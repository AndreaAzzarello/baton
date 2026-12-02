using System.IO;
using System.Reflection;
using Baton.Core.Updates;

namespace Baton.App.Services;

/// <summary>
/// Which build this is: full (carries its own .NET) or lite (needs the shared .NET Desktop Runtime). The build writes the name of
/// its program in a release ("BatonUpdateAsset" assembly metadata, from the BatonFlavor property); how the program is hosted is checked
/// against it, so a label that does not match the real build never picks an update.
/// </summary>
public static class AppFlavor
{
    /// <summary>The target of updates, or null when the label and the real build disagree (no update then).</summary>
    public static UpdateTarget? Current { get; } = UpdateTarget.FromBuild(AssetName(), IsFrameworkDependent());

    /// <summary>True for the lite build (as labelled); the settings say it.</summary>
    public static bool IsLite => Current?.IsLite ?? AssetName() is { } name && name != UpdateChecker.ExeName;

    private static string? AssetName() =>
        typeof(AppFlavor).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BatonUpdateAsset")?.Value;

    /// <summary>
    /// True when the program runs on the shared runtime folder (dotnet\shared\Microsoft.NETCore.App). A self-contained build runs on the
    /// runtime it carries, next to the program: only a lite label is checked against this, so a development build does not matter.
    /// </summary>
    private static bool IsFrameworkDependent() =>
        System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()
            .Contains(Path.Combine("shared", "Microsoft.NETCore.App"), StringComparison.OrdinalIgnoreCase);
}
