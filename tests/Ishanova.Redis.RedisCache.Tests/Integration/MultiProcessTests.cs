#if NET
// The coordinator runs on .NET; the .NET Framework side of X-04 is the net481 worker it starts.
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>
/// M-01 to M-03, cross-process initial load and X-04, with real separate processes (tests/Ishanova.Redis.RedisCache.Worker).
/// The worker must be built first (<c>dotnet build tests/Ishanova.Redis.RedisCache.Worker</c>); otherwise these tests
/// are skipped as pending, never passed.
/// </summary>
// Runs alone: its worker processes load the CPU, which would disturb the timing-sensitive tests running in parallel.
[Trait("Category", "MultiProcess")]
[Collection(IsolatedGroup.Name)]
public sealed class MultiProcessTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task M01_Stampede_AcrossProcesses_CallsTheFactoryOnce()
    {
        var connection = TestEnvironment.RequireRedis();
        var id = TestCache.NewApplicationId("m01");
        var startAt = StartInstant(seconds: 4);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            Worker.RunAsync("net10.0", Token, "stampede", connection, id, "cold-key", "25", startAt, "300")));

        var factoryCalls = results.Sum(r => r.Int("factoryCalls"));
        var values = results.SelectMany(r => r["values"].Split(',')).Distinct().ToList();
        Assert.All(results, r => Assert.Equal(0, r.Int("failures")));
        Assert.Equal(1, factoryCalls);
        Assert.Single(values);
    }

    [Fact]
    public async Task M02_RandomizedHistory_AcrossProcesses_HasNoStaleReads()
    {
        var connection = TestEnvironment.RequireRedis();
        var id = TestCache.NewApplicationId("m02");
        var startAt = StartInstant(seconds: 4);
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "isc-m02-" + Guid.NewGuid().ToString("N")));
        try
        {
            // ISHANOVA_M02="processes,durationMs,lanes" scales the run up for soak testing; the default is 4,8000,4.
            var scale = (Environment.GetEnvironmentVariable("ISHANOVA_M02") ?? "4,8000,4").Split(',');
            var files = Enumerable.Range(0, int.Parse(scale[0], CultureInfo.InvariantCulture)).Select(i => Path.Combine(directory.FullName, "history-" + i + ".tsv")).ToList();
            var results = await Task.WhenAll(files.Select((file, i) =>
                Worker.RunAsync("net10.0", Token, "history", connection, id, scale[1], (i + 1).ToString(CultureInfo.InvariantCulture), file, startAt, scale[2])));
            var history = files.SelectMany(File.ReadAllLines).Select(HistoryOperation.Parse).ToList();

            var violations = HistoryChecker.FindStaleReads(history);
            var reads = history.Count(o => o.Op == "read" && o.Value != "-");

            Assert.True(history.Count > 1_000, "Only " + history.Count + " operations were recorded.");
            Assert.True(reads > 100, "Only " + reads + " reads returned a value.");
            Assert.Equal(0, results.Sum(r => r.Int("errors")));
            Assert.True(violations.Count == 0, violations.Count + " stale reads, for example:\n" + string.Join("\n", violations.Take(5)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task M03_Reclaimers_InSeveralProcesses_OneKilled_AllJobsComplete()
    {
        var connection = TestEnvironment.RequireRedis();
        var id = TestCache.NewApplicationId("m03");
        await using var inspector = await TestCache.CreateAsync(connection, applicationId: id);

        var seed = await Worker.RunAsync("net10.0", Token, "reclaim-seed", connection, id, "3000");
        var entryKeys = (await inspector.ScopeKeysAsync()).Where(k => k.Contains(":e:{")).ToList();
        var reclaimers = Enumerable.Range(0, 3).Select(_ => Worker.Start("net10.0", "reclaim", connection, id, "30000")).ToList();
        try
        {
            await Task.WhenAll(reclaimers.Select(r => r.WaitForLineAsync("READY", Token)));
            await Task.Delay(150, Token);
            reclaimers[0].Kill();

            await FeatureTests.WaitUntilAsync(
                async () =>
                {
                    foreach (var key in entryKeys)
                    {
                        if (!await inspector.HoldsNoValueAsync(key))
                        {
                            return false;
                        }
                    }

                    return true;
                },
                timeoutMs: 30_000);

            Assert.Equal(3_000, seed.Int("written"));
            Assert.Equal(3_000, entryKeys.Count);
        }
        finally
        {
            foreach (var reclaimer in reclaimers)
            {
                reclaimer.Kill();
            }
        }
    }

    [Fact]
    public async Task N20_InitialLoad_AcrossProcesses_RunsOnce()
    {
        var connection = TestEnvironment.RequireRedis();
        var id = TestCache.NewApplicationId("n20");
        var startAt = StartInstant(seconds: 4);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            Worker.RunAsync("net10.0", Token, "init", connection, id, "20000", startAt)));

        Assert.Single(results, r => r["status"] == "Completed");
        Assert.Equal(3, results.Count(r => r["status"] == "Skipped"));
        Assert.Equal(1, results.Sum(r => r.Int("sourceCalls")));
        Assert.Equal(20_000, results.Sum(r => r.Int("written")));
    }

    [Theory]
    [InlineData("net481", "net10.0")]
    [InlineData("net10.0", "net481")]
    public async Task X04_CrossFramework_EntriesInvalidationsAndLeasesAreShared(string writer, string reader)
    {
        var connection = TestEnvironment.RequireRedis();
        var id = TestCache.NewApplicationId("x04");

        var written = await Worker.RunAsync(writer, Token, "interop-write", connection, id);
        var read = await Worker.RunAsync(reader, Token, "interop-read", connection, id);
        await Worker.RunAsync(reader, Token, "interop-invalidate", connection, id);
        var afterInvalidation = await Worker.RunAsync(writer, Token, "interop-read", connection, id);
        var startAt = StartInstant(seconds: 5);
        var stampede = await Task.WhenAll(
            Worker.RunAsync(writer, Token, "stampede", connection, id, "x04-cold", "10", startAt, "500"),
            Worker.RunAsync(reader, Token, "stampede", connection, id, "x04-cold", "10", startAt, "500"));

        Assert.Equal(5, written.Int("written"));
        Assert.Equal("NotFound", written["negative"]);
        Assert.Equal("plain-" + writer, read["plain"]);
        Assert.Equal(20_000 + writer.Length, read.Int("compressedLength"));
        Assert.Equal("42/answer/4/2026-12-15T00:00:00.0000000Z", read["object"]);
        Assert.Equal("tagged-" + writer, read["tagged"]);
        Assert.Equal("0.1.2.255", read["bytes"]);
        Assert.Equal("NotFound", read["negative"]);
        Assert.Equal(1, read.Int("groupMembers"));
        Assert.Equal("-", afterInvalidation["tagged"]);
        Assert.Equal("plain-" + writer, afterInvalidation["plain"]);
        Assert.Equal(1, stampede.Sum(r => r.Int("factoryCalls")));
        Assert.Single(stampede.SelectMany(r => r["values"].Split(',')).Distinct());
    }

    private static string StartInstant(int seconds) =>
        DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>One recorded operation of the M-02 history.</summary>
    private sealed record HistoryOperation(string Op, string Target, long Start, long End, string Outcome, string Value)
    {
        public static HistoryOperation Parse(string line)
        {
            var f = line.Split('\t');
            return new HistoryOperation(f[0], f[1], long.Parse(f[2], CultureInfo.InvariantCulture), long.Parse(f[3], CultureInfo.InvariantCulture), f[4], f[5]);
        }

        public override string ToString() => Op + " " + Target + " [" + Start + ".." + End + "] " + Outcome + " " + Value;
    }

    /// <summary>
    /// A read is stale when it returns a value although something that hides that value finished before the read
    /// started and began after the value's write had finished: a remove of the key, an invalidation of its tag, or a
    /// later unconditional Set that was written. Only real-time order between operations that do not overlap is used, so
    /// a reported violation is a genuine consistency failure (G-E3/G-E4, G-T1 in ARCHITECTURE.md §10).
    /// </summary>
    private static class HistoryChecker
    {
        public static List<string> FindStaleReads(List<HistoryOperation> history)
        {
            var writes = history.Where(o => o.Op is "set" or "load").ToDictionary(o => o.Value);
            var hiders = history.Where(o => o.Op is "remove" or "invalidate" || (o.Op == "set" && o.Outcome == "Written")).ToList();
            var violations = new List<string>();
            foreach (var read in history.Where(o => o.Op == "read" && o.Value != "-"))
            {
                if (!writes.TryGetValue(read.Value, out var write))
                {
                    violations.Add("read of a value nobody wrote: " + read);
                    continue;
                }

                var tag = "t" + ((read.Target[1] - '0') % 2);
                var hider = hiders.FirstOrDefault(h =>
                    h.Start > write.End
                    && h.End < read.Start
                    && h.Value != read.Value
                    && ((h.Op is "remove" or "set" && h.Target == read.Target) || (h.Op == "invalidate" && h.Target == tag)));
                if (hider is not null)
                {
                    violations.Add(read + " | written by " + write + " | hidden by " + hider);
                }
            }

            return violations;
        }
    }

    /// <summary>Runs the worker executable and parses its RESULT line.</summary>
    private sealed class Worker
    {
        private readonly Process _process;
        private readonly List<string> _output = new();
        private readonly TaskCompletionSource<bool> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Worker(Process process)
        {
            _process = process;
        }

        public static Worker Start(string framework, params string[] args)
        {
            var path = Locate(framework);
            var info = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
            {
                info.ArgumentList.Add(arg);
            }

            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            var worker = new Worker(process);
            process.OutputDataReceived += (_, e) => worker.Add(e.Data);
            process.ErrorDataReceived += (_, e) => worker.Add(e.Data is null ? null : "ERR " + e.Data);
            process.Exited += (_, _) => worker._exited.TrySetResult(true);
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return worker;
        }

        public static async Task<WorkerResult> RunAsync(string framework, CancellationToken cancellationToken, params string[] args)
        {
            var worker = Start(framework, args);
            try
            {
                await worker._exited.Task.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken);
                worker._process.WaitForExit();
            }
            catch
            {
                worker.Kill();
                throw;
            }

            var output = worker.Output();
            var result = output.LastOrDefault(l => l.StartsWith("RESULT ", StringComparison.Ordinal));
            Assert.True(worker._process.ExitCode == 0 && result is not null,
                framework + " worker " + string.Join(" ", args.Take(1)) + " exited with " + worker._process.ExitCode + ":\n" + string.Join("\n", output.TakeLast(30)));
            return new WorkerResult(result!.Substring(7).Split(' ').Select(p => p.Split(new[] { '=' }, 2)).ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : string.Empty));
        }

        public async Task WaitForLineAsync(string line, CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (!Output().Contains(line))
            {
                Assert.True(DateTime.UtcNow < deadline && !_exited.Task.IsCompleted, "The worker never printed " + line + ":\n" + string.Join("\n", Output()));
                await Task.Delay(50, cancellationToken);
            }
        }

        public void Kill()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void Add(string? line)
        {
            if (line is not null)
            {
                lock (_output)
                {
                    _output.Add(line);
                }
            }
        }

        private List<string> Output()
        {
            lock (_output)
            {
                return _output.ToList();
            }
        }

        private static string Locate(string framework)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ishanova.Redis.sln")))
            {
                directory = directory.Parent;
            }

            var path = directory is null
                ? null
                : Path.Combine(directory.FullName, "tests", "Ishanova.Redis.RedisCache.Worker", "bin", "Debug", framework, "Ishanova.Redis.RedisCache.Worker.exe");
            Assert.SkipWhen(path is null || !File.Exists(path), "Pending infrastructure: build tests/Ishanova.Redis.RedisCache.Worker (" + framework + ")");
            return path!;
        }
    }

    private sealed class WorkerResult(Dictionary<string, string> fields)
    {
        public string this[string name] => fields.TryGetValue(name, out var value) ? value : throw new KeyNotFoundException(name + " not in " + string.Join(" ", fields.Keys));

        public int Int(string name) => int.Parse(this[name], CultureInfo.InvariantCulture);
    }
}
#endif
