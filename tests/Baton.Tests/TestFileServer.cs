using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Baton.Tests;

public sealed class ServedFile
{
    public required byte[] Content { get; set; }
    public bool SupportsRanges { get; set; } = true;
    public string? ETag { get; set; } = "\"v1\"";
    public bool SendContentLength { get; set; } = true;
    public string? ContentDisposition { get; set; }
    public string ContentType { get; set; } = "application/octet-stream";
    public DateTimeOffset? LastModified { get; set; }

    /// <summary>Bytes per second for a request starting at the given offset; 0 = unthrottled.</summary>
    public Func<long, int> Throttle { get; set; } = _ => 0;

    /// <summary>The first <see cref="FailRequests"/> responses are aborted after this many bytes.</summary>
    public int FailAfterBytes { get; set; }

    /// <summary>Every response stops sending after this many bytes (a multiple of 16 KiB) and stays silent until the client closes it; 0 = never.</summary>
    public int StallAfterBytes { get; set; }
    public int FailRequests { get; set; }

    /// <summary>
    /// Called before a response is aborted (range start, bytes sent so far): the abort waits for it. A test that needs the client to have
    /// READ what was sent (an abort throws away what the client has not read yet) waits on the client's own progress here, not on time.
    /// </summary>
    public Func<long, long, Task>? BeforeCut { get; set; }
    internal int Failed;

    /// <summary>The first N requests are refused with 429 Too Many Requests.</summary>
    public int RejectRequests { get; set; }

    /// <summary>The status of the refused requests (429 unless a test needs another one, e.g. 503).</summary>
    public int RejectStatus { get; set; } = 429;

    /// <summary>Sent as the Retry-After header of the refused requests, as is (a hostile server may send anything).</summary>
    public string? RetryAfter { get; set; }
    internal int Rejected;

    /// <summary>The refusals start after this many requests were served (1: the probe passes, the first data request is refused).</summary>
    public int AllowFirstRequests { get; set; }
    internal int Seen;

    /// <summary>Requests beyond this many simultaneous ones get 429; 0 = no cap.</summary>
    public int MaxConcurrent { get; set; }
    internal int InFlight;

    /// <summary>Requests this returns false for are refused with 403, like a site that wants its session cookie.</summary>
    public Func<HttpRequest, bool>? Authorize { get; set; }

    /// <summary>Requires HTTP Basic authentication with this login (401 otherwise).</summary>
    public (string User, string Password)? BasicLogin { get; set; }

    /// <summary>Requires HTTP Digest authentication (MD5, qop=auth) with this login.</summary>
    public (string User, string Password)? DigestLogin { get; set; }

    /// <summary>Answers 302 to this address instead of serving the file.</summary>
    public string? RedirectTo { get; set; }

    /// <summary>
    /// Served only to a POST whose form this accepts (like a download behind a form); 405 to a GET, 400 to a wrong form.
    /// </summary>
    public Func<IFormCollection, bool>? RequireForm { get; set; }

    /// <summary>Sent as the Content-Encoding of every answer, as is (the bytes are not encoded: they stand for an encoded file).</summary>
    public string? ContentEncoding { get; set; }

    /// <summary>Sent as the Content-Range of the answers to open-ended requests (<c>bytes=N-</c>), as is; other ranges are answered truthfully.</summary>
    public string? OpenRangeContentRange { get; set; }

    /// <summary>Called with the number of the request (1 for the first) before it is answered.</summary>
    public Action<int>? OnRequest { get; set; }
    internal int Count;

    /// <summary>Answers being written right now (an answer ends when its body is sent or the client closes the connection).</summary>
    public int ActiveResponses => Volatile.Read(ref _active);
    internal int _active;

    public string Sha256 => Convert.ToHexString(SHA256.HashData(Content));
}

public sealed record LoggedRequest(string Path, long? From, long? To, bool HasIfRange, string Host = "", string Cookie = "", string Authorization = "",
    string Method = "GET", string Referer = "", DateTime At = default);

