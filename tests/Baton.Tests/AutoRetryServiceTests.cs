using System.Diagnostics;
using System.Security.Cryptography;
using Baton.Core;
using Baton.Core.Integration;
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

    [Theory]
    [InlineData(10)] // waiting for its automatic attempt
    [InlineData(0)]  // left as failed: the new address starts it again by itself
    public async Task NewAddressKeepingData_ThenAChangedFile_KeepsThePartialFile(int autoRetries)
    {
        var options = Options();
        options.AutoRetryLimit = autoRetries;
        var content = TestFileServer.RandomBytes(1024 * 1024, 21);
        var file = new ServedFile { Content = content, ETag = "\"same\"", FailRequests = 1, FailAfterBytes = 160 * 1024 };
        await using var service = NewService(options);
        long id = 0;
        file.BeforeCut = (from, sent) => WaitUntil(() => service.GetSnapshot(Volatile.Read(ref id)) is { } s && s.Downloaded >= from + sent - 16 * 1024);
        id = service.Add(_server.Add("old.bin", file), startNow: true);
        await WaitUntil(() => service.GetSnapshot(id)!.Status != DownloadStatus.Downloading);
        var kept = service.GetSnapshot(id)!.Downloaded;
        var mirror = new ServedFile { Content = content, ETag = "\"same\"" };
        var check = await service.CheckNewUrlAsync(id, _server.Add("new.bin", mirror));
        mirror.ETag = "\"v2\""; // another node of the same CDN

        await service.ChangeUrlAsync(id, check, keepData: true);
        if (autoRetries > 0)
            Due(service);
        await WaitUntil(() => service.GetSnapshot(id)!.Status != DownloadStatus.Downloading);

        Assert.Equal((DownloadStatus.Failed, kept), (service.GetSnapshot(id)!.Status, service.GetSnapshot(id)!.Downloaded));
    }

    [Fact]
    public async Task ALongRetryAfter_IsNotTriedForEver()
    {
        var options = Options();
        options.AutoRetryLimit = 1;
        options.MaxRetries = 1;
        var file = Busy();
        (file.RejectRequests, file.RetryAfter) = (int.MaxValue, "600");
        await using var service = NewService(options);
        var id = service.Add(_server.Add("forever.bin", file), startNow: true);

        for (var round = 0; round < 3 && service.GetSnapshot(id)!.Status != DownloadStatus.Failed; round++)
        {
            await WaitUntil(() => service.GetSnapshot(id)!.Status != DownloadStatus.Downloading);
            Due(service);
        }
        await WaitUntil(() => service.GetSnapshot(id)!.Status != DownloadStatus.Downloading);

        Assert.Equal(DownloadStatus.Failed, service.GetSnapshot(id)!.Status);
    }

    /// <summary>A body that answers a cancellation with a network error, as a connection dropped at that very moment does.</summary>
    private sealed class FailsOnCancel : Stream
    {
        private bool _sent;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_sent)
            {
                _sent = true;
                return Math.Min(buffer.Length, 4096);
            }
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            throw new IOException("connection reset");
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Answer(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer());
    }

    [Fact]
    public async Task APause_IsNotUndoneByAnAutomaticAttempt()
    {
        using var http = new HttpClient(new Answer(() =>
        {
            var content = new StreamContent(new FailsOnCancel());
            content.Headers.ContentLength = 1024 * 1024;
            content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 1024 * 1024 - 1, 1024 * 1024);
            return new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent) { Content = content };
        }));
        await using var service = new DownloadService(_store, http, Options(), _clock, autoTick: false);
        var id = service.Add("http://files.test/p.bin", startNow: true);
        await WaitUntil(() => service.GetSnapshot(id)!.Downloaded > 0);

        await service.PauseAsync(id);

        Assert.Equal((DownloadStatus.Paused, (DateTime?)null), (service.GetSnapshot(id)!.Status, service.GetSnapshot(id)!.RetryAtUtc));
    }

    [Fact]
    public async Task AManualRetryThatStarts_DoesNotEndItsQueue()
    {
        await using var service = NewService();
        var queue = service.SaveQueue(new DownloadQueue { Name = "End", EndAction = EndAction.CloseApp }).Id;
        var ended = 0;
        service.QueueFinished += _ => Interlocked.Increment(ref ended);
        service.Add(_server.Add("first.bin", new ServedFile { Content = new byte[1024] }), startNow: false, queueId: queue);
        var slow = Busy();
        slow.Throttle = _ => 32 * 1024;
        var id = service.Add(_server.Add("slow.bin", slow), startNow: true, queueId: queue);
        await Waiting(service, id);
        service.StartQueue(queue);
        await WaitUntil(() => service.GetSnapshots().Count(i => i.Status == DownloadStatus.Completed) == 1);
        Assert.Equal(0, ended);

        Due(service);

        Assert.Equal((DownloadStatus.Downloading, 0), (service.GetSnapshot(id)!.Status, ended));
    }

    [Fact]
    public async Task AFileThatGrewBeforeTheFirstByte_IsDownloadedWhole()
    {
        var options = Options();
        options.ProbeHoldLimit = TimeSpan.Zero;
        var file = new ServedFile { Content = TestFileServer.RandomBytes(128 * 1024, 31), FailRequests = 1, FailAfterBytes = 0 };
        await using var service = NewService(options);
        var id = service.Add(_server.Add("grew.bin", file), startNow: true);
        await WaitUntil(() => service.GetSnapshot(id)!.Status != DownloadStatus.Downloading);
        var first = service.GetSnapshot(id)!;
        Assert.True(first.RetryAtUtc is not null, $"first run: {first.Status} {first.Downloaded}/{first.TotalSize} {first.Error}");
        var grown = TestFileServer.RandomBytes(256 * 1024, 32);
        file.Content = grown;

        Due(service);
        await WaitUntil(() => service.GetSnapshot(id)!.Status != DownloadStatus.Downloading);
        var end = service.GetSnapshot(id)!;
        Assert.True(end.Status == DownloadStatus.Completed, $"{end.Status} {end.Downloaded}/{end.TotalSize} {end.Error}");

        Assert.Equal(Convert.ToHexString(SHA256.HashData(grown)), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, "grew.bin")))));
    }

    /// <summary>A manual download cut after 160 KB and now waiting for its automatic attempt.</summary>
    private async Task<(long Id, long Kept)> CutAndWaiting(DownloadService service, ServedFile file, string name)
    {
        long id = 0;
        file.BeforeCut = (from, sent) => WaitUntil(() => service.GetSnapshot(Volatile.Read(ref id)) is { } s && s.Downloaded >= from + sent - 16 * 1024);
        Volatile.Write(ref id, service.Add(_server.Add(name, file), startNow: true));
        await Waiting(service, id);
        return (id, service.GetSnapshot(id)!.Downloaded);
    }

    [Theory]
    [InlineData(-1)]        // removed
    [InlineData(64 * 1024)] // shortened
    public async Task APartFileRemovedWhileWaiting_IsNotCompletedWithZeros(int shortenTo)
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 33), FailRequests = 1, FailAfterBytes = 160 * 1024 };
        await using var service = NewService();
        var (id, _) = await CutAndWaiting(service, file, "gone.bin");
        foreach (var part in Directory.GetFiles(_dir, "*.part"))
        {
            if (shortenTo < 0)
                File.Delete(part);
            else
            {
                using var stream = new FileStream(part, FileMode.Open);
                stream.SetLength(shortenTo);
            }
        }

        Due(service);
        await WaitUntil(() => service.GetSnapshot(id)!.Status is DownloadStatus.Completed or DownloadStatus.Failed);

        Assert.Equal(file.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, "gone.bin")))));
    }

    [Fact]
    public async Task OneWebPageOnARangeRequest_KeepsThePartialFileOfAManualStart()
    {
        var options = Options();
        options.AutoRetryLimit = 0;
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 34), FailRequests = 1, FailAfterBytes = 160 * 1024 };
        await using var service = NewService(options);
        long id = 0;
        file.BeforeCut = (from, sent) => WaitUntil(() => service.GetSnapshot(Volatile.Read(ref id)) is { } s && s.Downloaded >= from + sent - 16 * 1024);
        Volatile.Write(ref id, service.Add(_server.Add("portal.bin", file), startNow: true));
        await WaitUntil(() => service.GetSnapshot(id)!.Status == DownloadStatus.Failed);
        var kept = service.GetSnapshot(id)!.Downloaded;
        var pages = 1;
        var etag = file.ETag;
        var fromZero = 0;
        file.Authorize = request =>
        {
            var range = request.Headers.Range.ToString();
            if (range.StartsWith("bytes=0-", StringComparison.Ordinal) && range != "bytes=0-0")
                Interlocked.Increment(ref fromZero);
            var portal = range.Length > 0 && range != "bytes=0-0" && Interlocked.Decrement(ref pages) == 0; // 200 and a page, once
            (file.ContentType, file.ETag) = portal ? ("text/html", "\"portal\"") : ("application/octet-stream", etag);
            return true;
        };

        service.Start(id);
        await WaitUntil(() => service.GetSnapshot(id)!.Status is DownloadStatus.Completed or DownloadStatus.Failed);

        Assert.True(fromZero == 0, $"the {kept} bytes kept were thrown away and asked for again");
    }

    [Fact]
    public async Task AFormIsNotSubmittedAgainByItself()
    {
        var file = new ServedFile { Content = new byte[1024], RequireForm = _ => true, RejectRequests = int.MaxValue, RejectStatus = 500 };
        await using var service = NewService();
        var context = new RequestContext(null, null, []) { Method = "POST", Body = "a=1", BodyType = "application/x-www-form-urlencoded" };
        var id = service.Add(_server.Add("form.bin", file), startNow: true, context: context);

        await WaitUntil(() => service.GetSnapshot(id)!.Status != DownloadStatus.Downloading);

        Assert.Equal((DownloadStatus.Failed, (DateTime?)null), (service.GetSnapshot(id)!.Status, service.GetSnapshot(id)!.RetryAtUtc));
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("resume")]
    [InlineData("resume-all")]
    public async Task AnAgentsResume_KeepsThePartialFileOfAChangedFile(string how)
    {
        var options = Options();
        options.AutoRetryLimit = 0;
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 41), FailRequests = 1, FailAfterBytes = 160 * 1024 };
        await using var service = NewService(options);
        long id = 0;
        file.BeforeCut = (from, sent) => WaitUntil(() => service.GetSnapshot(Volatile.Read(ref id)) is { } s && s.Downloaded >= from + sent - 16 * 1024);
        Volatile.Write(ref id, service.Add(_server.Add("agent.bin", file), startNow: true));
        await WaitUntil(() => service.GetSnapshot(id)!.Status == DownloadStatus.Failed);
        var kept = service.GetSnapshot(id)!.Downloaded;
        file.ETag = "\"v2\"";
        var control = new ControlHandler(service, () => AutomationLevel.Off, () => AutomationLevel.Off, _ => { }, "1");

        var type = how == "retry" ? Messages.Retry : Messages.Resume;
        var reply = how == "resume-all"
            ? await control.HandleAsync(new ChannelMessage(type, Origin: Origins.Mcp, All: true))
            : await control.HandleAsync(new ChannelMessage(type, Origin: Origins.Mcp, Id: id));
        Assert.True(reply.Ok);
        service.Tick();
        await WaitUntil(() => service.GetSnapshot(id)!.Status is not (DownloadStatus.Downloading or DownloadStatus.Queued));

        Assert.Equal(kept, service.GetSnapshot(id)!.Downloaded);
    }

    [Fact]
    public async Task PauseAll_AlsoStopsAQueuesWaitingAttempt()
    {
        await using var service = NewService();
        var id = service.Add(_server.Add("qa.bin", Busy()), startNow: false);
        service.StartQueue();
        await Waiting(service, id);

        await service.PauseAllAsync();
        Due(service);

        Assert.Equal(DownloadStatus.Paused, service.GetSnapshot(id)!.Status);
    }

    [Fact]
    public async Task WithoutRanges_APageDoesNotReplaceTheData()
    {
        var options = Options();
        (options.MaxRetries, options.AutoRetryLimit) = (2, 0);
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 51), SupportsRanges = false, FailRequests = 1, FailAfterBytes = 160 * 1024 };
        await using var service = NewService(options);
        long id = 0;
        file.BeforeCut = (from, sent) =>
        {
            file.ContentType = "text/html"; // what comes next is a page
            return WaitUntil(() => service.GetSnapshot(Volatile.Read(ref id)) is { } s && s.Downloaded >= sent - 16 * 1024);
        };
        Volatile.Write(ref id, service.Add(_server.Add("noranges.bin", file), startNow: true));

        await WaitUntil(() => service.GetSnapshot(id)!.Status is DownloadStatus.Failed or DownloadStatus.Completed);

        Assert.Equal(DownloadStatus.Failed, service.GetSnapshot(id)!.Status);
    }

    [Fact]
    public async Task ARangeServerThatStopsBeforeTheFirstByte_IsDownloadedWhole()
    {
        _store.SaveSettings(new AppSettings { DownloadFolder = _dir, MaxConnections = 4 });
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 35), FailRequests = int.MaxValue, FailAfterBytes = 0 }; // every answer, or the first run may finish by itself
        await using var service = NewService();
        var id = service.Add(_server.Add("stops.bin", file), startNow: true);
        await Waiting(service, id);
        (file.SupportsRanges, file.FailRequests) = (false, 0);

        Due(service);
        await WaitUntil(() => service.GetSnapshot(id)!.Status != DownloadStatus.Downloading);

        Assert.Equal(file.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, "stops.bin")))));
    }

    [Fact]
    public async Task AFolderThatIsNotThereForAWhile_DoesNotLoseThePartialFile()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 36), FailRequests = 1, FailAfterBytes = 160 * 1024 };
        await using var service = NewService();
        var folder = Path.Combine(_dir, "drive");
        long id = 0;
        file.BeforeCut = (from, sent) => WaitUntil(() => service.GetSnapshot(Volatile.Read(ref id)) is { } s && s.Downloaded >= from + sent - 16 * 1024);
        Volatile.Write(ref id, service.Add(_server.Add("away.bin", file), folder, startNow: true));
        await Waiting(service, id);
        var kept = service.GetSnapshot(id)!.Downloaded;
        Directory.Move(folder, folder + ".away");
        File.WriteAllText(folder, "");

        Due(service);
        await WaitUntil(() => service.GetSnapshot(id)!.Status == DownloadStatus.Failed);

        Assert.Equal(kept, service.GetSnapshot(id)!.Downloaded);
        File.Delete(folder);
        Directory.Move(folder + ".away", folder);
        service.Start(id);
        await WaitUntil(() => service.GetSnapshot(id)!.Status != DownloadStatus.Downloading);
        Assert.Equal(file.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, "away.bin")))));
    }

    [Fact]
    public async Task ALoginGivenLater_KeepsThePartialFileOfAChangedFile()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 37), FailRequests = 1, FailAfterBytes = 160 * 1024 };
        await using var service = NewService();
        Baton.Core.Net.LoginRequest? login = null;
        service.LoginRequired += request => login = request;
        long id = 0;
        file.BeforeCut = (from, sent) => WaitUntil(() => service.GetSnapshot(Volatile.Read(ref id)) is { } s && s.Downloaded >= from + sent - 16 * 1024);
        Volatile.Write(ref id, service.Add(_server.Add("login.bin", file), startNow: true));
        await Waiting(service, id);
        var kept = service.GetSnapshot(id)!.Downloaded;
        file.BasicLogin = ("u", "p");
        Due(service);
        await WaitUntil(() => login is not null);
        file.ETag = "\"v2\"";

        service.ProvideLogin(login!, "u", "p", remember: false);
        await WaitUntil(() => service.GetSnapshot(id)!.Status != DownloadStatus.Downloading);

        Assert.Equal(kept, service.GetSnapshot(id)!.Downloaded);
    }

    [Fact]
    public async Task AnAgent_IsToldWhyADownloadWithoutRanges_IsNotResumed()
    {
        var options = Options();
        options.AutoRetryLimit = 0;
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 61), SupportsRanges = false, FailRequests = 1, FailAfterBytes = 160 * 1024 };
        await using var service = NewService(options);
        long id = 0;
        file.BeforeCut = (from, sent) => WaitUntil(() => service.GetSnapshot(Volatile.Read(ref id)) is { } s && s.Downloaded >= sent - 16 * 1024);
        Volatile.Write(ref id, service.Add(_server.Add("norange.bin", file), startNow: true));
        await WaitUntil(() => service.GetSnapshot(id)!.Status == DownloadStatus.Failed);
        var control = new ControlHandler(service, () => AutomationLevel.Off, () => AutomationLevel.Off, _ => { }, "1");

        var one = await control.HandleAsync(new ChannelMessage(Messages.Retry, Origin: Origins.Cli, Id: id));
        var all = await control.HandleAsync(new ChannelMessage(Messages.Resume, Origin: Origins.Cli, All: true));

        Assert.Equal((false, Refusals.NoResume), (one.Ok, one.Error));
        Assert.Equal((0, (int?)1), (all.Count, all.Skipped));
        Assert.Equal(DownloadStatus.Failed, service.GetSnapshot(id)!.Status);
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
