using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using FluentFTP;
using FluentFTP.Exceptions;
using FluentFTP.Proxy.AsyncProxy;
using Baton.Core.Security;
using Baton.Core.Resources;
using System.Globalization;

namespace Baton.Core.Net;

/// <summary>
/// How bytes of one file are fetched. The download engine only asks what the file is (<see cref="ProbeAsync"/>)
/// and for a stream from an offset (<see cref="OpenAsync"/>), so segmentation, resume and fallback work the same
/// for HTTP and FTP.
/// </summary>
public interface ITransport : IDisposable
{
    Task<ProbeResult> ProbeAsync(CancellationToken ct);

    /// <summary>A stream starting at <paramref name="offset"/>; it may run past <paramref name="end"/> (inclusive, -1 = open).</summary>
    Task<Stream> OpenAsync(DownloadRecord record, long offset, long end, CancellationToken ct);

    /// <summary>True when <see cref="OpenProbeAsync"/> can keep the answer open as the first data request (HTTP, not a form).</summary>
    bool OpensProbe => false;

    /// <summary>
    /// Like <see cref="ProbeAsync"/>, but when the answer is the start of the file the transport keeps its body unread for the next
    /// <see cref="OpenAsync"/> from offset 0 (at most <paramref name="holdLimit"/>), so the first data needs no second request.
    /// </summary>
    Task<ProbeResult> OpenProbeAsync(TimeSpan holdLimit, CancellationToken ct) => ProbeAsync(ct);

    /// <summary>Closes an answer kept by <see cref="OpenProbeAsync"/> that nobody took.</summary>
    void DiscardProbe() { }
}

/// <summary>
/// HTTP and HTTPS with byte ranges, guarded by If-Range. A download started by a form (POST) is sent once per
/// attempt: the probe's response is the download itself, so the form is not submitted twice, and it is fetched as
/// one stream because servers do not answer ranges of a POST.
/// </summary>
public sealed class HttpTransport(HttpClient http, bool ownsClient, string url, RequestContext? context, TimeSpan timeout) : ITransport
{
    /// <summary>True when the transport has a client of its own (cookies, a login, or an agent's request that must not use saved logins).</summary>
    public bool OwnsClient => ownsClient;

    private HttpResponseMessage? _pending; // a POST response kept from the probe for the first OpenAsync
    private HeldProbe? _held;                // the body of an open probe, waiting for the first OpenAsync from offset 0

    public bool OpensProbe => context is not { IsPost: true };

    /// <summary>
    /// Asks for <c>bytes=0-</c> and keeps the answer open only when it is the whole file from its first byte (a 206 whose Content-Range
    /// is complete and consistent, or a 200 from a server that does not advertise ranges). Anything else (an unusual or unreadable
    /// Content-Range, a 200 from a server that does support ranges, a shorter 206) closes the body and asks as the plain probe does
    /// (<c>bytes=0-0</c>), so those servers are treated exactly as before. The address checks are the ones of every request:
    /// each redirect is checked before it is requested, and the body only exists on the final answer.
    /// </summary>
    public async Task<ProbeResult> OpenProbeAsync(TimeSpan holdLimit, CancellationToken ct)
    {
        DiscardProbe();
        if (!OpensProbe || holdLimit <= TimeSpan.Zero)
            return await ProbeAsync(ct);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        context.ApplyTo(request);
        request.Headers.Range = new RangeHeaderValue(0, null);
        HttpResponseMessage? response = await HttpErrors.SendAsync(http, request, timeout, ct);
        try
        {
            if (!response.IsSuccessStatusCode || KeepsBody(response))
            {
                // An error status throws here; an empty file ("Content-Range: bytes */0") ends here too, with no body.
                var probe = HttpProbe.Read(response, url);
                if (response.IsSuccessStatusCode)
                {
                    Hold(response, holdLimit);
                    response = null; // the transport owns it now
                }
                return probe;
            }
        }
        finally
        {
            response?.Dispose();
        }
        return await HttpProbe.ProbeAsync(http, url, ct, context, timeout);
    }

