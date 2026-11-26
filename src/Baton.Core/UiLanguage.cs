using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Baton.Core;

/// <summary>
/// Turns the language chosen in the settings into the cultures used for texts, dates, numbers and sizes. The choice is a
/// language code ("it", "pt-BR", "zh-Hans") or <see cref="Automatic"/>; the languages the app ships are those of
/// <c>locales/app</c> that are complete (see <see cref="Available"/>), so a new language needs no change here.
/// </summary>
public static class UiLanguage
{
    /// <summary>Follow Windows: its language when the app has it (or its parent language: pt-BR → pt), English otherwise.</summary>
    public const string Automatic = "auto";

    private const int MaxLength = 32;

    // en, pt-BR, zh-Hans, es-419: language, optional script (4 letters), optional region (2 letters or 3 digits)
    private static readonly Regex Tag = new("^[a-z]{2,3}(-[a-z]{4})?(-([a-z]{2}|[0-9]{3}))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The complete languages the app ships, English first: the assembly metadata written from <c>languages.props</c>.</summary>
    public static IReadOnlyList<string> Available { get; } = ReadAvailable();

    private static string[] ReadAvailable()
    {
        var listed = typeof(UiLanguage).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "BatonLanguages")?.Value?
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        return ["en", .. listed.Where(code => code != "en")];
    }

    /// <summary>
    /// A stored or typed value as a language code: the names the app wrote up to 1.4 ("Automatic", "English", "Italian") become
    /// "auto", "en" and "it"; a code gets its usual case (IT → it, pt-br → pt-BR); anything else (empty, too long, not a
    /// language tag) means <see cref="Automatic"/>. A well-formed code is kept even when the app does not have that language.
    /// </summary>
    public static string Normalize(string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
            return Automatic;
        switch (value)
        {
            case "Automatic": return Automatic;
            case "English": return "en";
            case "Italian": return "it";
        }
        if (value.Equals(Automatic, StringComparison.OrdinalIgnoreCase) || !Tag.IsMatch(value))
            return Automatic;
        var parts = value.Split('-');
        parts[0] = parts[0].ToLowerInvariant();
        for (var i = 1; i < parts.Length; i++)
            parts[i] = parts[i].Length == 4 ? char.ToUpperInvariant(parts[i][0]) + parts[i][1..].ToLowerInvariant() : parts[i].ToUpperInvariant();
        return string.Join('-', parts);
    }

    /// <summary>
    /// The culture of the texts (the language chosen, or the one Windows gives when the choice is automatic or the app does not
    /// have it) and the one of dates, numbers and sizes: the Windows regional format when it belongs to the language of the
    /// texts (en-GB for English, it-CH for Italian, pt-PT for pt), otherwise the usual one of that language (en-US, it-IT, pt-BR).
    /// Kept apart so that pt-BR texts are not looked up under pt-PT because of the regional format.
    /// </summary>
    public static (CultureInfo Texts, CultureInfo Formats) Resolve(string? saved, CultureInfo windowsLanguage, CultureInfo windowsFormat,
        IReadOnlyList<string> available)
    {
        var choice = Normalize(saved);
        var code = (choice != Automatic ? Find(available, choice) : null) ?? FromWindows(windowsLanguage, available);
        var texts = Specific(code);
        var formats = !windowsFormat.IsNeutralCulture && Descends(windowsFormat, code) ? windowsFormat : texts;
        return (texts, formats);
    }

    public static (CultureInfo Texts, CultureInfo Formats) Resolve(string? saved, CultureInfo windowsLanguage, CultureInfo windowsFormat) =>
        Resolve(saved, windowsLanguage, windowsFormat, Available);

    private static string? Find(IReadOnlyList<string> available, string code) =>
        available.FirstOrDefault(a => a.Equals(code, StringComparison.OrdinalIgnoreCase));

    /// <summary>The language "automatic" gives: the first of Windows' language and its parents (pt-BR, pt) the app has, else English.</summary>
    public static string FromWindows(CultureInfo windows, IReadOnlyList<string> available)
    {
        for (var culture = windows; culture.Name.Length > 0; culture = culture.Parent)
        {
            if (Find(available, culture.Name) is { } hit)
                return hit;
        }
        return "en";
    }

    /// <summary>A language by its own name, with a capital ("Italiano", "Deutsch", "Português (Brasil)"), so it is found whatever the current language.</summary>
    public static string NativeName(string code)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(code);
            var name = culture.NativeName;
            return name.Length == 0 ? code : char.ToUpper(name[0], culture) + name[1..];
        }
        catch (CultureNotFoundException)
        {
            return code;
        }
    }

    private static bool Descends(CultureInfo culture, string code)
    {
        for (; culture.Name.Length > 0; culture = culture.Parent)
        {
            if (culture.Name.Equals(code, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static CultureInfo Specific(string code)
    {
        try
        {
            return CultureInfo.CreateSpecificCulture(code);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.GetCultureInfo("en-US"); // a code the system has no data for must not stop the app
        }
    }

    /// <summary>
    /// A name the app gave (a built-in category, the main queue) in the language of the moment: while the user has not
    /// renamed it, which shows as the default of any language the app has, it follows the current language.
    /// </summary>
    public static string Follow(string resourceKey, string name)
    {
        var resources = Resources.Strings.ResourceManager;
        return Follow(name, Available, language => resources.GetString(resourceKey, CultureInfo.GetCultureInfo(language)),
            Resources.Strings.Culture?.Name ?? "");
    }

    /// <summary>
    /// <paramref name="textIn"/> says what the name reads in a language ("" is the neutral one, English). The name follows when
    /// it is that text in any language of <paramref name="available"/>; a name from a language the app no longer ships stays as it is.
    /// </summary>
    public static string Follow(string name, IEnumerable<string> available, Func<string, string?> textIn, string current) =>
        available.Append("").Any(language => name == textIn(language)) ? textIn(current) ?? name : name;
}
