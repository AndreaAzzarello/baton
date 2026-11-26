using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Baton.Core.Resources;

namespace Baton.Tests;

/// <summary>
/// The language files under <c>locales/</c> and what is shipped from them: every complete language follows the rules
/// (<see cref="LocaleRules"/>), and what the generators wrote is what the app and the extension load.
/// </summary>
public sealed class LocaleContentTests
{
    public static IEnumerable<object[]> CompleteLanguages() =>
        new[] { LocaleKind.App, LocaleKind.Extension }
            .SelectMany(kind => LocaleFile.ReadAll(kind).Where(file => file.Complete).Select(file => new object[] { kind, file.Code }));

    [Theory]
    [MemberData(nameof(CompleteLanguages))]
    public void EveryCompleteLanguage_FollowsTheRules(LocaleKind kind, string code)
    {
        var files = LocaleFile.ReadAll(kind);
        var problems = LocaleRules.Problems(kind, files.Single(f => f.Code == "en"), files.Single(f => f.Code == code));
        Assert.True(problems.Count == 0, $"{kind} {code}:\n  " + string.Join("\n  ", problems));
    }

    // ------------------------------------------------------------------ the rules themselves, on made-up languages

    private static LocaleFile English(params (string Key, string Text)[] texts) => Make("en", "complete", "human", texts);

    private static LocaleFile Make(string code, string status, string source, params (string Key, string Text)[] texts) =>
        new(code, status, source, texts.ToDictionary(t => t.Key, t => t.Text));

    private static List<string> Check(LocaleKind kind, LocaleFile english, LocaleFile language) => LocaleRules.Problems(kind, english, language);

    [Fact]
    public void AFaithfulTranslation_HasNoProblems()
    {
        var en = English(("A", "Open {0} files"), ("B", "Use <local> to skip"), ("C", "Plain"));
        Assert.Empty(Check(LocaleKind.App, en, Make("de", "complete", "human", ("A", "{0} Dateien öffnen"), ("B", "Mit <local> überspringen"), ("C", "Einfach"))));
    }

    [Fact]
    public void ATagEnglishDoesNotHave_IsRefused_ButEnglishsOwnTagIsAllowed()
    {
        var en = English(("A", "Plain"), ("B", "Use <local> to skip"));
        Assert.Contains(Check(LocaleKind.App, en, Make("de", "complete", "human", ("A", "<b>Einfach</b>"), ("B", "Mit <local> überspringen"))),
            problem => problem.StartsWith("A:") && problem.Contains("HTML"));
        Assert.DoesNotContain(Check(LocaleKind.App, en, Make("de", "complete", "human", ("A", "Einfach"), ("B", "Mit <local> überspringen"))),
            problem => problem.StartsWith("B:"));
    }

    [Theory]
    [InlineData("Klicke <a href=\"javascript:alert(1)\">hier</a>")]
    [InlineData("Klicke JavaScript:alert(1)")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("ein onclick = 1")]
    public void AScript_IsRefused(string text)
    {
        var en = English(("A", "Plain"));
        Assert.Contains(Check(LocaleKind.App, en, Make("de", "complete", "human", ("A", text))), problem => problem.Contains("script"));
    }

    [Fact]
    public void AnAddressWithMonthEquals_IsNotAScript()
    {
        // calendar?month=N is in a real text: "on" inside a word is not an on…= handler
        var en = English(("A", "Try calendar?month=N"));
        Assert.Empty(Check(LocaleKind.App, en, Make("de", "complete", "human", ("A", "Probiere calendar?month=N"))));
    }

    [Theory]
    [InlineData(LocaleKind.App, "Open {0} files", "Open {0} and {1} files")]
    [InlineData(LocaleKind.App, "Open {0} files", "Öffne alle Dateien")]
    [InlineData(LocaleKind.Extension, "Version $1 on $2", "Version $1 auf $3")]
    [InlineData(LocaleKind.Extension, "Hello $NAME$", "Hallo $name$")]
    public void ADifferentPlaceholder_IsRefused(LocaleKind kind, string english, string translated)
    {
        var problems = Check(kind, English(("A", english)), Make("de", "complete", "human", ("A", translated)));
        Assert.Contains(problems, problem => problem.Contains("placeholders"));
    }

    [Fact]
    public void TheFormatOfAPlaceholder_MayChange()
    {
        var en = English(("A", "{0:dddd d MMMM} at {1}"));
        Assert.Empty(Check(LocaleKind.App, en, Make("de", "complete", "human", ("A", "{0:d. MMMM} um {1}"))));
    }

    [Fact]
    public void Coverage_NeedsNinetyFivePercent_ExceptItalianWhichNeedsAll()
    {
        var keys = Enumerable.Range(0, 100).Select(i => ($"K{i}", $"Text {i}")).ToArray();
        var en = English(keys);
        Assert.Empty(Check(LocaleKind.App, en, Make("de", "complete", "human", keys.Take(95).ToArray())));
        Assert.Contains(Check(LocaleKind.App, en, Make("de", "complete", "human", keys.Take(94).ToArray())), p => p.Contains("94 of 100"));
        Assert.Contains(Check(LocaleKind.App, en, Make("it", "complete", "human", keys.Take(99).ToArray())), p => p.Contains("at least 100 %") || p.Contains("at least 100%"));
    }

