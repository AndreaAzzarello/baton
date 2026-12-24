using Baton.Core.PostDownload;

namespace Baton.Core;

public enum DownloadStatus
{
    Queued,
    Downloading,
    Paused,
    Completed,
    Failed,
}

/// <summary>A byte range of the target file and how much of it is already on disk.</summary>
public sealed class SegmentState
{
    public long Start { get; set; }

    /// <summary>Inclusive end offset, or -1 when the total size is unknown.</summary>
    public long End { get; set; }

    public long Written { get; set; }

    public long Position => Start + Written;

    public bool HasKnownEnd => End >= 0;

    /// <summary>Set when an open-ended stream reached its end.</summary>
    public bool Closed { get; set; }

    public long Remaining => HasKnownEnd ? Math.Max(0, End - Position + 1) : long.MaxValue;

    public bool IsComplete => Closed || (HasKnownEnd && Position > End);

    public SegmentState Clone() => new() { Start = Start, End = End, Written = Written, Closed = Closed };
}

public sealed class DownloadRecord
{
    public long Id { get; set; }
    public string Url { get; set; } = "";
    public string Directory { get; set; } = "";
    public string? FileName { get; set; }
    public long? TotalSize { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public bool SupportsRanges { get; set; }
    public DownloadStatus Status { get; set; }
    public string? Error { get; set; }
    public int SortOrder { get; set; }
    public DateTime AddedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public List<SegmentState> Segments { get; set; } = [];

    public long? CategoryId { get; set; }

    /// <summary>
    /// The category was guessed from the URL when the download was added: once the server reveals the real
    /// file name and type it is chosen again, and so is the folder if it was the category's folder.
    /// </summary>
    public bool AutoCategory { get; set; }

    /// <summary>Media type reported by the server, without parameters.</summary>
    public string? ContentType { get; set; }

    public long? QueueId { get; set; }

    /// <summary>Failed attempts since the last success; compared with the queue's retry count.</summary>
    public int Failures { get; set; }

    /// <summary>A failed download waiting in its queue is not started again before this time.</summary>
    public DateTime? RetryAtUtc { get; set; }

    /// <summary>Browser session details needed to fetch the file; null for downloads added by hand.</summary>
    public RequestContext? Context { get; set; }

    /// <summary>
    /// Set for a video or audio stream (HLS or DASH): <see cref="Url"/> is then its manifest, and the file is put
    /// together from many small segments instead of byte ranges of one file.
    /// </summary>
    public MediaSource? Media { get; set; }

    /// <summary>Hash and antivirus checks of the finished file; null when none were asked for.</summary>
    public PostCheck? Check { get; set; }

    /// <summary>What the automatic rule that matched this download still has to do (rename, connections, limit, scan, open); null when none matched.</summary>
    public Rules.AppliedRule? Rule { get; set; }

    public long DownloadedBytes =>
        Status == DownloadStatus.Completed && TotalSize is { } size ? size : Segments.Sum(s => s.Written);

    public string? PartPath => FileName is null ? null : Path.Combine(Directory, $"{FileName}.{Id}.part");

    public string? FinalPath => FileName is null ? null : Path.Combine(Directory, FileName);

    public DownloadRecord Clone()
    {
        var copy = (DownloadRecord)MemberwiseClone();
        copy.Segments = Segments.Select(s => s.Clone()).ToList();
        copy.Media = Media?.Clone();
        copy.Check = Check?.Clone();
        copy.Rule = Rule?.Clone();
        return copy;
    }
}

/// <summary>What a video stream download needs besides its manifest address.</summary>
public sealed class MediaSource
{
    /// <summary>"hls" or "dash".</summary>
    public string Kind { get; set; } = "";

    /// <summary>The quality the user picked, as listed by the media probe.</summary>
    public string VariantId { get; set; } = "";

    /// <summary>The quality as shown to the user, e.g. "1080p".</summary>
    public string? Label { get; set; }

    /// <summary>
    /// Set when the download completed without the single MP4 the user may expect (ffmpeg missing or failed): what
    /// was saved instead. Shown with the finished download.
    /// </summary>
    public string? Note { get; set; }

    /// <summary>The audio language chosen (as listed by the probe); null = the stream's default.</summary>
    public string? AudioId { get; set; }

    /// <summary>The subtitle tracks chosen (WebVTT), saved next to the video or put inside it.</summary>
    public List<string>? SubtitleIds { get; set; }

    /// <summary>"vtt" or "srt" (files next to the video) or "embed" (inside the video, with ffmpeg).</summary>
    public string? SubtitleMode { get; set; }

