using System.Diagnostics;

namespace Baton.Tests;

/// <summary>
/// The texts of the app and of the extension come from <c>locales/</c> through two generators. A translation that changes a
/// JSON file without running them would ship the old texts: this fails the build instead (CI runs these tests too).
/// </summary>
public sealed class LocaleFilesTests
{
    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "Baton.slnx")))
            dir = dir.Parent;
        return dir.FullName;
    }

    private static string? Python() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(folder => !folder.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) // the Store's stub opens the Store
            .SelectMany(folder => new[] { "python.exe", "py.exe" }.Select(exe => Path.Combine(folder.Trim('"'), exe)))
            .FirstOrDefault(File.Exists);

    private static async Task<(int Code, string Output)> Run(params string[] arguments)
    {
        var python = Python();
        if (python is null)
        {
            Assert.Fail("Python 3 is needed to check the generated texts (python tools/make_resx.py src --check).");
            return (1, "");
        }
        var info = new ProcessStartInfo(python)
        {
            WorkingDirectory = RepoRoot(), RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        info.ArgumentList.Add("-I");
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await output + await errors);
    }

    [Fact]
    public async Task AppTexts_MatchLocales()
    {
        var (code, output) = await Run("tools/make_resx.py", "src", "--check");
        Assert.True(code == 0, output);
    }

    [Fact]
    public async Task ExtensionTexts_MatchLocales()
    {
        var (code, output) = await Run("tools/make_locales.py", "extension", "--check");
        Assert.True(code == 0, output);
    }
}
