using System.Net;
using System.Security.Cryptography;
using Baton.Core;
using Baton.Core.Duplicates;
using Baton.Core.Net;

namespace Baton.Tests;

/// <summary>
/// O4, immediate start: the first request of a new download asks for the whole file and its answer is the first data, so no
/// one-byte probe comes first. The answer stays unread while the checks run, and is always closed: after a failed check, a time limit,
/// a cancellation, or when another connection takes the tail of the first range.
/// </summary>
public sealed class ImmediateStartTests : IAsyncLifetime
{
    private TestFileServer _server = null!;
    private readonly HttpClient _http = DownloadService.CreateHttpClient();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dm-tests", Guid.NewGuid().ToString("N"));
    private long _nextId = 1;

    public async Task InitializeAsync() => _server = await TestFileServer.StartAsync();

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _http.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static EngineOptions Options(int connections = 4, ConnectionBudget? budget = null) => new()
    {
        MaxConnections = connections,
        MinSegmentSize = 256 * 1024,
        BufferSize = 16 * 1024,
        ReadTimeout = TimeSpan.FromSeconds(10),
        RetryBaseDelay = TimeSpan.FromMilliseconds(800),
        CheckpointInterval = TimeSpan.FromMilliseconds(200),
        Budget = budget,
    };

    private DownloadRecord NewRecord(string url, RequestContext? context = null) => new() { Id = _nextId++, Url = url, Directory = _dir, Context = context };

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private List<LoggedRequest> RequestsFor(string name) => _server.Requests.Where(r => r.Path == name).ToList();

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Not reached in time: {what}");
            await Task.Delay(20);
        }
    }

    // The first request is the data

    [Fact]
    public async Task ANewDownload_StartsWithARequestForTheWholeFile_NotAOneByteProbe()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 1) };
        var url = _server.Add("whole.bin", file);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(4));

        await job.RunAsync(CancellationToken.None);

        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "whole.bin")));
        var requests = RequestsFor("whole.bin");
        Assert.Equal((0L, (long?)null), (requests[0].From, requests[0].To)); // "bytes=0-": the data itself
        Assert.DoesNotContain(requests, r => r.From == 0 && r.To == 0);
        Assert.Equal(4, requests.Count);                                        // one per range: the probe was one of them
        Assert.True(job.Record.SupportsRanges);
        Assert.Equal(1024 * 1024, job.Record.TotalSize);
    }

    [Fact]
    public async Task A200InsteadOf206_IsOneStreamFromOneRequest()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(700_000, 2), SupportsRanges = false };
        var url = _server.Add("plain200.bin", file);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(8));

        await job.RunAsync(CancellationToken.None);

        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "plain200.bin")));
        Assert.False(job.Record.SupportsRanges);
        Assert.Single(RequestsFor("plain200.bin"));
    }

    [Fact]
    public async Task A200WithContentEncoding_IsTheSameSingleStreamOfRawBytes()
    {
        // The bytes stand for a gzip file: they are stored as they come, not decoded, and the size is the encoded one.
        var file = new ServedFile { Content = TestFileServer.RandomBytes(500_000, 3), SupportsRanges = false, ContentEncoding = "gzip" };
        var url = _server.Add("encoded.bin", file);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(4));

        await job.RunAsync(CancellationToken.None);

        var path = Path.Combine(_dir, "encoded.bin");
        Assert.Equal(file.Sha256, Hash(path));
        Assert.Equal(file.Content.Length, new FileInfo(path).Length);
        Assert.Equal(file.Content.Length, job.Record.TotalSize);
        Assert.False(job.Record.SupportsRanges);
        Assert.Single(RequestsFor("encoded.bin"));
    }

    [Fact]
    public async Task A200FromAServerThatAdvertisesRanges_StillGetsItsParallelRanges()
    {
        // Some servers answer 200 to "bytes=0-" (the range covers everything) yet serve ranges: they are probed as before.
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 4) };
        var url = _server.Add("advertised.bin", file);
        using var rewrite = new HttpClient(new RangeToWhole(new HttpClientHandler { AllowAutoRedirect = false }));
        var job = new DownloadJob(NewRecord(url), rewrite, new RateLimiter(), Options(4));

        await job.RunAsync(CancellationToken.None);

        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "advertised.bin")));
        Assert.True(job.Record.SupportsRanges);
        Assert.Contains(RequestsFor("advertised.bin"), r => r.From == 0 && r.To == 0); // the plain probe, after the 200
    }

    /// <summary>Answers "bytes=0-" with a 200 and the whole file (Accept-Ranges: bytes), like a server that ignores a range that covers everything.</summary>
    private sealed class RangeToWhole(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.Range is { Ranges.Count: 1 } range && range.Ranges.First() is { From: 0, To: null })
                request.Headers.Range = null; // the test server then answers 200 with Accept-Ranges: bytes
            return base.SendAsync(request, ct);
        }
    }

    [Theory]
    [InlineData("bytes 0-99/*")]       // length unknown
    [InlineData("garbage")]            // not a Content-Range
    [InlineData("bytes 5-99/100")]     // not the start
    [InlineData("bytes 0-99/1048576")] // shorter than asked
    public async Task AnUnusualContentRange_ClosesTheBody_AndProbesAsBefore_WithoutAnError(string contentRange)
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 5), OpenRangeContentRange = contentRange };
        var name = $"cr-{Math.Abs((long)contentRange.GetHashCode())}.bin";
        var url = _server.Add(name, file);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(4));

        await job.RunAsync(CancellationToken.None);

        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, name)));
        Assert.True(job.Record.SupportsRanges);
        var requests = RequestsFor(name);
        Assert.Equal((0L, (long?)null), (requests[0].From, requests[0].To));
        Assert.Equal((0L, (long?)0L), (requests[1].From, requests[1].To)); // the plain probe follows
        await Eventually(() => file.ActiveResponses == 0, "no answer left open");
    }

    // Changes on the server

    [Fact]
    public async Task AFileThatChangesAfterTheFirstRequest_NeverEndsAsAMixOfTwoVersions()
    {
        var v1 = TestFileServer.RandomBytes(1024 * 1024, 6);
        var v2 = TestFileServer.RandomBytes(1024 * 1024, 7);
        var file = new ServedFile { Content = v1, ETag = "\"v1\"" };
        file.OnRequest = n =>
        {
            if (n == 2)
            {
                file.ETag = "\"v2\"";
                file.Content = v2;
            }
        };
        var url = _server.Add("changing.bin", file);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(4));

        await job.RunAsync(CancellationToken.None);

        // The ranges asked with If-Range "v1" got a 200 with the new file: the job started over once and ends with version 2 only.
        Assert.Equal(Convert.ToHexString(SHA256.HashData(v2)), Hash(Path.Combine(_dir, "changing.bin")));
        Assert.Equal("\"v2\"", job.Record.ETag);
        Assert.False(File.Exists(job.Record.PartPath));
    }

    // Redirects and logins

    [Fact]
    public async Task ARedirectedProbe_ReadsTheDataFromTheFinalAddress()
    {
        var target = new ServedFile { Content = TestFileServer.RandomBytes(600_000, 8) };
        var targetUrl = _server.Add("target.bin", target);
        var url = _server.Add("start.bin", new ServedFile { Content = [], RedirectTo = targetUrl });
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(4));

        await job.RunAsync(CancellationToken.None);

        Assert.Equal("target.bin", job.Record.FileName);
        Assert.Equal(target.Sha256, Hash(Path.Combine(_dir, "target.bin")));
        Assert.Equal((0L, (long?)null), (RequestsFor("target.bin")[0].From, RequestsFor("target.bin")[0].To));
        Assert.DoesNotContain(_server.Requests, r => r.From == 0 && r.To == 0);
    }

    [Fact]
    public async Task ALoginAskedOnTheProbe_IsAnsweredOnTheSameRequest_AndItsBodyIsTheData()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(400_000, 9), BasicLogin = ("lucia", "pw-o4") };
        var url = _server.Add("login.bin", file);
        var record = NewRecord(url, new RequestContext(null, null, []) { Username = "lucia", Password = "pw-o4" });
        var job = new DownloadJob(record, _http, new RateLimiter(), Options(2), network: NetworkContext.Default);

        await job.RunAsync(CancellationToken.None);

        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "login.bin")));
        var requests = RequestsFor("login.bin");
        Assert.Equal("", requests[0].Authorization);                  // the 401
        Assert.StartsWith("Basic ", requests[1].Authorization);       // the same range, with the login
        Assert.Equal((0L, (long?)null), (requests[1].From, requests[1].To));
        Assert.DoesNotContain(requests, r => r.From == 0 && r.To == 0);
    }

    [Fact]
    public async Task WithoutALogin_TheProbeAsksForOne()
    {
        var url = _server.Add("locked.bin", new ServedFile { Content = TestFileServer.RandomBytes(10_000, 10), BasicLogin = ("a", "b") });
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(2));

        await Assert.ThrowsAsync<AuthenticationRequiredException>(() => job.RunAsync(CancellationToken.None));

        Assert.False(File.Exists(Path.Combine(_dir, "locked.bin")));
    }

    [Fact]
    public async Task PublicOnly_ARedirectToAPrivateAddress_IsRefusedBeforeItIsRequested_SoNoBodyIsRead()
    {
        var asked = new List<Uri>();
        var network = new Stub(request =>
        {
            asked.Add(request.RequestUri!);
            return request.RequestUri!.AbsolutePath == "/start"
                ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("http://10.0.0.5/secret") } }
                : new HttpResponseMessage(HttpStatusCode.OK);
        });
        var ordinary = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new GuardedRedirectHandler(ordinary, network));
        using var transport = new HttpTransport(client, false, "http://8.8.8.8/start", new RequestContext(null, null, []) { PublicOnly = true }, TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<HttpRequestException>(() => transport.OpenProbeAsync(TimeSpan.FromSeconds(10), CancellationToken.None));

        Assert.DoesNotContain(asked, u => u.Host == "10.0.0.5");
        Assert.Single(asked);
    }

    [Fact]
    public async Task PublicOnly_TheProbeAsksForTheWholeFile_WithTheRequestMarkedForTheChecks()
    {
        var seen = new List<HttpRequestMessage>();
        var body = new byte[1000];
        var network = new Stub(request =>
        {
            seen.Add(request);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(body) };
            response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 999, 1000);
            return response;
        });
        using var client = new HttpClient(new GuardedRedirectHandler(new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK)), network));
        using var transport = new HttpTransport(client, false, "http://8.8.8.8/file", new RequestContext(null, null, []) { PublicOnly = true }, TimeSpan.FromSeconds(5));

        var probe = await transport.OpenProbeAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        transport.DiscardProbe();

        Assert.Equal(1000, probe.TotalSize);
        Assert.True(probe.SupportsRanges);
        Assert.Equal("bytes=0-", seen[0].Headers.Range!.ToString());
        Assert.True(seen[0].Options.TryGetValue(UrlGuard.PublicOnly, out var marked) && marked);
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = answer(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    // The probe is a live request: it is closed in every path

    [Fact]
    public async Task WhileTheChecksRun_TheProbeStaysOpenAndUnread_ThenBecomesTheFirstRange()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(8 * 1024 * 1024, 11), Throttle = _ => 8 * 1024 * 1024 };
        var url = _server.Add("held.bin", file);
        var activeDuringChecks = -1;
        var bytesAtChecks = -1L;
        DownloadJob? job = null;
        job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(4), onProbed: (_, _) =>
        {
            Thread.Sleep(300);
            activeDuringChecks = file.ActiveResponses;
            bytesAtChecks = job!.BytesDownloaded;
        });

        await job.RunAsync(CancellationToken.None);

        Assert.Equal(1, activeDuringChecks);   // the request is open...
        Assert.Equal(0, bytesAtChecks);        // ...and nothing was read from it before the checks ended
        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "held.bin")));
    }

    [Fact]
    public async Task ADuplicateFoundByTheChecks_ClosesTheProbe_AndLeavesNoPartFile()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(4 * 1024 * 1024, 12), Throttle = _ => 100 * 1024 };
        var url = _server.Add("dupe.bin", file);
        var budget = new ConnectionBudget(() => 8);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(4, budget), onProbed: (_, _) =>
            throw new DuplicateFoundException(new DuplicateMatch(DuplicateReason.SameName, null, "dupe.bin")));

        await Assert.ThrowsAsync<DuplicateFoundException>(() => job.RunAsync(CancellationToken.None));

        await Eventually(() => file.ActiveResponses == 0, "the probe closed");
        Assert.Equal((0, 0), budget.Snapshot(ConnectionBudget.KeyOf(url))); // the permit of the probe is back
        Assert.True(!Directory.Exists(_dir) || !Directory.EnumerateFiles(_dir, "*.part").Any()); // the folder is not even made before the checks end
    }

    [Fact]
    public async Task ChecksSlowerThanTheLimit_CloseTheProbe_AndTheFirstRangeAsksAgain()
    {
        // 4 MiB: with more than 1 MiB left unread the client closes the connection at once (a smaller rest it would first read and discard).
        var file = new ServedFile { Content = TestFileServer.RandomBytes(4 * 1024 * 1024, 13) };
        var url = _server.Add("slow-checks.bin", file);
        var activeAfterLimit = -1;
        var options = Options(4);
        options.ProbeHoldLimit = TimeSpan.FromMilliseconds(150);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), options, onProbed: (_, _) =>
        {
            Thread.Sleep(700);
            activeAfterLimit = file.ActiveResponses;
        });
        file.Throttle = from => from == 0 ? 400 * 1024 : 0; // only the answers from the start are slow, so the probe is still being sent at the limit

        await job.RunAsync(CancellationToken.None);

        Assert.Equal(0, activeAfterLimit); // the time limit closed it
        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "slow-checks.bin")));
        var firsts = RequestsFor("slow-checks.bin").Where(r => r.From == 0).ToList();
        Assert.True(firsts.Count >= 2, "the first range asked again"); // the probe and the new request
    }

    [Fact]
    public async Task ACancellationRightAfterTheProbe_ClosesIt_AndReturnsThePermit()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(4 * 1024 * 1024, 14), Throttle = _ => 100 * 1024 };
        var url = _server.Add("cancelled.bin", file);
        var budget = new ConnectionBudget(() => 8);
        using var cts = new CancellationTokenSource();
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(4, budget), onProbed: (_, _) => cts.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.RunAsync(cts.Token));

        await Eventually(() => file.ActiveResponses == 0, "every answer closed");
        Assert.Equal((0, 0), budget.Snapshot(ConnectionBudget.KeyOf(url)));
    }

    [Fact]
    public async Task WhenAnotherConnectionTakesTheTailOfTheFirstRange_TheProbeIsClosedAndNothingStaysOpen()
    {
        var file = new ServedFile
        {
            Content = TestFileServer.RandomBytes(4 * 1024 * 1024, 15),
            Throttle = from => from == 0 ? 256 * 1024 : 0, // the first range (the probe) crawls; the others finish and take its tail
        };
        var url = _server.Add("stolen.bin", file);
        var budget = new ConnectionBudget(() => 8);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(4, budget));

        await job.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "stolen.bin")));
        await Eventually(() => file.ActiveResponses == 0, "the probe's answer closed (it would take 16 s to finish by itself)");
        Assert.Equal((0, 0), budget.Snapshot(ConnectionBudget.KeyOf(url)));
    }

    // The permit of the probe

    [Fact]
    public async Task AFailingProbe_GivesItsPermitBack_BeforeTheWaitForTheRetry()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(512 * 1024, 16), RejectRequests = 1 };
        var url = _server.Add("refused-once.bin", file);
        var budget = new ConnectionBudget(() => 8);
        var key = ConnectionBudget.KeyOf(url);
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(2, budget)); // retry delay 640-960 ms

        var run = job.RunAsync(CancellationToken.None);
        await Eventually(() => file.Rejected >= 1, "the first request refused");
        await Task.Delay(200);
        Assert.False(run.IsCompleted);
        Assert.Equal((0, 0), budget.Snapshot(key)); // waiting for the retry holds nothing

        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "refused-once.bin")));
        Assert.Equal((0, 0), budget.Snapshot(key));
    }

    [Fact]
    public async Task IfTheFirstRangeNeverStarts_ThePermitIsNotLeftOnLoan()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(1024 * 1024, 17) };
        var url = _server.Add("never-starts.bin", file);
        var budget = new ConnectionBudget(() => 8);
        var key = ConnectionBudget.KeyOf(url);
        var usedDuringChecks = -1;
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(4, budget), onProbed: (_, _) =>
        {
            usedDuringChecks = budget.Snapshot(key).Used;
            throw new IOException("a check failed before any range started"); // an exception no retry catches
        });

        await Assert.ThrowsAsync<IOException>(() => job.RunAsync(CancellationToken.None));

        Assert.Equal(1, usedDuringChecks);               // the probe's connection holds one permit...
        Assert.Equal((0, 0), budget.Snapshot(key));      // ...and it is back when the run ends
    }

    [Fact]
    public async Task TheProbesPermit_BecomesTheFirstConnectionsPermit_SoTheServerCapHolds()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(3 * 1024 * 1024, 18), Throttle = _ => 1024 * 1024 };
        var url = _server.Add("capped.bin", file);
        var budget = new ConnectionBudget(() => 3);
        var key = ConnectionBudget.KeyOf(url);
        var peak = 0;
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(8, budget));

        var run = job.RunAsync(CancellationToken.None);
        while (!run.IsCompleted)
        {
            peak = Math.Max(peak, budget.Snapshot(key).Used);
            await Task.Delay(5);
        }
        await run;

        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "capped.bin")));
        Assert.InRange(peak, 1, 3); // the probe's permit is the first connection's: never a fourth for the probe
        Assert.Equal((0, 0), budget.Snapshot(key));
    }

    [Fact]
    public async Task WhenTheServersBudgetIsUsedUp_TheDownloadWaitsInTheBudgetAndSendsNothing_ThenOpensItsProbe()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(512 * 1024, 19) };
        var url = _server.Add("budget-full.bin", file);
        var budget = new ConnectionBudget(() => 1);
        var key = ConnectionBudget.KeyOf(url);
        var other = budget.TryAcquire(key, new object())!;
        var job = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(2, budget));

        var run = job.RunAsync(CancellationToken.None);
        await Eventually(() => budget.IsWaiting(job), "the download waits in the budget");
        await Task.Delay(300);
        Assert.Empty(_server.Requests);                         // nothing is sent without a permit (it would wait in the HTTP pool, unseen)
        Assert.Equal(0, job.ActiveConnections);
        Assert.True(budget.IsWaiting(job));                     // still waiting after the delay, and the only permit is still the other download's
        Assert.Equal(1, budget.Snapshot(key).Used);
        other.Dispose();                                        // the other download ends; the job gets its permit
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "budget-full.bin")));
        var requests = RequestsFor("budget-full.bin");
        Assert.Equal((0L, (long?)null), (requests[0].From, requests[0].To)); // the probe is the open request "bytes=0-", as for any download
        Assert.DoesNotContain(requests, r => r.From == 0 && r.To == 0);
        Assert.Equal((0, 0), budget.Snapshot(key));
    }

    // What stays as it was

    [Fact]
    public async Task APlainProbe_StillAsksForOneByte_AndAResumedDownloadDoesToo()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(2 * 1024 * 1024, 20), Throttle = _ => 300 * 1024 };
        var url = _server.Add("resumed.bin", file);
        var probe = await HttpProbe.ProbeAsync(_http, url, CancellationToken.None);
        Assert.Equal((0L, (long?)0L), (_server.Requests.Last().From, _server.Requests.Last().To));
        Assert.Equal(file.Content.Length, probe.TotalSize);

        DownloadRecord? saved = null;
        var first = new DownloadJob(NewRecord(url), _http, new RateLimiter(), Options(4), r => { saved = r; return Task.CompletedTask; });
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.2)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.RunAsync(cts.Token));
        Assert.True(saved!.Segments.Sum(s => s.Written) > 0);

        file.Throttle = _ => 0;
        var before = _server.Requests.Count;
        await new DownloadJob(saved.Clone(), _http, new RateLimiter(), Options(4)).RunAsync(CancellationToken.None);

        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "resumed.bin")));
        var resumed = _server.Requests.Skip(before).ToList();
        Assert.Equal((0L, (long?)0L), (resumed[0].From, resumed[0].To)); // the probe of a resume is the one-byte one
        Assert.DoesNotContain(resumed, r => r.From == 0 && r.To is null);
    }

    [Fact]
    public async Task AFormDownload_IsStillSentOnce()
    {
        var file = new ServedFile { Content = TestFileServer.RandomBytes(300_000, 21), RequireForm = form => form["token"] == "abc" };
        var url = _server.Add("form.bin", file);
        var context = new RequestContext(null, null, []) { Method = "POST", Body = "token=abc", BodyType = FormBody.UrlEncoded };
        var job = new DownloadJob(NewRecord(url, context), _http, new RateLimiter(), Options(4));

        await job.RunAsync(CancellationToken.None);

        Assert.Equal(file.Sha256, Hash(Path.Combine(_dir, "form.bin")));
        Assert.Single(RequestsFor("form.bin"));
    }
}
