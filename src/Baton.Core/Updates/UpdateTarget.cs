using System.Text.RegularExpressions;

namespace Baton.Core.Updates;

/// <summary>
/// Which build of Baton an update is for: the full one (self-contained, asset "Baton.exe") or the lite one (framework-dependent,
/// asset "Baton-lite-net&lt;major&gt;.exe", which needs the .NET Desktop Runtime of that major). On disk the program is always
/// called Baton.exe; the asset name is what the release carries and what the release signature covers. The two states are the only ones
/// that exist: a full build has no runtime major and a lite one always has one.
/// </summary>
public sealed partial class UpdateTarget : IEquatable<UpdateTarget>
{
    public const string LiteFileDescription = "Baton lite";

    private UpdateTarget(int? liteMajor) => LiteMajor = liteMajor;

    public static UpdateTarget Full { get; } = new(null);

    public static UpdateTarget Lite(int major) =>
        major is >= 1 and <= 99 ? new UpdateTarget(major) : throw new ArgumentOutOfRangeException(nameof(major));

    public bool IsLite => LiteMajor is not null;

    /// <summary>The .NET major the lite build runs on; null for the full build.</summary>
    public int? LiteMajor { get; }

    /// <summary>The program's name in a release: the signed file name.</summary>
    public string AssetName => LiteMajor is { } major ? LiteAssetName(major) : UpdateChecker.ExeName;

    public static string LiteAssetName(int major) => $"Baton-lite-net{major}.exe";

    /// <summary>
    /// True when <paramref name="name"/> is this build's program in a release. The lite name is compared exactly; the full build
    /// keeps accepting "Baton.exe" and the old "DownloadManager.exe" in any case, as before.
    /// </summary>
    public bool Accepts(string name) =>
        LiteMajor is not null
            ? string.Equals(name, AssetName, StringComparison.Ordinal)
            : name.Equals(UpdateChecker.ExeName, StringComparison.OrdinalIgnoreCase) || name.Equals(UpdateChecker.LegacyExeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The runtime major in a lite asset's name ("Baton-lite-net11.exe" is 11); null for any other name. Used only to pick the message.</summary>
    public static int? LiteMajorOf(string name) =>
        LiteName().Match(name) is { Success: true } m ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;

    /// <summary>
    /// The build's target from the asset name its build wrote ("Baton.exe" or "Baton-lite-net10.exe") and from how it is hosted.
    /// A lite build must run on the shared runtime: one that carries its own (a build label that disagrees with the real build)
    /// gets null, and the app does not update. A missing or unknown name is the full build (development builds).
    /// </summary>
    public static UpdateTarget? FromBuild(string? assetName, bool frameworkDependent)
    {
        var major = assetName is null ? null : LiteMajorOf(assetName);
        if (major is null || assetName != LiteAssetName(major.Value))
            return Full;
        return frameworkDependent ? Lite(major.Value) : null;
    }

    public bool Equals(UpdateTarget? other) => other is not null && LiteMajor == other.LiteMajor;

    public override bool Equals(object? obj) => Equals(obj as UpdateTarget);

    public override int GetHashCode() => LiteMajor ?? 0;

    public override string ToString() => AssetName;

    [GeneratedRegex(@"^Baton-lite-net([1-9][0-9]?)\.exe$", RegexOptions.CultureInvariant)]
    private static partial Regex LiteName();
}
