using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Baton.Bench;

/// <summary>
/// The benchmark's local server. One process serves every scenario: the scenario is in the query of the address, so a runner picks it per
/// download. Listens on 127.0.0.1 only, HTTP/1.1 only (the comparison is about connections, not protocols).
///   GET /f/{name}?size=BYTES[&amp;seed=N&amp;conn=BPS&amp;total=BPS&amp;rtt=MS&amp;ranges=0|1&amp;maxconn=N&amp;retry=S&amp;cutmean=BYTES&amp;p503=0..1
///                   &amp;stallp=0..1&amp;stallms=MS&amp;ramp=MS&amp;penalty=N&amp;redirect=N&amp;auth=user:pass&amp;group=NAME
///                   &amp;stallat=BYTES&amp;cutat=BYTES&amp;deny403after=S&amp;etagafter=S]
///     Faults without chance: every answer goes silent after stallat bytes (never closed by the server) or is cut after cutat bytes;
///     from S seconds after the group's first request every request gets 403, or the file gets another ETag.
///   GET /sha?size=BYTES[&amp;seed=N]   SHA-256 of the stream, cached      GET /log?group=NAME   one record per request (JSON)
///   GET /reset?group=NAME        clears the log and the counters         GET /ping
/// The content is a counter-based pseudo-random stream: any range of it is computed on demand, so a 1 GB file costs no memory or disk.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (OperatingSystem.IsWindows())
            WinTimer.Begin(1);   // Task.Delay at 1 ms instead of 15.6 ms: pacing stays accurate
        var https = args.Contains("--https");
        var selfTest = args.Contains("--selftest");
        var port = 0;
        var i = Array.IndexOf(args, "--port");
        if (i >= 0 && i + 1 < args.Length)
            port = int.Parse(args[i + 1], CultureInfo.InvariantCulture);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        X509Certificate2? certificate = https || selfTest ? NewCertificate() : null;
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Listen(IPAddress.Loopback, port, l => l.Protocols = HttpProtocols.Http1);
            if (certificate is not null)
                o.Listen(IPAddress.Loopback, 0, l => { l.Protocols = HttpProtocols.Http1; l.UseHttps(certificate); });
        });
        var app = builder.Build();
        var bench = new Bench();
        app.MapMethods("/f/{name}", ["GET", "HEAD"], bench.ServeAsync);
        app.MapGet("/sha", bench.Sha);
        app.MapGet("/log", bench.Log);
        app.MapGet("/reset", bench.Reset);
        app.MapGet("/ping", () => "pong");
        await app.StartAsync();
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.ToList();
        var http = addresses.First(a => a.StartsWith("http://", StringComparison.Ordinal));
        var tls = addresses.FirstOrDefault(a => a.StartsWith("https://", StringComparison.Ordinal));

        if (selfTest)
        {
            var failures = await SelfTest.RunAsync(http);
            await app.StopAsync();
            return failures;
        }

        // One line a runner can read: where the server is.
        Console.WriteLine(JsonSerializer.Serialize(new { http, https = tls }));
        Console.Error.WriteLine("BenchServer ready; close standard input or press Ctrl+C to stop.");
        var stop = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
        _ = Task.Run(() => { while (Console.In.ReadLine() is not null) { } stop.TrySetResult(); });
        await stop.Task;
        await app.StopAsync();
        return 0;
    }

    private static X509Certificate2 NewCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=baton-bench", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }
}

/// <summary>Raises the timer resolution of this process (winmm), so that Task.Delay waits about as long as it was asked to.</summary>
internal static partial class WinTimer
{
    [LibraryImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static partial uint TimeBeginPeriod(uint milliseconds);

    public static void Begin(uint milliseconds) => _ = TimeBeginPeriod(milliseconds);
}

/// <summary>One request, as the server saw it. Times are in milliseconds since the server started.</summary>
public sealed class Record
{
    public int N { get; set; }
    public string Group { get; set; } = "";
    public string Connection { get; set; } = "";
    public int Status { get; set; }
    public long? From { get; set; }
    public long? To { get; set; }
    public double StartMs { get; set; }
    /// <summary>Wall-clock start of the request: a client that finishes later than the network (the disk tail) can be timed against the same clock.</summary>
    public DateTime StartUtc { get; set; }
    public double FirstByteMs { get; set; } = -1;
    public double EndMs { get; set; } = -1;
    public long Sent { get; set; }
    public bool Cut { get; set; }
}

/// <summary>Counters shared by the requests of one group (one scenario run): a total rate, a concurrency cap, the log.</summary>
internal sealed class Group(string name)
{
    public string Name { get; } = name;
    public ConcurrentQueue<Record> Log { get; } = new();
    public int InFlight;
    public int Requests;
    private readonly Lock _lock = new();
    private double _next = -1;
    private double _first = -1;

