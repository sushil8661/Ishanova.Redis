using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Ishanova.Redis.RedisCache.Internal.Resilience;

/// <summary>Circuit states; the numeric values are reported by the <c>cache.circuit.state</c> gauge.</summary>
internal enum CircuitState
{
    Closed = 0,
    Open = 1,
    HalfOpen = 2,
}

/// <summary>Why the circuit opened; reported in the log and in the <c>CircuitStateChanged</c> event.</summary>
internal enum CircuitTripReason
{
    None,
    ConsecutiveFailures,
    FailureRatio,
    AuthenticationFailed,
    ProbeFailed,
}

/// <summary>
/// Identifies one admitted command: the breaker generation it was admitted in (advanced every time the circuit opens)
/// and whether it is the half-open probe. Completions of an older generation, or of a command that is not the probe,
/// never decide recovery (P2-14).
/// </summary>
internal readonly struct CircuitPermit
{
    public CircuitPermit(long generation, bool isProbe)
    {
        Generation = generation;
        IsProbe = isProbe;
    }

    public long Generation { get; }

    public bool IsProbe { get; }
}

/// <summary>The thresholds of a circuit breaker; replaced as a whole when the options change at runtime.</summary>
internal sealed class CircuitBreakerSettings
{
    public CircuitBreakerSettings(CircuitBreakerOptions options)
    {
        ConsecutiveFailureThreshold = options.ConsecutiveFailureThreshold;
        BreakDuration = options.BreakDuration;
        FailureRatioThreshold = options.FailureRatioThreshold;
        MinimumThroughput = options.MinimumThroughput;
        SamplingDuration = options.SamplingDuration;
    }

    public int ConsecutiveFailureThreshold { get; }

    public TimeSpan BreakDuration { get; }

    /// <summary>0 disables the ratio rule.</summary>
    public double FailureRatioThreshold { get; }

    public int MinimumThroughput { get; }

    public TimeSpan SamplingDuration { get; }
}

/// <summary>
/// Stops calling Redis after repeated failures, so a Redis outage costs fast misses instead of timeouts (§12.3).
/// Closed → Open when either rule trips: <c>ConsecutiveFailureThreshold</c> failures in a row, or a failure ratio of at
/// least <c>FailureRatioThreshold</c> over the last <c>SamplingDuration</c> with at least <c>MinimumThroughput</c> calls
/// (so a server that fails intermittently is also detected). Refused credentials open it at once. Open → HalfOpen after
/// <c>BreakDuration</c>; one probe decides.
/// </summary>
/// <remarks>
/// The closed state is read without locking, because every Redis command passes through here. A success costs a
/// timestamp read and one interlocked increment of the current sampling bucket.
/// </remarks>
internal sealed class RedisCircuitBreaker
{
    /// <summary>The sampling window is divided into this many buckets; the oldest bucket is dropped as time advances.</summary>
    private const int BucketCount = 10;

    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly string _cacheName;
    private readonly long[] _bucketEpochs = new long[BucketCount];
    private readonly int[] _bucketCalls = new int[BucketCount];
    private readonly int[] _bucketFailures = new int[BucketCount];
    private CircuitBreakerSettings _settings;
    private long _bucketWidthTicks;
    private int _state;
    private int _consecutiveFailures;
    private long _openedAt;
    private bool _probeInFlight;
    private long _generation;

    public RedisCircuitBreaker(CircuitBreakerOptions options, TimeProvider timeProvider, ILogger logger, string cacheName)
    {
        _timeProvider = timeProvider;
        _logger = logger;
        _cacheName = cacheName;
        _settings = new CircuitBreakerSettings(options);
        _bucketWidthTicks = BucketWidth(_settings, timeProvider);
    }

    /// <summary>Raised after every state change, outside the internal lock: (previous, current, reason).</summary>
    public Action<CircuitState, CircuitState, CircuitTripReason>? StateChanged { get; set; }

    public CircuitState State => (CircuitState)Volatile.Read(ref _state);

    public bool IsOpen => State != CircuitState.Closed;