    private static bool KeepsBody(HttpResponseMessage response) => response.StatusCode switch
    {
        HttpStatusCode.OK => !response.Headers.AcceptRanges.Contains("bytes", StringComparer.OrdinalIgnoreCase),
        HttpStatusCode.PartialContent => response.Content.Headers.ContentRange is { From: 0, To: { } to, Length: { } length } range
                                         && range.Unit == "bytes" && to == length - 1,
        _ => false,
    };

    private sealed class HeldProbe(HttpResponseMessage response)
    {
        public HttpResponseMessage Response => response;
        public Timer? Timer { get; set; }

        public void Close()
        {
            Timer?.Dispose();
            response.Dispose();
        }
    }

    private void Hold(HttpResponseMessage response, TimeSpan limit)
    {
        var held = new HeldProbe(response);
        held.Timer = new Timer(_ => Expire(held), null, limit, System.Threading.Timeout.InfiniteTimeSpan);
        Interlocked.Exchange(ref _held, held)?.Close();
    }

    /// <summary>The time limit passed before anyone took the body: it is closed, unless the owner took it at that very moment.</summary>
    private void Expire(HeldProbe held)
    {
        if (Interlocked.CompareExchange(ref _held, null, held) == held)
            held.Close();
    }

    /// <summary>Whoever takes the body (the first OpenAsync, the time limit, DiscardProbe) takes it alone: the others find nothing.</summary>
    private HttpResponseMessage? TakeProbe()
    {
        var held = Interlocked.Exchange(ref _held, null);
        held?.Timer?.Dispose();
        return held?.Response;
    }

    public void DiscardProbe() => Interlocked.Exchange(ref _held, null)?.Close();

    public async Task<ProbeResult> ProbeAsync(CancellationToken ct)
    {
        if (context is not { IsPost: true })
            return await HttpProbe.ProbeAsync(http, url, ct, context, timeout);

        Interlocked.Exchange(ref _pending, null)?.Dispose();
        var response = await HttpErrors.SendAsync(http, CreatePost(), timeout, ct);
        if (!response.IsSuccessStatusCode)
        {
            using (response)
                throw HttpErrors.FromResponse(response);
        }
        _pending = response;
        var finalUri = response.RequestMessage?.RequestUri ?? new Uri(url);
        return new ProbeResult(response.Content.Headers.ContentLength, false, null, response.Content.Headers.LastModified?.ToString("R"),
            FileNames.FromResponse(response.Content.Headers.ContentDisposition, finalUri), response.Content.Headers.ContentType?.MediaType);
    }

    public async Task<Stream> OpenAsync(DownloadRecord record, long offset, long end, CancellationToken ct)
    {
        if (context is { IsPost: true })
        {
            var response = Interlocked.Exchange(ref _pending, null) ?? await HttpErrors.SendAsync(http, CreatePost(), timeout, ct);
            if (!response.IsSuccessStatusCode)
            {
                using (response)
                    throw HttpErrors.FromResponse(response);
            }
            return new OwnedStream(await response.Content.ReadAsStreamAsync(ct), response);
        }

        // The answer to the open probe is the start of the file: the first range reads it instead of asking again.
        if (offset == 0 && TakeProbe() is { } kept)
        {
            try
            {
                Validate(kept, record, 0);
                return new OwnedStream(await kept.Content.ReadAsStreamAsync(ct), kept);
            }
            catch
            {
                kept.Dispose();
                throw;
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        context.ApplyTo(request);
        if (record.SupportsRanges)
        {
            request.Headers.Range = new RangeHeaderValue(offset, end >= 0 ? end : null);
            if (record.ETag is not null)
                request.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue(record.ETag));
            else if (record.LastModified is not null && DateTimeOffset.TryParse(record.LastModified, out var date))
                request.Headers.IfRange = new RangeConditionHeaderValue(date);
        }

        var get = await HttpErrors.SendAsync(http, request, timeout, ct);
        try
        {
            Validate(get, record, offset);
            return new OwnedStream(await get.Content.ReadAsStreamAsync(ct), get);
        }
        catch
        {
            get.Dispose();
            throw;
        }
    }

    private HttpRequestMessage CreatePost()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = FormBody.Create(context!.Body, context.BodyType) };
        context.ApplyTo(request);
        return request;
    }

    private static void Validate(HttpResponseMessage response, DownloadRecord record, long offset)
    {
        var page = DownloadJob.IsPage(response.Content.Headers.ContentType?.MediaType);
        if (record.SupportsRanges)
        {
            if (response.StatusCode == HttpStatusCode.OK)
                throw new ResourceChangedException(Strings.ErrorWholeFile) { Page = page };
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                throw new ResourceChangedException(Strings.ErrorRangeGone); // its error body is often a page: not a sign of anything
            if (!response.IsSuccessStatusCode)
                throw HttpErrors.FromResponse(response);
            var range = response.Content.Headers.ContentRange;
            if (range?.From != offset || (range.Length is { } length && length != record.TotalSize))
                throw new ResourceChangedException(Strings.ErrorRangeDiffers) { Page = page };
        }
        else if (!response.IsSuccessStatusCode)
        {
            throw HttpErrors.FromResponse(response);
        }
        else if (page && record.ContentType is not null && !DownloadJob.IsPage(record.ContentType))
        {
            throw new DownloadFailedException(Strings.ErrorFileChangedKept);
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _pending, null)?.Dispose();
        DiscardProbe();
        if (ownsClient)
            http.Dispose();
    }
}

