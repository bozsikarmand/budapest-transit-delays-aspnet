using System.Globalization;

namespace Kfg.Web.Infrastructure;

/// <summary>Value printing as PHP echoes database values: invariant, numbers without trailing zeros (as the SQLite-backed Laravel instance shows them).</summary>
public static class Fmt
{
    public static string Value(object? v) => v switch
    {
        null => "",
        string s => s,
        double d => d.ToString("0.##########", CultureInfo.InvariantCulture),
        float f => ((double)f).ToString("0.##########", CultureInfo.InvariantCulture),
        decimal m => m.ToString("0.############################", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        bool b => b ? "1" : "",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    /// <summary>Table cell: null → "–".</summary>
    public static string Cell(object? v) => v is null ? "–" : Value(v);

    /// <summary>number_format(v, 1, ',', ' ').</summary>
    public static string Comma1(object? v) => v is null
        ? "–"
        : Convert.ToDouble(v, CultureInfo.InvariantCulture).ToString("#,##0.0", CultureInfo.InvariantCulture).Replace(",", " ", StringComparison.Ordinal).Replace(".", ",", StringComparison.Ordinal);

    public static double? Num(object? v) => v is null ? null : Convert.ToDouble(v, CultureInfo.InvariantCulture);
}
