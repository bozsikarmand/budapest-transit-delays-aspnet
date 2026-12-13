using System.Globalization;

namespace Kfg.Core.Notify;

/// <summary>
/// Texts of scheduled notifications. Scheduled runs use APP_LOCALE (default hu),
/// like config('app.locale') in the Laravel version.
/// </summary>
public static class NotifyTexts
{
    public static string Locale =>
        string.Equals(Environment.GetEnvironmentVariable("APP_LOCALE"), "en", StringComparison.OrdinalIgnoreCase) ? "en" : "hu";

    private static bool En => Locale == "en";

    public static string AlertTitle => En ? "Budapest Transit Delays: alert" : "Késésfigyelő: riasztás";

    public static string AlertBody(string route, int hour, double pct, double avg) => En
        ? $"Route {route}, hour {hour}: delays over 5 min in {Num(pct)}% of observations (daily average {Num(avg)}%)"
        : $"{route} vonal, {hour}. óra: >5 perc késés {Num(pct)}% (átlag {Num(avg)}%)";

    public static string DigestTitle => En ? "Budapest Transit Delays: daily digest" : "Késésfigyelő: napi összefoglaló";

    public static string DigestMailSubject(DateOnly day) => En
        ? $"Budapest Transit Delays – daily digest ({Day(day)})"
        : $"Késésfigyelő – napi összefoglaló ({Day(day)})";

    public static string DigestBody(
        DateOnly day, double? avg, string best, double bestMin, string worst, double worstMin, int missing, int alerts) => En
        ? $"Yesterday ({Day(day)}): average median delay {Num(avg)} minutes. Most punctual: {best} ({Num(bestMin)} minutes), least punctual: {worst} ({Num(worstMin)} minutes). Missing trips: {missing}, alerts: {alerts}."
        : $"Tegnap ({Day(day)}): átlagos medián késés {Num(avg)} perc. Legpontosabb: {best} ({Num(bestMin)} perc), legrosszabb: {worst} ({Num(worstMin)} perc). Hiányzó járatok: {missing}, riasztások: {alerts}.";

    /// <summary>PHP-like float printing: 3.0 → "3", 2.5 → "2.5", null → "".</summary>
    public static string Num(double? v) => v is null ? "" : v.Value.ToString("0.##########", CultureInfo.InvariantCulture);

    private static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
