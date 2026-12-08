using System.Diagnostics;
using System.Security.Cryptography;
using Baton.Core;
using Baton.Core.Net;

namespace Baton.Tests;

/// <summary>The per-server connection budget: fair shares, order of arrival, cancellation, and permits returned while a job only waits.</summary>
public sealed class ConnectionBudgetTests : IAsyncLifetime
{
    private TestFileServer _server = null!;
    private readonly HttpClient _http = DownloadService.CreateHttpClient();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dm-tests", Guid.NewGuid().ToString("N"));
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    public async Task InitializeAsync() => _server = await TestFileServer.StartAsync();

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _http.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private const string Host = "http://example.test:80";

    [Fact]
    public async Task TryAcquire_TakesAFreePermit_ButNeverWaitsAndNeverPassesSomeoneOver()
    {
        var budget = new ConnectionBudget(() => 2);
        var a = new object();
        var b = new object();
        var c = new object();

        var first = budget.TryAcquire(Host, a);
        var second = budget.TryAcquire(Host, b);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal((2, 0), budget.Snapshot(Host));
        Assert.Null(budget.TryAcquire(Host, c)); // the cap is reached: no waiting, nothing queued
        Assert.Equal((2, 0), budget.Snapshot(Host));

        // Someone waits for the server: a permit that comes free goes to the one who waits, not to a newcomer.
        var waiting = budget.AcquireAsync(Host, c, CancellationToken.None);
        first!.Dispose();
        var granted = await waiting.WaitAsync(Patience);
        Assert.Null(budget.TryAcquire(Host, new object())); // full again

        var third = new object();
        var late = budget.AcquireAsync(Host, third, CancellationToken.None);
        granted.Dispose();
        (await late.WaitAsync(Patience)).Dispose();
        second!.Dispose();
        Assert.Equal((0, 0), budget.Snapshot(Host));

        var again = budget.TryAcquire(Host, a);
        Assert.NotNull(again);
        again!.Dispose();
        again.Dispose(); // twice counts once
        Assert.Equal((0, 0), budget.Snapshot(Host));
    }

    [Fact]
    public async Task TryAcquire_WhenSomeoneIsQueued_RefusesEvenIfAPermitIsFree()
    {
        var budget = new ConnectionBudget(() => 1);
        var holder = budget.TryAcquire(Host, new object())!;
        var waiter = budget.AcquireAsync(Host, new object(), CancellationToken.None);
        Assert.Equal((1, 1), budget.Snapshot(Host));
        holder.Dispose(); // the permit goes to the waiter at once, before any newcomer can take it
        Assert.Null(budget.TryAcquire(Host, new object()));
        (await waiter.WaitAsync(Patience)).Dispose();
        Assert.Equal((0, 0), budget.Snapshot(Host));
    }

