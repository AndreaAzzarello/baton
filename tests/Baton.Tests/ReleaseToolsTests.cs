using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Baton.Core.Updates;

namespace Baton.Tests;

/// <summary>
/// The release tools that keep the full and the lite build apart: the names a program may be signed under, the order the assets are
/// uploaded in, and the manifest that old versions can still read.
/// </summary>
public sealed class ReleaseToolsTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dm-tests", "release-tools-" + Guid.NewGuid().ToString("N"));
    private TestFileServer _server = null!;
    private readonly HttpClient _http = new();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _server = await TestFileServer.StartAsync();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "Baton.slnx")))
            dir = dir.Parent;
        return dir.FullName;
    }

    private static string Tool(string name) => Path.Combine(Root(), "tools", name);

    private static async Task<(int Exit, string Output)> PowerShellAsync(params string[] args)
    {
        var info = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            Environment = { ["PSModulePath"] = null, ["SOURCE_DATE_EPOCH"] = "1767225600" },
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass" }.Concat(args))
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3)))
            await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await output + await errors);
    }

    private static Task<(int Exit, string Output)> ScriptAsync(string tool, params string[] args) =>
        PowerShellAsync(["-File", Tool(tool), .. args]);

    private string Make(string name, string content = "x")
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    // ---- which build a program is, by name and by what the file says ----

    [Fact]
    public async Task ABuildIsOnlyEverSignedUnderItsOwnName()
    {
        (string Name, string Description, bool Ok)[] cases =
        [
            ("Baton.exe", "Baton", true),
            ("DownloadManager.exe", "Baton", true),
            ("Baton-lite-net10.exe", "Baton lite", true),
            ("Baton-lite-net9.exe", "Baton lite", true),
            ("Baton.exe", "Baton lite", false),               // the lite program as the full one: what the old versions would install
            ("Baton-lite-net10.exe", "Baton", false),         // the full program under the lite name
            ("DownloadManager.exe", "Baton lite", false),
            ("Baton (1).exe", "Baton lite", false),           // the lite program under a browser's name
            ("baton-lite-net10.exe", "Baton lite", false),    // names are compared exactly
            ("Baton-lite-net100.exe", "Baton lite", false),
            ("Baton-lite-net10.exe.", "Baton lite", false),
            ("Baton-Setup-1.5.0.exe", "Baton Setup", true),   // programs with no build of their own take any name
            ("batonctl.exe", "batonctl", true),
            ("Baton-Setup-1.5.0.exe", "Baton lite", false),
        ];
        var script = new StringBuilder(". '" + Tool("release-names.ps1") + "'\n");
        foreach (var (name, description, _) in cases)
            script.Append($"try {{ Assert-VariantMatches '{description}' '{name}'; 'ok' }} catch {{ 'refused' }}\n");
        var (exit, output) = await PowerShellAsync("-Command", script.ToString());
        Assert.Equal(0, exit);
        var answers = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(cases.Select(c => c.Ok ? "ok" : "refused"), answers);
    }

    [Fact]
    public async Task SignRelease_RefusesANameThatIsNotTheBuilds_BeforeAnyKeyIsTouched()
    {
        // The full program (Baton.exe from the test build) under the lite name: refused before the key folder is read.
        var exe = Directory.GetFiles(Path.Combine(Root(), "src", "Baton.App", "bin"), "Baton.exe", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc).First();
        var asLite = Path.Combine(_dir, "Baton-lite-net10.exe");
        File.Copy(exe, asLite);
        var (exit, output) = await ScriptAsync("sign-release.ps1", "-Exe", asLite, "-Version", "1.5.0", "-KeyFolder", Path.Combine(_dir, "no-keys"));
        Assert.NotEqual(0, exit);
        Assert.Contains("lite build's name", output);
        Assert.False(File.Exists(asLite + ".sig"));

        // -Url writes the full build's manifest: not for anything but Baton.exe.
        var other = Path.Combine(_dir, "Baton-Setup-1.5.0.exe");
        File.Copy(exe, other);
        var (exit2, output2) = await ScriptAsync("sign-release.ps1", "-Exe", other, "-Version", "1.5.0", "-Url", "https://example.org/x.exe", "-KeyFolder", Path.Combine(_dir, "no-keys"));
        Assert.NotEqual(0, exit2);
        Assert.Contains("make-feed", output2);
        Assert.False(File.Exists(Path.Combine(_dir, "latest.json")));
    }

    [Fact]
    public async Task BuildPackages_RefusesALiteExeThatIsNotTheLiteBuild_OrNotNamedLikeIt()
    {
        var root = Root();
        var projectVersion = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "Baton.App", "Baton.App.csproj")).Descendants("Version").First().Value;
        var exe = Directory.GetFiles(Path.Combine(root, "src", "Baton.App", "bin"), "Baton.exe", SearchOption.AllDirectories)
            .Where(f => FileVersionInfo.GetVersionInfo(f).ProductVersion?.StartsWith(projectVersion + "+", StringComparison.Ordinal) == true)
            .OrderByDescending(File.GetLastWriteTimeUtc).First();
        var cli = Directory.GetFiles(Path.Combine(root, "src", "Baton.Cli", "bin"), "batonctl.exe", SearchOption.AllDirectories)
            .Where(f => FileVersionInfo.GetVersionInfo(f).ProductVersion?.StartsWith(projectVersion, StringComparison.Ordinal) == true)
            .OrderByDescending(File.GetLastWriteTimeUtc).First();
        var full = Path.GetDirectoryName(exe)!;
        var wrongName = exe; // Baton.exe is not a lite release name
        var fullAsLite = Path.Combine(_dir, "Baton-lite-net10.exe");
        File.Copy(exe, fullAsLite);

        foreach (var (lite, message) in new[] { (wrongName, "not a lite release name"), (fullAsLite, "not the lite build") })
        {
            var (exit, output) = await ScriptAsync("build-packages.ps1", "-Source", full, "-Cli", cli, "-Out", Path.Combine(_dir, "out"), "-LiteExe", lite, "-SkipInstaller");
            Assert.NotEqual(0, exit);
            Assert.Contains(message, output);
            Assert.Empty(Directory.Exists(Path.Combine(_dir, "out")) ? Directory.GetFiles(Path.Combine(_dir, "out"), "*-portable-lite.zip") : []);
        }
    }

    // ---- the order of the assets ----

    private string[] AssetFiles()
    {
        foreach (var name in new[] { "Baton-lite-net10.exe", "Baton-lite-net10.exe.sig", "Baton-lite-net10.exe.sha256", "Baton-Setup-1.5.0.exe", "Baton-Setup-1.5.0.exe.sig",
                     "batonctl.exe", "Baton.exe.sig", "Baton.exe", "Baton.exe.sha256", "SHA256SUMS.txt", "Baton-1.5.0-portable.zip" })
            Make("assets/" + name);
        return Directory.GetFiles(Path.Combine(_dir, "assets")).Select(Path.GetFileName).ToArray()!;
    }

    /// <summary>The release JSON of the API: the names, in the order given, each with the "sha256:" digest of the file of the same name in assets (or the one given).</summary>
    private string AssetsJson(string name, IEnumerable<string> names, bool wrapped = true, Func<string, string?>? digestOf = null)
    {
        var assets = names.Select(n => new Dictionary<string, string?>
        {
            ["name"] = n,
            ["digest"] = digestOf is null ? "sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, "assets", n)))) : digestOf(n),
        }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value)).ToList();
        return Make(name, wrapped ? JsonSerializer.Serialize(new { tag_name = "v1.5.0", assets }) : JsonSerializer.Serialize(assets));
    }

    [Fact]
    public async Task ReleaseAssets_PutsBatonExeFirst_AndAlone_ThenTheRestInOrdinalOrder()
    {
        AssetFiles();
        var (exit, output) = await ScriptAsync("release-assets.ps1", "-Dir", Path.Combine(_dir, "assets"));
        Assert.Equal(0, exit);
        var all = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(["Baton.exe", "Baton.exe.sha256", "Baton.exe.sig"], all.Take(3));
        Assert.Equal(11, all.Length);
        var rest = all.Skip(3).ToArray();
        Assert.Equal(rest.OrderBy(n => n, StringComparer.Ordinal), rest);
        // The first .exe of the list is Baton.exe: what versions 1.1 and older would take.
        Assert.Equal("Baton.exe", all.First(n => n.EndsWith(".exe", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ReleaseAssets_Check_ComparesNamesAndDigests_NotTheOrder()
    {
        var files = AssetFiles();
        var dir = Path.Combine(_dir, "assets");
        // The API lists assets by name, not in the order they were uploaded: the order is not checked, so the list as the API gives it passes
        // (here the lite build and the installer come before Baton.exe), as an object and as the list of the releases API.
        var byName = files.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(Array.IndexOf(byName, "Baton-lite-net10.exe") < Array.IndexOf(byName, "Baton.exe"));
        foreach (var wrapped in new[] { true, false })
        {
            var (ok, output) = await ScriptAsync("release-assets.ps1", "-Dir", dir, "-Check", AssetsJson("good" + wrapped + ".json", byName, wrapped));
            Assert.True(ok == 0, output);
        }

        var (exit, output2) = await ScriptAsync("release-assets.ps1", "-Dir", dir, "-Check",
            AssetsJson("missing.json", files.Where(n => n != "batonctl.exe").Append("extra.exe"), digestOf: _ => "sha256:" + new string('a', 64)));
        Assert.NotEqual(0, exit);
        Assert.Contains("missing: batonctl.exe", output2);
        Assert.Contains("unexpected: extra.exe", output2);

        // Baton.exe with its .sha256 and .sig must be in the folder to be released at all.
        File.Delete(Path.Combine(dir, "Baton.exe.sig"));
        var (exit3, output3) = await ScriptAsync("release-assets.ps1", "-Dir", dir, "-Check", AssetsJson("nosig.json", files.Where(n => n != "Baton.exe.sig")));
        Assert.NotEqual(0, exit3);
        Assert.Contains("not in -Dir: Baton.exe.sig", output3);
    }

    [Fact]
    public async Task ReleaseAssets_Check_RefusesADigestThatIsNotTheSignedFile_OrNoDigestAtAll()
    {
        var files = AssetFiles();
        var dir = Path.Combine(_dir, "assets");
        var (wrong, outputWrong) = await ScriptAsync("release-assets.ps1", "-Dir", dir, "-Check",
            AssetsJson("wrong.json", files, digestOf: n => n == "batonctl.exe" ? "sha256:" + new string('0', 64) : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(dir, n))))));
        Assert.NotEqual(0, wrong);
        Assert.Contains("digest differs from the local file: batonctl.exe", outputWrong);

        var (none, outputNone) = await ScriptAsync("release-assets.ps1", "-Dir", dir, "-Check",
            AssetsJson("nodigest.json", files, digestOf: n => n == "Baton.exe" ? null : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(dir, n))))));
        Assert.NotEqual(0, none);
        Assert.Contains("no sha256 digest reported for: Baton.exe", outputNone);
    }

    // ---- the manifest ----

    private static readonly ECDsa Signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private static ReleaseKey Key()
    {
        var q = Signer.ExportParameters(false).Q;
        return ReleaseKey.FromBase64(Convert.ToBase64String([.. q.X!, .. q.Y!]))!;
    }

    /// <summary>A file with its .sha256 and .sig as tools\sign-release.ps1 writes them (here signed with the test's key).</summary>
    private byte[] Signed(string folder, string name, string version, int seed, string? hashAs = null, string? signedVersion = null)
    {
        var bytes = TestFileServer.RandomBytes(60_000, seed);
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var directory = Path.Combine(_dir, folder);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, name), bytes);
        File.WriteAllText(Path.Combine(directory, name + ".sha256"), (hashAs ?? sha) + "  " + name + "\n");
        var signature = Signer.SignData(Encoding.UTF8.GetBytes(UpdateSignature.Statement(Version.Parse(version), name, sha)), HashAlgorithmName.SHA256);
        File.WriteAllText(Path.Combine(directory, name + ".sig"), $"# {name} {signedVersion ?? version}\n{Key().Id} {Convert.ToBase64String(signature)}\n");
        return bytes;
    }

    private string FilesUrl => _server.BaseUrl + "/files";

    [Fact]
    public async Task MakeFeed_WritesAManifestOldVersionsStillRead_AndTheLiteBuildReadsItsOwnEntry()
    {
        var full = Signed("feed", "Baton.exe", "1.5.0", 1);
        var lite = Signed("feed", "Baton-lite-net10.exe", "1.5.0", 2);
        Signed("feed", "baton-extension-1.5.0.zip", "1.5.0", 3);
        foreach (var name in new[] { "Baton.exe", "Baton-lite-net10.exe", "baton-extension-1.5.0.zip" })
            _server.Add(name, new ServedFile { Content = File.ReadAllBytes(Path.Combine(_dir, "feed", name)) });

        var (exit, output) = await ScriptAsync("make-feed.ps1", "-Dir", Path.Combine(_dir, "feed"), "-BaseUrl", FilesUrl, "-Notes", "Novità");
        Assert.True(exit == 0, output);
        var feed = _server.Add("latest.json", new ServedFile { Content = File.ReadAllBytes(Path.Combine(_dir, "feed", "latest.json")), ContentType = "application/json" });
        var keys = new[] { Key() };

        // Versions up to 1.4.2 (the copy of its code) take the top level: the full build.
        var old = (await Legacy.UpdateChecker142.CheckAsync(_http, feed, new Version(1, 4, 2), default, keys))!;
        Assert.Equal(("Baton.exe", Convert.ToHexStringLower(SHA256.HashData(full))), (old.Name, old.Sha256));
        // This version: each build its own entry, and the extension package too.
        var f = (await UpdateChecker.CheckAsync(_http, feed, new Version(1, 4, 2), UpdateTarget.Full, default, keys))!;
        Assert.Equal(("Baton.exe", "Novità"), (f.Name, f.Notes));
        Assert.Equal("baton-extension-1.5.0.zip", f.Extension?.Name);
        var l = (await UpdateChecker.CheckAsync(_http, feed, new Version(1, 4, 2), UpdateTarget.Lite(10), default, keys))!;
        Assert.Equal(("Baton-lite-net10.exe", Convert.ToHexStringLower(SHA256.HashData(lite))), (l.Name, l.Sha256));
        Assert.Equal("baton-extension-1.5.0.zip", l.Extension?.Name);
    }

    [Fact]
    public async Task MakeFeed_WithoutALiteBuild_WritesNoVariants()
    {
        Signed("plain", "Baton.exe", "1.5.0", 4);
        var (exit, output) = await ScriptAsync("make-feed.ps1", "-Dir", Path.Combine(_dir, "plain"), "-BaseUrl", FilesUrl);
        Assert.True(exit == 0, output);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "plain", "latest.json")));
        Assert.False(json.RootElement.TryGetProperty("variants", out _));
        Assert.EndsWith("/Baton.exe", json.RootElement.GetProperty("url").GetString());
    }

    [Theory]
    [InlineData("versions", "signed as 1.5.1")]
    [InlineData("hash", "says")]
    [InlineData("nofull", "Baton.exe.sha256 is missing")]
    [InlineData("twolites", "More than one lite build")]
    [InlineData("insecure", "must be https")]
    public async Task MakeFeed_StopsOnAMixedUpRelease(string problem, string message)
    {
        var folder = "bad-" + problem;
        Signed(folder, "Baton.exe", "1.5.0", 5, hashAs: problem == "hash" ? new string('a', 64) : null);
        Signed(folder, "Baton-lite-net10.exe", "1.5.0", 6, signedVersion: problem == "versions" ? "1.5.1" : null);
        if (problem == "twolites")
            Signed(folder, "Baton-lite-net11.exe", "1.5.0", 7);
        if (problem == "nofull")
            File.Delete(Path.Combine(_dir, folder, "Baton.exe.sha256"));
        var (exit, output) = await ScriptAsync("make-feed.ps1", "-Dir", Path.Combine(_dir, folder), "-BaseUrl", problem == "insecure" ? "http://example.org/x" : FilesUrl);
        Assert.NotEqual(0, exit);
        Assert.Contains(message, output);
        Assert.False(File.Exists(Path.Combine(_dir, folder, "latest.json")));
    }
}
