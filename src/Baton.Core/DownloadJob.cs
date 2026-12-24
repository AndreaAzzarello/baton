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
    private bool _rangeRefused; // a range request was answered with something else: the partial data does not match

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

    /// <summary>Calls that wrote downloaded data to the part file (not the database); for tests and the benchmark.</summary>
    public long DataWrites => Interlocked.Read(ref _dataWrites);

    private long _dataWrites;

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
            catch (ResourceChangedException ex) when (attempt == 0)
            {
                // The file on the server changed since the partial data was written: start over once, after asking again what the
                // server has now (only that answer tells whether the data may be thrown away). One web page in place of one range
                // (a captive portal, a rate notice) says nothing about the file: the second look alone decides.
                _rangeRefused = !ex.Page || IsPage(Record.ContentType);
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
    /// permit first, like any connection (waiting for it in the budget when the server's connections are all in use), and gives it back
    /// before every wait for a retry. A resumed download, a form and FTP probe as before.
    /// </summary>
    private async Task<ProbeResult> ProbeForRunAsync(CancellationToken ct)
    {
        if (!_transport.OpensProbe || _options.ProbeHoldLimit <= TimeSpan.Zero || Record.Segments.Any(s => s.Written > 0))
            return await WithRetriesAsync(() => PlainProbeAsync(ct), ct);

        return await WithRetriesAsync(async () =>
        {
            ConnectionBudget.ConnectionPermit? permit = null;
            if (_options.Budget is { } budget)
            {
                var host = ConnectionBudget.KeyOf(Record.Url);
                // A busy server makes this download wait for its first connection in the budget, never in the HTTP pool: the pool has the
                // same limit, so a request sent without a permit would wait there where nobody sees it (the row said "Connecting" for as long
                // as another download held every connection, and nobody gave a connection back).
                permit = budget.TryAcquire(host, this) ?? await budget.AcquireAsync(host, this, ct);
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

    /// <summary>
    /// The plain probe (a resume, a form, the feature off). Over HTTP it holds a permit while it runs, taken in the budget like any
    /// connection: without one it would wait in the HTTP pool (same limit as the budget) behind the other downloads' connections, unseen.
    /// FTP probes as before.
    /// </summary>
    private async Task<ProbeResult> PlainProbeAsync(CancellationToken ct)
    {
        if (_options.Budget is not { } budget || _transport is FtpTransport)
            return await _transport.ProbeAsync(ct);
        var host = ConnectionBudget.KeyOf(Record.Url);
        using var permit = budget.TryAcquire(host, this) ?? await budget.AcquireAsync(host, this, ct);
        return await _transport.ProbeAsync(ct);
    }

    private async Task RunAfterProbeAsync(ProbeResult probe, CancellationToken ct)
    {
        // Only what the part file still holds counts as written: a missing or shortened file is not completed with zeros.
        // A folder that cannot be reached (a drive that is off) fails here, with the saved ranges untouched.
        if (Record.Segments.Any(s => s.Written > 0))
            Directory.CreateDirectory(Record.Directory);
        var onDisk = Record.PartPath is { } part && File.Exists(part) ? new FileInfo(part).Length : 0;
        foreach (var segment in Record.Segments)
            segment.Written = Math.Clamp(onDisk - segment.Start, 0, segment.Written);
        // With nothing written the saved ranges are only a plan for what the server had then.
        if (Record.Segments.Count > 0 && Record.Segments.All(s => s.Written == 0))
            DiscardPartialData();

        if (_rangeRefused || !CanResume(probe))
        {
            if (MustKeepPartialData(probe))
                throw new DownloadFailedException(Strings.ErrorFileChangedKept);
            DiscardPartialData();
            _rangeRefused = false;
        }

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
            var checkpoints = CheckpointLoopAsync(jobCts.Token);
            try
            {
                while (true)
                {
                    var before = BytesDownloaded;
                    var workers = Enumerable.Range(0, connections).Select(_ => WorkerAsync(jobCts)).ToArray();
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
                }
            }
            finally
            {
                jobCts.Cancel();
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

    /// <summary>
    /// Bytes on disk are not thrown away when a web page answers where the file was (a link that expired), nor by a run the user
    /// did not ask for with Start or Retry (a queue's, an automatic attempt, an agent's). A server without ranges has nothing to resume from: its attempts start over as before.
    /// </summary>
    private bool MustKeepPartialData(ProbeResult probe) =>
        Record.Segments.Any(s => s.Written > 0)
        && (((_options.KeepPartialData || Record.Failures > 0) && Record.SupportsRanges) || (IsPage(probe.ContentType) && !IsPage(Record.ContentType)));

    internal static bool IsPage(string? contentType) => string.Equals(contentType, "text/html", StringComparison.OrdinalIgnoreCase);

    private void DiscardPartialData()
    {
        Record.Segments = [];
        if (Record.PartPath is { } part && File.Exists(part))
            File.Delete(part);
    }

    private async Task WorkerAsync(CancellationTokenSource jobCts)
    {
        var ct = jobCts.Token;
        var slot = new ConnectionSlot(_options.Budget, ConnectionBudget.KeyOf(Record.Url), this);
        // The first worker to start takes the probe's permit and, with it, the first range (it reads the probe's answer).
        if (Interlocked.Exchange(ref _probePermit, null) is { } lent)
            slot.Lend(lent);
        try
        {
            while (true)
            {
                // The permit comes before the range: a connection that waits for one holds nothing.
                await slot.AcquireAsync(ct);
                if (_scheduler!.Acquire() is not { } segment)
                    break;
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
                    // Over its share while another download waits: the permit goes to it, a new one is taken in turn.
                    // The range stays this connection's meanwhile and goes on where it stopped.
                    slot.Release();
                    await slot.AcquireAsync(ct);
                }
            }
            catch (DownloadFailedException ex) when (ex.LinkRefused is not null && Volatile.Read(ref _connections) > 1)
            {
                // Refused while other connections work (a cap on connections, or a link that expired for new requests): this one
                // leaves and they go on. The refusal comes out when the one asking is the only one left.
                throw new RetireConnectionException();
            }
            catch (Exception ex) when ((IsTransient(ex) || IsExtraLoginRefused(ex)) && !ct.IsCancellationRequested)
            {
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

    internal static bool IsTransient(Exception ex) =>
        // Cancellation not requested by the caller means an internal timeout (e.g. connect timeout).
        (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException or ServerBusyException)
        && !StorageErrors.IsPermanent(ex); // a full disk or a folder that cannot be written is not fixed by retrying

    /// <summary>Downloads the range; true when it stopped early to give its permit away.</summary>
    private async Task<bool> TransferAsync(SegmentState segment, ConnectionSlot slot, CancellationToken ct)
    {
        // Without range support a broken stream can only restart from the first byte; what is on disk goes only once the
        // server has answered with the file again.
        var position = _scheduler!.PositionOf(segment);
        var restart = !Record.SupportsRanges && position > 0;
        var offset = restart ? 0 : position;
        var end = Record.SupportsRanges ? _scheduler.EndOf(segment) : -1;
        var sinceYieldCheck = 0L;
        slot.ConnectionBytes = 0;
        slot.CutMidBody = false;
        await using var body = await _transport.OpenAsync(Record, offset, end, ct);
        if (restart)
        {
            _scheduler!.Reset(segment);
            Interlocked.Exchange(ref _downloaded, 0);
            _file!.SetLength(0);
        }

        // O6: what is read waits in one buffer and is written in one call. The segment advances only after the write, so a saved
        // progress never claims a byte that is still in memory; every way out of this method writes what waits first.
        var capacity = WriteCapacity(_options);
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        var pending = 0;                  // bytes waiting in the buffer, from file position `offset`
        var pendingSince = 0L;            // when the first of them arrived
        var flushFailed = false;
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
                        read = await body.ReadAsync(buffer.AsMemory(pending, Math.Min(_options.BufferSize, capacity - pending)), idle.Token);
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
                    await FlushAsync();
                    if (segment.HasKnownEnd)
                    {
                        slot.CutMidBody = true;
                        throw new IOException(Strings.ErrorClosedEarly);
                    }
                    _scheduler.CloseOpenEnd(segment);
                    return false;
                }

                var usable = _scheduler.Clamp(segment, offset + pending, read);
                if (usable > 0)
                {
                    await _limiter.WaitAsync(usable, ct);
                    if (pending == 0)
                        pendingSince = Stopwatch.GetTimestamp();
                    pending += usable;
                    Interlocked.Add(ref _downloaded, usable);
                    slot.ConnectionBytes += usable;
                }

                // Either the range is done or another connection took over its tail: what is still waiting goes to disk now.
                var rangeEnd = segment.HasKnownEnd ? _scheduler.EndOf(segment) : -1;
                if (usable < read || (rangeEnd >= 0 && offset + pending > rangeEnd))
                {
                    await FlushAsync();
                    return false;
                }

                // Full, or the first waiting byte is older than the checkpoint interval (a slow connection is not left unsaved for long).
                if (pending == capacity || (pending > 0 && Stopwatch.GetElapsedTime(pendingSince) >= _options.CheckpointInterval))
                    await FlushAsync();

                // Only a range that can resume from its position may stop early.
                sinceYieldCheck += usable;
                if (sinceYieldCheck >= YieldCheckBytes && Record.SupportsRanges && segment.HasKnownEnd)
                {
                    sinceYieldCheck = 0;
                    if (slot.ShouldYield())
                    {
                        await FlushAsync();
                        return true;
                    }
                }
            }
        }
        finally
        {
            // A cut, a timeout, a pause, a cancellation or a closing app: the bytes already received are written (not when the disk itself
            // refused them) and counted, so the next request, or the next run, starts at the byte after the last one received.
            try
            {
                if (!flushFailed)
                    await FlushAsync();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        async Task FlushAsync()
        {
            if (pending == 0)
                return;
            // The tail of the range may have been taken meanwhile: only what still belongs to it is written.
            var allowed = _scheduler.Clamp(segment, offset, pending);
            if (allowed < pending)
            {
                Interlocked.Add(ref _downloaded, allowed - pending);
                slot.ConnectionBytes -= pending - allowed;
            }
            pending = 0;
            if (allowed == 0)
                return;
            flushFailed = true;
            await RandomAccess.WriteAsync(_file!.SafeFileHandle, buffer.AsMemory(0, allowed), offset, CancellationToken.None);
            flushFailed = false;
            Interlocked.Increment(ref _dataWrites);
            offset += allowed;
            _scheduler.Advance(segment, allowed);
        }
    }

    /// <summary>
    /// The size of a connection's write buffer: <see cref="EngineOptions.WriteBufferSize"/> cut to the smallest range that may be split,
    /// because a tail taken by another connection then always starts beyond the bytes waiting; never less than one read.
    /// </summary>
    public static int WriteCapacity(EngineOptions options) =>
        options.WriteBufferSize <= options.BufferSize
            ? options.BufferSize
            : (int)Math.Max(options.BufferSize, Math.Min(options.WriteBufferSize, Math.Max(1, options.MinSegmentSize)));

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
