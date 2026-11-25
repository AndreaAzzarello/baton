using System.Buffers;
using System.Diagnostics;
using System.Net;
using Baton.Core.Net;
using Baton.Core.Resources;
using System.Globalization;

namespace Baton.Core;

/// <summary>A running download, as the service sees it: a file (<see cref="DownloadJob"/>) or a stream (<see cref="Media.MediaJob"/>).</summary>
public interface IDownloadJob
{
    DownloadRecord Record { get; }
    long BytesDownloaded { get; }
    int ActiveConnections { get; }
    List<SegmentView>? SegmentsView();
    Task RunAsync(CancellationToken ct);
}

/// <summary>
/// Downloads one file with several range connections into a single preallocated part file, over HTTP(S) or FTP(S).
/// Progress is checkpointed so a cancelled or crashed job can resume where it stopped.
/// </summary>
public sealed class DownloadJob : IDownloadJob
{
    private readonly HttpClient _sharedHttp;
    private readonly NetworkContext? _network;
    private ITransport _transport = null!;
    private readonly RateLimiter _limiter;
    private readonly EngineOptions _options;
    private readonly Func<DownloadRecord, Task> _onCheckpoint;
    private readonly Action<DownloadRecord, ProbeResult>? _onProbed;
    private readonly SemaphoreSlim _checkpointGate = new(1, 1);
    private long _downloaded;
    private int _connections;
    private SegmentScheduler? _scheduler;
    private FileStream? _file;

    // Adaptive number of connections (O5): the workers whose index is not below the target wait, holding neither a permit nor a range.
    private ConnectionRamp? _ramp;
    private int _target = int.MaxValue;
    private TaskCompletionSource _turnChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _noMoreWork;
    private long[] _workerBytes = [];
    private int[] _delivering = [];

    public DownloadJob(
        DownloadRecord record,
        HttpClient http,
        RateLimiter limiter,
        EngineOptions options,
        Func<DownloadRecord, Task>? onCheckpoint = null,
        Action<DownloadRecord, ProbeResult>? onProbed = null,
        NetworkContext? network = null)
    {
        Record = record;
        _sharedHttp = http;
        _network = network;
        _limiter = limiter;
        _options = options;
        _onCheckpoint = onCheckpoint ?? (_ => Task.CompletedTask);
        _onProbed = onProbed;
        _downloaded = record.Segments.Sum(s => s.Written);
    }

    /// <summary>The job's private copy of the record; up to date after every checkpoint.</summary>
    public DownloadRecord Record { get; }

    public long BytesDownloaded => Interlocked.Read(ref _downloaded);

    public int ActiveConnections => Volatile.Read(ref _connections);

    /// <summary>Live ranges while the transfer runs; null before the first response.</summary>
    public List<SegmentView>? SegmentsView() => _scheduler?.View();