    [Fact]
    public async Task Permits_BeyondTheCap_WaitInOrderOfArrival_AndAreGivenBack()
    {
        var budget = new ConnectionBudget(() => 2);
        var a = new object();
        var b = new object();
        var c = new object();
        var first = await budget.AcquireAsync(Host, a, CancellationToken.None);
        var second = await budget.AcquireAsync(Host, b, CancellationToken.None);

        var thirdTask = budget.AcquireAsync(Host, c, CancellationToken.None);
        var fourthTask = budget.AcquireAsync(Host, c, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(thirdTask.IsCompleted);
        Assert.Equal((2, 2), budget.Snapshot(Host));
        Assert.True(budget.IsWaiting(c));

        first.Dispose();
        var third = await thirdTask.WaitAsync(Patience);
        Assert.False(fourthTask.IsCompleted); // one permit freed, one request served, in order
        second.Dispose();
        var fourth = await fourthTask.WaitAsync(Patience);

        third.Dispose();
        third.Dispose(); // giving back twice counts once
        fourth.Dispose();
        Assert.Equal((0, 0), budget.Snapshot(Host));
    }

    [Fact]
    public async Task EveryJob_GetsAPermit_BeforeAnyJobGetsASecondOne()
    {
        var budget = new ConnectionBudget(() => 4);
        var greedy = new object();
        var late = new object();
        var held = new List<ConnectionBudget.ConnectionPermit>();
        for (var i = 0; i < 4; i++)
            held.Add(await budget.AcquireAsync(Host, greedy, CancellationToken.None));

        var greedyMore = budget.AcquireAsync(Host, greedy, CancellationToken.None);
        var lateFirst = budget.AcquireAsync(Host, late, CancellationToken.None);
        held[0].Dispose();

        // The permit goes to the job that has none, though the other asked first.
        var permit = await lateFirst.WaitAsync(Patience);
        Assert.False(greedyMore.IsCompleted);
        permit.Dispose();
        (await greedyMore.WaitAsync(Patience)).Dispose();
        foreach (var p in held)
            p.Dispose();
    }

    [Fact]
    public async Task ADifferentServer_HasItsOwnBudget()
    {
        var budget = new ConnectionBudget(() => 1);
        using var one = await budget.AcquireAsync("http://a.test:80", new object(), CancellationToken.None);
        using var other = await budget.AcquireAsync("http://b.test:80", new object(), CancellationToken.None);
        Assert.Equal((1, 0), budget.Snapshot("http://a.test:80"));
    }

    [Fact]
    public async Task ACancelledWait_LeavesTheQueue_AndLosesNoPermit()
    {
        var budget = new ConnectionBudget(() => 1);
        var holder = await budget.AcquireAsync(Host, new object(), CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var cancelled = budget.AcquireAsync(Host, new object(), cts.Token);
        var next = budget.AcquireAsync(Host, new object(), CancellationToken.None);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        holder.Dispose();
        (await next.WaitAsync(Patience)).Dispose();
        Assert.Equal((0, 0), budget.Snapshot(Host));
    }

    [Fact]
    public async Task TenDownloadsFromOneServer_NeverHoldMoreThanTheCap_AndAllComplete()
    {
        const int cap = 4;
        var budget = new ConnectionBudget(() => cap);
        var files = Enumerable.Range(0, 10).Select(i => new ServedFile
        {
            Content = TestFileServer.RandomBytes(512 * 1024, 100 + i),
            Throttle = _ => 2 * 1024 * 1024,
        }).ToList();
        var jobs = files.Select((file, i) => new DownloadJob(
            new DownloadRecord { Id = i + 1, Url = _server.Add($"ten{i}.bin", file), Directory = _dir }, _http, new RateLimiter(), Options(budget, connections: 3))).ToList();

        var peak = 0;
        using var stop = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                peak = Math.Max(peak, budget.Snapshot(ConnectionBudget.KeyOf(_server.BaseUrl)).Used);
                await Task.Delay(5);
            }
        });
        await Task.WhenAll(jobs.Select(j => j.RunAsync(CancellationToken.None))).WaitAsync(TimeSpan.FromSeconds(60));
        await stop.CancelAsync();
        await watcher;

