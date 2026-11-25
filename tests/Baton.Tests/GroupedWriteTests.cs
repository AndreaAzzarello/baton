using System.Security.Cryptography;
using Baton.Core;
using Baton.Core.Net;

namespace Baton.Tests;

/// <summary>
/// O6: a connection gathers what it reads and writes it in few calls. The saved progress must never claim a byte that is still in memory:
/// a segment advances only after its bytes were written, and every way out of a transfer (end of range, cut, pause, cancel, close,
/// giving the permit away) writes what is waiting first.
/// </summary>
public sealed class GroupedWriteTests : IAsyncLifetime
{
    private TestFileServer _server = null!;
    private readonly HttpClient _http = DownloadService.CreateHttpClient();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dm-tests", Guid.NewGuid().ToString("N"));

    public async Task InitializeAsync()
    {
        _server = await TestFileServer.StartAsync();
        Directory.CreateDirectory(_dir);
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _http.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static EngineOptions Options(int connections = 1, long minSegment = 1024 * 1024, int writeBuffer = 128 * 1024,
        int checkpointMs = 200, ConnectionBudget? budget = null) => new()
    {
        MaxConnections = connections,
        MinSegmentSize = minSegment,
        BufferSize = 16 * 1024,
        WriteBufferSize = writeBuffer,
        ReadTimeout = TimeSpan.FromSeconds(10),
        MaxRetries = 4,
        RetryBaseDelay = TimeSpan.FromMilliseconds(50),
        CheckpointInterval = TimeSpan.FromMilliseconds(checkpointMs),
        Budget = budget,
    };

    private static string HashOf(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static async Task WaitUntil(Func<bool> condition, string what, int seconds = 20)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(seconds), $"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    /// <summary>Null when every saved byte of every segment is on disk and equal to the file; otherwise what is wrong.</summary>
    private static string? SavedBytesNotOnDisk(string? partPath, byte[] content, IEnumerable<SegmentState> segments)
    {
        if (partPath is null || !File.Exists(partPath))
            return null;
        using var part = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        foreach (var s in segments.Where(s => s.Written > 0))
        {
            var data = new byte[s.Written];
            part.Position = s.Start;
            part.ReadExactly(data);
            if (!data.AsSpan().SequenceEqual(content.AsSpan((int)s.Start, (int)s.Written)))
                return $"segment {s.Start}..{s.Start + s.Written - 1} is saved as written but the part file differs";
        }
        return null;
    }

    private static Func<DownloadRecord, Task> Watch(byte[] content, List<string> violations, List<long> saved) => record =>
    {
        if (record.Status == DownloadStatus.Completed)
            return Task.CompletedTask;
        saved.Add(record.Segments.Sum(s => s.Written));
        if (SavedBytesNotOnDisk(record.PartPath, content, record.Segments) is { } wrong)
            lock (violations) violations.Add(wrong);
        return Task.CompletedTask;
    };

    private DownloadJob NewJob(string name, ServedFile file, EngineOptions options, Func<DownloadRecord, Task>? onCheckpoint = null, long id = 1) =>
        new(new DownloadRecord { Id = id, Url = _server.Add(name, file), Directory = _dir }, _http, new RateLimiter(), options, onCheckpoint);

    [Fact]
    public async Task ManySmallReads_AreWrittenInFewCalls()
    {
        // 4 MiB arriving in pieces of 16 KiB: 256 reads, a write every 128 KiB.
        var file = new ServedFile { Content = TestFileServer.RandomBytes(4 * 1024 * 1024, 11) };
        var job = NewJob("few.bin", file, Options(checkpointMs: 5000));

        await job.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(file.Sha256, HashOf(Path.Combine(_dir, "few.bin")));
        Assert.True(job.DataWrites <= 40, $"{job.DataWrites} write calls for 4 MiB");
    }

    [Fact]
    public async Task TheSavedProgress_NeverClaimsBytesThatAreStillInTheBuffer()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(2 * 1024 * 1024, 12), Throttle = _ => 600_000 };
        var violations = new List<string>();
        var saved = new List<long>();
        var job = NewJob("claims.bin", file, Options(connections: 2, checkpointMs: 40), Watch(file.Content, violations, saved));

        await job.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Empty(violations);
        Assert.True(saved.Count(b => b > 0) >= 5, $"too few saves with progress to prove anything: {string.Join(',', saved)}");
        Assert.Equal(file.Sha256, HashOf(Path.Combine(_dir, "claims.bin")));
    }

