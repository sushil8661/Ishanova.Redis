namespace Ishanova.Redis.RedisCache.Internal.Resilience;

/// <summary>Kinds of journaled operations; each is replayed with the script that produced it.</summary>
internal enum JournalOperationKind
{
    /// <summary>Keys: [entry key]. Replayed with entry_remove.</summary>
    EntryRemove,

    /// <summary>Keys: [document key, tombstone key]. Replayed with semantic_remove.</summary>
    SemanticRemove,

    /// <summary>Keys: tag or epoch keys. Replayed with tag_invalidate (hard).</summary>
    VersionInvalidation,

    /// <summary>Keys: tag or epoch keys. Replayed with tag_invalidate (soft).</summary>
    SoftVersionInvalidation,
}

/// <summary>An acknowledged remove or invalidation. Holds keys only, never values.</summary>
internal sealed class JournalOperation
{
    public JournalOperation(JournalOperationKind kind, IReadOnlyList<string> keys)
    {
        Kind = kind;
        Keys = keys;
    }

    public JournalOperationKind Kind { get; }

    public IReadOnlyList<string> Keys { get; }
}

/// <summary>The operations to replay, and whether some were dropped by overflow within the window.</summary>
internal sealed class JournalReplaySet
{
    public JournalReplaySet(IReadOnlyList<JournalOperation> operations, bool overflowed)
    {
        Operations = operations;
        Overflowed = overflowed;
    }

    public IReadOnlyList<JournalOperation> Operations { get; }

    public bool Overflowed { get; }
}

/// <summary>
/// A bounded, in-memory ring of the removes and invalidations acknowledged by this process within the replay window
/// (ARCHITECTURE.md §12.3.1). After a failover, acknowledged but unreplicated operations may be lost; replaying them
/// produces new tokens, so a replay can only delete or invalidate, never resurrect or validate stale data.
/// </summary>
internal sealed class FailoverRecoveryJournal
{
    private readonly object _gate = new();
    private readonly Queue<(long Timestamp, JournalOperation Operation)> _operations = new();
    private readonly TimeSpan _replayWindow;
    private readonly int _capacity;
    private readonly TimeProvider _timeProvider;
    private long? _lastOverflowTimestamp;

    public FailoverRecoveryJournal(TimeSpan replayWindow, int capacity, TimeProvider timeProvider)
    {
        _replayWindow = replayWindow;
        _capacity = capacity;
        _timeProvider = timeProvider;
    }

    public void Record(JournalOperation operation)
    {
        var now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            PruneExpired();
            if (_operations.Count == _capacity)
            {
                _operations.Dequeue();
                _lastOverflowTimestamp = now;
            }

            _operations.Enqueue((now, operation));
        }
    }

    /// <summary>
    /// Returns the operations still inside the window. They stay journaled, so a later connection event within the window
    /// replays them again; replays are idempotent in effect (they only invalidate).
    /// </summary>
    public JournalReplaySet GetReplaySet()
    {
        lock (_gate)
        {
            PruneExpired();
            var operations = new List<JournalOperation>(_operations.Count);
            foreach (var item in _operations)
            {
                operations.Add(item.Operation);
            }

            var overflowed = _lastOverflowTimestamp is long overflowAt && _timeProvider.GetElapsedTime(overflowAt) < _replayWindow;
            return new JournalReplaySet(operations, overflowed);
        }
    }

    private void PruneExpired()
    {
        while (_operations.Count > 0 && _timeProvider.GetElapsedTime(_operations.Peek().Timestamp) >= _replayWindow)
        {
            _operations.Dequeue();
        }
    }
}
