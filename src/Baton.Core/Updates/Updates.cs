using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Baton.Core.Updates;

/// <summary>A newer version found at the update address; <paramref name="Extension"/> is null for a release without the extension's package (before 1.3.3).</summary>
public sealed record UpdateInfo(Version Version, string Notes, Uri Download, string Sha256, string Name, ExtensionAsset? Extension = null,
    UpdateTarget? Target = null);

/// <summary>What is wrong when a check or an update does not go through.</summary>
public enum UpdateProblem
{
    /// <summary>The ordinary case: an error to show when the user asked, to log otherwise.</summary>
    Failed,

    /// <summary>A newer version exists but cannot be verified (no SHA-256, no valid signature, a file that is not this build's): told even after an automatic check, once per release.</summary>
    Unverifiable,

    /// <summary>A newer version exists but not for this build (a release without the lite build, or one for another .NET): told even after an automatic check, once per release.</summary>
    NotForThisVariant,
}

public sealed class UpdateException : Exception
{
    public UpdateException(string message, Exception? inner = null, bool unverifiable = false)
        : this(message, unverifiable ? UpdateProblem.Unverifiable : UpdateProblem.Failed, inner)
    {
    }

    public UpdateException(string message, UpdateProblem problem, Exception? inner = null) : base(message, inner) => Problem = problem;

    public UpdateProblem Problem { get; }

    /// <summary>A newer version exists but cannot be verified (no SHA-256): the user is told even after an automatic check.</summary>
    public bool Unverifiable => Problem == UpdateProblem.Unverifiable;

    /// <summary>The release the problem is about, when known.</summary>
    public Version? Release { get; init; }

    /// <summary>Whether an automatic check says it (once per <see cref="ReportKey"/>) instead of staying silent.</summary>
    public bool ToldAfterAutomaticCheck => Problem != UpdateProblem.Failed;

    /// <summary>What "told once" is remembered by: the kind of problem and the release, not the wording (a change of language is not a new problem).</summary>
    public string ReportKey => Release is { } release ? $"{Problem}:{release.ToString(3)}" : $"{Problem}:{Message}";
}

/// <summary>
/// Reads the update address: a GitHub "latest release" (api.github.com/repos/OWNER/REPO/releases/latest), whose
/// executable asset comes with a "&lt;exe&gt;.sha256" asset holding its hash and a "&lt;exe&gt;.sig" asset holding the
/// author's signature, or a small JSON manifest
/// { "version": "1.1.0", "notes": "…", "url": "https://…/Baton.exe", "sha256": "…", "signature": "…" }.
/// Without a SHA-256 and a valid signature (<see cref="UpdateSignature"/>) an update is never offered. Only https
/// addresses are used (http only for this computer, for tests).
/// </summary>
public static partial class UpdateChecker
{
    /// <summary>The program in a release; up to 1.1 it was called DownloadManager.exe.</summary>
    public const string ExeName = "Baton.exe";
    public const string LegacyExeName = "DownloadManager.exe";

    private const int MaxManifestBytes = 1024 * 1024;
    private const int MaxSignatureBytes = 4 * 1024;

    /// <param name="keys">The accepted signing keys; the ones built into the app when null (tests pass their own).</param>
    public static async Task<UpdateInfo?> CheckAsync(HttpClient http, string address, Version current, UpdateTarget target, CancellationToken ct,
        IReadOnlyList<ReleaseKey>? keys = null)
    {
        keys ??= UpdateSignature.Trusted;
        var url = Allowed(address) ?? throw new UpdateException(Resources.Strings.UpdateErrorAddress);
        var root = ParseRelease(await GetTextAsync(http, url, MaxManifestBytes, ct));
        var gitHub = root.TryGetProperty("tag_name", out _);
        // The version first: a release that is not newer is never reported, whatever it lacks.
        var version = ParseVersion(Text(root, gitHub ? "tag_name" : "version")) ?? throw new UpdateException(Resources.Strings.UpdateErrorNoRelease);
        if (version <= Normalize(current))
            return null;
        var update = gitHub ? await FromGitHubAsync(http, root, version, target, keys, ct) : FromManifest(root, url, version, target, keys);
        return update with { Extension = await ExtensionOfAsync(http, root, gitHub, url, version, ct), Target = target };
    }