/// <summary>The fields of a submitted form, sent again the way the form encoded them.</summary>
public static class FormBody
{
    public const string UrlEncoded = "application/x-www-form-urlencoded";
    public const string Multipart = "multipart/form-data";

    /// <summary>
    /// <paramref name="fields"/> is always URL-encoded (that is how the extension passes them); a multipart form gets a
    /// multipart body with the same fields, as text parts (forms that upload files are left to the browser).
    /// </summary>
    public static HttpContent Create(string? fields, string? type)
    {
        fields ??= "";
        if (type != Multipart)
            return new StringContent(fields, null, UrlEncoded);
        var content = new MultipartFormDataContent();
        foreach (var (name, value) in Parse(fields))
            content.Add(new StringContent(value), name);
        return content;
    }

    public static List<(string Name, string Value)> Parse(string fields) =>
        fields.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair =>
            {
                var at = pair.IndexOf('=');
                var name = at < 0 ? pair : pair[..at];
                var value = at < 0 ? "" : pair[(at + 1)..];
                return (Decode(name), Decode(value));
            })
            .ToList();

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
}

public enum FtpSecurity
{
    /// <summary>ftp:// — no encryption.</summary>
    None,

    /// <summary>ftpes:// — plain connection upgraded with AUTH TLS (explicit FTPS), port 21.</summary>
    Explicit,

    /// <summary>ftps:// — TLS from the first byte (implicit FTPS), port 990.</summary>
    Implicit,
}

/// <summary>FTP and FTPS: SIZE and MDTM to identify the file, REST to resume and to fetch segments in parallel.</summary>
public sealed class FtpTransport : ITransport
{
    private readonly Uri _url;
    private readonly string _path;
    private readonly NetworkCredential _login;
    private readonly AppSettings _settings;
    private readonly CertificateTrust _trust;
    private readonly ProxyResolver? _proxy;
    private readonly bool _publicOnly;
    private readonly Func<IPAddress, bool> _isBlocked;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private bool _certificateRejected;
    private bool _addressBlocked;

    /// <param name="publicOnly">
    /// The address was asked for by an agent (the local API): the control connection only goes to a public address that
    /// this transport resolved itself (so a DNS answer that changes after the check cannot lead it to a private one), and
    /// the data connection always goes to the same address as the control connection, never to the one a server names.
    /// </param>
    /// <param name="isBlocked">The addresses refused when <paramref name="publicOnly"/> is set (tests only; private by default).</param>
    /// <param name="resolve">Name resolution (tests only).</param>
    public FtpTransport(Uri url, NetworkCredential login, AppSettings settings, CertificateTrust trust, ProxyResolver? proxy,
        bool publicOnly = false, Func<IPAddress, bool>? isBlocked = null, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        _publicOnly = publicOnly;
        _isBlocked = isBlocked ?? UrlGuard.IsPrivate;
        _resolve = resolve ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
        _url = url;
        _path = Uri.UnescapeDataString(url.AbsolutePath);
        _login = login;
        _settings = settings;
        _trust = trust;
        _proxy = proxy;
    }