    /// <summary>Seconds since the group's first request.</summary>
    public double Age()
    {
        lock (_lock)
        {
            if (_first < 0)
                _first = Pacing.Now();
            return Pacing.Now() - _first;
        }
    }
    private readonly ConcurrentDictionary<(long Start, bool Probe), int> _attempts = new();

    /// <summary>How many requests asked for this first byte before this one (0 for the first): a retry of the same bytes is another draw.</summary>
    public int NextAttempt(long start, bool probe) => _attempts.AddOrUpdate((start, probe), 0, (_, n) => n + 1);

    /// <summary>Seconds to wait before sending <paramref name="bytes"/> so that the group's total stays at <paramref name="rate"/>.</summary>
    public double Reserve(int bytes, double rate)
    {
        lock (_lock)
        {
            var now = Pacing.Now();
            if (_next < 0)
                _next = now;
            var start = Math.Max(_next, now - Pacing.MaxBurst);
            _next = start + bytes / rate;
            return Math.Max(0, start - now);
        }
    }

    public void Clear()
    {
        Log.Clear();
        _attempts.Clear();
        Requests = 0;
        lock (_lock)
            _next = _first = -1;
    }
}

internal static class Pacing
{
    /// <summary>Credit for the time a wait overshot (a timer never wakes up exactly on time), so that the average rate holds.</summary>
    public const double MaxBurst = 0.05;
    private static readonly long Start = Stopwatch.GetTimestamp();

    public static double Now() => Stopwatch.GetElapsedTime(Start).TotalSeconds;
}

/// <summary>
/// A pacing clock for one request. With a ramp, the speed of a TCP connection starts at 10 % of the limit and grows to the limit in
/// <paramref name="ramp"/> seconds counted from the first use of the connection (a simulated slow start: loopback has none, a real
/// network has one for every new connection; a connection that is reused keeps what it reached).
/// </summary>
internal sealed class ConnectionClock(double rate, double ramp = 0, double connectionStart = 0)
{
    private double _next = Pacing.Now();
    private readonly double _origin = ramp > 0 ? Bytes(Math.Max(0, Pacing.Now() - connectionStart), rate, ramp) : 0;
    private double _sent;

    /// <summary>Bytes a connection could have sent <paramref name="tau"/> seconds after its first use: the speed grows from 10 % to 100 % over the ramp.</summary>
    private static double Bytes(double tau, double rate, double ramp) =>
        tau < ramp ? rate * (0.1 * tau + 0.45 * tau * tau / ramp) : rate * (0.55 * ramp + (tau - ramp));

    /// <summary>The inverse of <see cref="Bytes"/>: when (after the first use) the connection has sent <paramref name="bytes"/>.</summary>
    private static double Time(double bytes, double rate, double ramp) =>
        bytes < rate * 0.55 * ramp
            ? (-0.1 + Math.Sqrt(0.01 + 1.8 * bytes / (rate * ramp))) / (0.9 / ramp)
            : ramp + (bytes - rate * 0.55 * ramp) / rate;

    public double Reserve(int bytes)
    {
        var now = Pacing.Now();
        if (ramp > 0)
        {
            // An absolute schedule: the curve is followed exactly, whatever the size of the pieces.
            _sent += bytes;
            return Math.Max(0, connectionStart + Time(_origin + _sent, rate, ramp) - now);
        }
        var start = Math.Max(_next, now - Pacing.MaxBurst);
        _next = start + bytes / rate;
        return Math.Max(0, start - now);
    }
}

internal sealed class Bench
{
    private readonly ConcurrentDictionary<string, Group> _groups = new();
    /// <summary>When every TCP connection was first used (seconds), for the simulated slow start (<c>ramp</c>).</summary>
    private static readonly ConcurrentDictionary<string, double> ConnectionStarts = new();
    private readonly ConcurrentDictionary<(long Size, ulong Seed), string> _hashes = new();

