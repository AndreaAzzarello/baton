using Baton.Core;

namespace Baton.Tests;

/// <summary>
/// O1: a running download saves its progress every few seconds (or after many bytes), not every second, and the save touches only the
/// progress: a save that arrives late can never put an older state, error or retry time back.
/// </summary>
public sealed class ProgressSaveTests : IAsyncLifetime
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

    private static EngineOptions Options(TimeSpan? saveEvery, long saveBytes, TimeSpan minGap) => new()
    {
        MaxConnections = 2,
        MinSegmentSize = 64 * 1024,
        BufferSize = 16 * 1024,
        ReadTimeout = TimeSpan.FromSeconds(5),
        MaxRetries = 2,
        RetryBaseDelay = TimeSpan.FromMilliseconds(50),
        CheckpointInterval = TimeSpan.FromMilliseconds(50),
        ProgressSaveInterval = saveEvery,
        ProgressSaveBytes = saveBytes,
        ProgressSaveMinGap = minGap,
    };

    // When a save is due (the pure rule)

    [Theory]
    [InlineData(5000, 1000, 4000, 0L, false)]   // 4 s of 5: not yet
    [InlineData(5000, 1000, 4500, 0L, true)]    // a tick that falls just short of the interval counts
    [InlineData(5000, 1000, 5000, 0L, true)]
    [InlineData(5000, 1000, 1000, 70_000_000L, false)] // 64 MB arrived but not 2 s since the last save
    [InlineData(5000, 1000, 2000, 70_000_000L, true)]
    [InlineData(5000, 1000, 3000, 10_000_000L, false)] // under 64 MB and under the interval
    [InlineData(0, 1000, 500, 0L, true)]        // no own interval: every checkpoint tick
    [InlineData(1000, 100, 940, 70_000_000L, false)] // the minimum gap (2 s) is capped by the interval, so bytes cannot save earlier than it
    public void SaveDue_FollowsIntervalBytesAndMinimumGap(int intervalMs, int tickMs, int elapsedMs, long bytes, bool expected)
    {
        var options = new EngineOptions
        {
            CheckpointInterval = TimeSpan.FromMilliseconds(tickMs),
            ProgressSaveInterval = intervalMs == 0 ? null : TimeSpan.FromMilliseconds(intervalMs),
            ProgressSaveBytes = 64L * 1024 * 1024,
            ProgressSaveMinGap = TimeSpan.FromSeconds(2),
        };

        Assert.Equal(expected, DownloadJob.ProgressSaveDue(options, TimeSpan.FromMilliseconds(elapsedMs), bytes));
    }

    [Fact]
    public void SaveDue_WithBytesTurnedOff_WaitsForTheInterval()
    {
        var options = new EngineOptions { ProgressSaveInterval = TimeSpan.FromSeconds(5), ProgressSaveBytes = 0 };

        Assert.False(DownloadJob.ProgressSaveDue(options, TimeSpan.FromSeconds(2), long.MaxValue / 2));
    }

    // A real job

    [Fact]
    public async Task Job_SavesProgressAtItsInterval_NotAtEveryTick()
    {
        // About 2.5 s: two connections at 400 KB/s for 2 MB. The checkpoint tick is 50 ms, the save interval 1 s.
        var file = new ServedFile { Content = TestFileServer.RandomBytes(2_000_000), Throttle = _ => 400_000 };
        var url = _server.Add("slow.bin", file);
        var saves = new List<(DateTime At, long Downloaded)>();
        var record = new DownloadRecord { Id = 1, Url = url, Directory = _dir };
        var job = new DownloadJob(record, _http, new RateLimiter(), Options(TimeSpan.FromSeconds(1), 0, TimeSpan.Zero),
            r => { lock (saves) saves.Add((DateTime.UtcNow, r.Segments.Sum(s => s.Written))); return Task.CompletedTask; });

        await job.RunAsync(CancellationToken.None);

        // Two or three saves by the clock plus the final one; with a save at every tick there would be dozens.
        Assert.InRange(saves.Count, 2, 6);
        Assert.Equal(file.Sha256, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, "slow.bin")))));
        Assert.Equal(2_000_000, saves[^1].Downloaded);   // the last save is the whole file
    }

    [Fact]
    public async Task Job_SavesAfterManyBytes_EvenBeforeTheInterval()
    {
        // The interval is an hour; 300 KB of data triggers a save, so a 2 MB download saves several times, and never twice within the gap.
        var file = new ServedFile { Content = TestFileServer.RandomBytes(2_000_000), Throttle = _ => 400_000 };
        var url = _server.Add("bytes.bin", file);
        var saves = new List<(DateTime At, long Downloaded)>();
        var record = new DownloadRecord { Id = 1, Url = url, Directory = _dir };
        var gap = TimeSpan.FromMilliseconds(300);
        var job = new DownloadJob(record, _http, new RateLimiter(), Options(TimeSpan.FromHours(1), 300_000, gap),
            r => { lock (saves) saves.Add((DateTime.UtcNow, r.Segments.Sum(s => s.Written))); return Task.CompletedTask; });

        await job.RunAsync(CancellationToken.None);

        Assert.InRange(saves.Count, 4, 12);
        // Not counting the two at the end (the last data and the completion), neighbours are about the gap apart or more (a tick of slack).
        for (var i = 1; i < saves.Count - 2; i++)
            Assert.True(saves[i].At - saves[i - 1].At >= gap - TimeSpan.FromMilliseconds(60), $"saves {i - 1} and {i} are too close");
    }

    // The store: a progress save touches only the progress

    private static DownloadRecord Sample(string directory) => new()
    {
        Url = "http://example.test/a.bin",
        Directory = directory,
        AddedUtc = DateTime.UtcNow,
        Status = DownloadStatus.Downloading,
        Failures = 3,
        Segments = [new SegmentState { Start = 0, End = 999, Written = 100 }],
    };

    [Fact]
    public void UpdateProgress_WritesSegmentsAndSizes_ButNotStateErrorOrRetry()
    {
        using var store = new DownloadStore(Path.Combine(_dir, "a.db"));
        var record = Sample(_dir);
        record.Id = store.Insert(record);
        // The row is meanwhile paused with a retry time and an error, as the service would have written it.
        var state = record.Clone();
        state.Status = DownloadStatus.Paused;
        state.Error = "stopped by the user";
        state.RetryAtUtc = DateTime.UtcNow.AddMinutes(5);
        store.Update(state);

        var progress = record.Clone();
        progress.Status = DownloadStatus.Downloading;   // an old snapshot's state
        progress.Error = null;
        progress.RetryAtUtc = null;
        progress.TotalSize = 1000;
        progress.ETag = "\"v9\"";
        progress.FileName = "a.bin";
        progress.Segments = [new SegmentState { Start = 0, End = 999, Written = 700 }];
        Assert.True(store.UpdateProgress(1, progress));

        var saved = Assert.Single(store.LoadAll());
        Assert.Equal(DownloadStatus.Paused, saved.Status);
        Assert.Equal("stopped by the user", saved.Error);
        Assert.NotNull(saved.RetryAtUtc);
        Assert.Equal(1000, saved.TotalSize);
        Assert.Equal("\"v9\"", saved.ETag);
        Assert.Equal("a.bin", saved.FileName);
        Assert.Equal(700, Assert.Single(saved.Segments).Written);
    }

    [Fact]
    public void UpdateProgress_ALateSaveCannotUndoCompleted()
    {
        using var store = new DownloadStore(Path.Combine(_dir, "b.db"));
        var record = Sample(_dir);
        record.Id = store.Insert(record);
        var done = record.Clone();
        done.Status = DownloadStatus.Completed;
        done.CompletedUtc = DateTime.UtcNow;
        done.Segments = [new SegmentState { Start = 0, End = 999, Written = 1000 }];
        store.Update(done);

        var late = record.Clone();   // a snapshot taken while it was still running
        late.Segments = [new SegmentState { Start = 0, End = 999, Written = 400 }];
        store.UpdateProgress(1, late);

        Assert.Equal(DownloadStatus.Completed, store.LoadAll().Single().Status);
    }

    [Fact]
    public void UpdateProgress_ASaveOvertakenByANewerOneIsDropped()
    {
        using var store = new DownloadStore(Path.Combine(_dir, "c.db"));
        var record = Sample(_dir);
        record.Id = store.Insert(record);
        var newer = record.Clone();
        newer.Segments = [new SegmentState { Start = 0, End = 999, Written = 800 }];
        var older = record.Clone();
        older.Segments = [new SegmentState { Start = 0, End = 999, Written = 300 }];

        Assert.True(store.UpdateProgress(2, newer));
        Assert.False(store.UpdateProgress(1, older));
        Assert.False(store.UpdateProgress(2, older));

        Assert.Equal(800, store.LoadAll().Single().Segments.Single().Written);
    }

    [Fact]
    public void UpdateProgress_ForADeletedDownload_DoesNothingAndDoesNotThrow()
    {
        using var store = new DownloadStore(Path.Combine(_dir, "d.db"));
        var record = Sample(_dir);
        record.Id = store.Insert(record);
        store.Delete(record.Id);

        Assert.False(store.UpdateProgress(1, record));
        Assert.Empty(store.LoadAll());
    }
}