    /// <summary>Applies changed thresholds (runtime options reload). The current state and its timing are kept.</summary>
    public void Reconfigure(CircuitBreakerOptions options)
    {
        var settings = new CircuitBreakerSettings(options);
        lock (_gate)
        {
            _settings = settings;
            Volatile.Write(ref _bucketWidthTicks, BucketWidth(settings, _timeProvider));
            Array.Clear(_bucketEpochs, 0, BucketCount);
        }
    }

    /// <summary>For callers that do not track their permit (tests): admits like <see cref="TryAcquirePermission(out CircuitPermit)"/>.</summary>
    public bool TryAcquirePermission() => TryAcquirePermission(out _);

    /// <summary>For callers that do not track their permit (tests): the completion of the most recently admitted command.</summary>
    public void RecordSuccess() => RecordSuccess(LatestPermit());

    /// <inheritdoc cref="RecordSuccess()"/>
    public void RecordFailure(bool immediately = false) => RecordFailure(LatestPermit(), immediately);

    /// <inheritdoc cref="RecordSuccess()"/>
    public void RecordNeutral() => RecordNeutral(LatestPermit());

    /// <summary>
    /// Returns <see langword="true"/> when a command may be sent now, with the <paramref name="permit"/> its completion must
    /// be reported with. In half-open state only one probe is allowed.
    /// </summary>
    public bool TryAcquirePermission(out CircuitPermit permit)
    {
        if (State == CircuitState.Closed)
        {
            permit = new CircuitPermit(Volatile.Read(ref _generation), isProbe: false);
            return true;
        }

        permit = default;

        var changed = false;
        lock (_gate)
        {
            if (State == CircuitState.Open)
            {
                if (_timeProvider.GetElapsedTime(_openedAt) < _settings.BreakDuration)
                {
                    return false;
                }

                Volatile.Write(ref _state, (int)CircuitState.HalfOpen);
                changed = true;
            }

            if (State == CircuitState.Closed)
            {
                permit = new CircuitPermit(_generation, isProbe: false);
                return true;
            }

            if (_probeInFlight)
            {
                return false;
            }

            _probeInFlight = true;
            permit = new CircuitPermit(_generation, isProbe: true);
        }

        if (changed)
        {
            StateChanged?.Invoke(CircuitState.Open, CircuitState.HalfOpen, CircuitTripReason.None);
        }

        return true;
    }

    public void RecordSuccess(CircuitPermit permit)
    {
        if (State == CircuitState.Closed)
        {
            if (Volatile.Read(ref _consecutiveFailures) != 0)
            {
                Interlocked.Exchange(ref _consecutiveFailures, 0);
            }

            Sample(failure: false);
            return;
        }

        CircuitState previous;
        lock (_gate)
        {
            // Only the current probe closes the circuit: a command admitted before it opened says nothing about recovery.
            if (!IsCurrentProbe(permit))
            {
                return;
            }

            _probeInFlight = false;
            _consecutiveFailures = 0;
            previous = State;
            if (previous == CircuitState.Closed)
            {
                return;
            }

            Volatile.Write(ref _state, (int)CircuitState.Closed);
            Array.Clear(_bucketEpochs, 0, BucketCount);
            Log.CircuitClosed(_logger, _cacheName);
        }

        StateChanged?.Invoke(previous, CircuitState.Closed, CircuitTripReason.None);
    }