    [Fact]
    public async Task CancelledInTheMiddle_WritesWhatWasReceived_AndSavesExactlyThat()
    {
        // A long age limit and no periodic save: only the way out can write the buffer and save the progress.
        var file = new ServedFile { Content = TestFileServer.RandomBytes(2 * 1024 * 1024, 13), Throttle = _ => 250_000 };
        var violations = new List<string>();
        var saved = new List<long>();
        var job = NewJob("cancelled.bin", file, Options(checkpointMs: 60_000), Watch(file.Content, violations, saved));
        using var cts = new CancellationTokenSource();
        var run = job.RunAsync(cts.Token);

        await WaitUntil(() => job.BytesDownloaded >= 200_000, "200 KB received");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Empty(violations);
        Assert.Equal(job.BytesDownloaded, saved[^1]);
        Assert.True(saved[^1] >= 200_000);
        Assert.Equal(job.Record.Segments.Sum(s => s.Written), saved[^1]);
    }

    [Fact]
    public async Task ACutInTheMiddleOfABody_ResumesFromTheLastReceivedByte()
    {
        // The first answer is cut after 18 chunks of 16 KiB (288 KiB): 256 KiB were written, 32 KiB waited in the buffer.
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 14), FailAfterBytes = 300 * 1024, FailRequests = 1 };
        var job = NewJob("cut.bin", file, Options());

        await job.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(file.Sha256, HashOf(Path.Combine(_dir, "cut.bin")));
        Assert.Contains(_server.Requests, r => r.Path.EndsWith("cut.bin") && r.From == 288 * 1024);
    }

    [Fact]
    public async Task GivingThePermitAway_ResumesFromTheLastReceivedByte_AndBothFilesAreRight()
    {
        // Cap 2: download A holds both permits; B arrives, waits, and A hands one over after 256 KiB, with bytes in the buffer.
        var budget = new ConnectionBudget(() => 2);
        var a = new ServedFile { Content = TestFileServer.RandomBytes(6 * 1024 * 1024, 15), Throttle = _ => 1_000_000 };
        var b = new ServedFile { Content = TestFileServer.RandomBytes(2 * 1024 * 1024, 16) };
        var jobA = NewJob("yield-a.bin", a, Options(connections: 2, budget: budget), id: 1);
        var jobB = NewJob("yield-b.bin", b, Options(budget: budget), id: 2);
        var key = ConnectionBudget.KeyOf(_server.BaseUrl);

        var runA = jobA.RunAsync(CancellationToken.None);
        await WaitUntil(() => budget.Snapshot(key).Used == 2, "A holds both permits");
        var runB = jobB.RunAsync(CancellationToken.None);
        await Task.WhenAll(runA, runB).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(a.Sha256, HashOf(Path.Combine(_dir, "yield-a.bin")));
        Assert.Equal(b.Sha256, HashOf(Path.Combine(_dir, "yield-b.bin")));
        var requestsA = _server.Requests.Count(r => r.Path.EndsWith("yield-a.bin"));
        Assert.True(requestsA >= 3, $"{requestsA} requests: the permit never changed hands");
    }

    [Fact]
    public async Task UnknownSize_IsWrittenToTheLastByte()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024 + 3, 17), SupportsRanges = false, SendContentLength = false };
        var job = NewJob("unknown.bin", file, Options());

        await job.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(file.Sha256, HashOf(Path.Combine(_dir, "unknown.bin")));
        Assert.Equal(1024 * 1024 + 3, job.Record.TotalSize);
    }

    [Fact]
    public async Task ASlowConnection_SavesWhatItHasWithinTheCheckpointInterval()
    {
        // 80 KB/s in pieces of 16 KiB: the buffer (128 KiB) would take 1.6 s to fill, the age limit (200 ms) writes it much sooner.
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 18), Throttle = _ => 80_000 };
        var violations = new List<string>();
        var saved = new List<long>();
        var job = NewJob("slow.bin", file, Options(checkpointMs: 200), Watch(file.Content, violations, saved));
        using var cts = new CancellationTokenSource();
        var run = job.RunAsync(cts.Token);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await WaitUntil(() => saved.Any(b => b > 0), "progress saved");
        var first = watch.Elapsed;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(first < TimeSpan.FromSeconds(1.2), $"first progress saved after {first}");
        Assert.Empty(violations);
    }

    [Fact]
    public async Task ATailTakenByAnotherConnection_NeverMeetsBytesWaitingInABigBuffer()
    {
        // A buffer of 1 MiB asked for, a minimum range of 64 KiB: the buffer is cut to 64 KiB, so a stolen tail starts beyond every waiting byte.
        var file = new ServedFile { Content = TestFileServer.RandomBytes(4 * 1024 * 1024, 19), Throttle = from => from == 0 ? 400_000 : 0 };
        var job = NewJob("steal.bin", file, Options(connections: 4, minSegment: 64 * 1024, writeBuffer: 1024 * 1024));

        await job.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(file.Sha256, HashOf(Path.Combine(_dir, "steal.bin")));
        Assert.True(job.Record.Segments.Count > 4, $"{job.Record.Segments.Count} ranges: no tail was taken");
        Assert.All(job.Record.Segments, s => Assert.Equal(s.End - s.Start + 1, s.Written));
    }

    public enum Way { Pause, Close, Cancel }

    [Theory]
    [InlineData(Way.Pause)]
    [InlineData(Way.Close)]
    [InlineData(Way.Cancel)]
    public async Task AStalledConnection_WritesItsBufferOnPauseCancelAndClose_AndTheProgressNeverPassesTheDisk(Way way)
    {
        // The server sends 48 KiB and then says nothing: the 48 KiB sit in the buffer, no read comes back to age them.
        var name = $"stall-{way}.bin";
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 20), StallAfterBytes = 48 * 1024 };
        var url = _server.Add(name, file);
        var violations = new List<string>();
        var saved = new List<long>();
        var engine = Options(checkpointMs: 100);

        long savedAfter;
        string? wrongAfter;
        if (way == Way.Cancel)
        {
            var job = NewJob(name + "c", file, engine, Watch(file.Content, violations, saved));
            using var cts = new CancellationTokenSource();
            var run = job.RunAsync(cts.Token);
            await WaitUntil(() => job.BytesDownloaded == 48 * 1024, "48 KiB received");
            await Task.Delay(400); // several checkpoint intervals of silence
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));
            savedAfter = saved[^1];
            wrongAfter = SavedBytesNotOnDisk(job.Record.PartPath, file.Content, job.Record.Segments);
        }
        else
        {
            var folder = Path.Combine(_dir, "svc");
            Directory.CreateDirectory(folder);
            using var store = new DownloadStore(Path.Combine(_dir, $"{way}.db"));
            var service = new DownloadService(store, engineTemplate: engine);
            try
            {
                var id = service.Add(url, folder, name, startNow: true, skipDuplicateCheck: true);
                await WaitUntil(() => service.GetSnapshot(id) is { Downloaded: 48 * 1024 }, "48 KiB received");
                for (var i = 0; i < 4; i++) // the saved state, looked at during the silence
                {
                    var during = store.LoadAll().Single();
                    if (SavedBytesNotOnDisk(during.PartPath, file.Content, during.Segments) is { } wrong)
                        violations.Add(wrong);
                    await Task.Delay(100);
                }
                if (way == Way.Pause)
                    await service.PauseAsync(id);
                else
                    await service.DisposeAsync();
                var after = store.LoadAll().Single();
                savedAfter = after.Segments.Sum(s => s.Written);
                wrongAfter = SavedBytesNotOnDisk(after.PartPath, file.Content, after.Segments);
            }
            finally
            {
                await service.DisposeAsync();
            }
        }

        Assert.Empty(violations);
        Assert.Null(wrongAfter);
        Assert.Equal(48 * 1024, savedAfter);
    }
}