    /// <summary>
    /// The extension's package of the release of <paramref name="version"/> itself, for a program that finds an older
    /// extension next to it (an update made by 1.3.2 or earlier replaced only Baton.exe). A GitHub "latest" address is
    /// turned into that version's tag; any other address counts only when it describes that very version. Null when the
    /// release has no package.
    /// </summary>
    public static async Task<ExtensionAsset?> ExtensionOfAsync(HttpClient http, string address, Version version, CancellationToken ct)
    {
        version = Normalize(version);
        var url = ReleaseAddressFor(Allowed(address) ?? throw new UpdateException(Resources.Strings.UpdateErrorAddress), version);
        var root = ParseRelease(await GetTextAsync(http, url, MaxManifestBytes, ct));
        var gitHub = root.TryGetProperty("tag_name", out _);
        return ParseVersion(Text(root, gitHub ? "tag_name" : "version")) == version ? await ExtensionOfAsync(http, root, gitHub, url, version, ct) : null;
    }

    /// <summary>The release as a JSON object; anything else (not JSON, a list, a number) is not a release.</summary>
    private static JsonElement ParseRelease(string text)
    {
        try
        {
            var root = JsonDocument.Parse(text).RootElement;
            return root.ValueKind == JsonValueKind.Object ? root : throw new UpdateException(Resources.Strings.UpdateErrorNoRelease);
        }
        catch (JsonException ex)
        {
            throw new UpdateException(Resources.Strings.UpdateErrorNoRelease, ex);
        }
    }