    /// <param name="immediately">Open regardless of the thresholds (refused credentials).</param>
    /// <param name="permit">The permit the failed command was admitted with.</param>
    public void RecordFailure(CircuitPermit permit, bool immediately = false)
    {
        var reason = CircuitTripReason.None;
        if (State == CircuitState.Closed)
        {
            if (permit.Generation != Volatile.Read(ref _generation))
            {
                // Admitted before the circuit last opened: already accounted for by that opening.
                return;
            }

            var consecutive = Interlocked.Increment(ref _consecutiveFailures);
            var (calls, failures) = Sample(failure: true);
            var settings = Volatile.Read(ref _settings);
            if (immediately)
            {
                reason = CircuitTripReason.AuthenticationFailed;
            }
            else if (consecutive >= settings.ConsecutiveFailureThreshold)
            {
                reason = CircuitTripReason.ConsecutiveFailures;
            }
            else if (settings.FailureRatioThreshold > 0 && calls >= settings.MinimumThroughput && failures >= calls * settings.FailureRatioThreshold)
            {
                reason = CircuitTripReason.FailureRatio;
            }
            else
            {
                return;
            }
        }
        else
        {
            reason = immediately ? CircuitTripReason.AuthenticationFailed : CircuitTripReason.ProbeFailed;
        }

        CircuitState previous;
        lock (_gate)
        {
            previous = State;
            if (previous == CircuitState.Open || (previous == CircuitState.HalfOpen && !IsCurrentProbe(permit)))
            {
                // Open already, or a late failure of a command that is not the probe: the probe alone decides.
                return;
            }

            if (previous == CircuitState.Closed && permit.Generation != _generation)
            {
                return;
            }

            _probeInFlight = false;
            _generation++;
            _openedAt = _timeProvider.GetTimestamp();
            Volatile.Write(ref _state, (int)CircuitState.Open);
            Log.CircuitOpened(_logger, _cacheName, _settings.BreakDuration, reason.ToString());
        }

        StateChanged?.Invoke(previous, CircuitState.Open, reason);
    }

    /// <summary>Ends a probe whose failure says nothing about availability (for example an out-of-memory reply).</summary>
    public void RecordNeutral(CircuitPermit permit)
    {
        if (State == CircuitState.Closed)
        {
            return;
        }

        lock (_gate)
        {
            if (IsCurrentProbe(permit))
            {
                _probeInFlight = false;
            }
        }
    }

    /// <summary>Under <see cref="_gate"/>: whether the permit is the outstanding probe of the current generation.</summary>
    private bool IsCurrentProbe(CircuitPermit permit) => permit.IsProbe && permit.Generation == _generation && _probeInFlight;

    /// <summary>The permit of the most recently admitted command, for callers that do not track permits.</summary>
    private CircuitPermit LatestPermit()
    {
        lock (_gate)
        {
            return new CircuitPermit(_generation, isProbe: _probeInFlight);
        }
    }

    /// <summary>The sampling window's totals, for tests and diagnostics.</summary>
    public (int Calls, int Failures) WindowTotals() => Totals(CurrentEpoch());

    /// <summary>Counts one outcome in the current bucket and returns the window's totals when it was a failure.</summary>
    private (int Calls, int Failures) Sample(bool failure)
    {
        if (Volatile.Read(ref _settings).FailureRatioThreshold <= 0)
        {
            return (0, 0);
        }

        var epoch = CurrentEpoch();
        var index = (int)(epoch % BucketCount);
        if (Volatile.Read(ref _bucketEpochs[index]) != epoch)
        {
            lock (_gate)
            {
                if (_bucketEpochs[index] != epoch)
                {
                    _bucketCalls[index] = 0;
                    _bucketFailures[index] = 0;
                    Volatile.Write(ref _bucketEpochs[index], epoch);
                }
            }
        }

        Interlocked.Increment(ref _bucketCalls[index]);
        if (!failure)
        {
            return (0, 0);
        }

        Interlocked.Increment(ref _bucketFailures[index]);
        return Totals(epoch);
    }

    private (int Calls, int Failures) Totals(long epoch)
    {
        var calls = 0;
        var failures = 0;
        for (var i = 0; i < BucketCount; i++)
        {
            var bucketEpoch = Volatile.Read(ref _bucketEpochs[i]);
            if (bucketEpoch > epoch - BucketCount && bucketEpoch <= epoch)
            {
                calls += Volatile.Read(ref _bucketCalls[i]);
                failures += Volatile.Read(ref _bucketFailures[i]);
            }
        }

        return (calls, failures);
    }

    private long CurrentEpoch() => _timeProvider.GetTimestamp() / Volatile.Read(ref _bucketWidthTicks);

    private static long BucketWidth(CircuitBreakerSettings settings, TimeProvider timeProvider) =>
        Math.Max(1, (long)(settings.SamplingDuration.TotalSeconds * timeProvider.TimestampFrequency / BucketCount));
}
