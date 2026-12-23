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