    public MediaSource Clone()
    {
        var copy = (MediaSource)MemberwiseClone();
        copy.SubtitleIds = SubtitleIds is null ? null : [.. SubtitleIds];
        return copy;
    }
}

/// <summary>Immutable view of a download for the UI.</summary>
public sealed record DownloadSnapshot(
    long Id,
    string Url,
    string DisplayName,
    string Directory,
    string? FinalPath,
    long? TotalSize,
    long Downloaded,
    DownloadStatus Status,
    string? Error,
    int Connections,
    int SortOrder,
    bool SupportsRanges,
    DateTime AddedUtc,
    long? CategoryId = null,
    DateTime? CompletedUtc = null,
    string? ETag = null,
    string? LastModified = null,
    string? ContentType = null,
    long? QueueId = null,
    DateTime? RetryAtUtc = null,
    PostCheck? Check = null,
    bool WaitingForConnection = false);

/// <summary>A byte range for the progress view; <see cref="Active"/> when a connection is downloading it right now.</summary>
public sealed record SegmentView(long Start, long End, long Written, bool Active);

public sealed class EngineOptions
{
    public int MaxConnections { get; set; } = 8;
    public long MinSegmentSize { get; set; } = 1024 * 1024;
    public int BufferSize { get; set; } = 64 * 1024;