        Assert.True(peak <= cap, $"{peak} connections were held at once, the cap is {cap}");
        Assert.True(peak >= 1);
        for (var i = 0; i < files.Count; i++)
            Assert.Equal(files[i].Sha256, HashOf(Path.Combine(_dir, $"ten{i}.bin")));
        Assert.Equal((0, 0), budget.Snapshot(ConnectionBudget.KeyOf(_server.BaseUrl)));
    }

    /// <summary>
    /// The app's HTTP pool has the same limit as the budget (NetworkContext). A download added while another holds every connection
    /// used to send its one-byte probe without a permit, so the probe waited in the pool: the budget never saw a waiter, the row stayed on
    /// "Connecting", nobody yielded a connection and the new download starved until the first one ended (found in a real trial, 1.5).
    /// </summary>
    [Fact]
    public async Task ADownloadAddedWhileAnotherHoldsEveryConnection_WaitsInTheBudget_AndGetsAShare()
    {
        const int cap = 2;
        var budget = new ConnectionBudget(() => cap);
        using var pool = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = cap, AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.None })
        { Timeout = Timeout.InfiniteTimeSpan };
        var requestsA = 0;
        var urlA = _server.Add("pool-a.bin", new ServedFile { Content = TestFileServer.RandomBytes(64 * 1024 * 1024, 31), Throttle = _ => 512 * 1024, OnRequest = _ => Interlocked.Increment(ref requestsA) });
        var urlB = _server.Add("pool-b.bin", new ServedFile { Content = TestFileServer.RandomBytes(64 * 1024 * 1024, 32), Throttle = _ => 512 * 1024 });
        var key = ConnectionBudget.KeyOf(urlA);
        using var cts = new CancellationTokenSource();

        var first = new DownloadJob(new DownloadRecord { Id = 1, Url = urlA, Directory = Path.Combine(_dir, "pa") }, pool, new RateLimiter(), Options(budget, connections: 4));
        var firstRun = first.RunAsync(cts.Token);
        var sw = Stopwatch.StartNew();
        // The server has seen both requests of the first download: every connection of the HTTP pool is busy with its long answers (a second
        // download added a moment earlier could still slip its probe into a free pool connection and hide the defect).
        while ((budget.Snapshot(key).Used < cap || Volatile.Read(ref requestsA) < cap) && sw.Elapsed < Patience)
            await Task.Delay(10);
        Assert.Equal(cap, budget.Snapshot(key).Used); // the first download holds every connection of the server
        Assert.True(Volatile.Read(ref requestsA) >= cap);

        var second = new DownloadJob(new DownloadRecord { Id = 2, Url = urlB, Directory = Path.Combine(_dir, "pb") }, pool, new RateLimiter(), Options(budget, connections: 4));
        var secondRun = second.RunAsync(cts.Token);
        sw.Restart();
        // At 512 KB/s the first download cannot finish in the time of this test, so whatever the second does, it does while the pool is full.
        while (!budget.IsWaiting(second) && second.ActiveConnections == 0 && sw.Elapsed < TimeSpan.FromSeconds(3))
            await Task.Delay(10);
        Assert.True(budget.IsWaiting(second) || second.ActiveConnections > 0, "the second download is neither waiting in the budget nor connected: its probe is stuck in the HTTP pool");

        // The first one gives a connection back at its next safe moment, so the second gets its share while the first is still running.
        sw.Restart();
        while (second.ActiveConnections == 0 && sw.Elapsed < Patience)
            await Task.Delay(10);
        Assert.True(second.ActiveConnections > 0, "the second download never got a connection");
        Assert.False(firstRun.IsCompleted);
        Assert.True(first.ActiveConnections >= 1, "the first download was left without any connection");

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstRun.WaitAsync(Patience));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondRun.WaitAsync(Patience));
        Assert.Equal((0, 0), budget.Snapshot(key));
    }

    /// <summary>The same for a download that is resumed (its probe is the plain one-byte request): it too waits in the budget, not in the pool.</summary>
    [Fact]
    public async Task AResumedDownloadAddedWhileAnotherHoldsEveryConnection_AlsoWaitsInTheBudget_AndGetsAShare()
    {
        const int cap = 2;
        // A download stopped part of the way earlier, with nothing else running.
        var fileB = new ServedFile { Content = TestFileServer.RandomBytes(64 * 1024 * 1024, 42), Throttle = _ => 2 * 1024 * 1024 };
        var urlB = _server.Add("resume-b.bin", fileB);
        DownloadRecord? saved = null;
        var early = new DownloadJob(new DownloadRecord { Id = 2, Url = urlB, Directory = Path.Combine(_dir, "rb") }, _http, new RateLimiter(),
            Options(new ConnectionBudget(() => 64), connections: 2), r => { saved = r; return Task.CompletedTask; });
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1.5)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => early.RunAsync(stop.Token));
        Assert.True(saved!.Segments.Sum(s => s.Written) > 0, "nothing was saved to resume from");

        var budget = new ConnectionBudget(() => cap);
        using var pool = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = cap, AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.None })
        { Timeout = Timeout.InfiniteTimeSpan };
        var requestsA = 0;
        var urlA = _server.Add("resume-a.bin", new ServedFile { Content = TestFileServer.RandomBytes(64 * 1024 * 1024, 41), Throttle = _ => 512 * 1024, OnRequest = _ => Interlocked.Increment(ref requestsA) });
        var key = ConnectionBudget.KeyOf(urlA);
        using var cts = new CancellationTokenSource();
        var first = new DownloadJob(new DownloadRecord { Id = 1, Url = urlA, Directory = Path.Combine(_dir, "ra") }, pool, new RateLimiter(), Options(budget, connections: 4));
        var firstRun = first.RunAsync(cts.Token);
        var sw = Stopwatch.StartNew();
        while ((budget.Snapshot(key).Used < cap || Volatile.Read(ref requestsA) < cap) && sw.Elapsed < Patience)
            await Task.Delay(10);
        Assert.Equal(cap, budget.Snapshot(key).Used);
        Assert.True(Volatile.Read(ref requestsA) >= cap);

        var resumed = new DownloadJob(saved.Clone(), pool, new RateLimiter(), Options(budget, connections: 4));
        var resumedRun = resumed.RunAsync(cts.Token);
        sw.Restart();
        while (!budget.IsWaiting(resumed) && resumed.ActiveConnections == 0 && sw.Elapsed < TimeSpan.FromSeconds(3))
            await Task.Delay(10);
        Assert.True(budget.IsWaiting(resumed) || resumed.ActiveConnections > 0, "the resumed download is neither waiting in the budget nor connected: its probe is stuck in the HTTP pool");

        sw.Restart();
        while (resumed.ActiveConnections == 0 && sw.Elapsed < Patience)
            await Task.Delay(10);
        Assert.True(resumed.ActiveConnections > 0, "the resumed download never got a connection");
        Assert.False(firstRun.IsCompleted);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstRun.WaitAsync(Patience));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resumedRun.WaitAsync(Patience));
        Assert.Equal((0, 0), budget.Snapshot(key));
    }

    [Fact]
    public async Task CancellingJobs_WhileTheyHoldOrAwaitPermits_GivesEverythingBack()
    {
        var budget = new ConnectionBudget(() => 2);
        var file = new ServedFile { Content = TestFileServer.RandomBytes(4 * 1024 * 1024, 77), Throttle = _ => 256 * 1024 };
        var url = _server.Add("cancel.bin", file);
        using var cts = new CancellationTokenSource();
        var jobs = Enumerable.Range(0, 4).Select(i => new DownloadJob(
            new DownloadRecord { Id = i + 1, Url = url, Directory = Path.Combine(_dir, $"c{i}") }, _http, new RateLimiter(), Options(budget, connections: 2))).ToList();
        var runs = jobs.Select(j => j.RunAsync(cts.Token)).ToList();

        var key = ConnectionBudget.KeyOf(url);
        var sw = Stopwatch.StartNew();
        while (budget.Snapshot(key).Waiting == 0 && sw.Elapsed < Patience)
            await Task.Delay(10);
        Assert.True(budget.Snapshot(key).Waiting > 0, "the jobs never had to wait");

        await cts.CancelAsync();
        foreach (var run in runs)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Patience));
        Assert.Equal((0, 0), budget.Snapshot(key));
    }

    [Fact]
    public async Task WhileAJobWaitsForRetryAfter_ItsPermitServesAnotherDownload()
    {
        var budget = new ConnectionBudget(() => 1);
        // The probe passes, the first data request is refused and asks for 3 s.
        var slow = new ServedFile { Content = TestFileServer.RandomBytes(128 * 1024, 31), RejectRequests = 1, AllowFirstRequests = 1, RetryAfter = "3" };
        var quick = new ServedFile { Content = TestFileServer.RandomBytes(128 * 1024, 32) };
        var slowUrl = _server.Add("slow.bin", slow);
        var quickUrl = _server.Add("quick.bin", quick);

        // The one-byte probe of old (no open probe): this is about the wait of a data request; the wait of a refused probe is in ImmediateStartTests.
        var waitingOptions = Options(budget, connections: 1);
        waitingOptions.ProbeHoldLimit = TimeSpan.Zero;
        var waiting = new DownloadJob(new DownloadRecord { Id = 1, Url = slowUrl, Directory = _dir }, _http, new RateLimiter(), waitingOptions);
        var other = new DownloadJob(new DownloadRecord { Id = 2, Url = quickUrl, Directory = _dir }, _http, new RateLimiter(), Options(budget, connections: 1));

        var sw = Stopwatch.StartNew();
        var first = waiting.RunAsync(CancellationToken.None);
        while (Volatile.Read(ref slow.Rejected) < 1 && sw.Elapsed < Patience)
            await Task.Delay(10);
        Assert.True(slow.Rejected >= 1, "the refusal never came");

        var started = sw.Elapsed;
        await other.RunAsync(CancellationToken.None).WaitAsync(Patience);
        var served = sw.Elapsed - started;

        Assert.False(first.IsCompleted, "the waiting job should still be waiting");
        Assert.True(served < TimeSpan.FromSeconds(2), $"the other download waited {served} for a permit held by a job that only waits");
        await first.WaitAsync(Patience);
        Assert.Equal(slow.Sha256, HashOf(Path.Combine(_dir, "slow.bin")));
        Assert.Equal(quick.Sha256, HashOf(Path.Combine(_dir, "quick.bin")));
        Assert.Equal((0, 0), budget.Snapshot(ConnectionBudget.KeyOf(slowUrl)));
    }

    [Fact]
    public async Task ShouldYield_OnlyWhenAnotherOwnerWaits_AndTheHolderIsOverItsShare()
    {
        var budget = new ConnectionBudget(() => 4);
        var a = new object();
        var b = new object();
        var held = new List<ConnectionBudget.ConnectionPermit>();
        for (var i = 0; i < 4; i++)
            held.Add(await budget.AcquireAsync(Host, a, CancellationToken.None));
        Assert.False(budget.ShouldYield(Host, a)); // nobody waits

        var own = budget.AcquireAsync(Host, a, CancellationToken.None);
        Assert.False(budget.ShouldYield(Host, a)); // only its own request waits

        var other = budget.AcquireAsync(Host, b, CancellationToken.None);
        Assert.True(budget.ShouldYield(Host, a));  // 4 held, share is 2
        Assert.False(budget.ShouldYield(Host, b)); // holds nothing

        held[0].Dispose();
        held[1].Dispose();
        var bPermit = await other.WaitAsync(Patience);
        Assert.False(budget.ShouldYield(Host, a)); // down to its share
        bPermit.Dispose();
        (await own.WaitAsync(Patience)).Dispose();
        held[2].Dispose();
        held[3].Dispose();
        Assert.Equal((0, 0), budget.Snapshot(Host));
    }

    [Fact]
    public async Task ShouldYield_IsFalse_WhenTheWaitingOwnerAlreadyHasItsShare()
    {
        // Ten downloads, cap 16: share 1. Everyone holds one or two and wants more: nobody has to give anything back.
        var budget = new ConnectionBudget(() => 16);
        var owners = Enumerable.Range(0, 10).Select(_ => new object()).ToList();
        var held = new List<ConnectionBudget.ConnectionPermit>();
        foreach (var o in owners)
            held.Add(await budget.AcquireAsync(Host, o, CancellationToken.None));
        for (var i = 0; i < 6; i++)
            held.Add(await budget.AcquireAsync(Host, owners[0], CancellationToken.None)); // owner 0 holds 7
        var more = owners.Skip(1).Select(o => budget.AcquireAsync(Host, o, CancellationToken.None)).ToList();
        Assert.False(budget.ShouldYield(Host, owners[0])); // the waiters hold their share (1)
        foreach (var p in held)
            p.Dispose();
        foreach (var t in more)
            (await t.WaitAsync(Patience)).Dispose();
    }

    [Fact]
    public async Task ALateDownload_StartsWithinSeconds_WhileTwoOthersHoldTheWholeCap()
    {
        var budget = new ConnectionBudget(() => 16);
        ServedFile Slow(int seed) => new() { Content = TestFileServer.RandomBytes(16 * 1024 * 1024, seed), Throttle = _ => 512 * 1024 };
        var files = new[] { Slow(1), Slow(2), Slow(3) };
        var jobs = files.Select((file, i) => new DownloadJob(
            new DownloadRecord { Id = i + 1, Url = _server.Add($"late{i}.bin", file), Directory = _dir }, _http, new RateLimiter(), Options(budget, connections: 8))).ToList();
        var key = ConnectionBudget.KeyOf(_server.BaseUrl);

        var runs = new List<Task> { jobs[0].RunAsync(CancellationToken.None), jobs[1].RunAsync(CancellationToken.None) };
        var sw = Stopwatch.StartNew();
        while (budget.Snapshot(key).Used < 16 && sw.Elapsed < Patience)
            await Task.Delay(10);
        Assert.Equal(16, budget.Snapshot(key).Used);

        runs.Add(jobs[2].RunAsync(CancellationToken.None));
        var arrived = sw.Elapsed;
        while (jobs[2].BytesDownloaded == 0 && sw.Elapsed < Patience)
            await Task.Delay(10);
        var waited = sw.Elapsed - arrived;

        Assert.True(waited < TimeSpan.FromSeconds(2.5), $"the late download waited {waited} for its first byte");
        await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(60));
        for (var i = 0; i < files.Length; i++)
            Assert.Equal(files[i].Sha256, HashOf(Path.Combine(_dir, $"late{i}.bin")));
        Assert.Equal((0, 0), budget.Snapshot(key));
    }

    [Fact]
    public async Task TenDownloadsFromOneServer_AllAdvanceTogether_UnderTheDefaultCap()
    {
        var budget = new ConnectionBudget(() => 16);
        var files = Enumerable.Range(0, 10).Select(i => new ServedFile
        {
            Content = TestFileServer.RandomBytes(8 * 1024 * 1024, 200 + i),
            Throttle = _ => 512 * 1024,
        }).ToList();
        var jobs = files.Select((file, i) => new DownloadJob(
            new DownloadRecord { Id = i + 1, Url = _server.Add($"ten16-{i}.bin", file), Directory = _dir }, _http, new RateLimiter(), Options(budget, connections: 8))).ToList();

        var runs = jobs.Select(j => j.RunAsync(CancellationToken.None)).ToList();
        var sw = Stopwatch.StartNew();
        while (jobs.Any(j => j.BytesDownloaded == 0) && sw.Elapsed < TimeSpan.FromSeconds(6))
            await Task.Delay(20);
        Assert.True(jobs.All(j => j.BytesDownloaded > 0), $"after {sw.Elapsed} {jobs.Count(j => j.BytesDownloaded == 0)} of 10 had no data yet");

        await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(90));
        for (var i = 0; i < files.Count; i++)
            Assert.Equal(files[i].Sha256, HashOf(Path.Combine(_dir, $"ten16-{i}.bin")));
        Assert.Equal((0, 0), budget.Snapshot(ConnectionBudget.KeyOf(_server.BaseUrl)));
    }

    private static EngineOptions Options(ConnectionBudget budget, int connections) => new()
    {
        MaxConnections = connections,
        MinSegmentSize = 64 * 1024,
        BufferSize = 16 * 1024,
        ReadTimeout = TimeSpan.FromSeconds(10),
        MaxRetries = 5,
        RetryBaseDelay = TimeSpan.FromMilliseconds(20),
        CheckpointInterval = TimeSpan.FromMilliseconds(200),
        MaxRetryAfterWait = TimeSpan.FromSeconds(10),
        Budget = budget,
    };

    private static string HashOf(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