    /// <summary>GitHub's ".../releases/latest" becomes ".../releases/tags/v&lt;version&gt;"; any other address stays as it is.</summary>
    public static Uri ReleaseAddressFor(Uri address, Version version)
    {
        const string latest = "/releases/latest";
        return address.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) && address.AbsolutePath.EndsWith(latest, StringComparison.OrdinalIgnoreCase)
            ? new Uri(address, address.AbsolutePath[..^latest.Length] + "/releases/tags/v" + Normalize(version).ToString(3))
            : address;
    }

    private static async Task<ExtensionAsset?> ExtensionOfAsync(HttpClient http, JsonElement root, bool gitHub, Uri baseUrl, Version version, CancellationToken ct)
    {
        var name = ExtensionPackage.NameFor(version);
        if (!gitHub)
        {
            if (!root.TryGetProperty("extension", out var package) || package.ValueKind != JsonValueKind.Object)
                return null;
            var link = Text(package, "url") is { } u && Uri.TryCreate(baseUrl, u, out var resolved) ? Allowed(resolved.AbsoluteUri) : null;
            return new ExtensionAsset(name, link,
                Text(package, "sha256")?.Trim().ToLowerInvariant(), Text(package, "signature"));
        }
        var assets = Assets(root);
        var zip = assets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (zip.Url is null)
            return null;
        var shaText = await AssetTextAsync(http, assets, name + ".sha256", 4 * 1024, ct);
        return new ExtensionAsset(name, Allowed(zip.Url), shaText is null ? null : ShaFromAsset(shaText, name),
            await AssetTextAsync(http, assets, name + ".sig", MaxSignatureBytes, ct));
    }

    private static List<(string Name, string? Url)> Assets(JsonElement root) =>
        root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(a => (Name: Text(a, "name") ?? "", Url: Text(a, "browser_download_url"))).ToList()
            : [];

    /// <summary>The text of a small release asset, or null when it is missing or not readable.</summary>
    private static async Task<string?> AssetTextAsync(HttpClient http, List<(string Name, string? Url)> assets, string name, int limit, CancellationToken ct)
    {
        var asset = assets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (asset.Url is null || Allowed(asset.Url) is not { } url)
            return null;
        try
        {
            return await GetTextAsync(http, url, limit, ct);
        }
        catch (Exception ex) when (ex is UpdateException or HttpRequestException)
        {
            return null; // listed but not readable: as unverifiable as a missing one
        }
    }

    /// <summary>
    /// The manifest keeps the full build at its top level, as every version since 1.1 reads it (older versions ignore what they do not
    /// know); the lite build is "variants.lite" with its own url, sha256 and signature, under the top level's version and notes.
    /// A build takes only its own entry and only a program with its own name: there is no fallback from one build to the other.
    /// </summary>
    private static UpdateInfo FromManifest(JsonElement root, Uri baseUrl, Version version, UpdateTarget target, IReadOnlyList<ReleaseKey> keys)
    {
        var entry = root;
        if (target.IsLite
            && !(root.TryGetProperty("variants", out var variants) && variants.ValueKind == JsonValueKind.Object
                 && variants.TryGetProperty("lite", out entry) && entry.ValueKind == JsonValueKind.Object))
            throw NoLite(version);
        var download = Text(entry, "url") is { } link && Uri.TryCreate(baseUrl, link, out var u) ? Allowed(u.AbsoluteUri) : null;
        var sha = Text(entry, "sha256")?.Trim().ToLowerInvariant();
        if (download is null || sha is null || !IsSha256(sha))
            throw new UpdateException(Resources.Strings.UpdateErrorNoHash, unverifiable: true) { Release = version };
        // The last segment of the address, unescaped: what the program is called in the release, and so what the signature covers.
        var name = Uri.UnescapeDataString(Path.GetFileName(download.AbsolutePath));
        if (!target.Accepts(name))
            throw WrongVariant(name, version);
        CheckSignature(Text(entry, "signature"), "\"signature\"", version, target.IsLite ? target.AssetName : name, sha, keys);
        return new UpdateInfo(version, Text(root, "notes") ?? "", download, sha, name);
    }

    private static UpdateException NoLite(Version version) =>
        new(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorNoLite, version.ToString(3)), UpdateProblem.NotForThisVariant) { Release = version };

    private static UpdateException WrongVariant(string name, Version version) =>
        new(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorWrongVariant, name), UpdateProblem.Unverifiable) { Release = version };

    /// <summary>The lite build is not in the release: say which .NET its lite build is for when it has one for another, else that it has none.</summary>
    private static UpdateException LiteMissing(Version version, UpdateTarget target, IEnumerable<string> assetNames) =>
        assetNames.Select(UpdateTarget.LiteMajorOf).Where(m => m is not null && m != target.LiteMajor).Max() is { } other
            ? new UpdateException(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorLiteRuntime, version.ToString(3), other),
                UpdateProblem.NotForThisVariant) { Release = version }
            : NoLite(version);

    /// <summary>Refuses an update whose signature is missing, or is not a valid one by an accepted key.</summary>
    private static void CheckSignature(string? signatures, string where, Version version, string file, string sha, IReadOnlyList<ReleaseKey> keys)
    {
        if (string.IsNullOrWhiteSpace(signatures))
            throw new UpdateException(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorNoSignature, where, version.ToString(3)),
                UpdateProblem.Unverifiable) { Release = version };
        if (!UpdateSignature.Verify(signatures, version, file, sha, keys))
            throw new UpdateException(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorBadSignature, version.ToString(3)),
                UpdateProblem.Unverifiable) { Release = version };
    }

    /// <summary>
    /// The program of <paramref name="target"/> in a GitHub release, by its exact name: "Baton.exe" (or the old "DownloadManager.exe") for
    /// the full build, "Baton-lite-net&lt;major&gt;.exe" for the lite one. No other .exe is ever taken (an installer, the command line,
    /// the other build), and the lite build never falls back to the full one.
    /// </summary>
    private static async Task<UpdateInfo> FromGitHubAsync(HttpClient http, JsonElement root, Version version, UpdateTarget target,
        IReadOnlyList<ReleaseKey> keys, CancellationToken ct)
    {
        var notes = Text(root, "body") ?? "";
        var assets = Assets(root);
        (string Name, string? Url) exe;
        if (target.IsLite)
        {
            exe = assets.FirstOrDefault(a => string.Equals(a.Name, target.AssetName, StringComparison.Ordinal));
            if (exe.Url is null || Allowed(exe.Url) is null)
                throw LiteMissing(version, target, assets.Select(a => a.Name));
        }
        else
        {
            exe = assets.FirstOrDefault(a => a.Name.Equals(ExeName, StringComparison.OrdinalIgnoreCase));
            if (exe.Url is null)
                exe = assets.FirstOrDefault(a => a.Name.Equals(LegacyExeName, StringComparison.OrdinalIgnoreCase));
        }
        if (exe.Url is null || Allowed(exe.Url) is not { } download)
            throw new UpdateException(Resources.Strings.UpdateErrorNoExe) { Release = version };

        // The hash comes only from the "<exe>.sha256" asset.
        var sha = await AssetTextAsync(http, assets, exe.Name + ".sha256", 4 * 1024, ct) is { } shaText ? ShaFromAsset(shaText, exe.Name) : null;
        if (sha is null)
            throw new UpdateException(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorNoShaAsset, exe.Name + ".sha256", version.ToString(3)),
                UpdateProblem.Unverifiable) { Release = version };

        var signatures = await AssetTextAsync(http, assets, exe.Name + ".sig", MaxSignatureBytes, ct);
        CheckSignature(signatures, exe.Name + ".sig", version, exe.Name, sha, keys);
        return new UpdateInfo(version, notes, download, sha, exe.Name);
    }

    /// <summary>
    /// The hash in a ".sha256" file as the usual tools write it: "hash  name" (sha256sum), "SHA256 (name) = hash" (BSD),
    /// certutil's output, or the bare hash from PowerShell. Null when there is none, or when the file names another file of
    /// the same kind (another program for a ".exe", another package for a ".zip").
    /// </summary>
    public static string? ShaFromAsset(string text, string exeName)
    {
        var tokens = text.Split((char[])[' ', '\t', '\r', '\n', '(', ')', '=', '*', ':'], StringSplitOptions.RemoveEmptyEntries);
        var kind = Path.GetExtension(exeName);
        if (tokens.Any(t => t.EndsWith(kind, StringComparison.OrdinalIgnoreCase) && !t.Equals(exeName, StringComparison.OrdinalIgnoreCase)))
            return null;
        return tokens.FirstOrDefault(IsSha256)?.ToLowerInvariant();
    }

    /// <summary>The address if it may be used: https, or http to this computer.</summary>
    public static Uri? Allowed(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0)
            return null;
        if (uri.Scheme == "https")
            return uri;
        return uri.Scheme == "http" && uri.IsLoopback ? uri : null;
    }

    public static Version? ParseVersion(string? text)
    {
        var match = VersionText().Match(text ?? "");
        return match.Success && Version.TryParse(match.Value, out var v) ? Normalize(v) : null;
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    public static bool IsSha256(string? hex) => hex is { Length: 64 } && hex.All(Uri.IsHexDigit);

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static async Task<string> GetTextAsync(HttpClient http, Uri url, int limit, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json, application/json;q=0.9, */*;q=0.5");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new UpdateException(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorStatus, (int)response.StatusCode));
        if (response.Content.Headers.ContentLength > limit)
            throw new UpdateException(Resources.Strings.UpdateErrorTooLarge);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length > limit)
            throw new UpdateException(Resources.Strings.UpdateErrorTooLarge);
        using var reader = new StreamReader(new MemoryStream(bytes), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"\d+\.\d+(\.\d+)?")]
    private static partial Regex VersionText();

}

/// <summary>
/// Puts an update in place safely. The new executable is downloaded next to the data, verified (SHA-256, and that it
/// is a Windows program), then the running executable is renamed to "Baton.exe.old" (Windows allows renaming
/// a running program) and the new one takes its name. The old version, started as a watcher, then starts the new one
/// and waits for it to report that it started; if it closes or does not report within the time allowed, the old
/// version is put back and started again. "Restore previous version" does the same swap by hand.
/// </summary>
public static class UpdateInstaller
{
    public const long MaxUpdateBytes = 600L * 1024 * 1024;
    public const string WatchArgument = "--update-watch";
    public const string UpdatedArgument = "--updated";

    public static string BackupOf(string exe) => exe + ".old";

    /// <summary>Downloads the update to <paramref name="folder"/> and checks it; the path of the verified file.</summary>
    public static async Task<string> DownloadAsync(HttpClient http, UpdateInfo update, string folder, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, "Baton.new.exe");
        var temp = target + ".part";
        using (var response = await http.GetAsync(update.Download, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            if (!response.IsSuccessStatusCode)
                throw new UpdateException(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorStatus, (int)response.StatusCode));
            var total = response.Content.Headers.ContentLength;
            if (total > MaxUpdateBytes)
                throw new UpdateException(Resources.Strings.UpdateErrorTooLarge);
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
            var buffer = new byte[1 << 16];
            long written = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                written += read;
                if (written > MaxUpdateBytes)
                    throw new UpdateException(Resources.Strings.UpdateErrorTooLarge);
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                if (total is > 0)
                    progress?.Report((double)written / total.Value);
            }
        }
        try
        {
            await VerifyAsync(temp, update.Sha256, ct);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
        File.Move(temp, target, overwrite: true);
        return target;
    }

    public static async Task VerifyAsync(string file, string sha256, CancellationToken ct)
    {
        string actual;
        await using (var stream = File.OpenRead(file))
            actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
            throw new UpdateException(Resources.Strings.UpdateErrorHashMismatch);
        await using var check = File.OpenRead(file);
        if (check.ReadByte() != 'M' || check.ReadByte() != 'Z')
            throw new UpdateException(Resources.Strings.UpdateErrorNotProgram);
    }

    /// <summary>
    /// The downloaded program is the version and the build that was offered: its file version is <paramref name="update"/>'s and its
    /// description says lite exactly when the target is lite. A program of another build (a lite one signed under the wrong name, say)
    /// is never put in place, whatever its hash says.
    /// </summary>
    public static void CheckDownloaded(string file, UpdateInfo update)
    {
        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(file);
        CheckDownloaded(VersionOf(file), info.FileDescription, update);
    }

    /// <summary>The checks of <see cref="CheckDownloaded(string, UpdateInfo)"/> on what the file says about itself.</summary>
    public static void CheckDownloaded(Version fileVersion, string? description, UpdateInfo update)
    {
        var lite = string.Equals(description, UpdateTarget.LiteFileDescription, StringComparison.Ordinal);
        var target = update.Target ?? UpdateTarget.Full;
        if (lite != target.IsLite || fileVersion != update.Version)
            throw new UpdateException(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorWrongVariant, update.Name), UpdateProblem.Unverifiable)
            {
                Release = update.Version,
            };
    }

    /// <summary>Renames the running executable to ".old" and puts the verified update in its place.</summary>
    public static void Swap(string verified, string currentExe)
    {
        var backup = BackupOf(currentExe);
        if (File.Exists(backup))
            File.Delete(backup);
        File.Move(currentExe, backup);
        try
        {
            File.Copy(verified, currentExe);
        }
        catch
        {
            File.Move(backup, currentExe); // nothing changed after all
            throw;
        }
        File.Delete(verified);
    }

    /// <summary>
    /// The previous version is put back; the one that failed is kept as ".failed" for inspection. A version from before
    /// the rename goes back under its own name (<paramref name="restoredExe"/>, DownloadManager.exe).
    /// </summary>
    public static bool Restore(string currentExe, string? restoredExe = null)
    {
        var backup = BackupOf(currentExe);
        if (!File.Exists(backup))
            return false;
        var failed = currentExe + ".failed";
        if (File.Exists(failed))
            File.Delete(failed);
        if (File.Exists(currentExe))
            File.Move(currentExe, failed);
        File.Move(backup, restoredExe ?? currentExe, overwrite: restoredExe is not null);
        return true;
    }

    /// <summary>The first version called Baton: an older program in a backup goes back as DownloadManager.exe.</summary>
    public static readonly Version FirstBatonVersion = new(1, 2, 0);

    /// <summary>A program's file version (major.minor.build); 0.0.0 when it has none.</summary>
    public static Version VersionOf(string path) =>
        System.Diagnostics.FileVersionInfo.GetVersionInfo(path) is { FileMajorPart: var major, FileMinorPart: var minor, FileBuildPart: var build }
            ? new Version(major, minor, build)
            : new Version(0, 0, 0);

    /// <summary>Baton.exe next to <paramref name="legacyExe"/> (DownloadManager.exe, where an update from 1.1 put this version).</summary>
    public static string BatonNextTo(string legacyExe) => Path.Combine(Path.GetDirectoryName(legacyExe)!, UpdateChecker.ExeName);

    /// <summary>
    /// After Baton.exe has started (and so has told a waiting 1.1 watcher it is up), tidies the folder: the copy left
    /// under the old name is removed, and the version it replaced becomes Baton.exe.old, so "restore previous version"
    /// keeps working. An older DownloadManager.exe that was simply next to Baton.exe becomes the previous version.
    /// </summary>
    public static void FinishRename(string batonExe, Func<string, Version?> versionOf)
    {
        var folder = Path.GetDirectoryName(batonExe)!;
        var legacy = Path.Combine(folder, UpdateChecker.LegacyExeName);
        var legacyBackup = BackupOf(legacy);
        var backup = BackupOf(batonExe);
        if (File.Exists(legacy))
        {
            if (versionOf(legacy) >= FirstBatonVersion)
                File.Delete(legacy); // the copy this version ran from before taking its new name
            else if (!File.Exists(backup))
                File.Move(legacy, backup);
        }
        if (File.Exists(legacyBackup) && !File.Exists(backup))
            File.Move(legacyBackup, backup);
    }

    /// <summary>
    /// The watcher's work (run by the previous version): wait for the app that started it to close, start the new
    /// version, and wait for its "started" mark. Restores the previous version when the new one closes or stays silent.
    /// Returns true when the update is in place.
    /// </summary>
    public static async Task<bool> WatchAsync(string currentExe, string marker, Func<Task> waitForOldApp, Func<string, IProcessHandle> start,
        TimeSpan timeout, Action<string> restart, CancellationToken ct = default)
    {
        await waitForOldApp();
        if (File.Exists(marker))
            File.Delete(marker);
        var process = start(currentExe);
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(marker))
                return true;
            if (process.HasExited)
                break;
            await Task.Delay(200, ct);
        }
        if (File.Exists(marker))
            return true;
        process.Kill();
        Restore(currentExe);
        restart(currentExe);
        return false;
    }
}

/// <summary>A started process as the watcher sees it (tests use a fake one).</summary>
public interface IProcessHandle
{
    bool HasExited { get; }
    void Kill();
}

public sealed class ProcessHandle(System.Diagnostics.Process process) : IProcessHandle
{
    public bool HasExited => process.HasExited;

    public void Kill()
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }
}
