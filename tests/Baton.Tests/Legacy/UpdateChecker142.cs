// A faithful copy of the update checker of 1.4.2 (the text between the markers is `git show v1.4.2:src/Baton.Core/Updates/Updates.cs`
// with only the class name changed), so a test can say what that version does with a feed. Do not edit it: the test
// UpdateChecker142_IsTheCopyOfTheTaggedCode compares its text with the hash of the tagged code.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Baton.Core.Updates;
using Resources = Baton.Core.Resources;

namespace Baton.Tests.Legacy;

// ---- begin v1.4.2 ----
/// <summary>
/// Reads the update address: a GitHub "latest release" (api.github.com/repos/OWNER/REPO/releases/latest), whose
/// executable asset comes with a "&lt;exe&gt;.sha256" asset holding its hash and a "&lt;exe&gt;.sig" asset holding the
/// author's signature, or a small JSON manifest
/// { "version": "1.1.0", "notes": "…", "url": "https://…/Baton.exe", "sha256": "…", "signature": "…" }.
/// Without a SHA-256 and a valid signature (<see cref="UpdateSignature"/>) an update is never offered. Only https
/// addresses are used (http only for this computer, for tests).
/// </summary>
public static partial class UpdateChecker142
{
    /// <summary>The program in a release; up to 1.1 it was called DownloadManager.exe.</summary>
    public const string ExeName = "Baton.exe";
    public const string LegacyExeName = "DownloadManager.exe";

    private const int MaxManifestBytes = 1024 * 1024;
    private const int MaxSignatureBytes = 4 * 1024;

    /// <param name="keys">The accepted signing keys; the ones built into the app when null (tests pass their own).</param>
    public static async Task<UpdateInfo?> CheckAsync(HttpClient http, string address, Version current, CancellationToken ct,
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
        var update = gitHub ? await FromGitHubAsync(http, root, version, keys, ct) : FromManifest(root, url, version, keys);
        return update with { Extension = await ExtensionOfAsync(http, root, gitHub, url, version, ct) };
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

    private static UpdateInfo FromManifest(JsonElement root, Uri baseUrl, Version version, IReadOnlyList<ReleaseKey> keys)
    {
        var download = Text(root, "url") is { } link && Uri.TryCreate(baseUrl, link, out var u) ? Allowed(u.AbsoluteUri) : null;
        var sha = Text(root, "sha256")?.Trim().ToLowerInvariant();
        if (download is null || sha is null || !IsSha256(sha))
            throw new UpdateException(Resources.Strings.UpdateErrorNoHash, unverifiable: true);
        var name = Path.GetFileName(download.AbsolutePath);
        CheckSignature(Text(root, "signature"), "\"signature\"", version, name, sha, keys);
        return new UpdateInfo(version, Text(root, "notes") ?? "", download, sha, name);
    }

    /// <summary>Refuses an update whose signature is missing, or is not a valid one by an accepted key.</summary>
    private static void CheckSignature(string? signatures, string where, Version version, string file, string sha, IReadOnlyList<ReleaseKey> keys)
    {
        if (string.IsNullOrWhiteSpace(signatures))
            throw new UpdateException(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorNoSignature, where, version.ToString(3)),
                unverifiable: true);
        if (!UpdateSignature.Verify(signatures, version, file, sha, keys))
            throw new UpdateException(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorBadSignature, version.ToString(3)),
                unverifiable: true);
    }

    private static async Task<UpdateInfo> FromGitHubAsync(HttpClient http, JsonElement root, Version version, IReadOnlyList<ReleaseKey> keys,
        CancellationToken ct)
    {
        var notes = Text(root, "body") ?? "";
        var assets = Assets(root);
        var exe = assets.FirstOrDefault(a => a.Name.Equals(ExeName, StringComparison.OrdinalIgnoreCase));
        if (exe.Url is null)
            exe = assets.FirstOrDefault(a => a.Name.Equals(LegacyExeName, StringComparison.OrdinalIgnoreCase));
        if (exe.Url is null)
            exe = assets.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        if (exe.Url is null || Allowed(exe.Url) is not { } download)
            throw new UpdateException(Resources.Strings.UpdateErrorNoExe);

        // The hash comes only from the "<exe>.sha256" asset.
        var sha = await AssetTextAsync(http, assets, exe.Name + ".sha256", 4 * 1024, ct) is { } shaText ? ShaFromAsset(shaText, exe.Name) : null;
        if (sha is null)
            throw new UpdateException(string.Format(CultureInfo.CurrentCulture, Resources.Strings.UpdateErrorNoShaAsset, exe.Name + ".sha256", version.ToString(3)),
                unverifiable: true);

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
// ---- end v1.4.2 ----
