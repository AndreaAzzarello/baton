using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Baton.Core;
using Baton.Core.Net;

namespace Baton.Tests;

/// <summary>Retry-After of 429/503: respected up to a limit, never trusted beyond it, whatever a hostile server sends.</summary>
public sealed class RetryAfterTests : IAsyncLifetime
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

    private static EngineOptions Fast() => new()
    {
        MaxConnections = 2,
        MinSegmentSize = 64 * 1024,
        BufferSize = 16 * 1024,
        ReadTimeout = TimeSpan.FromSeconds(5),
        MaxRetries = 5,
        RetryBaseDelay = TimeSpan.FromMilliseconds(20),
        CheckpointInterval = TimeSpan.FromMilliseconds(200),
        MaxRetryAfterWait = TimeSpan.FromSeconds(3),
    };

    private DownloadRecord NewRecord(string url) => new() { Id = 1, Url = url, Directory = _dir };

    private static string HashOf(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static TimeSpan? Parse(string? value)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        if (value is not null)
            response.Headers.TryAddWithoutValidation("Retry-After", value);
        return RetryAfterHeader.Parse(response, new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));
    }

    [Theory]
    [InlineData("5", 5)]
    [InlineData("0", 0)]
    [InlineData("1.5", 1.5)]
    [InlineData("999999999", 86_400)]                       // beyond a day is a day
    [InlineData("1e300", 86_400)]
    [InlineData("Wed, 25 Nov 2026 11:00:00 GMT", 0)]        // a date in the past
    [InlineData("Fri, 31 Dec 9999 23:59:59 GMT", 86_400)]   // a date in the far future
    [InlineData("Wed, 25 Nov 2026 12:00:30 GMT", 30)]
    public void Parse_ReadsAndLimitsAnyValue(string value, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), Parse(value));

    [Theory]
    [InlineData("soon")]
    [InlineData("-5")]                                      // negative: unreadable, so the ordinary backoff applies
    [InlineData("Wed, 21 Oct 1900 07:28:00 GMT")]           // before 1970 the header cannot be read either
    [InlineData("NaN")]
    [InlineData("5 seconds")]
    public void Parse_Garbage_IsNotSaid(string value) => Assert.Null(Parse(value));

    [Fact]
    public void Parse_NoHeader_IsNotSaid() => Assert.Null(Parse(null));

    [Fact]
    public void Backoff_DoublesAndVariesByTwentyPercent_ReproduciblyWithASeed()
    {
        var a = new Random(7);
        var b = new Random(7);
        for (var failures = 1; failures <= 8; failures++)
        {
            var delay = DownloadJob.BackoffDelay(TimeSpan.FromSeconds(1), failures, a);
            Assert.Equal(delay, DownloadJob.BackoffDelay(TimeSpan.FromSeconds(1), failures, b));
            var plain = Math.Pow(2, Math.Min(failures - 1, 5));
            Assert.InRange(delay.TotalSeconds, plain * 0.8, plain * 1.2);
        }
    }

    [Fact]
    public async Task ShortRetryAfter_IsWaitedInFull_ThenTheDownloadCompletes()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(256 * 1024, 11), RejectRequests = 2, RetryAfter = "1" };
        var url = _server.Add("wait.bin", file);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Fast());

        var sw = Stopwatch.StartNew();
        await job.RunAsync(CancellationToken.None);

        Assert.True(sw.Elapsed >= TimeSpan.FromSeconds(1.9), $"two refusals asking 1 s each were not respected: {sw.Elapsed}");
        Assert.Equal(file.Sha256, HashOf(Path.Combine(_dir, "wait.bin")));
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("garbage")]
    [InlineData("Wed, 21 Oct 1900 07:28:00 GMT")]
    public async Task HostileRetryAfter_FallsBackToTheOrdinaryBackoff(string value)
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(256 * 1024, 12), RejectRequests = 3, RetryAfter = value };
        var url = _server.Add("hostile.bin", file);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Fast());

        var sw = Stopwatch.StartNew();
        await job.RunAsync(CancellationToken.None);

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
        Assert.Equal(file.Sha256, HashOf(Path.Combine(_dir, "hostile.bin")));
    }

    [Theory]
    [InlineData("999999999", 86_400)]
    [InlineData("Fri, 31 Dec 9999 23:59:59 GMT", 86_400)]
    [InlineData("60", 60)]
    public async Task LongRetryAfter_IsNotWaitedInPlace_TheJobAsksToBeRetriedLater(string value, double seconds)
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(256 * 1024, 13), RejectRequests = 100, RetryAfter = value };
        var url = _server.Add("later.bin", file);
        var options = Fast();
        options.MaxRetryAfterWait = TimeSpan.FromSeconds(30);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), options);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<RetryLaterException>(() => job.RunAsync(CancellationToken.None));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"waited in place: {sw.Elapsed}");
        Assert.Equal(TimeSpan.FromSeconds(seconds), ex.Wait);
    }

    [Fact]
    public async Task Service_ManualDownload_WithLongRetryAfter_GoesBackToTheQueueUntilThen()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(256 * 1024, 14), RejectRequests = 100, RetryAfter = "999999999" };
        var url = _server.Add("manual.bin", file);
        Directory.CreateDirectory(_dir);
        using var store = new DownloadStore(Path.Combine(_dir, "t.db"));
        store.SaveSettings(new AppSettings { DownloadFolder = _dir, MaxConnections = 2 });
        await using var service = new DownloadService(store, engineTemplate: Fast());

        var id = service.Add(url, startNow: true);
        var deadline = Stopwatch.StartNew();
        while (service.GetSnapshot(id)!.RetryAtUtc is null && deadline.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(50);

        var snapshot = service.GetSnapshot(id)!;
        Assert.Equal(DownloadStatus.Queued, snapshot.Status);
        var wait = snapshot.RetryAtUtc!.Value - DateTime.UtcNow;
        Assert.InRange(wait, TimeSpan.FromHours(23.9), TimeSpan.FromHours(24.01)); // capped at 24 h, not 31 years
        Assert.DoesNotContain(service.GetSnapshots(), s => s.Status == DownloadStatus.Downloading); // the slot is free
    }
}
