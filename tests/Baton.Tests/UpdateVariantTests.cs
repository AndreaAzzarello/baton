using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Baton.Core.Updates;

namespace Baton.Tests;

/// <summary>The full and the lite build of Baton: exact asset names, a feed both can read, and no signature that passes across builds.</summary>
public sealed class UpdateVariantTests : IAsyncLifetime
{
    private TestFileServer _server = null!;
    private readonly HttpClient _http = new();
    private static readonly Version Current = new(1, 4, 2);
    private static readonly UpdateTarget Lite10 = UpdateTarget.Lite(10);

    public async Task InitializeAsync() => _server = await TestFileServer.StartAsync();

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
    }

    private static readonly ECDsa Signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly ReleaseKey[] Keys = [KeyOf(Signer)];

    private static ReleaseKey KeyOf(ECDsa key)
    {
        var q = key.ExportParameters(false).Q;
        return ReleaseKey.FromBase64(Convert.ToBase64String([.. q.X!, .. q.Y!]))!;
    }

    private static byte[] Exe(int seed)
    {
        var bytes = TestFileServer.RandomBytes(120_000, seed);
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        return bytes;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>A ".sig" text as tools\sign-release.ps1 writes it.</summary>
    private static string Sign(string version, string file, byte[] exe) =>
        $"{KeyOf(Signer).Id} {Convert.ToBase64String(Signer.SignData(Encoding.UTF8.GetBytes(UpdateSignature.Statement(Version.Parse(version), file, Sha(exe))), HashAlgorithmName.SHA256))}\n";

    private string Serve(string name, string text, string type = "application/json") =>
        _server.Add(name, new ServedFile { Content = Encoding.UTF8.GetBytes(text), ContentType = type });

    private static readonly byte[] FullExe = Exe(101);
    private static readonly byte[] LiteExe = Exe(102);

    /// <summary>The assets of a release the way tools\release-assets.ps1 orders them: Baton.exe first.</summary>
    private string Asset(string name, byte[] exe, string version, string? signedAs = null, byte[]? signedBytes = null, string? shaAs = null)
    {
        var url = _server.Add(name, new ServedFile { Content = exe });
        var sha = Serve(name + ".sha256", $"{Sha(exe)}  {shaAs ?? name}\n", "text/plain");
        var sig = Serve(name + ".sig", Sign(version, signedAs ?? name, signedBytes ?? exe), "text/plain");
        return $$"""
            { "name": "{{name}}", "browser_download_url": "{{url}}" },
            { "name": "{{name}}.sha256", "browser_download_url": "{{sha}}" },
            { "name": "{{name}}.sig", "browser_download_url": "{{sig}}" }
            """;
    }

    private string Release(string file, params string[] assets) =>
        Serve(file, $$"""{ "tag_name": "v1.5.0", "body": "notes", "assets": [ {{string.Join(",\n", assets)}} ] }""");

    // ---- the build's own target ----

    [Fact]
    public void UpdateTarget_HasTwoStates_AndNamesThemExactly()
    {
        Assert.False(UpdateTarget.Full.IsLite);
        Assert.Equal("Baton.exe", UpdateTarget.Full.AssetName);
        Assert.Equal("Baton-lite-net10.exe", Lite10.AssetName);
        Assert.True(Lite10.IsLite);
        Assert.Equal(Lite10, UpdateTarget.Lite(10));
        Assert.NotEqual(Lite10, UpdateTarget.Full);
        Assert.NotEqual(Lite10, UpdateTarget.Lite(11));
        Assert.Throws<ArgumentOutOfRangeException>(() => UpdateTarget.Lite(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => UpdateTarget.Lite(100));
    }

    [Theory]
    [InlineData("Baton-lite-net10.exe", true)]
    [InlineData("baton-lite-net10.exe", false)]
    [InlineData("Baton-lite-net10.exe.sha256", false)]
    [InlineData("Baton-lite-net100.exe", false)]
    [InlineData("Baton-lite-net1.exe", false)]
    [InlineData("Baton.exe", false)]
    [InlineData("Baton-Setup-1.5.0.exe", false)]
    [InlineData("Baton-lite-net10.exe ", false)]
    [InlineData("Baton-lite-net10.exe.", false)]
    public void TheLiteBuildAcceptsOnlyItsOwnName(string name, bool accepted) => Assert.Equal(accepted, Lite10.Accepts(name));

    [Theory]
    [InlineData("Baton.exe", true)]
    [InlineData("baton.exe", true)]
    [InlineData("DownloadManager.exe", true)]
    [InlineData("Baton-lite-net10.exe", false)]
    [InlineData("Baton-Setup-1.5.0.exe", false)]
    [InlineData("batonctl.exe", false)]
    [InlineData("Baton.exe.sig", false)]
    public void TheFullBuildAcceptsBatonExe_AndTheOldNameAlone(string name, bool accepted) => Assert.Equal(accepted, UpdateTarget.Full.Accepts(name));

    [Theory]
    [InlineData("Baton-lite-net10.exe", 10)]
    [InlineData("Baton-lite-net9.exe", 9)]
    [InlineData("Baton-lite-net99.exe", 99)]
    [InlineData("Baton-lite-net100.exe", null)]
    [InlineData("Baton-lite-net0.exe", null)]
    [InlineData("Baton-lite-net.exe", null)]
    [InlineData("baton-lite-net10.exe", null)]
    [InlineData("Baton.exe", null)]
    public void LiteMajorOf_ReadsOnlyTheExactPattern(string name, int? major) => Assert.Equal(major, UpdateTarget.LiteMajorOf(name));

    [Fact]
    public void FromBuild_ALiteLabelNeedsTheSharedRuntime()
    {
        Assert.Equal(UpdateTarget.Full, UpdateTarget.FromBuild("Baton.exe", frameworkDependent: false));
        Assert.Equal(UpdateTarget.Full, UpdateTarget.FromBuild(null, frameworkDependent: true)); // a development build
        Assert.Equal(UpdateTarget.Full, UpdateTarget.FromBuild("something else", frameworkDependent: true));
        Assert.Equal(Lite10, UpdateTarget.FromBuild("Baton-lite-net10.exe", frameworkDependent: true));
        // A lite label on a build that carries its own runtime is a label that lies: no update picked at all.
        Assert.Null(UpdateTarget.FromBuild("Baton-lite-net10.exe", frameworkDependent: false));
    }

    // ---- a GitHub release with both builds ----

    [Fact]
    public async Task GitHubRelease_EachBuildTakesItsOwnAsset_WhateverTheOrder()
    {
        var full = Asset("Baton.exe", FullExe, "1.5.0");
        var lite = Asset("Baton-lite-net10.exe", LiteExe, "1.5.0");
        var fullFirst = Release("full-first.json", full, lite);
        var liteFirst = Release("lite-first.json", lite, full);

        foreach (var release in new[] { fullFirst, liteFirst })
        {
            var f = (await UpdateChecker.CheckAsync(_http, release, Current, UpdateTarget.Full, default, Keys))!;
            Assert.Equal(("Baton.exe", Sha(FullExe), UpdateTarget.Full), (f.Name, f.Sha256, f.Target));
            var l = (await UpdateChecker.CheckAsync(_http, release, Current, Lite10, default, Keys))!;
            Assert.Equal(("Baton-lite-net10.exe", Sha(LiteExe), Lite10), (l.Name, l.Sha256, l.Target));
        }
    }

    [Fact]
    public async Task GitHubRelease_TheLiteBuildNeverFallsBackToTheFullOne()
    {
        var onlyFull = Release("only-full.json", Asset("Baton.exe", FullExe, "1.5.0"));
        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, onlyFull, Current, Lite10, default, Keys));
        Assert.Equal(UpdateProblem.NotForThisVariant, ex.Problem);
        Assert.True(ex.ToldAfterAutomaticCheck);
        Assert.Contains("1.5.0", ex.Message);

        // Not newer: never an error, even without the lite build.
        Assert.Null(await UpdateChecker.CheckAsync(_http, onlyFull, new Version(1, 5, 0), Lite10, default, Keys));
        Assert.Null(await UpdateChecker.CheckAsync(_http, onlyFull, new Version(1, 6, 0), Lite10, default, Keys));
    }

    [Fact]
    public async Task GitHubRelease_ALiteForAnotherRuntime_SaysWhichOne()
    {
        var net11 = Release("net11.json", Asset("Baton.exe", FullExe, "1.5.0"), Asset("Baton-lite-net11.exe", LiteExe, "1.5.0"));
        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, net11, Current, Lite10, default, Keys));
        Assert.Equal(UpdateProblem.NotForThisVariant, ex.Problem);
        Assert.Contains("11", ex.Message);
        // The full build does not care.
        Assert.NotNull(await UpdateChecker.CheckAsync(_http, net11, Current, UpdateTarget.Full, default, Keys));
    }

    [Theory]
    [InlineData("baton-lite-net10.exe")]
    [InlineData("Baton-lite-net100.exe")]
    [InlineData("Baton-lite-net10.exe.sha256")]
    [InlineData("Baton-1.5.0-portable-lite.zip")]
    [InlineData("Baton-Setup-1.5.0.exe")]
    public async Task GitHubRelease_ALookAlikeIsNotTheLiteBuild(string name)
    {
        var release = Release("lookalike-" + name + ".json", Asset("Baton.exe", FullExe, "1.5.0"), Asset(name, LiteExe, "1.5.0"));
        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, release, Current, Lite10, default, Keys));
        Assert.Equal(UpdateProblem.NotForThisVariant, ex.Problem);
    }

    [Fact]
    public async Task GitHubRelease_TheFullBuildNoLongerTakesTheFirstExe()
    {
        // A release with an installer and the lite build but no Baton.exe: the full build used to take whichever .exe came first.
        var release = Release("no-baton.json", Asset("Baton-lite-net10.exe", LiteExe, "1.5.0"), Asset("Baton-Setup-1.5.0.exe", Exe(103), "1.5.0"));
        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, release, Current, UpdateTarget.Full, default, Keys));
        Assert.Equal(UpdateProblem.Failed, ex.Problem);
    }

    [Fact]
    public async Task GitHubRelease_ASignatureMadeForTheOtherBuildIsRefused_InBothDirections()
    {
        // The lite program with the signature of Baton.exe (and Baton.exe's own hash file is not used: only the .sig is swapped).
        var liteWithFullSig = Release("cross1.json", Asset("Baton.exe", FullExe, "1.5.0"),
            Asset("Baton-lite-net10.exe", LiteExe, "1.5.0", signedAs: "Baton.exe"));
        var a = await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, liteWithFullSig, Current, Lite10, default, Keys));
        Assert.Equal(UpdateProblem.Unverifiable, a.Problem);
        Assert.DoesNotContain(".sig", a.Message);

        // The full program signed under the lite name.
        var fullWithLiteSig = Release("cross2.json", Asset("Baton.exe", FullExe, "1.5.0", signedAs: "Baton-lite-net10.exe"),
            Asset("Baton-lite-net10.exe", LiteExe, "1.5.0"));
        var b = await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, fullWithLiteSig, Current, UpdateTarget.Full, default, Keys));
        Assert.Equal(UpdateProblem.Unverifiable, b.Problem);

        // The signature of the other program's bytes under this program's own name does not verify either.
        var otherBytes = Release("cross3.json", Asset("Baton.exe", FullExe, "1.5.0"),
            Asset("Baton-lite-net10.exe", LiteExe, "1.5.0", signedBytes: FullExe));
        await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, otherBytes, Current, Lite10, default, Keys));
    }

    [Fact]
    public async Task GitHubRelease_AHashFileThatNamesTheOtherBuildIsNotThisBuildsHash()
    {
        var release = Release("cross-sha.json", Asset("Baton.exe", FullExe, "1.5.0"),
            Asset("Baton-lite-net10.exe", LiteExe, "1.5.0", shaAs: "Baton.exe"));
        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, release, Current, Lite10, default, Keys));
        Assert.Equal(UpdateProblem.Unverifiable, ex.Problem);
        Assert.Contains("Baton-lite-net10.exe.sha256", ex.Message); // names what the release lacks
    }

    // ---- a manifest with both builds ----

    private string Manifest(string file, string version, string fullUrl, byte[] fullBytes, string fullSignedAs, string? variantsJson)
    {
        var sig = JsonSerializer(Sign(version, fullSignedAs, fullBytes));
        return Serve(file, $$"""
            { "version": "{{version}}", "notes": "n", "url": "{{fullUrl}}", "sha256": "{{Sha(fullBytes)}}", "signature": {{sig}}{{(variantsJson is null ? "" : ", \"variants\": " + variantsJson)}} }
            """);
    }

    private static string JsonSerializer(string text) => System.Text.Json.JsonSerializer.Serialize(text);

    private string LiteVariant(string url, byte[] bytes, string version, string? signedAs = "Baton-lite-net10.exe") =>
        $$"""{ "lite": { "url": "{{url}}", "sha256": "{{Sha(bytes)}}", "signature": {{JsonSerializer(Sign(version, signedAs ?? "Baton-lite-net10.exe", bytes))}} } }""";

    [Fact]
    public async Task Manifest_TopLevelStaysTheFullBuild_AndTheLiteBuildIsInVariants()
    {
        var fullUrl = _server.Add("Baton.exe", new ServedFile { Content = FullExe });
        var liteUrl = _server.Add("Baton-lite-net10.exe", new ServedFile { Content = LiteExe });
        var feed = Manifest("both-manifest.json", "1.5.0", fullUrl, FullExe, "Baton.exe", LiteVariant(liteUrl, LiteExe, "1.5.0"));

        var f = (await UpdateChecker.CheckAsync(_http, feed, Current, UpdateTarget.Full, default, Keys))!;
        Assert.Equal(("Baton.exe", Sha(FullExe)), (f.Name, f.Sha256));
        var l = (await UpdateChecker.CheckAsync(_http, feed, Current, Lite10, default, Keys))!;
        Assert.Equal(("Baton-lite-net10.exe", Sha(LiteExe), liteUrl), (l.Name, l.Sha256, l.Download.AbsoluteUri));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("\"lite\"")]
    [InlineData("{ }")]
    [InlineData("{ \"lite\": 5 }")]
    [InlineData("{ \"lite\": [] }")]
    [InlineData("{ \"full\": { } }")]
    public async Task Manifest_WithoutAUsableLiteEntry_IsNotForTheLiteBuild(string? variants)
    {
        var fullUrl = _server.Add("Baton.exe", new ServedFile { Content = FullExe });
        var feed = Manifest("no-lite-" + Math.Abs((variants ?? "null").GetHashCode()) + ".json", "1.5.0", fullUrl, FullExe, "Baton.exe", variants);
        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, feed, Current, Lite10, default, Keys));
        Assert.Equal(UpdateProblem.NotForThisVariant, ex.Problem);
        Assert.NotNull(await UpdateChecker.CheckAsync(_http, feed, Current, UpdateTarget.Full, default, Keys)); // the full build is untouched
    }

    [Fact]
    public async Task Manifest_ANameThatIsNotTheBuilds_IsRefused()
    {
        var fullUrl = _server.Add("Baton.exe", new ServedFile { Content = FullExe });
        var liteUrl = _server.Add("Baton-lite-net10.exe", new ServedFile { Content = LiteExe });

        // variants.lite pointing at Baton.exe (with the full build's own hash and signature).
        var liteIsFull = Manifest("lite-is-full.json", "1.5.0", fullUrl, FullExe, "Baton.exe", LiteVariant(fullUrl, FullExe, "1.5.0", signedAs: "Baton.exe"));
        var a = await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, liteIsFull, Current, Lite10, default, Keys));
        Assert.Equal(UpdateProblem.Unverifiable, a.Problem);

        // The top level pointing at the lite program (a manifest made from the wrong file): 1.4.2 would install it, this build refuses.
        var fullIsLite = Manifest("full-is-lite.json", "1.5.0", liteUrl, LiteExe, "Baton-lite-net10.exe", null);
        var b = await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, fullIsLite, Current, UpdateTarget.Full, default, Keys));
        Assert.Equal(UpdateProblem.Unverifiable, b.Problem);
    }

    [Fact]
    public async Task Manifest_ALiteSignatureIsOnlyValidForItsOwnNameAndVersion()
    {
        var fullUrl = _server.Add("Baton.exe", new ServedFile { Content = FullExe });
        var liteUrl = _server.Add("Baton-lite-net10.exe", new ServedFile { Content = LiteExe });
        // The signature of the lite 1.5.0 offered as 1.5.1, and the full program's signature in the lite entry.
        var replay = Manifest("lite-replay.json", "1.5.1", fullUrl, FullExe, "Baton.exe",
            $$"""{ "lite": { "url": "{{liteUrl}}", "sha256": "{{Sha(LiteExe)}}", "signature": {{JsonSerializer(Sign("1.5.0", "Baton-lite-net10.exe", LiteExe))}} } }""");
        await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, replay, Current, Lite10, default, Keys));

        var crossed = Manifest("lite-crossed.json", "1.5.0", fullUrl, FullExe, "Baton.exe",
            $$"""{ "lite": { "url": "{{liteUrl}}", "sha256": "{{Sha(LiteExe)}}", "signature": {{JsonSerializer(Sign("1.5.0", "Baton.exe", LiteExe))}} } }""");
        await Assert.ThrowsAsync<UpdateException>(() => UpdateChecker.CheckAsync(_http, crossed, Current, Lite10, default, Keys));

        // Same version or older: never offered, whatever the entry holds.
        var feed = Manifest("lite-old.json", "1.5.0", fullUrl, FullExe, "Baton.exe", LiteVariant(liteUrl, LiteExe, "1.5.0"));
        Assert.Null(await UpdateChecker.CheckAsync(_http, feed, new Version(1, 5, 0), Lite10, default, Keys));
        Assert.Null(await UpdateChecker.CheckAsync(_http, feed, new Version(2, 0, 0), Lite10, default, Keys));
    }

    // ---- the downloaded file ----

    private static UpdateInfo Info(UpdateTarget target) =>
        new(new Version(1, 5, 0), "", new Uri("http://127.0.0.1/x"), new string('a', 64), target.AssetName, Target: target);

    [Fact]
    public void CheckDownloaded_AcceptsTheBuildAndVersionThatWereOffered()
    {
        UpdateInstaller.CheckDownloaded(new Version(1, 5, 0), "Baton", Info(UpdateTarget.Full));
        UpdateInstaller.CheckDownloaded(new Version(1, 5, 0), null, Info(UpdateTarget.Full));
        UpdateInstaller.CheckDownloaded(new Version(1, 5, 0), UpdateTarget.LiteFileDescription, Info(Lite10));
    }

    [Theory]
    [InlineData("Baton lite", false, "1.5.0")] // a lite program offered as the full build
    [InlineData("Baton", true, "1.5.0")] // a full program offered as the lite build
    [InlineData("Baton", false, "1.4.9")] // another version than the one offered
    [InlineData("Baton lite", true, "1.5.1")]
    [InlineData("baton lite", true, "1.5.0")] // the description is compared exactly
    public void CheckDownloaded_RefusesAnotherBuildOrVersion(string description, bool lite, string version)
    {
        var ex = Assert.Throws<UpdateException>(() =>
            UpdateInstaller.CheckDownloaded(Version.Parse(version), description, Info(lite ? Lite10 : UpdateTarget.Full)));
        Assert.Equal(UpdateProblem.Unverifiable, ex.Problem);
    }

    // ---- the versions already out there ----

    [Theory]
    [InlineData("UpdateChecker142", "v1.4.2", "3e2231631f42c93e3c768e38fa22cf38691502f931c9d1d043558b1465e3894e")]
    [InlineData("UpdateChecker110", "v1.1.0", "d5eb3655aa091fa3cfd7ff5d75a4f48adad66ee7fe8571761ff5606d06c0e673")]
    public void TheLegacyCheckers_AreTheCodeOfTheirTags(string name, string tag, string sha256OfTheTaggedCode)
    {
        var text = File.ReadAllText(LegacyFile(name)).Replace("\r\n", "\n");
        var begin = "// ---- begin " + tag + " ----\n";
        var start = text.IndexOf(begin, StringComparison.Ordinal) + begin.Length;
        var body = text[start..text.IndexOf("// ---- end " + tag + " ----", StringComparison.Ordinal)].Replace(name, "UpdateChecker");
        Assert.Equal(sha256OfTheTaggedCode, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body))));
    }

    private static string LegacyFile(string name, [CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "Legacy", name + ".cs");

    private string BothReleases(string file, bool liteFirst)
    {
        var full = Asset("Baton.exe", FullExe, "1.5.0");
        var lite = Asset("Baton-lite-net10.exe", LiteExe, "1.5.0");
        return Release(file, liteFirst ? [lite, full] : [full, lite]);
    }

    [Fact]
    public async Task Version142_ReadsTheNewFeeds_AndKeepsTakingTheFullBuild()
    {
        // The updater of 1.4.2 takes Baton.exe by its exact name, wherever it is in the list (and a manifest's top level).
        foreach (var liteFirst in new[] { true, false })
        {
            var info = (await Legacy.UpdateChecker142.CheckAsync(_http, BothReleases("v142-" + liteFirst + ".json", liteFirst), Current, default, Keys))!;
            Assert.Equal(("Baton.exe", Sha(FullExe)), (info.Name, info.Sha256));
        }
        var fullUrl = _server.Add("Baton.exe", new ServedFile { Content = FullExe });
        var liteUrl = _server.Add("Baton-lite-net10.exe", new ServedFile { Content = LiteExe });
        var feed = Manifest("v142-manifest.json", "1.5.0", fullUrl, FullExe, "Baton.exe", LiteVariant(liteUrl, LiteExe, "1.5.0"));
        var fromManifest = (await Legacy.UpdateChecker142.CheckAsync(_http, feed, Current, default, Keys))!;
        Assert.Equal(("Baton.exe", Sha(FullExe)), (fromManifest.Name, fromManifest.Sha256));
    }

    [Fact]
    public async Task Version11_TakesTheFirstExe_SoTheOrderOfTheAssetsDecidesWhichBuildItGets()
    {
        // 1.1 takes the first .exe of a release without DownloadManager.exe, and a lite build listed before it is installed there (it is signed
        // under its own name, so the signature passes). GitHub's API lists the assets by name, so for 1.5.0 the lite build IS first: a known
        // limit of 1.1 (docs/SIGNING.md); 1.2 and later choose by exact name. The order of the upload does not change it.
        var wrong = (await Legacy.UpdateChecker110.CheckAsync(_http, BothReleases("v11-lite-first.json", liteFirst: true), Current, default, Keys))!;
        Assert.Equal("Baton-lite-net10.exe", wrong.Name);
        var right = (await Legacy.UpdateChecker110.CheckAsync(_http, BothReleases("v11-full-first.json", liteFirst: false), Current, default, Keys))!;
        Assert.Equal(("Baton.exe", Sha(FullExe)), (right.Name, right.Sha256));
    }

    // ---- what is told, and once ----

    [Fact]
    public void ReportKey_FollowsTheKindAndTheRelease_NotTheWording()
    {
        var a = new UpdateException("La versione 1.5.0 non ha la variante leggera", UpdateProblem.NotForThisVariant) { Release = new Version(1, 5, 0) };
        var sameInEnglish = new UpdateException("Version 1.5.0 has no lite build", UpdateProblem.NotForThisVariant) { Release = new Version(1, 5, 0) };
        var next = new UpdateException("x", UpdateProblem.NotForThisVariant) { Release = new Version(1, 5, 1) };
        var otherKind = new UpdateException("x", UpdateProblem.Unverifiable) { Release = new Version(1, 5, 0) };
        Assert.Equal(a.ReportKey, sameInEnglish.ReportKey);
        Assert.NotEqual(a.ReportKey, next.ReportKey);
        Assert.NotEqual(a.ReportKey, otherKind.ReportKey);
        Assert.False(new UpdateException("plain").ToldAfterAutomaticCheck);
        Assert.True(new UpdateException("x", unverifiable: true).ToldAfterAutomaticCheck);
    }
}