    [Fact]
    public void ABlankText_CountsAsMissing()
    {
        var keys = Enumerable.Range(0, 100).Select(i => ($"K{i}", $"Text {i}")).ToArray();
        var withBlanks = keys.Select((k, i) => i < 94 ? k : (k.Item1, "   ")).ToArray();
        Assert.Contains(Check(LocaleKind.App, English(keys), Make("de", "complete", "human", withBlanks)), p => p.Contains("94 of 100"));
    }

    [Fact]
    public void AMachineTranslation_CannotBeComplete()
    {
        var en = English(("A", "Plain"));
        Assert.Contains(Check(LocaleKind.App, en, Make("de", "complete", "machine", ("A", "Einfach"))), p => p.Contains("machine"));
        Assert.DoesNotContain(Check(LocaleKind.App, en, Make("de", "complete", "machine-reviewed", ("A", "Einfach"))), p => p.Contains("machine"));
    }

    [Theory]
    [InlineData(45, false)]
    [InlineData(46, true)]
    public void TheExtensionName_StaysUnderTheStrictestStoreLimit(int length, bool refused)
    {
        var en = English(("extName", "Baton"));
        var problems = Check(LocaleKind.Extension, en, Make("de", "complete", "human", ("extName", new string('N', length))));
        Assert.Equal(refused, problems.Any(p => p.StartsWith("extName")));
    }

    [Theory]
    [InlineData(132, false)]
    [InlineData(133, true)]
    public void TheExtensionDescription_StaysUnderTheLimit(int length, bool refused)
    {
        var en = English(("extDescription", "Sends downloads"));
        var problems = Check(LocaleKind.Extension, en, Make("de", "complete", "human", ("extDescription", new string('D', length))));
        Assert.Equal(refused, problems.Any(p => p.StartsWith("extDescription")));
    }

    [Theory]
    [InlineData("pt-BR", false)]
    [InlineData("de", false)]
    [InlineData("zh-Hans", true)] // Chrome's folders are zh_CN and zh_TW
    [InlineData("tlh", true)] // a culture .NET knows nothing about
    public void TheLanguageCode_MustBeOneTheBrowserAndDotNetKnow(string code, bool refused)
    {
        var en = English(("A", "Plain"));
        var problems = Check(LocaleKind.Extension, en, Make(code, "complete", "human", ("A", "Einfach")));
        Assert.Equal(refused, problems.Any(p => p.Contains("Chrome") || p.Contains("culture")));
    }

    // ------------------------------------------------------------------ what is shipped

    private static string[] ShippedLanguages() =>
        typeof(Strings).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "BatonLanguages").Value!
            .Split(';', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void TheAssemblyMetadata_ListsTheCompleteLanguagesOfTheApp()
    {
        var complete = LocaleFile.ReadAll(LocaleKind.App).Where(f => f.Complete).Select(f => f.Code).ToArray();
        Assert.Equal(complete.Order(StringComparer.Ordinal), ShippedLanguages().Order(StringComparer.Ordinal));
        Assert.Equal("en", ShippedLanguages()[0]);
    }

    [Fact]
    public void EveryLanguageOfTheApp_HasItsSatellite_AndADraftHasNone()
    {
        foreach (var file in LocaleFile.ReadAll(LocaleKind.App).Where(f => f.Code != "en"))
        {
            var set = Strings.ResourceManager.GetResourceSet(CultureInfo.GetCultureInfo(file.Code), createIfNotExists: true, tryParents: false);
            if (file.Complete)
            {
                Assert.NotNull(set);
                var blank = set!.Cast<DictionaryEntry>().Where(e => string.IsNullOrWhiteSpace((string?)e.Value)).Select(e => e.Key).ToList();
                Assert.True(blank.Count == 0, $"{file.Code} has blank texts: {string.Join(", ", blank)}");
            }
            else
            {
                Assert.Null(set);
            }
        }
    }

    [Fact]
    public void TheExtensionsFolders_AreTheCompleteLanguages_WithoutBlankMessages()
    {
        var folder = Path.Combine(LocaleFilesTests.RepoRoot(), "extension", "_locales");
        var complete = LocaleFile.ReadAll(LocaleKind.Extension).Where(f => f.Complete).Select(f => f.Code.Replace('-', '_')).ToArray();
        var shipped = Directory.GetDirectories(folder).Select(d => Path.GetFileName(d)).ToArray();
        Assert.Equal(complete.Order(StringComparer.Ordinal), shipped.Order(StringComparer.Ordinal));
        foreach (var name in shipped)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, name, "messages.json")));
            var blank = json.RootElement.EnumerateObject().Where(p => string.IsNullOrWhiteSpace(p.Value.GetProperty("message").GetString())).Select(p => p.Name).ToList();
            Assert.True(blank.Count == 0, $"{name} has blank messages: {string.Join(", ", blank)}");
        }
    }
}
