using System.Security.Cryptography;
using Baton.Core;
using Baton.Core.Net;

namespace Baton.Tests;

/// <summary>
/// After a cut in the middle of a body, a connection that delivered plenty reconnects almost at once, a few times in a row; a short
/// connection, a refusal or a pause asked by the server keep the ordinary backoff.
/// </summary>
public sealed class QuickReconnectTests : IAsyncLifetime
{
    private TestFileServer _server = null!;
    private readonly HttpClient _http = DownloadService.CreateHttpClient();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dm-tests", Guid.NewGuid().ToString("N"));

    public async Task InitializeAsync() => _server = await TestFileServer.StartAsync();

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _http.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>
    /// The ordinary backoff base, wide on purpose: a quick reconnection (about 100 ms) and the lowest ordinary wait (0.8 x this) are then far
    /// apart, so the checks below are relative ("much shorter than the lowest backoff", "not shorter than it") and no absolute limit in
    /// milliseconds decides: a slow machine adds tens or hundreds of milliseconds to every gap.
    /// </summary>
    private static readonly TimeSpan Base = TimeSpan.FromMilliseconds(1500);

    private sealed class LowestRandom : Random
    {
        public override double NextDouble() => 0;
    }

    /// <summary>The shortest wait the engine's own backoff gives after the n-th failure in a row (its random factor at its lowest).</summary>
    private static TimeSpan LowestBackoff(int failures) => DownloadJob.BackoffDelay(Base, failures, new LowestRandom());

    /// <summary>A quick reconnection is shorter than half of the lowest first backoff: more than the wait it replaces, never reached by it.</summary>
    private static double QuickCeilingMs => LowestBackoff(1).TotalMilliseconds / 2;

    /// <summary>...and it is not instantaneous: it waits for about half of the configured quick delay at least (the delay varies by +-25 %).</summary>
    private static double QuickFloorMs => Options().QuickReconnectDelay.TotalMilliseconds * 0.5;

    private static void AssertQuick(double gap, string what) =>
        Assert.True(gap < QuickCeilingMs && gap >= QuickFloorMs, $"{what}: {gap:N0} ms, a quick reconnection is {QuickFloorMs:N0}-{QuickCeilingMs:N0} ms");

    private static void AssertBackoff(double gap, int failures, string what) =>
        Assert.True(gap >= LowestBackoff(failures).TotalMilliseconds, $"{what}: {gap:N0} ms, the backoff after failure {failures} is at least {LowestBackoff(failures).TotalMilliseconds:N0} ms");

    private static EngineOptions Options() => new()
    {
        MaxConnections = 1,
        MinSegmentSize = 64 * 1024,
        BufferSize = 16 * 1024,
        ReadTimeout = TimeSpan.FromSeconds(10),
        MaxRetries = 10,
        RetryBaseDelay = Base,
        CheckpointInterval = TimeSpan.FromMilliseconds(200),
        Budget = new ConnectionBudget(() => 16),
    };

    /// <summary>
    /// The wait before each next data request (the one-byte probe left out), in milliseconds: from the moment the server cut the previous
    /// one (<paramref name="cuts"/>, in order) to the start of the next; after a response that was not cut (a refusal), from its start.
    /// Not from the start of the previous request: that would count the time the transfer took, which a loaded machine stretches to seconds.
    /// </summary>
    private double[] Gaps(string name, IReadOnlyList<DateTime> cuts)
    {
        var data = _server.Requests.Where(r => r.Path.EndsWith(name) && !(r.From == 0 && r.To == 0)).Select(r => r.At).ToList();
        return data.Zip(data.Skip(1), (a, b) => (b - a).TotalMilliseconds).Select((fromStart, i) => i < cuts.Count ? (data[i + 1] - cuts[i]).TotalMilliseconds : fromStart).ToArray();
    }

    /// <summary>The gate of the cut (see <see cref="ClientHasReadAsync"/>), noting when each cut happens.</summary>
    private static List<DateTime> CutAfterTheClientRead(ServedFile file, DownloadJob job)
    {
        var cuts = new List<DateTime>();
        file.BeforeCut = async (from, sent) =>
        {
            await ClientHasReadAsync(job, from + sent);
            lock (cuts) cuts.Add(DateTime.UtcNow);
        };
        return cuts;
    }

