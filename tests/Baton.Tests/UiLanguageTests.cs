using System.Globalization;
using Baton.Core;

namespace Baton.Tests;

/// <summary>
/// How the interface language is stored, normalized and resolved. The languages the app ships are passed in, so a language
/// that is not there yet (or one made up) can be tried.
/// </summary>
public sealed class UiLanguageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dm-tests", "lang-" + Guid.NewGuid().ToString("N"));

    public UiLanguageTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private static CultureInfo C(string name) => CultureInfo.GetCultureInfo(name);

    [Theory]
    [InlineData("Automatic", "auto")]
    [InlineData("Italian", "it")]
    [InlineData("English", "en")]
    [InlineData("auto", "auto")]
    [InlineData("AUTO", "auto")]
    [InlineData("it", "it")]
    [InlineData("IT", "it")]
    [InlineData(" it ", "it")]
    [InlineData("pt-br", "pt-BR")]
    [InlineData("zh-hans", "zh-Hans")]
    [InlineData("es-419", "es-419")]
    [InlineData("xx", "xx")] // well formed: kept even if the app has no such language (it falls back to Automatic when used)
    [InlineData("7", "auto")]
    [InlineData("", "auto")]
    [InlineData(null, "auto")]
    [InlineData("it_IT", "auto")]
    [InlineData("italian", "auto")]
    [InlineData("it-", "auto")]
    public void Normalize_GivesACodeOrAutomatic(string? stored, string expected) => Assert.Equal(expected, UiLanguage.Normalize(stored));

    [Fact]
    public void Normalize_RefusesAVeryLongValue() => Assert.Equal("auto", UiLanguage.Normalize("en-" + new string('x', 40)));

    private static readonly string[] EnIt = ["en", "it"];

    [Theory]
    // saved, Windows language, Windows format, texts, formats
    [InlineData("it", "it-IT", "en-US", "it-IT", "it-IT")]
    [InlineData("Italian", "en-GB", "en-GB", "it-IT", "it-IT")] // the name 1.4 wrote
    [InlineData("en", "it-IT", "it-IT", "en-US", "en-US")]
    [InlineData("English", "it-IT", "it-IT", "en-US", "en-US")]
    [InlineData("auto", "it-IT", "it-IT", "it-IT", "it-IT")]
    [InlineData("auto", "it-IT", "it-CH", "it-IT", "it-CH")] // Swiss Italian formats stay
    [InlineData("auto", "de-DE", "de-DE", "en-US", "en-US")] // a language the app has not: English
    [InlineData("auto", "en-GB", "en-GB", "en-US", "en-GB")]
    [InlineData("it", "en-GB", "en-GB", "it-IT", "it-IT")]
    [InlineData("en", "it-IT", "en-AU", "en-US", "en-AU")]
    [InlineData("xx", "it-IT", "it-IT", "it-IT", "it-IT")] // a saved language the app does not have: as Automatic
    [InlineData("de", "en-GB", "en-GB", "en-US", "en-GB")]
    [InlineData("garbage", "de-DE", "de-DE", "en-US", "en-US")]
    public void Resolve_FollowsTheChoiceOrWindows(string saved, string windowsLanguage, string windowsFormat, string texts, string formats)
    {
        var (resolvedTexts, resolvedFormats) = UiLanguage.Resolve(saved, C(windowsLanguage), C(windowsFormat), EnIt);
        Assert.Equal((texts, formats), (resolvedTexts.Name, resolvedFormats.Name));
    }

    [Theory]
    // The texts follow the language, the regional format only if it belongs to that language (pt-BR texts never become pt-PT).
    [InlineData("pt-BR", "it-IT", "pt-PT", new[] { "en", "pt-BR" }, "pt-BR", "pt-BR")]
    [InlineData("pt-BR", "pt-PT", "pt-PT", new[] { "en", "pt-BR", "pt-PT" }, "pt-BR", "pt-BR")]
    [InlineData("pt-PT", "pt-BR", "pt-BR", new[] { "en", "pt-BR", "pt-PT" }, "pt-PT", "pt-PT")]
    [InlineData("pt", "it-IT", "pt-PT", new[] { "en", "pt" }, "pt-BR", "pt-PT")] // the format of Portugal is a Portuguese one
    [InlineData("zh-Hans", "en-US", "zh-TW", new[] { "en", "zh-Hans" }, "zh-CN", "zh-CN")] // not the traditional Chinese format
    [InlineData("auto", "pt-BR", "pt-BR", new[] { "en", "pt" }, "pt-BR", "pt-BR")] // pt-BR falls to pt, the language the app has
    [InlineData("auto", "zh-Hans-CN", "zh-CN", new[] { "en", "zh-Hans" }, "zh-CN", "zh-CN")]
    [InlineData("auto", "pt-PT", "pt-PT", new[] { "en", "pt-BR" }, "en-US", "en-US")] // pt-BR is not a parent of pt-PT
    [InlineData("PT-br", "en-US", "en-US", new[] { "en", "pt-BR" }, "pt-BR", "pt-BR")] // case does not matter
    public void Resolve_KeepsTheTextsOfTheLanguageApartFromTheRegionalFormat(string saved, string windowsLanguage, string windowsFormat,
        string[] available, string texts, string formats)
    {
        var (resolvedTexts, resolvedFormats) = UiLanguage.Resolve(saved, C(windowsLanguage), C(windowsFormat), available);
        Assert.Equal((texts, formats), (resolvedTexts.Name, resolvedFormats.Name));
    }

    [Fact]
    public void Resolve_ANeutralWindowsFormat_IsNotUsed()
    {
        // "it" alone has no region: dates and sizes need the usual culture of the language
        var (_, formats) = UiLanguage.Resolve("it", C("it-IT"), C("it"), EnIt);
        Assert.Equal("it-IT", formats.Name);
    }

    [Fact]
    public void Available_HasEnglishFirst_AndTheCompleteLanguages()
    {
        Assert.Equal("en", UiLanguage.Available[0]);
        Assert.Contains("it", UiLanguage.Available);
    }

    [Theory]
    [InlineData("en", "English")]
    [InlineData("it", "Italiano")]
    [InlineData("de", "Deutsch")]
    [InlineData("pt-BR", "Português (Brasil)")]
    public void NativeName_IsTheLanguageInItself_WithACapital(string code, string expected) => Assert.Equal(expected, UiLanguage.NativeName(code));

    [Fact]
    public void FromWindows_TakesTheLanguageOrItsParent()
    {
        Assert.Equal("pt", UiLanguage.FromWindows(C("pt-BR"), ["en", "pt"]));
        Assert.Equal("pt-BR", UiLanguage.FromWindows(C("pt-BR"), ["en", "pt", "pt-BR"]));
        Assert.Equal("en", UiLanguage.FromWindows(C("fr-FR"), EnIt));
    }

    // ------------------------------------------------------------------ built-in names that follow the language (Q6)

    private static string? TextIn(string language) => language switch
    {
        "zz" => "Zeta General", // a made-up language the app has
        "it" => "Generale",
        _ => "General", // English and the neutral resources
    };

    [Fact]
    public void ABuiltInName_FollowsTheLanguage_InEveryLanguageTheAppHas()
    {
        string[] available = ["en", "it", "zz"];
        Assert.Equal("General", UiLanguage.Follow("Zeta General", available, TextIn, "en"));
        Assert.Equal("Generale", UiLanguage.Follow("Zeta General", available, TextIn, "it"));
        Assert.Equal("Zeta General", UiLanguage.Follow("General", available, TextIn, "zz"));
        Assert.Equal("Zeta General", UiLanguage.Follow("Generale", available, TextIn, "zz"));
    }

    [Fact]
    public void ARenamedBuiltInName_StaysAsTheUserWroteIt()
    {
        string[] available = ["en", "it", "zz"];
        foreach (var language in new[] { "en", "it", "zz" })
            Assert.Equal("My downloads", UiLanguage.Follow("My downloads", available, TextIn, language));
    }

    [Fact]
    public void ANameInALanguageTheAppNoLongerShips_IsKeptAsWritten()
    {
        // the language went back to draft: its default name is now like a name the user typed
        Assert.Equal("Zeta General", UiLanguage.Follow("Zeta General", EnIt, TextIn, "it"));
    }

    // ------------------------------------------------------------------ what the database keeps

    [Theory]
    [InlineData("Italian")] // written by 1.4 and before
    [InlineData("English")]
    [InlineData("Automatic")]
    [InlineData("pt-BR")]
    [InlineData("xx")] // a language the app has not (any more)
    public void TheStoredLanguage_IsKeptAsItWas_WhenOtherSettingsAreSaved(string stored)
    {
        var path = Path.Combine(_dir, "downloads.db");
        using (var store = new DownloadStore(path))
        {
            store.SaveSettings(new AppSettings { Language = stored });
            var settings = store.LoadSettings();
            settings.Theme = AppTheme.Dark;
            settings.MaxConnections = 5;
            store.SaveSettings(settings);
            Assert.Equal(stored, store.LoadSettings().Language);
        }
        Assert.Equal(stored, DownloadStore.LanguageOf(path));
    }

    [Fact]
    public void ANewDatabase_StartsAutomatic()
    {
        var path = Path.Combine(_dir, "downloads.db");
        using (var store = new DownloadStore(path))
            Assert.Equal("auto", store.LoadSettings().Language);
        Assert.Equal("auto", DownloadStore.LanguageOf(path));
    }
}
