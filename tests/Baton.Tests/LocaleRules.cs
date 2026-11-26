using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Baton.Tests;

public enum LocaleKind
{
    App,
    Extension,
}

internal sealed record LocaleFile(string Code, string Status, string Source, IReadOnlyDictionary<string, string> Texts)
{
    public bool Complete => Status == "complete";

    public static LocaleFile Read(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var texts = new Dictionary<string, string>();
        string status = "", source = "";
        foreach (var property in json.RootElement.EnumerateObject())
        {
            if (property.Name == "_meta")
            {
                status = property.Value.GetProperty("status").GetString()!;
                source = property.Value.GetProperty("source").GetString()!;
            }
            else
            {
                texts[property.Name] = property.Value.GetString()!;
            }
        }
        return new LocaleFile(Path.GetFileNameWithoutExtension(path), status, source, texts);
    }

    public static IReadOnlyList<LocaleFile> ReadAll(LocaleKind kind) =>
        Directory.GetFiles(Path.Combine(LocaleFilesTests.RepoRoot(), "locales", kind == LocaleKind.App ? "app" : "extension"), "*.json")
            .Select(Read).OrderBy(file => file.Code, StringComparer.Ordinal).ToList();
}

/// <summary>
/// What a language file must satisfy to be shipped. The generators stop on the structural faults (unknown keys, placeholders,
/// bad metadata, Italian incomplete); the rest, which depends on the stores and on what a text may contain, is here.
/// </summary>
internal static class LocaleRules
{
    /// <summary>Share of English keys a complete language other than Italian must have; the rest shows English.</summary>
    public const double MinimumCoverage = 0.95;

    // The strictest limits of the stores for the extension's name and description (MDN, manifest.json/name, 2024: AMO and Edge
    // 45 characters; Chrome 75 for the name and 132 for the description). The docs do not say whether they apply to the text
    // that replaces __MSG_…__, so they are applied to it.
    public const int NameLimit = 45;
    public const int DescriptionLimit = 132;

    /// <summary>
    /// The locales Chrome knows (https://developer.chrome.com/docs/extensions/reference/api/i18n, "Locales"): a folder of another
    /// name is ignored by the browser. Folders use "_" where the language file uses "-".
    /// </summary>
    public static readonly IReadOnlySet<string> ChromeLocales = new HashSet<string>(StringComparer.Ordinal)
    {
        "ar", "am", "bg", "bn", "ca", "cs", "da", "de", "el", "en", "en_AU", "en_GB", "en_US", "es", "es_419", "et", "fa", "fi",
        "fil", "fr", "gu", "he", "hi", "hr", "hu", "id", "it", "ja", "kn", "ko", "lt", "lv", "ml", "mr", "ms", "nl", "no", "pl",
        "pt_BR", "pt_PT", "ro", "ru", "sk", "sl", "sr", "sv", "sw", "ta", "te", "th", "tr", "uk", "vi", "zh_CN", "zh_TW",
    };

    private static readonly Regex AppHole = new(@"\{\d+(?::[^}]*)?\}", RegexOptions.Compiled);
    private static readonly Regex ExtensionHole = new(@"\$\d+|\$[A-Za-z_][A-Za-z0-9_@]*\$", RegexOptions.Compiled);
    private static readonly Regex Tag = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Handler = new(@"\bon[a-z]+\s*=", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string Holes(LocaleKind kind, string text)
    {
        var holes = kind == LocaleKind.App
            ? AppHole.Matches(text).Select(m => Regex.Replace(m.Value, ":[^}]*", ""))
            : ExtensionHole.Matches(text).Select(m => m.Value);
        return string.Join(",", holes.Distinct().Order(StringComparer.Ordinal));
    }

    private static string Tags(string text) => string.Join("", Tag.Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal));

    /// <summary>The problems of a complete language, empty when it can be shipped.</summary>
    public static List<string> Problems(LocaleKind kind, LocaleFile english, LocaleFile language)
    {
        var problems = new List<string>();
        if (language.Source == "machine")
            problems.Add("a complete language cannot have source \"machine\": a person has to review it first");

        var present = language.Texts.Where(pair => english.Texts.ContainsKey(pair.Key) && pair.Value.Trim().Length > 0).ToList();
        var coverage = (double)present.Count / english.Texts.Count;
        var needed = language.Code == "it" ? 1.0 : MinimumCoverage;
        if (coverage < needed)
            problems.Add($"{present.Count} of {english.Texts.Count} texts ({coverage:P1}), at least {needed:P0} are needed");

        foreach (var (key, text) in present)
        {
            if (Holes(kind, text) != Holes(kind, english.Texts[key]))
                problems.Add($"{key}: placeholders differ from English");
            if (Tags(text) != Tags(english.Texts[key]))
                problems.Add($"{key}: HTML tags that English does not have");
        }
        foreach (var (key, text) in language.Texts.Concat(english.Texts))
        {
            if (text.Contains("javascript:", StringComparison.OrdinalIgnoreCase) || Handler.IsMatch(text))
                problems.Add($"{key}: script (javascript: or an on…= handler)");
        }

        try
        {
            CultureInfo.GetCultureInfo(language.Code, predefinedOnly: true);
        }
        catch (CultureNotFoundException)
        {
            problems.Add($"{language.Code} is not a culture .NET knows");
        }
        if (kind == LocaleKind.Extension)
        {
            if (!ChromeLocales.Contains(language.Code.Replace('-', '_')))
                problems.Add($"{language.Code} is not in Chrome's table of locales: the browser would ignore the folder");
            if (language.Texts.TryGetValue("extName", out var name) && name.Length > NameLimit)
                problems.Add($"extName has {name.Length} characters, the limit is {NameLimit}");
            if (language.Texts.TryGetValue("extDescription", out var description) && description.Length > DescriptionLimit)
                problems.Add($"extDescription has {description.Length} characters, the limit is {DescriptionLimit}");
        }
        return problems.Distinct().ToList();
    }
}
