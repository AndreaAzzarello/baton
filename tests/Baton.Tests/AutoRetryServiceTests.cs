using System.Diagnostics;
using System.Security.Cryptography;
using Baton.Core;
using Microsoft.Data.Sqlite;

namespace Baton.Tests;

/// <summary>A download that stops for a passing reason is tried again by itself, after waits that grow; time is the fake clock's.</summary>
public sealed class AutoRetryServiceTests : IAsyncLifetime
{
    private TestFileServer _server = null!;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dm-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new(new DateTime(2026, 10, 14, 10, 0, 0));
    private DownloadStore _store = null!;

    public async Task InitializeAsync()
    {
        _server = await TestFileServer.StartAsync();
        Directory.CreateDirectory(_dir);
        _store = new DownloadStore(Path.Combine(_dir, "state.db"));
        _store.SaveSettings(new AppSettings { DownloadFolder = _dir, MaxConnections = 1 });
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static EngineOptions Options() => new()
    {
        MinSegmentSize = 64 * 1024,
        RetryBaseDelay = TimeSpan.FromMilliseconds(10),
        MaxRetries = 0,
        MaxQuickReconnects = 0,
        CheckpointInterval = TimeSpan.FromMilliseconds(100),
    };

    private DownloadService NewService(EngineOptions? options = null) =>
        new(_store, engineTemplate: options ?? Options(), clock: _clock, autoTick: false);

    private static ServedFile Busy(int seed = 1) =>
        new() { Content = TestFileServer.RandomBytes(128 * 1024, seed), RejectRequests = 1, RejectStatus = 503 };

    private static async Task WaitUntil(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "Condition not reached in time");
            await Task.Delay(10);
        }
    }

    private static Task Waiting(DownloadService service, long id) => WaitUntil(() => service.GetSnapshot(id)!.RetryAtUtc is not null);

    private void Due(DownloadService service)
    {
        _clock.Advance(TimeSpan.FromHours(1));
        service.Tick();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualDownload_IsTriedAgainByItself_AlsoWithItsQueueStopped(bool stopped)
    {
        var file = Busy();
        await using var service = NewService();
        if (stopped)
            await service.StopQueueAsync();
        var id = service.Add(_server.Add("busy.bin", file), startNow: true);

        await Waiting(service, id);
        var waiting = service.GetSnapshot(id)!;
        Assert.Equal(DownloadStatus.Queued, waiting.Status);
        Assert.InRange(waiting.RetryAtUtc!.Value - _clock.UtcNow, TimeSpan.FromSeconds(24), TimeSpan.FromSeconds(36));
        service.Tick();
        Assert.Equal(DownloadStatus.Queued, service.GetSnapshot(id)!.Status); // not before its time

        Due(service);
        await WaitUntil(() => service.GetSnapshot(id)!.Status == DownloadStatus.Completed);
        Assert.Equal(file.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, "busy.bin")))));
    }

    [Fact]
    public async Task ARefusedLink_IsNotTriedAgain()
    {
        await using var service = NewService();
        var id = service.Add(_server.Add("no.bin", new ServedFile { Content = new byte[10], Authorize = _ => false }), startNow: true);

        await WaitUntil(() => service.GetSnapshot(id)!.Status != DownloadStatus.Downloading);

        Assert.Equal(DownloadStatus.Failed, service.GetSnapshot(id)!.Status);
    }

    [Fact]
    public async Task PauseOrRemove_WhileWaiting_EndsTheRetries()
    {
        await using var service = NewService();
        var paused = service.Add(_server.Add("p.bin", Busy()), startNow: true);
        var removed = service.Add(_server.Add("r.bin", Busy()), startNow: true);
        await Waiting(service, paused);
        await Waiting(service, removed);

        await service.PauseAsync(paused);
        await service.RemoveAsync(removed, deleteFile: false);
        Due(service);

        Assert.Equal(DownloadStatus.Paused, service.GetSnapshot(paused)!.Status);
        Assert.Null(service.GetSnapshot(removed));
    }

    [Fact]
    public async Task PauseAll_EndsTheRetries()
    {
        await using var service = NewService();
        var id = service.Add(_server.Add("all.bin", Busy()), startNow: true);
        await Waiting(service, id);

        await service.PauseAllAsync();
        Due(service);

        Assert.Equal(DownloadStatus.Paused, service.GetSnapshot(id)!.Status);
    }

    [Fact]
    public async Task AScheduledSecondChance_KeepsThePartialFileOfAChangedFile()
    {
        _clock.UtcNow = FakeClock.Local(2026, 10, 14, 21, 59);
        var options = Options();
        options.AutoRetryLimit = 0;
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 11), FailRequests = 1, FailAfterBytes = 160 * 1024 };
        await using var service = NewService(options);
        long id = 0;
        file.BeforeCut = (from, sent) => WaitUntil(() => service.GetSnapshot(Volatile.Read(ref id)) is { } s && s.Downloaded >= from + sent - 16 * 1024);
        var queue = service.SaveQueue(new DownloadQueue
        {
            Name = "Night",
            Schedule = new QueueSchedule { Enabled = true, Start = new TimeOnly(22, 0), Stop = new TimeOnly(23, 0) },
        }).Id;
        Volatile.Write(ref id, service.Add(_server.Add("night.bin", file), startNow: false, queueId: queue));
        _clock.UtcNow = FakeClock.Local(2026, 10, 14, 22, 0);
        service.Tick();
        await WaitUntil(() => service.GetSnapshot(id)!.Status == DownloadStatus.Failed);
        var kept = service.GetSnapshot(id)!.Downloaded;
        Assert.True(kept > 0);

        file.ETag = "\"v2\"";
        _clock.UtcNow = FakeClock.Local(2026, 10, 14, 23, 30);
        service.Tick();
        _clock.UtcNow = FakeClock.Local(2026, 10, 15, 22, 0);
        service.Tick();
        await WaitUntil(() => service.GetSnapshot(id)!.Status is DownloadStatus.Failed or DownloadStatus.Completed);

        var end = service.GetSnapshot(id)!;
        Assert.Equal(Baton.Core.Resources.Strings.ErrorFileChangedKept, end.Error);
        Assert.Equal(kept, end.Downloaded);
    }

    [Fact]
    public async Task TenFailedTogether_StartOneAtATime()
    {
        await using var service = NewService();
        var files = Enumerable.Range(0, 10).Select(i => Busy(i)).ToList();
        var ids = files.Select((f, i) => service.Add(_server.Add($"t{i}.bin", f), startNow: true)).ToList();
        foreach (var id in ids)
            await Waiting(service, id);
        foreach (var file in files)
            file.Throttle = _ => 8 * 1024; // the one started stays running

        Due(service);
        Assert.Equal(1, ids.Count(id => service.GetSnapshot(id)!.Status == DownloadStatus.Downloading));
        service.Tick();
        Assert.Equal(2, ids.Count(id => service.GetSnapshot(id)!.Status == DownloadStatus.Downloading));
    }

    [Fact]
    public async Task ALongerRetryAfter_Wins()
    {
        var file = Busy();
        file.RetryAfter = "100";
        var options = Options();
        options.AutoRetryBaseDelay = TimeSpan.FromSeconds(1);
        await using var service = NewService(options);
        var id = service.Add(_server.Add("after.bin", file), startNow: true);

        await Waiting(service, id);

        Assert.Equal(_clock.UtcNow.AddSeconds(100), service.GetSnapshot(id)!.RetryAtUtc);
    }

    [Fact]
    public async Task GivesUpAfterTheLimit()
    {
        var options = Options();
        options.AutoRetryLimit = 2;
        var file = Busy();
        file.RejectRequests = int.MaxValue;
        await using var service = NewService(options);
        var id = service.Add(_server.Add("down.bin", file), startNow: true);

        for (var i = 0; i < 2; i++)
        {
            await Waiting(service, id);
            Due(service);
        }
        await WaitUntil(() => service.GetSnapshot(id)!.Status == DownloadStatus.Failed);
    }

    [Fact]
    public async Task NewBytes_StartTheCountAgain()
    {
        var options = Options();
        options.AutoRetryLimit = 1;
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 9), FailRequests = int.MaxValue, FailAfterBytes = 160 * 1024 };
        await using var service = NewService(options);
        long id = 0;
        // The cut waits for the client to have read what was sent, so every attempt brings new bytes, however loaded the machine is.
        file.BeforeCut = (from, sent) => WaitUntil(() => service.GetSnapshot(Volatile.Read(ref id)) is { } s && s.Downloaded >= from + sent - 16 * 1024);
        Volatile.Write(ref id, service.Add(_server.Add("cuts.bin", file), startNow: true));

        var attempts = 0;
        await WaitUntil(() =>
        {
            var now = service.GetSnapshot(id)!;
            if (now.RetryAtUtc is not null)
            {
                attempts++;
                Due(service);
            }
            return now.Status is DownloadStatus.Completed or DownloadStatus.Failed;
        });
        var end = service.GetSnapshot(id)!;
        Assert.True(end.Status == DownloadStatus.Completed, $"{end.Status} after {attempts} attempts, {end.Downloaded} bytes: {end.Error}");
        Assert.True(attempts > 1, $"{attempts} automatic attempts: the limit of 1 was never passed");
    }
}
