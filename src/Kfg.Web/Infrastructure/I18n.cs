using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Kfg.Web.Infrastructure;

/// <summary>
/// Laravel-style translation: Hungarian source strings, English from Resources/en.json, ":name" placeholders.
/// The locale comes from the "kfg-locale" cookie (hu by default; only hu and en are accepted).
/// </summary>
public sealed class I18n
{
    public const string CookieName = "kfg-locale";

    public static readonly string[] Supported = ["hu", "en"];

    private static readonly Lazy<Dictionary<string, string>> English = new(LoadEnglish);

    public I18n(IHttpContextAccessor accessor)
    {
        var cookie = accessor.HttpContext?.Request.Cookies[CookieName];
        Locale = cookie is "en" ? "en" : DefaultLocale;
    }

    private I18n(string locale) => Locale = locale;

    public static I18n For(string locale) => new(locale == "en" ? "en" : "hu");

    /// <summary>APP_LOCALE (default hu), as config('app.locale').</summary>
    public static string DefaultLocale =>
        string.Equals(Environment.GetEnvironmentVariable("APP_LOCALE"), "en", StringComparison.OrdinalIgnoreCase) ? "en" : "hu";

    public string Locale { get; }

    public bool IsEnglish => Locale == "en";

    public CultureInfo Culture => IsEnglish ? CultureInfo.GetCultureInfo("en-GB") : CultureInfo.GetCultureInfo("hu-HU");

    /// <summary>__(key, [replacements]); replacements is an anonymous object or a dictionary.</summary>
    public string T(string key, object? replace = null)
    {
        var text = IsEnglish && English.Value.TryGetValue(key, out var en) ? en : key;
        if (replace is null)
        {
            return text;
        }

        var pairs = replace is IEnumerable<KeyValuePair<string, object?>> dict
            ? dict
            : replace.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => new KeyValuePair<string, object?>(p.Name, p.GetValue(replace)));

        // longest names first, so ":legjobbPerc" is not eaten by ":legjobb"
        foreach (var (name, value) in pairs.OrderByDescending(p => p.Key.Length))
        {
            text = text.Replace(":" + name, Fmt.Value(value), StringComparison.Ordinal);
        }

        return text;
    }

    private static Dictionary<string, string> LoadEnglish()
    {
        using var s = typeof(I18n).Assembly.GetManifestResourceStream("Kfg.Web.Resources.en.json")
                      ?? throw new InvalidOperationException("en.json resource missing");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? [];
    }
}