/// <summary>Local HTTP server with single-range, If-Range, throttling and fault injection.</summary>
public sealed class TestFileServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, ServedFile> _files = new();

    private TestFileServer(WebApplication app) => _app = app;

    public string BaseUrl { get; private set; } = "";
    public ConcurrentQueue<LoggedRequest> Requests { get; } = new();

    public static async Task<TestFileServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var server = new TestFileServer(app);
        app.MapGet("/files/{name}", server.HandleAsync);
        app.MapPost("/files/{name}", server.HandleAsync);
        await app.StartAsync();
        server.BaseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return server;
    }

    public string Add(string name, ServedFile file)
    {
        _files[name] = file;
        return $"{BaseUrl}/files/{name}";
    }

    /// <summary>The same file under a made-up host name that only the test proxies can reach.</summary>
    public string UrlVia(string name, string host) => $"http://{host}:{new Uri(BaseUrl).Port}/files/{name}";

    public static byte[] RandomBytes(int length, int seed = 42)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private async Task HandleAsync(HttpContext ctx, string name)
    {
        if (!_files.TryGetValue(name, out var file))
        {
            ctx.Response.StatusCode = 404;
            return;
        }

        RangeItemHeaderValue? requested = null;
        if (RangeHeaderValue.TryParse(ctx.Request.Headers.Range.ToString(), out var range) && range.Ranges.Count == 1)
            requested = range.Ranges.First();
        Requests.Enqueue(new LoggedRequest(name, requested?.From, requested?.To, !string.IsNullOrEmpty(ctx.Request.Headers.IfRange.ToString()),
            ctx.Request.Host.Host, ctx.Request.Headers.Cookie.ToString(), ctx.Request.Headers.Authorization.ToString(),
            ctx.Request.Method, ctx.Request.Headers.Referer.ToString(), DateTime.UtcNow));
        file.OnRequest?.Invoke(Interlocked.Increment(ref file.Count));

        if (file.RequireForm is { } accepts)
        {
            if (!HttpMethods.IsPost(ctx.Request.Method))
            {
                ctx.Response.StatusCode = 405;
                return;
            }
            if (!ctx.Request.HasFormContentType || !accepts(await ctx.Request.ReadFormAsync()))
            {
                ctx.Response.StatusCode = 400;
                return;
            }
        }
        else if (HttpMethods.IsPost(ctx.Request.Method))
        {
            ctx.Response.StatusCode = 405;
            return;
        }

        if (file.RedirectTo is { } target)
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers.Location = target;
            return;
        }
        if (file.BasicLogin is { } basic)
        {
            var expected = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{basic.User}:{basic.Password}"));
            if (ctx.Request.Headers.Authorization.ToString() != expected)
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"Test files\"";
                return;
            }
        }
        if (file.DigestLogin is { } digest && !DigestAuthorized(ctx.Request, digest.User, digest.Password))
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.Headers.WWWAuthenticate = $"Digest realm=\"{DigestRealm}\", nonce=\"{Guid.NewGuid():N}\", qop=\"auth\", algorithm=MD5";
            return;
        }

        if (file.Authorize is { } authorize && !authorize(ctx.Request))
        {
            ctx.Response.StatusCode = 403;
            return;
        }

        if (file.RejectRequests > 0 && Interlocked.Increment(ref file.Seen) > file.AllowFirstRequests
            && Interlocked.Increment(ref file.Rejected) <= file.RejectRequests)
        {
            ctx.Response.StatusCode = file.RejectStatus;
            if (file.RetryAfter is not null)
                ctx.Response.Headers["Retry-After"] = file.RetryAfter;
            return;
        }

        try
        {
            if (file.MaxConcurrent > 0 && Interlocked.Increment(ref file.InFlight) > file.MaxConcurrent)
            {
                ctx.Response.StatusCode = 429;
                return;
            }
            Interlocked.Increment(ref file._active);
            try
            {
                await SendBodyAsync(ctx, file);
            }
            finally
            {
                Interlocked.Decrement(ref file._active);
            }
        }
        finally
        {
            if (file.MaxConcurrent > 0)
                Interlocked.Decrement(ref file.InFlight);
        }
    }

    private const string DigestRealm = "Digest files";

    /// <summary>RFC 7616 digest check (MD5, qop=auth): response = MD5(HA1:nonce:nc:cnonce:qop:HA2).</summary>
    private static bool DigestAuthorized(HttpRequest request, string user, string password)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase))
            return false;
        var fields = System.Text.RegularExpressions.Regex.Matches(header[7..], @"(\w+)=(?:""([^""]*)""|([^,\s]*))")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value, StringComparer.OrdinalIgnoreCase);
        static string Md5(string text) => Convert.ToHexStringLower(MD5.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        if (!fields.TryGetValue("username", out var name) || name != user || !fields.TryGetValue("response", out var response))
            return false;
        var ha1 = Md5($"{user}:{DigestRealm}:{password}");
        var ha2 = Md5($"{request.Method}:{fields.GetValueOrDefault("uri")}");
        var expected = Md5($"{ha1}:{fields.GetValueOrDefault("nonce")}:{fields.GetValueOrDefault("nc")}:{fields.GetValueOrDefault("cnonce")}:{fields.GetValueOrDefault("qop")}:{ha2}");
        return expected == response;
    }

    private static async Task SendBodyAsync(HttpContext ctx, ServedFile file)
    {
        var content = file.Content;
        var length = content.LongLength;
        long from = 0, to = length - 1;
        var partial = false;
        var ifRange = ctx.Request.Headers.IfRange.ToString();
        var ifRangeOk = string.IsNullOrEmpty(ifRange) || ifRange == file.ETag
                        || (file.LastModified is { } lm && ifRange == lm.ToString("R"));
        RangeItemHeaderValue? requested = null;
        if (RangeHeaderValue.TryParse(ctx.Request.Headers.Range.ToString(), out var range) && range.Ranges.Count == 1)
            requested = range.Ranges.First();

        if (file.SupportsRanges && requested is not null && ifRangeOk)
        {
            from = requested.From ?? 0;
            to = Math.Min(requested.To ?? length - 1, length - 1);
            if (from >= length)
            {
                ctx.Response.StatusCode = 416;
                ctx.Response.Headers.ContentRange = $"bytes */{length}";
                return;
            }
            partial = true;
        }

        if (file.ETag is not null)
            ctx.Response.Headers.ETag = file.ETag;
        if (file.SupportsRanges)
            ctx.Response.Headers.AcceptRanges = "bytes";
        if (file.ContentDisposition is not null)
            ctx.Response.Headers.ContentDisposition = file.ContentDisposition;
        ctx.Response.ContentType = file.ContentType;
        if (file.LastModified is { } modified)
            ctx.Response.Headers.LastModified = modified.ToString("R");
        ctx.Response.StatusCode = partial ? 206 : 200;
        if (file.ContentEncoding is not null)
            ctx.Response.Headers.ContentEncoding = file.ContentEncoding;
        if (partial)
            ctx.Response.Headers.ContentRange = file.OpenRangeContentRange is { } fake && requested?.To is null
                ? fake
                : $"bytes {from}-{to}/{length}";
        if (file.SendContentLength)
            ctx.Response.ContentLength = to - from + 1;

        var fail = file.FailRequests > 0 && Interlocked.Increment(ref file.Failed) <= file.FailRequests;
        var bps = file.Throttle(from);
        const int chunk = 16 * 1024;
        long sent = 0;
        for (var pos = from; pos <= to; pos += chunk)
        {
            var count = (int)Math.Min(chunk, to - pos + 1);
            if (file.StallAfterBytes > 0 && sent >= file.StallAfterBytes)
            {
                try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); } catch (OperationCanceledException) { }
                return;
            }
            if (fail && sent + count > file.FailAfterBytes)
            {
                await ctx.Response.Body.FlushAsync();
                if (file.BeforeCut is { } gate)
                    await gate(from, sent);
                await Task.Delay(50); // the reset of an abort throws away what the client has not read yet: let it read what was sent
                ctx.Abort();
                return;
            }
            try
            {
                await ctx.Response.Body.WriteAsync(content.AsMemory((int)pos, count), ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
            catch (Exception) when (ctx.RequestAborted.IsCancellationRequested)
            {
                return; // client closed the connection (e.g. range stolen or paused)
            }
            sent += count;
            if (bps > 0)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds((double)count / bps), ctx.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
