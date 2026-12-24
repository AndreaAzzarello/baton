using System.Text.Json;

namespace Baton.Core.Integration;

/// <summary>A download handed over by the browser extension.</summary>
/// <param name="Queue">Name of the queue (0.4); older extensions omit it and get the main queue.</param>
/// <param name="Method">"GET" or "POST" (protocol 2): a download started by submitting a form.</param>
/// <param name="Body">The form fields, URL-encoded, for a POST.</param>
/// <param name="BodyType">How the form encodes its fields: application/x-www-form-urlencoded or multipart/form-data (the fields are passed URL-encoded either way).</param>
/// <param name="Folder">Protocol 4, not from the browser: the destination folder (a full path).</param>
/// <param name="Category">Protocol 4, not from the browser: the name of the category that decides the folder.</param>
/// <param name="Start">Protocol 4, not from the browser: false adds the download paused.</param>
/// <param name="AllowDuplicate">Protocol 4, not from the browser: add it even if it looks like a duplicate.</param>
/// <param name="Size">The size in bytes when the browser knows it (optional, from the browser only); older extensions omit it.</param>
public sealed record BrowserDownload(
    string Url,
    string? FileName = null,
    string? Referrer = null,
    string? UserAgent = null,
    List<BrowserCookie>? Cookies = null,
    string? Queue = null,
    string? Method = null,
    string? Body = null,
    string? BodyType = null,
    string? Folder = null,
    string? Category = null,
    bool? Start = null,
    bool? AllowDuplicate = null,
    long? Size = null)
{
    public RequestContext ToContext() => new(Referrer, UserAgent, Cookies ?? [])
    {
        Method = string.Equals(Method, "POST", StringComparison.OrdinalIgnoreCase) ? "POST" : null,
        Body = Body,
        BodyType = BodyType,
    };

    /// <summary>
    /// A form another site sent to this address (or with no known origin). Repeating it carries the user's session to
    /// that address on behalf of a page they may not trust, so the app always asks first.
    /// </summary>
    public bool IsCrossSitePost => string.Equals(Method, "POST", StringComparison.OrdinalIgnoreCase) && !Urls.SameSite(Url, Referrer);
}

/// <summary>A video or audio resource the extension saw the page load (protocol 2).</summary>
/// <param name="Url">The stream: an HLS (.m3u8) or DASH (.mpd) manifest, or a media file.</param>
/// <param name="VariantId">For "addMedia": the quality chosen from the list "probeMedia" returned.</param>
/// <param name="Label">For "addMedia": that quality as the list showed it (e.g. "720p").</param>
/// <param name="AudioId">For "addMedia" (protocol 3): the audio language chosen from "audioTracks"; null = the default one.</param>
/// <param name="SubtitleIds">For "addMedia" (protocol 3): the subtitles chosen from "subtitles".</param>
/// <param name="SubtitleMode">"vtt" or "srt" (a file next to the video) or "embed" (inside the video, with ffmpeg).</param>
public sealed record MediaRequest(
    string Url,
    string? PageUrl = null,
    string? Title = null,
    string? Referrer = null,
    string? UserAgent = null,
    List<BrowserCookie>? Cookies = null,
    string? VariantId = null,
    string? Queue = null,
    string? Label = null,
    string? AudioId = null,
    List<string>? SubtitleIds = null,
    string? SubtitleMode = null)
{
    public RequestContext ToContext() => new(Referrer ?? PageUrl, UserAgent, Cookies ?? []);
}

/// <summary>One link or image of a page, for "download all" (protocol 2).</summary>
/// <param name="Kind">"link" or "image".</param>
public sealed record BatchItem(string Url, string? Text = null, string? Kind = null);

/// <summary>Every link and image of a page, for "download all" (protocol 2).</summary>
public sealed record BatchRequest(
    string PageUrl,
    string? PageTitle,
    List<BatchItem> Items,
    string? UserAgent = null,
    List<BrowserCookie>? Cookies = null,
    string? Queue = null);

/// <summary>"Capture this site": the page the extension's menu was used on, with its cookies (protocol 3).</summary>
public sealed record GrabRequest(string Url, string? Title = null, string? UserAgent = null, List<BrowserCookie>? Cookies = null);

/// <summary>One quality of a video, as offered in the extension's list.</summary>
public sealed record MediaVariantInfo(string Id, string Label, long? EstimatedBytes, int? Height, string Kind);

/// <summary>An audio language or a subtitle track of a video (protocol 3).</summary>
public sealed record MediaTrackInfo(string Id, string Label, string? Language, bool IsDefault);

/// <summary>What the app found at a media address.</summary>
/// <param name="Blocked">Not offered: "drm" (protected content), "terms" (site that forbids it), "live" (a live stream).</param>
/// <param name="AudioTracks">The audio languages to choose from (protocol 3); absent or one when there is no choice.</param>
/// <param name="Subtitles">WebVTT subtitles the stream offers (protocol 3).</param>
public sealed record MediaInfoReply(string Kind, List<MediaVariantInfo> Variants, double? DurationSeconds, string? Blocked = null, string? Message = null,
    List<MediaTrackInfo>? AudioTracks = null, List<MediaTrackInfo>? Subtitles = null);

/// <summary>
/// Message from the extension (through the native host) to the app. <see cref="Version"/> is the protocol version
/// the extension speaks: absent in 0.5 and earlier (protocol 1), 2 from 0.6.
/// </summary>
public sealed record ChannelMessage(
    string Type,
    BrowserDownload? Download = null,
    int? Version = null,
    MediaRequest? Media = null,
    BatchRequest? Batch = null,
    GrabRequest? Grab = null,
    string? Origin = null,
    long? Id = null,
    bool? All = null,
    string? Queue = null,
    string? Link = null,
    string? Url = null,
    int? Limit = null,
    long? After = null);

