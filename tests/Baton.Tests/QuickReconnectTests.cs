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

    private static EngineOptions Options() => new()
    {
        MaxConnections = 1,
        MinSegmentSize = 64 * 1024,
        BufferSize = 16 * 1024,
        ReadTimeout = TimeSpan.FromSeconds(10),
        MaxRetries = 10,
        RetryBaseDelay = TimeSpan.FromMilliseconds(400),
        CheckpointInterval = TimeSpan.FromMilliseconds(200),
        Budget = new ConnectionBudget(() => 16),
    };

    /// <summary>Time between the starts of the data requests (the one-byte probe left out), in milliseconds.</summary>
    private double[] Gaps(string name)
    {
        var data = _server.Requests.Where(r => r.Path.EndsWith(name) && !(r.From == 0 && r.To == 0)).Select(r => r.At).ToList();
        return data.Zip(data.Skip(1), (a, b) => (b - a).TotalMilliseconds).ToArray();
    }

    private async Task<(ServedFile File, double[] Gaps)> RunAsync(string name, int size, int cutAfter)
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(size, 5), FailAfterBytes = cutAfter, FailRequests = int.MaxValue };
        var job = new DownloadJob(new DownloadRecord { Id = 1, Url = _server.Add(name, file), Directory = _dir }, _http, new RateLimiter(), Options());
        await job.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(file.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, name)))));
        return (file, Gaps(name));
    }

    [Fact]
    public async Task ACutAfter300KiB_ReconnectsQuicklyThreeTimes_ThenBacksOff()
    {
        // 1.5 MiB in pieces of 300 KiB: five cuts, the server never lets a connection finish a megabyte.
        var (_, gaps) = await RunAsync("cut300.bin", 1500 * 1024, 300 * 1024);
        Assert.True(gaps.Length >= 5, $"{gaps.Length} reconnections");
        Assert.All(gaps.Take(3), g => Assert.True(g < 300, $"quick reconnection took {g:N0} ms"));
        Assert.All(gaps.Skip(3).Take(2), g => Assert.True(g >= 300, $"backoff took only {g:N0} ms"));
        Assert.True(gaps.Length <= 6, $"{gaps.Length} reconnections: a storm"); // never a reconnection storm
    }

    [Fact]
    public async Task ACutBefore256KiB_KeepsTheOrdinaryBackoff()
    {
        var (_, gaps) = await RunAsync("cut100.bin", 400 * 1024, 100 * 1024);
        Assert.True(gaps.Length >= 3);
        Assert.All(gaps.Take(3), g => Assert.True(g >= 300, $"reconnection after {g:N0} ms"));
    }

    [Fact]
    public async Task AConnectionThatDeliversAMegabyte_StartsTheCountAgain()
    {
        // Every connection delivers about 1.2 MiB before the cut: five cuts in a row, all quick.
        var (_, gaps) = await RunAsync("cut12.bin", 6 * 1024 * 1024, 1200 * 1024);
        Assert.True(gaps.Length >= 5, $"{gaps.Length} reconnections");
        Assert.All(gaps, g => Assert.True(g < 300, $"reconnection after {g:N0} ms"));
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
        await job.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(file.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, "refused.bin")))));
        var gaps = Gaps("refused.bin");
        Assert.True(gaps.Length >= 2, $"{gaps.Length} gaps");
        Assert.True(gaps[0] < 300, $"quick reconnection took {gaps[0]:N0} ms");
        Assert.InRange(gaps[1], 300, 560);
    }
}