    public static bool IsFtp(Uri url) => url.Scheme is "ftp" or "ftps" or "ftpes";

    public static FtpSecurity SecurityOf(Uri url) => url.Scheme switch
    {
        "ftps" => FtpSecurity.Implicit,
        "ftpes" => FtpSecurity.Explicit,
        _ => FtpSecurity.None,
    };

    public static int PortOf(Uri url) => url.IsDefaultPort || url.Port <= 0 ? (SecurityOf(url) == FtpSecurity.Implicit ? 990 : 21) : url.Port;

    public async Task<ProbeResult> ProbeAsync(CancellationToken ct)
    {
        using var client = await ConnectAsync(ct);
        try
        {
            var size = await client.GetFileSize(_path, -1, ct);
            if (size < 0 && !await client.FileExists(_path, ct))
                throw new DownloadFailedException(Strings.ErrorFtpMissing);
            DateTime? modified = null;
            if (client.HasFeature(FtpCapability.MDTM))
            {
                var time = await client.GetModifiedTime(_path, ct);
                if (time != DateTime.MinValue)
                    modified = DateTime.SpecifyKind(time, DateTimeKind.Utc);
            }
            var resumable = size >= 0 && client.HasFeature(FtpCapability.REST);
            return new ProbeResult(size >= 0 ? size : null, resumable, null, modified?.ToString("R"), FileNames.Sanitize(FileNames.FromUrl(_url)));
        }
        catch (Exception ex) when (Translate(ex) is { } translated)
        {
            throw translated;
        }
        finally
        {
            await QuietDisconnectAsync(client);
        }
    }

    public async Task<Stream> OpenAsync(DownloadRecord record, long offset, long end, CancellationToken ct)
    {
        var client = await ConnectAsync(ct);
        try
        {
            var stream = await client.OpenRead(_path, FtpDataType.Binary, offset, false, ct);
            return new OwnedStream(stream, client);
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (Translate(ex) is { } translated)
                throw translated;
            throw;
        }
    }

    private async Task<AsyncFtpClient> ConnectAsync(CancellationToken ct)
    {
        var port = PortOf(_url);
        var timeout = (int)TimeSpan.FromSeconds(Math.Clamp(_settings.TimeoutSeconds, 5, 600)).TotalMilliseconds;
        var config = new FtpConfig
        {
            EncryptionMode = SecurityOf(_url) switch
            {
                FtpSecurity.Implicit => FtpEncryptionMode.Implicit,
                FtpSecurity.Explicit => FtpEncryptionMode.Explicit,
                _ => FtpEncryptionMode.None,
            },
            // PASVEX is EPSV for servers without EPSV: the data connection goes to the control connection's address.
            DataConnectionType = _publicOnly ? FtpDataConnectionType.PASVEX : _settings.FtpActiveMode ? FtpDataConnectionType.AutoActive : FtpDataConnectionType.AutoPassive,
            ConnectTimeout = timeout,
            ReadTimeout = timeout,
            DataConnectionConnectTimeout = timeout,
            DataConnectionReadTimeout = timeout,
            RetryAttempts = 1,
            ValidateAnyCertificate = false,
            LogPassword = false,
            LogUserName = false,
            LogToConsole = false,
            SocketKeepAlive = true,
        };

        var viaProxy = _proxy?.Resolve(_url) is { } p && p.Scheme is "socks5" or "http";
        var pinned = _publicOnly && !viaProxy ? await ResolvePublicAsync(ct) : null;
        var encrypted = SecurityOf(_url) != FtpSecurity.None;
        // Without TLS the connection goes to the checked address itself; with TLS the certificate must match the name, so
        // the name is kept and the remote address is checked before the login (during the handshake) and after it.
        var client = CreateClient(port, config, encrypted ? null : pinned);
        client.ValidateCertificate += (_, e) =>
        {
            if (_publicOnly && !viaProxy && client.SocketRemoteEndPoint is IPEndPoint remote && _isBlocked(remote.Address))
            {
                e.Accept = false;
                _addressBlocked = true;
                return;
            }
            var accepted = _trust.Validate(_url.Host, port, e.Certificate, e.PolicyErrors);
            _certificateRejected |= !accepted;
            e.Accept = accepted;
        };
        try
        {
            await client.Connect(ct);
            if (_publicOnly && !viaProxy && client.SocketRemoteEndPoint is IPEndPoint connected && _isBlocked(connected.Address))
                throw new DownloadFailedException(Strings.MediaErrorPrivate);
            return client;
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (Translate(ex) is { } translated)
                throw translated;
            throw;
        }
    }