    private Group GroupOf(string? name) => _groups.GetOrAdd(string.IsNullOrEmpty(name) ? "default" : name, n => new Group(n));

    private static long Long(IQueryCollection q, string key, long fallback = 0) =>
        long.TryParse(q[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static double Double(IQueryCollection q, string key, double fallback = 0) =>
        double.TryParse(q[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public async Task ServeAsync(HttpContext ctx, string name)
    {
        var q = ctx.Request.Query;
        var size = Long(q, "size");
        if (size <= 0)
        {
            ctx.Response.StatusCode = 400;
            return;
        }
        var seed = (ulong)Long(q, "seed", 42);
        var group = GroupOf(q["group"]);
        var record = new Record
        {
            N = Interlocked.Increment(ref group.Requests),
            Group = group.Name,
            Connection = ctx.Connection.Id,
            StartMs = Pacing.Now() * 1000,
            StartUtc = DateTime.UtcNow,
        };
        group.Log.Enqueue(record);
        var inFlight = Interlocked.Increment(ref group.InFlight);
        try
        {
            await ServeCoreAsync(ctx, q, size, seed, group, record, inFlight);
        }
        finally
        {
            Interlocked.Decrement(ref group.InFlight);
            record.EndMs = Pacing.Now() * 1000;
        }
    }

    /// <summary>The first byte a request asks for, and whether it is a one-byte request (a probe for size and ranges).</summary>
    private static (long Start, bool Probe) RequestedStart(HttpContext ctx, long size)
    {
        if (RangeHeaderValue.TryParse(ctx.Request.Headers.Range.ToString(), out var range) && range.Ranges.Count == 1)
        {
            var item = range.Ranges.First();
            if (item.From is { } from)
                return (from, item.To == from);
            if (item.To is { } suffix)
                return (Math.Max(0, size - suffix), false);
        }
        return (0, false);
    }

    private static Random FaultRandom(ulong seed, long start, int attempt, bool probe)
    {
        var key = unchecked(seed * 0x9E3779B97F4A7C15UL ^ (ulong)start * 0xD6E8FEB86659FD93UL ^ ((ulong)attempt * 2 + (probe ? 1UL : 0UL)) * 0xA24BAED4963EE407UL);
        key ^= key >> 33;
        key = unchecked(key * 0xFF51AFD7ED558CCDUL);
        key ^= key >> 33;
        return new Random(unchecked((int)(key ^ (key >> 32))));
    }

    private static async Task ServeCoreAsync(HttpContext ctx, IQueryCollection q, long size, ulong seed, Group group, Record record, int inFlight)
    {
        // The faults (503, where a connection is cut, stalls) belong to the bytes asked for, not to the order of the requests: the same
        // schedule for every client, whatever the number of requests it makes before (a client that drops its one-byte probe must not
        // move every fault to another request). The key is the seed of the faults, the first byte asked and how many times that first
        // byte was asked for before; a one-byte probe has its own series.
        var (start, probe) = RequestedStart(ctx, size);
        var random = FaultRandom((ulong)Long(q, "fseed", (long)seed), start, group.NextAttempt(start, probe), probe);
        var age = group.Age();
        if (Double(q, "deny403after") is > 0 and var deny && age >= deny)
        {
            ctx.Response.StatusCode = 403;
            record.Status = 403;
            record.From = start;
            return;
        }

        var maxConn = (int)Long(q, "maxconn");
        if (maxConn > 0 && inFlight > maxConn)
        {
            ctx.Response.StatusCode = 429;
            ctx.Response.Headers.RetryAfter = Long(q, "retry", 1).ToString(CultureInfo.InvariantCulture);
            record.Status = 429;
            return;
        }
        if (random.NextDouble() < Double(q, "p503"))
        {
            ctx.Response.StatusCode = 503;
            if (Long(q, "retry") > 0)
                ctx.Response.Headers.RetryAfter = Long(q, "retry").ToString(CultureInfo.InvariantCulture);
            record.Status = 503;
            record.From = start; // the log shows which bytes were refused (to match the retry)
            return;
        }
        if (q["auth"].ToString() is { Length: > 0 } login)
        {
            var expected = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(login));
            if (ctx.Request.Headers.Authorization.ToString() != expected)
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"bench\"";
                record.Status = 401;
                return;
            }
        }
        if (Long(q, "redirect") is > 0 and var hops)
        {
            var rest = string.Join('&', q.Where(p => p.Key != "redirect").Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value.ToString())}")
                .Append($"redirect={hops - 1}"));
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers.Location = $"{ctx.Request.Path}?{rest}";
            record.Status = 302;
            return;
        }

        var rtt = Long(q, "rtt");
        if (rtt > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(rtt), ctx.RequestAborted);

        var changed = Double(q, "etagafter") is > 0 and var after && age >= after;
        var etag = $"\"b{seed:x}-{size:x}{(changed ? "-2" : "")}\"";
        var from = 0L;
        var to = size - 1;
        var supportsRanges = Long(q, "ranges", 1) != 0;
        if (supportsRanges)
            ctx.Response.Headers.AcceptRanges = "bytes";
        ctx.Response.Headers.ETag = etag;
        if (supportsRanges && RangeHeaderValue.TryParse(ctx.Request.Headers.Range.ToString(), out var range) && range.Ranges.Count == 1 &&
            (ctx.Request.Headers.IfRange.Count == 0 || ctx.Request.Headers.IfRange.ToString() == etag))
        {
            var item = range.Ranges.First();
            if (item.From is { } f)
            {
                from = f;
                to = Math.Min(item.To ?? size - 1, size - 1);
            }
            else if (item.To is { } suffix)
            {
                from = Math.Max(0, size - suffix);
            }
            if (from >= size || from > to)
            {
                ctx.Response.StatusCode = 416;
                ctx.Response.Headers.ContentRange = $"bytes */{size}";
                record.Status = 416;
                return;
            }
            record.From = from;
            record.To = to;
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{size}";
        }
        var length = to - from + 1;
        record.Status = ctx.Response.StatusCode;
        ctx.Response.ContentLength = length;
        ctx.Response.ContentType = "application/octet-stream";
        ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{ctx.Request.RouteValues["name"]}\"";
        if (HttpMethods.IsHead(ctx.Request.Method))
            return;
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        var connRate = Double(q, "conn");
        var totalRate = Double(q, "total");
        var ramp = Long(q, "ramp") / 1000.0;
        var connectionStart = ramp > 0 ? ConnectionStarts.GetOrAdd(ctx.Connection.Id, _ => Pacing.Now()) : 0;
        var clock = connRate > 0 ? new ConnectionClock(connRate, ramp, connectionStart) : null;
        // penalty=N: a server (or a CDN) that slows the whole client down when it has more than N requests open: the total is halved.
        var penalty = Long(q, "penalty");
        var cutMean = Long(q, "cutmean");
        var exactCut = Long(q, "cutat");
        var cutAt = exactCut > 0 ? exactCut : cutMean > 0 ? (long)(cutMean * (0.5 + random.NextDouble())) : -1;
        var stallAt = Long(q, "stallat");
        var stallP = Double(q, "stallp");
        var stallMs = Long(q, "stallms");
        var chunk = connRate > 0 || totalRate > 0 ? 16 * 1024 : 64 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(chunk);
        try
        {
            long sent = 0;
            while (sent < length)
            {
                if (stallAt > 0 && sent >= stallAt)
                    await Task.Delay(Timeout.Infinite, ctx.RequestAborted); // silent until the client gives up
                var n = (int)Math.Min(chunk, length - sent);
                if (stallAt > 0)
                    n = (int)Math.Min(n, stallAt - sent);
                if (exactCut > sent)
                    n = (int)Math.Min(n, exactCut - sent);
                var wait = Math.Max(clock?.Reserve(n) ?? 0, totalRate > 0 ? group.Reserve(n, penalty > 0 && group.InFlight > penalty ? totalRate / 2 : totalRate) : 0);
                if (wait > 0.0005)
                    await Task.Delay(TimeSpan.FromSeconds(wait), ctx.RequestAborted);
                if (stallP > 0 && stallMs > 0 && random.NextDouble() < stallP / Math.Max(1, length / chunk))
                    await Task.Delay((int)stallMs, ctx.RequestAborted);
                Content.Fill(buffer.AsSpan(0, n), from + sent, seed);
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, n), ctx.RequestAborted);
                if (record.FirstByteMs < 0)
                    record.FirstByteMs = Pacing.Now() * 1000;
                sent += n;
                record.Sent = sent;
                if (cutAt >= 0 && sent >= cutAt && sent < length)
                {
                    record.Cut = true;
                    ctx.Abort();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the client went away: the record keeps what was sent
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public IResult Sha(HttpContext ctx)
    {
        var size = Long(ctx.Request.Query, "size");
        var seed = (ulong)Long(ctx.Request.Query, "seed", 42);
        if (size <= 0)
            return Results.BadRequest();
        return Results.Text(_hashes.GetOrAdd((size, seed), key =>
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 20];
            for (long offset = 0; offset < key.Size; offset += buffer.Length)
            {
                var n = (int)Math.Min(buffer.Length, key.Size - offset);
                Content.Fill(buffer.AsSpan(0, n), offset, key.Seed);
                hash.AppendData(buffer, 0, n);
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }));
    }

    public IResult Log(HttpContext ctx) => Results.Json(GroupOf(ctx.Request.Query["group"]).Log.ToArray());

    public IResult Reset(HttpContext ctx)
    {
        GroupOf(ctx.Request.Query["group"]).Clear();
        return Results.Ok();
    }
}

/// <summary>The served bytes: a counter-based generator (splitmix64 over 8-byte blocks), so any offset costs the same.</summary>
internal static class Content
{
    private static ulong Mix(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    public static void Fill(Span<byte> destination, long offset, ulong seed)
    {
        Span<byte> block = stackalloc byte[8];
        var done = 0;
        while (done < destination.Length)
        {
            var position = offset + done;
            var index = (ulong)(position >> 3);
            var within = (int)(position & 7);
            if (within == 0 && destination.Length - done >= 8)
            {
                // aligned: whole blocks straight into the destination
                var whole = (destination.Length - done) >> 3;
                var target = MemoryMarshal.Cast<byte, ulong>(destination.Slice(done, whole * 8));
                for (var b = 0; b < whole; b++)
                    target[b] = Mix(seed ^ (index + (ulong)b) * 0xD6E8FEB86659FD93UL);
                done += whole * 8;
                continue;
            }
            BitConverter.TryWriteBytes(block, Mix(seed ^ index * 0xD6E8FEB86659FD93UL));
            var take = Math.Min(8 - within, destination.Length - done);
            block.Slice(within, take).CopyTo(destination.Slice(done, take));
            done += take;
        }
    }
}

/// <summary>--selftest: the pacing holds within 2 % and ranges and the hash agree, checked against the server itself.</summary>
internal static class SelfTest
{
    public static async Task<int> RunAsync(string baseUrl)
    {
        var failures = 0;
        using var client = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 64 }) { Timeout = Timeout.InfiniteTimeSpan };