    public async Task RunAsync(CancellationToken ct)
    {
        Record.Error = null;
        using var transport = CreateTransport();
        _transport = transport;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await RunOnceAsync(ct);
                return;
            }
            catch (ResourceChangedException) when (attempt == 0)
            {
                // The file on the server changed since the partial data was written: start over once.
                DiscardPartialData();
            }
        }
    }

    /// <summary>
    /// Browser cookies and a login given for this download get a client of their own, so they never reach other
    /// downloads or other sites.
    /// </summary>
    private ITransport CreateTransport()
    {
        if (_network is not null)
            return _network.CreateTransport(Record, _sharedHttp);
        if (FtpTransport.IsFtp(new Uri(Record.Url)))
            return NetworkContext.Default.CreateTransport(Record);
        var own = Record.Context is { Cookies.Count: > 0 } context
            ? DownloadService.CreateHttpClient(RequestContexts.ToCookieContainer(context.Cookies))
            : null;
        return new HttpTransport(own ?? _sharedHttp, own is not null, Record.Url, Record.Context, _options.ReadTimeout);
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        var probe = await ProbeForRunAsync(ct);
        try
        {
            await RunAfterProbeAsync(probe, ct);
        }
        finally
        {
            // Whatever ended the run (a duplicate, an error, a cancellation, a range nobody started), a kept answer is closed and
            // a permit the probe took and no connection used goes back to the budget.
            _transport.DiscardProbe();
            Interlocked.Exchange(ref _probePermit, null)?.Dispose();
        }
    }

    /// <summary>A permit taken for the probe's connection, lent to the first connection of the run (which reads the probe's answer).</summary>
    private ConnectionBudget.ConnectionPermit? _probePermit;

    /// <summary>
    /// A new download over HTTP asks for the whole file and keeps the answer open: the probe is the first data request. It takes its
    /// permit first, like any connection (a busy server gets the one-byte probe of old), and gives it back before every wait for a
    /// retry. A resumed download, a form and FTP probe as before.
    /// </summary>
    private async Task<ProbeResult> ProbeForRunAsync(CancellationToken ct)
    {
        if (!_transport.OpensProbe || _options.ProbeHoldLimit <= TimeSpan.Zero || Record.Segments.Any(s => s.Written > 0))
            return await WithRetriesAsync(() => _transport.ProbeAsync(ct), ct);

        return await WithRetriesAsync(async () =>
        {
            ConnectionBudget.ConnectionPermit? permit = null;
            if (_options.Budget is { } budget)
            {
                permit = budget.TryAcquire(ConnectionBudget.KeyOf(Record.Url), this);
                if (permit is null)
                    return await _transport.ProbeAsync(ct);
            }
            try
            {
                var probe = await _transport.OpenProbeAsync(_options.ProbeHoldLimit, ct);
                Interlocked.Exchange(ref _probePermit, permit)?.Dispose();
                permit = null;
                return probe;
            }
            finally
            {
                permit?.Dispose();
            }
        }, ct);
    }

    private async Task RunAfterProbeAsync(ProbeResult probe, CancellationToken ct)
    {
        if (!CanResume(probe))
            DiscardPartialData();

        Record.TotalSize = probe.TotalSize;
        Record.SupportsRanges = probe.SupportsRanges;
        Record.ETag = probe.ETag;
        Record.LastModified = probe.LastModified;
        Record.FileName ??= probe.FileName;
        Record.ContentType = probe.ContentType;
        // Nothing is on disk yet, so the folder may still change (e.g. the category is known only now).
        if (Record.Segments.All(s => s.Written == 0))
            _onProbed?.Invoke(Record, probe);
        if (Record.Segments.Count == 0)
            Record.Segments = SegmentScheduler.Plan(probe.TotalSize, probe.SupportsRanges, _options.MaxConnections, _options.MinSegmentSize);

        Directory.CreateDirectory(Record.Directory);
        _scheduler = new SegmentScheduler(Record.Segments, _options.MinSegmentSize);
        Interlocked.Exchange(ref _downloaded, Record.Segments.Sum(s => s.Written));

        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _file = new FileStream(Record.PartPath!, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 0, FileOptions.Asynchronous);
        try
        {
            if (Record.SupportsRanges && Record.TotalSize is { } size)
            {
                SparseFile.TryMarkSparse(_file.SafeFileHandle);
                if (_file.Length != size)
                    _file.SetLength(size);
            }

            var connections = Record.SupportsRanges ? Math.Max(1, _options.MaxConnections) : 1;
            _workerBytes = new long[connections];
            _delivering = new int[connections];
            // Large HTTP downloads with several connections start with a few and climb to the user's number (never above it).
            _ramp = _options.AdaptiveConnections && connections > _options.RampStart && Record.SupportsRanges && _transport.OpensProbe
                    && Record.TotalSize is { } rampSize && rampSize >= _options.RampMinSize
                ? new ConnectionRamp(connections, _options.RampStart)
                : null;
            SetTarget(_ramp?.Target ?? int.MaxValue);
            var checkpoints = CheckpointLoopAsync(jobCts.Token);
            var rampLoop = _ramp is null ? Task.CompletedTask : RampLoopAsync(jobCts.Token);
            try
            {
                while (true)
                {
                    var before = BytesDownloaded;
                    var workers = Enumerable.Range(0, connections).Select(index => WorkerAsync(jobCts, index)).ToArray();
                    try
                    {
                        await Task.WhenAll(workers);
                    }
                    catch when (workers.Any(w => w.IsFaulted) && !ct.IsCancellationRequested)
                    {
                        var errors = workers.Where(w => w.IsFaulted).SelectMany(w => w.Exception!.InnerExceptions).ToList();
                        throw errors.OfType<ResourceChangedException>().FirstOrDefault() ?? errors[0];
                    }

                    if (_scheduler.AllComplete || ct.IsCancellationRequested)
                        break;
                    if (connections == 1 && BytesDownloaded == before)
                        throw new DownloadFailedException(Strings.ErrorAllConnectionsRefused);
                    // Retired connections can leave a range nobody picked up: finish it on one connection.
                    connections = 1;
                    _ramp = null;
                    _noMoreWork = false;
                    SetTarget(int.MaxValue);
                }
            }
            finally
            {
                jobCts.Cancel();
                await rampLoop.ContinueWith(_ => { }, TaskScheduler.Default);
                await checkpoints.ContinueWith(_ => { }, TaskScheduler.Default);
                await CheckpointAsync();
            }

            ct.ThrowIfCancellationRequested();
            if (!_scheduler.AllComplete)
                throw new DownloadFailedException(Strings.ErrorIncomplete);

            Record.TotalSize ??= _file.Length;
            if (_file.Length != Record.TotalSize)
                throw new DownloadFailedException(string.Format(CultureInfo.CurrentCulture, Strings.ErrorSizeMismatch, Record.TotalSize, _file.Length));
        }
        finally
        {
            await _file.DisposeAsync();
            _file = null;
        }

        var finalPath = FileNames.MakeUnique(Record.FinalPath!);
        File.Move(Record.PartPath!, finalPath);
        ZoneIdentifier.TryMark(finalPath, Record.Url, Record.Context?.Referrer);
        Record.FileName = Path.GetFileName(finalPath);
        Record.Status = DownloadStatus.Completed;
        Record.CompletedUtc = DateTime.UtcNow;
        await _onCheckpoint(Record.Clone());
    }

    private bool CanResume(ProbeResult probe)
    {
        if (Record.Segments.Count == 0 || Record.Segments.All(s => s.Written == 0))
            return true; // nothing to lose
        if (!probe.SupportsRanges || !Record.SupportsRanges || probe.TotalSize != Record.TotalSize)
            return false;
        if (Record.ETag is not null)
            return Record.ETag == probe.ETag;
        if (Record.LastModified is not null)
            return Record.LastModified == probe.LastModified;
        return true;
    }

    private void DiscardPartialData()
    {
        Record.Segments = [];
        if (Record.PartPath is { } part && File.Exists(part))
            File.Delete(part);
    }

    private async Task WorkerAsync(CancellationTokenSource jobCts, int index)
    {
        var ct = jobCts.Token;
        var slot = new ConnectionSlot(_options.Budget, ConnectionBudget.KeyOf(Record.Url), this) { Index = index };
        var lentChecked = false;
        try
        {
            while (true)
            {
                // A worker the target does not want yet holds nothing (not even the probe's permit) until it is wanted.
                if (!await WaitForTurnAsync(index, ct))
                    break;
                // The first worker to start takes the probe's permit and, with it, the first range (it reads the probe's answer).
                if (!lentChecked)
                {
                    lentChecked = true;
                    if (Interlocked.Exchange(ref _probePermit, null) is { } lent)
                        slot.Lend(lent);
                }
                // The permit comes before the range: a connection that waits for one holds nothing.
                await slot.AcquireAsync(ct);
                if (_scheduler!.Acquire() is not { } segment)
                {
                    _noMoreWork = true;
                    SignalTurn();
                    break;
                }
                Interlocked.Increment(ref _connections);
                try
                {
                    await DownloadSegmentAsync(segment, slot, ct);
                }
                finally
                {
                    Interlocked.Decrement(ref _connections);
                    _scheduler.Release(segment);
                    slot.Release();
                }
            }
        }
        catch (RetireConnectionException)
        {
            // This connection gives up; its range is released for the remaining ones.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            jobCts.Cancel(); // one fatal error stops the other connections
            throw;
        }
        finally
        {
            slot.Release();
        }
    }

    private const long YieldCheckBytes = 256 * 1024;

    /// <summary>The permit of one worker: taken before a range, given back after it, and while it only waits.</summary>
    private sealed class ConnectionSlot(ConnectionBudget? budget, string host, object owner)
    {
        private ConnectionBudget.ConnectionPermit? _permit;

        public async Task AcquireAsync(CancellationToken ct)
        {
            if (budget is not null && _permit is null)
                _permit = await budget.AcquireAsync(host, owner, ct);
        }

        /// <summary>Starts with a permit the job already holds (the probe's).</summary>
        public void Lend(ConnectionBudget.ConnectionPermit permit) => _permit = permit;

        public void Release()
        {
            _permit?.Dispose();
            _permit = null;
        }

        /// <summary>This connection holds more than its fair share while another download waits for the server.</summary>
        public bool ShouldYield() => budget is not null && _permit is not null && budget.ShouldYield(host, owner);

        /// <summary>Bytes the last connection of this worker delivered, and whether it ended by a cut while reading the body.</summary>
        public long ConnectionBytes { get; set; }

        public bool CutMidBody { get; set; }

        /// <summary>The position of this worker among the job's workers (the adaptive target counts from 0).</summary>
        public int Index { get; init; }

        /// <summary>Quick reconnections in a row; a connection that delivers enough data starts the count again.</summary>
        public int QuickReconnects { get; set; }
    }

    private async Task DownloadSegmentAsync(SegmentState segment, ConnectionSlot slot, CancellationToken ct)
    {
        var failures = 0;
        while (!_scheduler!.IsComplete(segment))
        {
            var before = _scheduler.PositionOf(segment);
            try
            {
                if (await TransferAsync(segment, slot, ct))
                {
                    // The target went down: this connection is not wanted any more, its range goes back to the others.
                    if (slot.Index >= Volatile.Read(ref _target))
                        throw new RetireConnectionException();
                    // Over its share while another download waits: the permit goes to it, a new one is taken in turn.
                    // The range stays this connection's meanwhile and goes on where it stopped.
                    slot.Release();
                    await slot.AcquireAsync(ct);
                }
            }
            catch (Exception ex) when ((IsTransient(ex) || IsExtraLoginRefused(ex)) && !ct.IsCancellationRequested)
            {
                // A connection the climb added was refused before it delivered anything: the climb ends and it is not tried again.
                if (RetireRefusedAddition(slot, ex))
                    throw new RetireConnectionException();
                if (_scheduler.PositionOf(segment) > before)
                    failures = 0;
                if (slot.ConnectionBytes >= _options.QuickReconnectResetBytes)
                    slot.QuickReconnects = 0;

                // While other connections still work, a refused or failing extra connection is dropped
                // instead of failing the download: servers often cap connections per client.
                var othersActive = Volatile.Read(ref _connections) > 1;
                if (!othersActive && !IsTransient(ex))
                    throw; // the only connection was refused its login: the user is asked for one
                var limit = othersActive && IsServerBusy(ex) ? 2 : _options.MaxRetries;
                var asked = RetryAfterOf(ex);
                if (asked > _options.MaxRetryAfterWait)
                {
                    // Too long to wait here: this connection leaves, or, when it is the last one, the download goes back to the queue.
                    if (othersActive)
                        throw new RetireConnectionException();
                    throw new RetryLaterException(asked.Value, ex);
                }
                // A quick reconnection is not a failure of the server: it has its own count (at most MaxQuickReconnects in a row), so
                // a refusal that meets it waits like the first one (1 s), not like the second (2 s).
                var quick = asked is null && QuickReconnectDue(slot, ex);
                if (!quick && ++failures > limit)
                {
                    if (othersActive)
                        throw new RetireConnectionException();
                    throw new DownloadFailedException(string.Format(CultureInfo.CurrentCulture, Strings.ErrorGivingUp, limit, ex.Message), ex);
                }
                if (asked is null)
                {
                    if (quick)
                    {
                        // A connection cut in the middle of the body after it delivered plenty: nothing is wrong with the
                        // server's state, so the rest is asked for again almost at once (a few times in a row, then the
                        // ordinary backoff). The permit goes back meanwhile and a new one is taken, like any connection.
                        slot.QuickReconnects++;
                        slot.Release();
                        await Task.Delay(QuickReconnectDelay(), ct);
                        await slot.AcquireAsync(ct);
                        continue;
                    }
                    await Task.Delay(RetryDelay(failures, asked), ct);
                    continue;
                }
                // The server asked for a pause: this connection does nothing meanwhile, so its permit serves
                // other downloads of the same server, and a new one is taken when the wait is over.
                slot.Release();
                await Task.Delay(asked.Value, ct);
                await slot.AcquireAsync(ct);
            }
        }
    }

    /// <summary>Only a network cut while reading a body, never an HTTP answer, and never when the server asked for a pause.</summary>
    private bool QuickReconnectDue(ConnectionSlot slot, Exception ex) =>
        slot.CutMidBody
        && ex is IOException or HttpRequestException { StatusCode: null }
        && !IsServerBusy(ex)
        && slot.ConnectionBytes >= _options.QuickReconnectMinBytes
        && slot.QuickReconnects < _options.MaxQuickReconnects;

    private TimeSpan QuickReconnectDelay() =>
        _options.QuickReconnectDelay * (0.75 + 0.5 * (_options.RetryRandom ?? Random.Shared).NextDouble());

    private bool RetireRefusedAddition(ConnectionSlot slot, Exception ex)
    {
        if (_ramp is not { } ramp || slot.Index < ramp.Start || slot.ConnectionBytes > 0
            || ex is not (HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } or ServerBusyException))
            return false;
        if (!ramp.Done)
        {
            ramp.Refused(_delivering.Count(d => d != 0));
            SetTarget(ramp.Target);
        }
        return slot.Index >= ramp.Target;
    }

    private bool IsServerBusy(Exception ex) =>
        ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable }
            or ServerBusyException
            || IsExtraLoginRefused(ex);

    /// <summary>
    /// FTP servers answer 530 both for a wrong password and for "too many users". When the same login already works on
    /// another connection, it means the latter: handled like HTTP 429.
    /// </summary>
    private bool IsExtraLoginRefused(Exception ex) =>
        ex is AuthenticationRequiredException { FtpCode: "530" } && Volatile.Read(ref _connections) > 1;

    private sealed class RetireConnectionException : Exception;

    private async Task<T> WithRetriesAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        for (var failures = 1; ; failures++)
        {
            try
            {
                return await action();
            }
            catch (Exception ex) when (IsTransient(ex) && !ct.IsCancellationRequested && failures <= _options.MaxRetries)
            {
                var asked = RetryAfterOf(ex);
                if (asked > _options.MaxRetryAfterWait)
                    throw new RetryLaterException(asked.Value, ex);
                await Task.Delay(RetryDelay(failures, asked), ct);
            }
        }
    }

    private static TimeSpan? RetryAfterOf(Exception ex) => ex is HttpBusyException busy ? busy.RetryAfter : null;

    /// <summary>
    /// What the server asked (Retry-After) is respected as it is, never shortened; without it the delay doubles at each
    /// failure and varies by +-20 %, so that many downloads refused together do not all come back at the same moment.
    /// </summary>
    private TimeSpan RetryDelay(int failures, TimeSpan? asked) =>
        asked ?? BackoffDelay(_options.RetryBaseDelay, failures, _options.RetryRandom ?? Random.Shared);

    /// <summary>The delay doubles at each failure (up to 32 times the base) and varies by +-20 %.</summary>
    public static TimeSpan BackoffDelay(TimeSpan baseDelay, int failures, Random random) =>
        baseDelay * Math.Pow(2, Math.Min(failures - 1, 5)) * (0.8 + 0.4 * random.NextDouble());

    private static bool IsTransient(Exception ex) =>
        // Cancellation not requested by the caller means an internal timeout (e.g. connect timeout).
        (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException or ServerBusyException)
        && !StorageErrors.IsPermanent(ex); // a full disk or a folder that cannot be written is not fixed by retrying

    /// <summary>Downloads the range; true when it stopped early to give its permit away.</summary>
    private async Task<bool> TransferAsync(SegmentState segment, ConnectionSlot slot, CancellationToken ct)
    {
        if (!Record.SupportsRanges && _scheduler!.PositionOf(segment) > 0)
        {
            // Without range support a broken stream can only restart from the first byte.
            _scheduler.Reset(segment);
            Interlocked.Exchange(ref _downloaded, 0);
            _file!.SetLength(0);
        }

        var offset = _scheduler!.PositionOf(segment);
        var end = Record.SupportsRanges ? _scheduler.EndOf(segment) : -1;
        var sinceYieldCheck = 0L;
        slot.ConnectionBytes = 0;
        slot.CutMidBody = false;
        await using var body = await _transport.OpenAsync(Record, offset, end, ct);
        var buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSize);
        try
        {
            while (true)
            {
                int read;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    idle.CancelAfter(_options.ReadTimeout);
                    try
                    {
                        read = await body.ReadAsync(buffer.AsMemory(0, _options.BufferSize), idle.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException(string.Format(CultureInfo.CurrentCulture, Strings.ErrorNoData, _options.ReadTimeout.TotalSeconds));
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException && !ct.IsCancellationRequested)
                    {
                        slot.CutMidBody = true;
                        throw;
                    }
                }

                if (read == 0)
                {
                    if (segment.HasKnownEnd)
                    {
                        slot.CutMidBody = true;
                        throw new IOException(Strings.ErrorClosedEarly);
                    }
                    _scheduler.CloseOpenEnd(segment);
                    return false;
                }

                var usable = _scheduler.Clamp(segment, offset, read);
                if (usable > 0)
                {
                    await _limiter.WaitAsync(usable, ct);
                    await RandomAccess.WriteAsync(_file!.SafeFileHandle, buffer.AsMemory(0, usable), offset, ct);
                    offset += usable;
                    _scheduler.Advance(segment, usable);
                    Interlocked.Add(ref _downloaded, usable);
                    slot.ConnectionBytes += usable;
                    if (slot.Index < _workerBytes.Length)
                    {
                        Interlocked.Add(ref _workerBytes[slot.Index], usable);
                        if (slot.ConnectionBytes == usable)
                            Volatile.Write(ref _delivering[slot.Index], 1);
                    }
                }

                // Either the range is done or another connection took over its tail.
                if (usable < read || _scheduler.IsComplete(segment))
                    return false;

                // Only a range that can resume from its position may stop early.
                sinceYieldCheck += usable;
                if (sinceYieldCheck >= YieldCheckBytes && Record.SupportsRanges && segment.HasKnownEnd)
                {
                    sinceYieldCheck = 0;
                    if (slot.ShouldYield() || slot.Index >= Volatile.Read(ref _target))
                        return true;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (slot.Index < _delivering.Length)
                Volatile.Write(ref _delivering[slot.Index], 0);
        }
    }

    /// <summary>Waits until the target wants this worker; false when there is no work left for it.</summary>
    private async Task<bool> WaitForTurnAsync(int index, CancellationToken ct)
    {
        while (true)
        {
            var changed = Volatile.Read(ref _turnChanged);
            if (index < Volatile.Read(ref _target))
                return true;
            if (_noMoreWork)
                return false;
            await changed.Task.WaitAsync(ct);
        }
    }

    private void SetTarget(int target)
    {
        Volatile.Write(ref _target, target);
        SignalTurn();
    }

    private void SignalTurn() =>
        Interlocked.Exchange(ref _turnChanged, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    /// <summary>Feeds the ramp with the counters until the climb is over and applies its target.</summary>
    private async Task RampLoopAsync(CancellationToken ct)
    {
        var ramp = _ramp!;
        var clock = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        var bytes = new long[_workerBytes.Length];
        while (!ramp.Done && await timer.WaitForNextTickAsync(ct))
        {
            for (var i = 0; i < bytes.Length; i++)
                bytes[i] = Interlocked.Read(ref _workerBytes[i]);
            ramp.Sample(clock.Elapsed.TotalSeconds, BytesDownloaded, bytes);
            if (Volatile.Read(ref _target) != ramp.Target)
                SetTarget(ramp.Target);
        }
        if (Volatile.Read(ref _target) != ramp.Target)
            SetTarget(ramp.Target);
    }

    private async Task CheckpointLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.CheckpointInterval);
        var sinceSave = Stopwatch.StartNew();
        var savedAt = BytesDownloaded;
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (!ProgressSaveDue(_options, sinceSave.Elapsed, BytesDownloaded - savedAt))
                continue;
            await CheckpointAsync();
            sinceSave.Restart();
            savedAt = BytesDownloaded;
        }
    }

    /// <summary>
    /// The interval has passed (a tick that falls just short of it counts), or enough bytes arrived and the minimum gap has passed.
    /// The progress bar does not wait for this: it reads the running job.
    /// </summary>
    public static bool ProgressSaveDue(EngineOptions options, TimeSpan elapsed, long bytesSince)
    {
        var interval = options.ProgressSaveInterval ?? options.CheckpointInterval;
        if (elapsed + options.CheckpointInterval / 2 >= interval)
            return true;
        var gap = TimeSpan.FromTicks(Math.Min(options.ProgressSaveMinGap.Ticks, interval.Ticks));
        return options.ProgressSaveBytes > 0 && bytesSince >= options.ProgressSaveBytes && elapsed >= gap;
    }

    /// <summary>
    /// Snapshot first, then flush: every byte counted in the snapshot was already written,
    /// so the saved state never claims data that is not on disk.
    /// </summary>
    private async Task CheckpointAsync()
    {
        await _checkpointGate.WaitAsync();
        try
        {
            if (_scheduler is null || _file is null)
                return;
            var snapshot = _scheduler.Snapshot();
            _file.Flush(flushToDisk: true);
            Record.Segments = snapshot;
            await _onCheckpoint(Record.Clone());
        }
        finally
        {
            _checkpointGate.Release();
        }
    }
}