/// <summary>A download as the command line, the API and MCP see it. Never holds cookies, passwords, tokens or form fields; the address has no login or query.</summary>
public sealed record DownloadInfo(long Id, string Name, string Url, string Folder, string? Path, string Status, long Downloaded, long? TotalSize,
    string? Error, string? Queue, string? Category, DateTime AddedUtc, DateTime? CompletedUtc);

/// <summary>What "probe" found at an address (protocol 5): the name the server gives, the type, the size when known and whether it resumes.</summary>
public sealed record ProbeInfo(string Name, string? ContentType, long? Size, bool Resumable);

/// <summary>The download already there that made an automatic add skip (protocol 4).</summary>
public sealed record DuplicateInfo(string Reason, long? ExistingId, string ExistingPath);

/// <param name="Probe">For "probe" (protocol 5).</param>
/// <param name="Level">For "capabilities" (protocol 5): "off", "readOnly", "readAdd" or "extended".</param>
/// <param name="Code">Why a request failed (protocol 5; absent on success and from older apps). Stable; <c>Error</c> is the text for people.</param>
/// <param name="NextCursor">For "list" with a limit (protocol 5): the "after" of the next page; absent on the last page.</param>
/// <param name="Categories">For "categories" (1.4.2): the names of the categories as the interface shows them.</param>
/// <param name="Queues">For "queues": the names of the app's queues, the main one first (added in 0.5).</param>
/// <param name="Protocol">The protocol version the app speaks (2 from 0.6; absent from older apps, which speak 1).</param>
/// <param name="AppVersion">The app's version, for the extension's connection check.</param>
/// <param name="ExtensionVersion">
/// For "hello" (from 1.3.3): the version of the extension folder next to Baton.exe, so an older extension loaded from it
/// knows that reloading would bring it up to date.
/// </param>
public sealed record ChannelReply(
    bool Ok,
    bool Running = true,
    string? Error = null,
    List<string>? Queues = null,
    int? Protocol = null,
    string? AppVersion = null,
    MediaInfoReply? Media = null,
    string? ExtensionVersion = null,
    List<DownloadInfo>? Downloads = null,
    DownloadInfo? Download = null,
    string? Result = null,
    long? Id = null,
    DuplicateInfo? Duplicate = null,
    int? Count = null,
    ProbeInfo? Probe = null,
    string? Level = null,
    long? NextCursor = null,
    ReplyCode? Code = null,
    List<string>? Categories = null,
    int? Skipped = null);

/// <summary>Refusals whose words the command line also has in Italian.</summary>
public static class Refusals
{
    /// <summary>Resume or retry of a download whose server has no ranges, with data on disk. "Resume all" counts them in <see cref="ChannelReply.Skipped"/>.</summary>
    public const string NoResume = "Not resumed: this server cannot resume, so it would start from zero and throw away what is already downloaded. To do that, start it from Baton's window.";
}

public static class Messages
{
    /// <summary>
    /// Version 1: ping, add, queues (extension 0.2–0.5). Version 2: hello, POST downloads, probeMedia, addMedia, batch.
    /// Version 3: grab, audio languages and subtitles of videos. Version 4: the command line (origin, list, status, pause, resume,
    /// retry, remove, open, queue start/stop, version) and the buttons of notifications (link). Version 5: MCP (probe, capabilities, a page of
    /// the list with limit and after). A newer app keeps answering older messages unchanged.
    /// </summary>
    public const int ProtocolVersion = 5;

    public const string Ping = "ping";
    public const string Add = "add";
    public const string Activate = "activate";

    /// <summary>The extension's popup asks for the queue names, to offer them for intercepted downloads.</summary>
    public const string Queues = "queues";

    /// <summary>Connection check: the app answers with its protocol and version (protocol 2).</summary>
    public const string Hello = "hello";

    /// <summary>What qualities a video address offers (protocol 2).</summary>
    public const string ProbeMedia = "probeMedia";

    /// <summary>Download a video in the chosen quality (protocol 2).</summary>
    public const string AddMedia = "addMedia";

    /// <summary>Open "download all" with the links and images of a page (protocol 2).</summary>
    public const string Batch = "batch";

    /// <summary>Open a new grabber project for the page (protocol 3).</summary>
    public const string Grab = "grab";

    public const string List = "list";
    public const string Status = "status";
    public const string Pause = "pause";
    public const string Resume = "resume";
    public const string Retry = "retry";
    public const string Remove = "remove";
    public const string Open = "open";
    public const string QueueStart = "queueStart";
    public const string QueueStop = "queueStop";
    public const string Version = "version";

    /// <summary>The names of the categories, for <c>batonctl categories</c> (1.4.2); a read-only question, not for the browser.</summary>
    public const string Categories = "categories";

    /// <summary>What a download address is (name, type, size, ranges) without downloading it (protocol 5).</summary>
    public const string Probe = "probe";

    /// <summary>The level the caller's origin has in the settings, so MCP can offer only the tools that would work (protocol 5).</summary>
    public const string Capabilities = "capabilities";

    /// <summary>A button of a notification, forwarded by the process Windows started with its "baton:" link; the app checks the signature.</summary>
    public const string Link = "link";

    /// <summary>Messages that never start the app: the answer without it is enough.</summary>
    public static readonly string[] Questions = [Ping, Queues, Hello, Version];

    /// <summary>The options of the source-generated context, for code that serializes the two messages with them.</summary>
    public static JsonSerializerOptions Json => ProtocolJson.Default.Options;
}