        async Task<(long Bytes, double Seconds)> DownloadAsync(string path, string? range = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + path);
            if (range is not null)
                request.Headers.TryAddWithoutValidation("Range", range);
            var watch = Stopwatch.StartNew();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            await using var body = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[64 * 1024];
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer)) > 0)
                total += read;
            return (total, watch.Elapsed.TotalSeconds);
        }

        void Check(string what, bool ok, string detail)
        {
            if (!ok)
                failures++;
            Console.WriteLine($"{(ok ? "OK  " : "FAIL")} {what}: {detail}");
        }

        // Per-connection rate: 2 MB/s for 4 s, and 20 MB/s for 2 s.
        foreach (var (rate, seconds) in new[] { (2_000_000L, 4), (20_000_000L, 2) })
        {
            var (bytes, elapsed) = await DownloadAsync($"/f/a.bin?size={rate * seconds}&conn={rate}&group=rate{rate}");
            var delivered = bytes / elapsed;
            Check($"per-connection {rate / 1e6:0} MB/s", Math.Abs(delivered / rate - 1) <= 0.02, $"{delivered / 1e6:0.000} MB/s ({(delivered / rate - 1) * 100:+0.00;-0.00} %)");
        }

        // Total rate shared by 4 connections: 8 MB/s for 3 s.
        const long total = 8_000_000;
        var watch = Stopwatch.StartNew();
        var all = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => DownloadAsync($"/f/a.bin?size={total * 3 / 4}&total={total}&group=shared")));
        var sharedRate = all.Sum(a => a.Bytes) / watch.Elapsed.TotalSeconds;
        Check("total 8 MB/s over 4 connections", Math.Abs(sharedRate / total - 1) <= 0.02, $"{sharedRate / 1e6:0.000} MB/s ({(sharedRate / total - 1) * 100:+0.00;-0.00} %)");

        // The same bytes whatever the way they are asked for: the hash of the whole equals the hash of two halves served as ranges.
        var sha = await client.GetStringAsync($"{baseUrl}/sha?size=3000000&seed=7");
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var range in new[] { "bytes=0-1499999", "bytes=1500000-2999999" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/f/h.bin?size=3000000&seed=7");
            request.Headers.TryAddWithoutValidation("Range", range);
            using var response = await client.SendAsync(request);
            Check($"range {range}", response.StatusCode == HttpStatusCode.PartialContent, response.StatusCode.ToString());
            whole.AppendData(await response.Content.ReadAsByteArrayAsync());
        }
        Check("hash of the ranges equals /sha", Convert.ToHexStringLower(whole.GetHashAndReset()) == sha, sha[..16] + "…");

        // Limits: no Range support, a cap on connections, the log.
        using (var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/f/n.bin?size=1000&ranges=0"))
        {
            request.Headers.TryAddWithoutValidation("Range", "bytes=0-9");
            using var response = await client.SendAsync(request);
            Check("no ranges: 200 with the whole body", response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength == 1000, response.StatusCode.ToString());
        }
        var capped = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => client.GetAsync($"{baseUrl}/f/c.bin?size=2000000&conn=1000000&maxconn=4&group=cap")));
        Check("max 4 connections: the others get 429 with Retry-After", capped.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests) == 2 &&
            capped.Where(r => r.StatusCode == HttpStatusCode.TooManyRequests).All(r => r.Headers.RetryAfter is not null), string.Join(',', capped.Select(r => (int)r.StatusCode)));
        var log = await client.GetFromJsonAsync<Record[]>($"{baseUrl}/log?group=cap");
        Check("log has one record per request", log?.Length == 6, $"{log?.Length}");

        // A 503 says how long to wait when the address has `retry` (a long wait is what the app's "attempt N failed, retrying at" trial needs),
        // and says nothing when it has not.
        using (var with = await client.GetAsync($"{baseUrl}/f/r1.bin?size=1000&p503=1&retry=600&group=r503"))
        using (var without = await client.GetAsync($"{baseUrl}/f/r2.bin?size=1000&p503=1&group=r503b"))
            Check("503 carries Retry-After only with retry=",
                with.StatusCode == HttpStatusCode.ServiceUnavailable && with.Headers.RetryAfter?.Delta == TimeSpan.FromSeconds(600) &&
                without.StatusCode == HttpStatusCode.ServiceUnavailable && without.Headers.RetryAfter is null,
                $"{(int)with.StatusCode} {with.Headers.RetryAfter?.Delta}, {(int)without.StatusCode} {without.Headers.RetryAfter?.Delta}");

        // The faults without chance: the exact byte where an answer stops, and the change after a given time.
        async Task<(long Bytes, bool Ended)> ReadAsync(string path)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            long got = 0;
            try
            {
                using var response = await client.GetAsync(baseUrl + path, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                await using var body = await response.Content.ReadAsStreamAsync(limit.Token);
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await body.ReadAsync(buffer, limit.Token)) > 0)
                    got += read;
                return (got, true);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException)
            {
                return (got, false);
            }
        }
        var stalled = await ReadAsync("/f/s.bin?size=300000&stallat=100000&group=stall");
        Check("stallat: silent after that byte", stalled is { Bytes: 100000, Ended: false }, $"{stalled.Bytes} {stalled.Ended}");
        var cut = await ReadAsync("/f/s.bin?size=300000&cutat=100000&group=cutat");
        Check("cutat: closed early at most at that byte", cut is { Bytes: <= 100000, Ended: false }, $"{cut.Bytes} {cut.Ended}");

        const string late = "size=1000&deny403after=0.5&group=deny";
        const string moved = "size=1000&etagafter=0.5&group=etag";
        using var before = await client.GetAsync($"{baseUrl}/f/d.bin?{late}");
        using var firstTag = await client.GetAsync($"{baseUrl}/f/e.bin?{moved}");
        await Task.Delay(700);
        using var afterwards = await client.GetAsync($"{baseUrl}/f/d.bin?{late}");
        using var secondTag = await client.GetAsync($"{baseUrl}/f/e.bin?{moved}");
        Check("deny403after: 403 from then on", before.StatusCode == HttpStatusCode.OK && afterwards.StatusCode == HttpStatusCode.Forbidden,
            $"{(int)before.StatusCode}, {(int)afterwards.StatusCode}");
        Check("etagafter: another ETag from then on", firstTag.Headers.ETag?.Tag != secondTag.Headers.ETag?.Tag, $"{firstTag.Headers.ETag}, {secondTag.Headers.ETag}");

        // Faults follow the bytes asked for, not the order: the same ranges asked in the opposite order, and with a one-byte probe
        // in front, get the same answers (a 503 or not, a cut at the same place).
        var starts = Enumerable.Range(1, 24).Select(i => i * 7000L).ToList();
        async Task<Dictionary<long, string>> AskAsync(string group, IEnumerable<long> order, bool withProbe)
        {
            var result = new Dictionary<long, string>();
            var query = $"size=1000000&p503=0.5&cutmean=20000&fseed=3&group={group}";
            if (withProbe)
                using (var probeRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/f/o.bin?{query}"))
                {
                    probeRequest.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
                    using var probeResponse = await client.SendAsync(probeRequest);
                }
            foreach (var start in order)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/f/o.bin?{query}");
                request.Headers.TryAddWithoutValidation("Range", $"bytes={start}-{start + 39999}");
                using var response = await client.SendAsync(request);
                var cut = false;
                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    try { await response.Content.ReadAsByteArrayAsync(); } catch (HttpRequestException) { cut = true; } catch (IOException) { cut = true; }
                }
                result[start] = $"{(int)response.StatusCode}{(cut ? " cut" : "")}";
            }
            return result;
        }
        var forward = await AskAsync("order-a", starts, withProbe: false);
        var backward = await AskAsync("order-b", Enumerable.Reverse(starts), withProbe: true);
        var differing = starts.Count(s => forward[s] != backward[s]);
        Check("faults follow the bytes asked for, not the order (or a probe in front)", differing == 0 && forward.Values.Distinct().Count() > 1,
            $"{differing} of {starts.Count} differ; {forward.Values.Count(v => v == "503")} refused");

        // Simulated slow start: a new connection starts at 10 % of its limit and reaches it in about 300 ms, so the same bytes take longer.
        async Task<double> TimeAsync(string query)
        {
            using var fresh = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.Zero });
            var clock = Stopwatch.StartNew();
            await fresh.GetByteArrayAsync($"{baseUrl}/f/r.bin?size=400000&conn=1000000&{query}");
            return clock.Elapsed.TotalSeconds;
        }
        var plain = await TimeAsync("group=ramp-a");
        var ramped = await TimeAsync("ramp=300&group=ramp-b");
        Check("ramp: a new connection is slower at first (400 kB at 1 MB/s: 0.40 s plain, about 0.53 s with a 300 ms ramp)", ramped > plain + 0.08, $"plain {plain:N2} s, ramp {ramped:N2} s");

        // Penalty: more than N requests open at once halve the total rate.
        async Task<double> ParallelAsync(string query, int count)
        {
            var clock = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, count).Select(_ => client.GetByteArrayAsync($"{baseUrl}/f/p.bin?size=1000000&conn=2000000&total=6000000&{query}")));
            return clock.Elapsed.TotalSeconds;
        }
        var unpenalized = await ParallelAsync("penalty=8&group=pen-a", 6);
        var penalized = await ParallelAsync("penalty=4&group=pen-b", 6);
        Check("penalty: 6 requests above a limit of 4 take about twice as long as under a limit of 8", penalized > unpenalized * 1.5, $"{unpenalized:N2} s against {penalized:N2} s");
        return failures;
    }
}
