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