    /// <summary>
    /// O6: a connection gathers what it reads into one buffer of up to this size and writes it in one call (never more than
    /// <see cref="MinSegmentSize"/>, never less than <see cref="BufferSize"/>). Zero, or not above <see cref="BufferSize"/>: one write per read, as before.
    /// </summary>
    public int WriteBufferSize { get; set; } = 128 * 1024;
    public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public int MaxRetries { get; set; } = 6;
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>A Retry-After up to this long is waited in place; a longer one sends the download back to the queue until then.</summary>
    public TimeSpan MaxRetryAfterWait { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// The run was not asked for by the user with Start or Retry: data on disk is never thrown away for it.
    /// </summary>
    public bool KeepPartialData { get; set; }

    /// <summary>A download that stops for a passing reason is tried again after this long, then twice as long, up to 20 times this.</summary>
    public TimeSpan AutoRetryBaseDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Automatic attempts in a row without one new byte before the download is left as failed.</summary>
    public int AutoRetryLimit { get; set; } = 10;

    /// <summary>After a cut in the middle of a body (network error, not HTTP) a connection that delivered at least this much reconnects after about this delay.</summary>
    public TimeSpan QuickReconnectDelay { get; set; } = TimeSpan.FromMilliseconds(100);
    public long QuickReconnectMinBytes { get; set; } = 256 * 1024;

    /// <summary>Quick reconnections in a row for one connection; a connection that delivers <see cref="QuickReconnectResetBytes"/> starts the count again.</summary>
    public int MaxQuickReconnects { get; set; } = 3;
    public long QuickReconnectResetBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// A new download's first request asks for the whole file and its answer is kept open as the first data; it is closed if nothing
    /// takes it within this time (the checks before the first byte, such as the duplicate check, must not hold a connection for long).
    /// Zero or less: the probe asks for one byte, as before.
    /// </summary>
    public TimeSpan ProbeHoldLimit { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Shared by all jobs: caps the connections held open to one server. Null: no cap (single jobs, tests).</summary>
    public Net.ConnectionBudget? Budget { get; set; }

    /// <summary>Source of the +-20 % jitter of the retry delays; null: shared random. Tests give a seeded one.</summary>
    public Random? RetryRandom { get; set; }
    /// <summary>How often a job looks at whether its progress is due to be saved (and, for a media job, how often it saves).</summary>
    public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How often a file job saves its progress (segments and sizes) to the database; null: at every <see cref="CheckpointInterval"/>.
    /// The progress bar does not depend on it, it reads the running job. A crash costs at most this much downloaded again.
    /// </summary>
    public TimeSpan? ProgressSaveInterval { get; set; }

    /// <summary>A file job also saves when this many bytes arrived since the last save (0: never for this reason).</summary>
    public long ProgressSaveBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>The saves triggered by bytes never come closer than this (capped by the interval itself).</summary>
    public TimeSpan ProgressSaveMinGap { get; set; } = TimeSpan.FromSeconds(2);
}

public sealed class AppSettings
{
    public int MaxConnections { get; set; } = 8;

    /// <summary>Downloads that all queues together may run at once; each queue also has its own limit.</summary>
    public int MaxConcurrentDownloads { get; set; } = 10;
    public long SpeedLimitKBps { get; set; }
    public string DownloadFolder { get; set; } = KnownFolders.Downloads;

    /// <summary>Categories with a relative folder ("Video") get a subfolder of the download folder; off, everything lands in it.</summary>
    public bool CategorySubfolders { get; set; } = true;

    /// <summary>The user has chosen between one folder and a subfolder per type (first-run wizard, or the notice shown once after the 1.4 upgrade).</summary>
    public bool CategoryModeAsked { get; set; }

    /// <summary>What to do when a download looks like one already there; Ask shows the dialog (and makes command line, API and MCP skip it).</summary>
    public Duplicates.DuplicateAction DuplicateAction { get; set; } = Duplicates.DuplicateAction.Ask;

    /// <summary>
    /// Offer to download a copied link to a known kind of file (a notification, never a dialog by itself). Off by default;
    /// the copied text is judged and forgotten, never stored or logged.
    /// </summary>
    public bool MonitorClipboard { get; set; }

    /// <summary>Sites whose copied links are no longer offered ("Not for this site" on the notification), separated by spaces.</summary>
    public string ClipboardIgnoredHosts { get; set; } = "";

    // Automation (1.4.1). Off by default; the command line is not subject to these levels.

    /// <summary>What MCP may do (used by 1.4.2). Off, read only, read and add, or extended control.</summary>
    public Integration.AutomationLevel McpLevel { get; set; } = Integration.AutomationLevel.Off;

    /// <summary>What the local API may do; anything but Off also starts its server.</summary>
    public Integration.AutomationLevel ApiLevel { get; set; } = Integration.AutomationLevel.Off;

    /// <summary>Port of the local API (127.0.0.1 and localhost only).</summary>
    public int ApiPort { get; set; } = DefaultApiPort;

    public const int DefaultApiPort = 7745;

    /// <summary>The secret every API request carries (Bearer). Kept in memory in clear, stored encrypted with DPAPI; empty until the API is first turned on.</summary>
    public string ApiToken { get; set; } = "";

    /// <summary>Let the API (and MCP) add or probe addresses on the local network and on this computer. Off: private, link-local, CGNAT and loopback addresses are refused.</summary>
    public bool AllowLocalNetworkForAgents { get; set; }

    /// <summary>Removed downloads are remembered (a keyed hash of the address, name, size) to recognise them again.</summary>
    public bool RememberRemovedForDuplicates { get; set; } = true;

    /// <summary>Completed downloads older than this many days leave the list by themselves (files stay); 0 = never.</summary>
    public int ClearCompletedAfterDays { get; set; }

    /// <summary>Until version 0.3 the state of the only queue; now the main queue keeps it (read during the upgrade).</summary>
    public bool QueueRunning { get; set; } = true;

    /// <summary>MB that all downloads together may transfer in any 60 minutes; 0 = no quota.</summary>
    public long GlobalQuotaMBPerHour { get; set; }

    /// <summary>Closing the main window keeps the app running in the notification area.</summary>
    public bool CloseToTray { get; set; } = true;

    // Network

    /// <summary>System by default: the proxy configured in Windows, as the app always used.</summary>
    public ProxyMode ProxyMode { get; set; } = ProxyMode.System;

    public ProxyType ProxyType { get; set; } = ProxyType.Http;
    public string ProxyHost { get; set; } = "";
    public int ProxyPort { get; set; } = 8080;
    public string ProxyUser { get; set; } = "";

    /// <summary>Kept in memory only; stored encrypted with DPAPI.</summary>
    public string ProxyPassword { get; set; } = "";

    /// <summary>Hosts reached without the proxy, separated by ";" or spaces; "*" is a wildcard, "&lt;local&gt;" means names without a dot.</summary>
    public string ProxyBypass { get; set; } = "";

    /// <summary>Address (http, https or file) of the proxy auto-configuration script.</summary>
    public string PacUrl { get; set; } = "";

    /// <summary>FTP data connections opened by the server (PORT/EPRT) instead of the default passive mode.</summary>
    public bool FtpActiveMode { get; set; }

    /// <summary>How long to wait for a connection, a response or more data.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    public int MaxConnectionsPerServer { get; set; } = 16;
    public string UserAgent { get; set; } = DefaultUserAgent;

    public const string DefaultUserAgent = "Baton/1.5";

    /// <summary>
    /// The default of an earlier version ("Baton/1.2", or "DownloadManager/1.0" from before the rename), saved as is: it
    /// follows the version, a custom value does not.
    /// </summary>
    public static bool IsEarlierDefaultUserAgent(string value) =>
        value != DefaultUserAgent && (VersionAfter(value, "Baton/") || VersionAfter(value, "DownloadManager/"));

    private static bool VersionAfter(string value, string product) =>
        value.StartsWith(product, StringComparison.Ordinal)
        && value[product.Length..] is { Length: > 0 } number && number.All(c => char.IsAsciiDigit(c) || c == '.');

    /// <summary>ffmpeg.exe used to put the video and audio of a stream into one MP4; empty = look for it in PATH.</summary>
    public string FfmpegPath { get; set; } = "";

    /// <summary>Show the add dialog for downloads sent by the browser extension instead of starting them directly.</summary>
    public bool ConfirmBrowserDownloads { get; set; } = true;

    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>
    /// Language of the interface as stored: "auto" (follow Windows) or a language code such as "it" or "pt-BR". Kept as it was
    /// read (up to 1.4 it was "Automatic", "English" or "Italian", and a language the app does not have is kept too):
    /// only the settings window writes a new one, and only when the user picks another language.
    /// </summary>
    public string Language { get; set; } = UiLanguage.Automatic;

    /// <summary>
    /// Portable copy only: the user agreed (true) or refused (false) to register it as the browsers' native messaging host,
    /// the one registry entry it may write; null until asked.
    /// </summary>
    public bool? PortableBrowserHost { get; set; }

    /// <summary>Windows notification when a download completes.</summary>
    public bool NotifyOnCompletion { get; set; } = true;

    // After the download

    /// <summary>Compute the hash of every finished file (also without an expected one), with <see cref="HashAlgorithm"/>.</summary>
    public bool ComputeHashOnCompletion { get; set; }

    public string HashAlgorithm { get; set; } = "SHA256";

    /// <summary>Scan every finished file with the antivirus below. Off by default.</summary>
    public bool ScanOnCompletion { get; set; }

    /// <summary>Empty = Windows Defender (MpCmdRun.exe).</summary>
    public string ScannerPath { get; set; } = "";

    public string ScannerArguments { get; set; } = VirusScanner.DefaultArguments;

    /// <summary>Exit codes that mean "threat found" (0 always means clean).</summary>
    public string ScanThreatCodes { get; set; } = VirusScanner.DefaultThreatCodes;

    public int ScanTimeoutSeconds { get; set; } = 300;

    // Updates

    /// <summary>Look for a newer version at <see cref="UpdateUrl"/> when the app starts. Off by default.</summary>
    public bool UpdateCheckEnabled { get; set; }

    /// <summary>A GitHub "latest release" API address, or a JSON manifest (version, notes, url, sha256).</summary>
    // Empty (the default up to 1.1.0) and the never published 1.1.1 default mean the project's own releases.
    public string UpdateUrl
    {
        get;
        set => field = string.IsNullOrWhiteSpace(value) || value.Trim() == LegacyDefaultUpdateUrl ? DefaultUpdateUrl : value;
    } = DefaultUpdateUrl;

    /// <summary>The releases of the project's own repository; checking stays off until the user turns it on.</summary>
    public const string DefaultUpdateUrl = "https://api.github.com/repos/AndreaAzzarello/baton/releases/latest";

    private const string LegacyDefaultUpdateUrl = "https://api.github.com/repos/AndreaAzzarello/DownloadManager/releases/latest";

    /// <summary>The move of folders off the Desktop was proposed once (whatever the answer): it is not proposed again.</summary>
    public bool DesktopRelocationAsked { get; set; }

    /// <summary>The toolbar's buttons in order, by id (see the app's toolbar); empty = the default set.</summary>
    public string ToolbarItems { get; set; } = "";

    public bool ToolbarSmallIcons { get; set; }

    public bool ToolbarShowText { get; set; } = true;

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}

public enum ProxyMode
{
    None,
    System,
    Manual,
    Pac,
}

public enum ProxyType
{
    Http,
    Https,
    Socks5,
}

public enum AppTheme
{
    System,
    Light,
    Dark,
}

public sealed class DownloadFailedException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>403, 404 or 410: the server refuses this address (an expired link, or one connection too many).</summary>
    public int? LinkRefused { get; init; }
}

/// <summary>The remote file no longer matches the partial data on disk.</summary>
public sealed class ResourceChangedException(string message) : Exception(message)
{
    /// <summary>A web page answered where part of the file was asked.</summary>
    public bool Page { get; init; }
}
