using System.Security.Cryptography;
using Baton.Core;

namespace Baton.Tests;

/// <summary>Downloads that go on by themselves: a refused extra connection, a partial file that is kept, the automatic retries.</summary>
public sealed class AutoResumeTests : IAsyncLifetime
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

    private static EngineOptions Fast(int connections = 4) => new()
    {
        MaxConnections = connections,
        MinSegmentSize = 64 * 1024,
        BufferSize = 16 * 1024,
        ReadTimeout = TimeSpan.FromSeconds(10),
        MaxRetries = 5,
        RetryBaseDelay = TimeSpan.FromMilliseconds(50),
        CheckpointInterval = TimeSpan.FromMilliseconds(200),
    };

    private DownloadJob NewJob(string url) => new(new DownloadRecord { Id = 1, Url = url, Directory = _dir }, _http, new RateLimiter(), Fast());

    private string HashOf(string name) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, name))));

    // The partial file

    private static readonly byte[] Page = "<html><body>Link expired</body></html>"u8.ToArray();

    private static void TurnIntoPage(ServedFile file)
    {
        file.Content = Page;
        file.ContentType = "text/html";
        file.ETag = null;
        file.SupportsRanges = false;
    }

    /// <summary>A download stopped with part of the file on disk; the record as the database would keep it.</summary>
    private async Task<(ServedFile File, DownloadRecord Saved)> PartialAsync(string name)
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 4), Throttle = _ => 100 * 1024 };
        var job = NewJob(_server.Add(name, file));
        using var cts = new CancellationTokenSource();
        var run = job.RunAsync(cts.Token);
        while (job.BytesDownloaded < 64 * 1024)
            await Task.Delay(5);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        file.Throttle = _ => 0;
        return (file, job.Record.Clone());
    }

    private async Task AssertKeptAsync(DownloadRecord saved)
    {
        var part = File.ReadAllBytes(saved.PartPath!);
        var written = saved.Segments.Sum(s => s.Written);
        var again = new DownloadJob(saved.Clone(), _http, new RateLimiter(), Fast());

        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() => again.RunAsync(CancellationToken.None));

        Assert.Equal(Baton.Core.Resources.Strings.ErrorFileChangedKept, ex.Message);
        Assert.Equal(written, again.Record.Segments.Sum(s => s.Written));
        Assert.Equal(part, File.ReadAllBytes(saved.PartPath!));
        Assert.False(File.Exists(saved.FinalPath));
    }

    [Fact]
    public async Task Resume_AnsweredWithAPage_KeepsThePartialFile()
    {
        var (file, saved) = await PartialAsync("expired.bin");
        TurnIntoPage(file);

        await AssertKeptAsync(saved);
    }

    [Fact]
    public async Task AutomaticAttempt_OnAChangedFile_KeepsThePartialFile()
    {
        var (file, saved) = await PartialAsync("auto.bin");
        file.ETag = "\"v2\"";
        saved.Failures = 1;

        await AssertKeptAsync(saved);
    }

    [Fact]
    public async Task APageInTheMiddleOfTheRun_KeepsThePartialFile()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 5), FailRequests = 1, FailAfterBytes = 320 * 1024 };
        var job = new DownloadJob(new DownloadRecord { Id = 1, Url = _server.Add("mid.bin", file), Directory = _dir }, _http, new RateLimiter(), Fast(1));
        file.BeforeCut = async (from, sent) =>
        {
            while (job.BytesDownloaded < from + sent - 16 * 1024)
                await Task.Delay(5);
            TurnIntoPage(file);
        };

        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() => job.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60)));

        Assert.Equal(Baton.Core.Resources.Strings.ErrorFileChangedKept, ex.Message);
        Assert.True(job.Record.Segments.Sum(s => s.Written) > 0);
        Assert.True(File.Exists(job.Record.PartPath));
        Assert.False(File.Exists(job.Record.FinalPath));
    }

    // A refused connection

    [Fact]
    public async Task OneRefusedConnection_Leaves_TheOthersFinishTheFile()
    {
        var seen = 0;
        var file = new ServedFile
        {
            Content = TestFileServer.RandomBytes(2 * 1024 * 1024, 1),
            Throttle = _ => 1024 * 1024,
            Authorize = _ => Interlocked.Increment(ref seen) != 2,
        };
        await NewJob(_server.Add("one.bin", file)).RunAsync(CancellationToken.None);

        Assert.Equal(file.Sha256, HashOf("one.bin"));
    }

    [Fact]
    public async Task EveryNewRequestRefused_TheDownloadFailsWithTheRefusal()
    {
        var seen = 0;
        var file = new ServedFile
        {
            Content = TestFileServer.RandomBytes(2 * 1024 * 1024, 2),
            Throttle = _ => 1024 * 1024,
            Authorize = _ => Interlocked.Increment(ref seen) == 1,
        };
        var job = NewJob(_server.Add("all.bin", file));

        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() => job.RunAsync(CancellationToken.None));

        Assert.Equal(403, ex.LinkRefused);
    }

    [Fact]
    public async Task BusyExtraConnections_DoNotFailTheDownload()
    {
        var file = new ServedFile
        {
            Content = TestFileServer.RandomBytes(2 * 1024 * 1024, 3),
            Throttle = _ => 1024 * 1024,
            AllowFirstRequests = 1,
            RejectRequests = 9,
            RejectStatus = 503,
        };
        await NewJob(_server.Add("busy.bin", file)).RunAsync(CancellationToken.None);

        Assert.Equal(file.Sha256, HashOf("busy.bin"));
    }
}