    /// <summary>A SOCKS5 or HTTP (CONNECT) proxy carries FTP; other proxy kinds cannot, and the connection is direct.</summary>
    private async Task<IPAddress> ResolvePublicAsync(CancellationToken ct)
    {
        var host = _url.IdnHost.Trim('[', ']');
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await _resolve(host, ct);
        var allowed = addresses.FirstOrDefault(a => !_isBlocked(a));
        return allowed ?? throw new DownloadFailedException(Strings.MediaErrorPrivate);
    }

    private AsyncFtpClient CreateClient(int port, FtpConfig config, IPAddress? pinned = null)
    {
        if (_proxy?.Resolve(_url) is { } proxy && proxy.Scheme is "socks5" or "http")
        {
            var profile = new FtpProxyProfile
            {
                FtpHost = _url.Host,
                FtpPort = port,
                FtpCredentials = _login,
                ProxyHost = proxy.Host,
                ProxyPort = proxy.Port,
                ProxyCredentials = _proxy.Credentials?.GetCredential(proxy, "Basic"),
            };
            AsyncFtpClientProxy client = proxy.Scheme == "socks5" ? new AsyncFtpClientSocks5Proxy(profile) : new AsyncFtpClientHttp11Proxy(profile);
            client.Config = config;
            return client;
        }
        return new AsyncFtpClient(pinned?.ToString() ?? _url.Host, _login, port, config);
    }

    /// <summary>Turns FTP replies into what the engine understands: busy (like HTTP 429), login, missing file, certificate.</summary>
    private Exception? Translate(Exception ex)
    {
        if (ex is OperationCanceledException or DownloadFailedException or AuthenticationRequiredException or ServerBusyException)
            return null;
        if (_addressBlocked)
            return new DownloadFailedException(Strings.MediaErrorPrivate, ex);
        if (_certificateRejected || ex is AuthenticationException && ex.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase))
            return new UntrustedCertificateException(_url.Host, ex);
        var code = ex switch
        {
            FtpCommandException command => command.CompletionCode,
            _ when ex.Message.Length >= 3 && char.IsDigit(ex.Message[0]) => ex.Message[..3],
            _ => null,
        };
        return code switch
        {
            "421" => new ServerBusyException(string.Format(CultureInfo.CurrentCulture, Strings.ErrorFtpRefusedConnection, ex.Message), ex),
            "530" => new AuthenticationRequiredException(_url, false, "FTP", _url.Host, "530"),
            "550" or "553" => new DownloadFailedException(string.Format(CultureInfo.CurrentCulture, Strings.ErrorFtpRefusedFile, ex.Message), ex),
            ['4', _, _] => new IOException(string.Format(CultureInfo.CurrentCulture, Strings.ErrorFtpTemporary, ex.Message), ex),
            ['5', _, _] => new DownloadFailedException(string.Format(CultureInfo.CurrentCulture, Strings.ErrorFtp, ex.Message), ex),
            _ when ex is FtpException => new IOException(ex.Message, ex),
            _ => null,
        };
    }

    private static async Task QuietDisconnectAsync(AsyncFtpClient client)
    {
        try
        {
            if (client.IsConnected)
                await client.Disconnect(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or FtpException or TimeoutException or ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
    }
}

/// <summary>A stream that releases what produced it (the HTTP response, the FTP connection) when it is disposed.</summary>
internal sealed class OwnedStream(Stream inner, IDisposable owner) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.ReadAsync(buffer, offset, count, cancellationToken);

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                // Closing an FTP data stream before its end makes the server answer 426: that is expected here.
                inner.Dispose();
            }
            catch (Exception ex) when (ex is IOException or FtpException or TimeoutException or ObjectDisposedException)
            {
            }
            owner.Dispose();
        }
        base.Dispose(disposing);
    }
}