    /// <summary>
    /// The cut waits until the client has read what the server sent: an abort throws away what is still unread, and on a loaded machine that
    /// could be most of it, so the connection would not have "delivered" what the test says (the rules count the bytes the client read).
    /// Progress of the job, not time: the position of the file is the bytes read, as the single connection here starts where the last stopped.
    /// </summary>
    private static async Task ClientHasReadAsync(DownloadJob job, long position)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (job.BytesDownloaded < position - 16 * 1024 && DateTime.UtcNow < until)
            await Task.Delay(5);
    }

    private async Task<(ServedFile File, double[] Gaps)> RunAsync(string name, int size, int cutAfter)
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(size, 5), FailAfterBytes = cutAfter, FailRequests = int.MaxValue };
        var job = new DownloadJob(new DownloadRecord { Id = 1, Url = _server.Add(name, file), Directory = _dir }, _http, new RateLimiter(), Options());
        var cuts = CutAfterTheClientRead(file, job);
        await job.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(file.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, name)))));
        return (file, Gaps(name, cuts));
    }

    [Fact]
    public async Task ACutAfter300KiB_ReconnectsQuicklyThreeTimes_ThenBacksOff()
    {
        // 1.5 MiB in pieces of 300 KiB: five cuts, the server never lets a connection finish a megabyte.
        var (_, gaps) = await RunAsync("cut300.bin", 1500 * 1024, 300 * 1024);
        Assert.True(gaps.Length >= 5, $"{gaps.Length} reconnections");
        for (var i = 0; i < 3; i++)
            AssertQuick(gaps[i], $"reconnection {i + 1}");
        // Each cut came after progress, which starts the failure count again: every ordinary wait is the first backoff.
        AssertBackoff(gaps[3], 1, "reconnection 4");
        AssertBackoff(gaps[4], 1, "reconnection 5");
        Assert.True(gaps.Length <= 6, $"{gaps.Length} reconnections: a storm"); // never a reconnection storm
    }

    [Fact]
    public async Task ACutBefore256KiB_KeepsTheOrdinaryBackoff()
    {
        var (_, gaps) = await RunAsync("cut100.bin", 400 * 1024, 100 * 1024);
        Assert.True(gaps.Length >= 3);
        for (var i = 0; i < 3; i++)
            AssertBackoff(gaps[i], 1, $"reconnection {i + 1}");
    }

    [Fact]
    public async Task AConnectionThatDeliversAMegabyte_StartsTheCountAgain()
    {
        // Every connection delivers about 1.2 MiB before the cut: five cuts in a row, all quick.
        var (_, gaps) = await RunAsync("cut12.bin", 6 * 1024 * 1024, 1200 * 1024);
        Assert.True(gaps.Length >= 5, $"{gaps.Length} reconnections");
        for (var i = 0; i < gaps.Length; i++)
            AssertQuick(gaps[i], $"reconnection {i + 1}");
    }

    [Fact]
    public async Task ARefusalMetByAQuickReconnection_WaitsLikeAFirstFailure()
    {
        // The first request is cut after 300 KiB, the quick reconnection is refused with 503, the next one passes: the wait after the
        // refusal is the base delay (400 ms +-20 %), not the doubled one that a quick reconnection counted as a failure would give.
        var file = new ServedFile
        {
            Content = TestFileServer.RandomBytes(900 * 1024, 5), FailAfterBytes = 300 * 1024, FailRequests = 1,
            AllowFirstRequests = 1, RejectRequests = 1, RejectStatus = 503,
        };
        var job = new DownloadJob(new DownloadRecord { Id = 1, Url = _server.Add("refused.bin", file), Directory = _dir }, _http, new RateLimiter(), Options());
        var cuts = CutAfterTheClientRead(file, job);
        await job.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(file.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, "refused.bin")))));
        var gaps = Gaps("refused.bin", cuts);
        Assert.True(gaps.Length >= 2, $"{gaps.Length} gaps");
        AssertQuick(gaps[0], "the reconnection after the cut");
        // After the refusal the wait is the first backoff (0.8-1.2 x the base), not the second (1.6-2.4 x) that a quick reconnection counted as a failure would give.
        AssertBackoff(gaps[1], 1, "the wait after the refusal");
        Assert.True(gaps[1] < LowestBackoff(2).TotalMilliseconds, $"the wait after the refusal took {gaps[1]:N0} ms: it is the doubled backoff");
    }
}
