using System.Text;
using Kfg.Web.Reports;

namespace Kfg.Web.Infrastructure;

/// <summary>The 12 CSV reports: semicolon-separated, header in the UI language, no BOM.</summary>
public sealed class CsvExport(ReportQueries q, I18n l)
{
    /// <summary>Export names used until December 2026, redirected permanently.</summary>
    public static readonly IReadOnlyDictionary<string, string> Renamed = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["vonalak"] = "routes", ["riasztasok"] = "alerts", ["rangsor"] = "ranking", ["elorejelzes"] = "predictions",
        ["idojaras"] = "weather", ["zavarok"] = "disruptions", ["zavar-ok"] = "disruption-impact",
        ["megallo-elorejelzes"] = "stop-predictions", ["hianyzo"] = "missing", ["adatminoseg"] = "data-quality",
        ["rangsor_teljes"] = "ranking-all-time", ["forecast"] = "forecast-accuracy",
    };

    public static readonly string[] Reports =
    [
        "routes", "alerts", "ranking", "predictions", "weather", "disruptions", "disruption-impact", "stop-predictions",
        "missing", "data-quality", "ranking-all-time", "forecast-accuracy",
    ];

    private static IEnumerable<object?[]> Map(IEnumerable<Row> rows, params string[] cols) => rows.Select(r => cols.Select(r.Get).ToArray());

    /// <summary>(header, rows) of a report, or null if unknown.</summary>
    public (string[] Header, IEnumerable<object?[]> Rows)? Build(string report) => report switch
    {
        "routes" => (H("Vonal", "Megfigyelések", "Járat-megfigyelések", "Átlagos medián késés (perc)", "Átlagos P90 késés (perc)", ">5 perc késés (%)"),
            Map(q.RouteSummaryToday(), "vonal", "megfigyelesek", "jarat_megfigyelesek", "atlag_median_perc", "atlag_p90_perc", "pct_gt5")),
        "alerts" => (H("Vonal", "Óra", "Órai >5 perc (%)", "Napi átlag (%)"),
            Map(q.HomeAlerts(), "vonal", "ora", "orai_pct", "napi_atlag_pct")),
        "ranking" => (H("Vonal", "Pontszám", "Megfigyelések (db)", "Medián késés (perc)", ">5 perc (%)"),
            Map(q.RankingToday(), "vonal", "pontszam", "megfigyelesek", "median_perc", "pct_gt5")),
        "predictions" => (H("Vonal", "Várt pontszám", "Előzmény (nap)"),
            Map(q.Predictions(), "vonal", "vart_pontszam", "elozmeny_napok")),
        "weather" => (H("Csapadék", "Átlagos >5 perc (%)", "Óra-megfigyelések"),
            Map(q.WeatherImpact(), "csapadek", "atlag_gt5_pct", "ora_megfigyelesek")),
        "disruptions" => (H("Óra típusa", "Átlagos >5 perc (%)", "Óra-megfigyelések"),
            Map(q.AlertCorrelation(), "allapot", "atlag_gt5_pct", "ora_megfigyelesek")),
        "disruption-impact" => (H("Nap", "Óra", "Vonal", "Zavar", "Zavaros óra >5 perc (%)", "Az óra átlaga (%)", "Eltérés (pont)"),
            Map(q.AlertImpactList(500), "nap", "ora", "vonal", "zavar", "zavaros_ora_pct", "atlag_pct", "elteres_pct")),
        "stop-predictions" => (H("Vonal (részlet)", "Megálló", "Óra", "Várható késés (perc)", "Intervallum alsó (perc)", "Intervallum felső (perc)", "Megfigyelések"),
            Map(q.AllStopPredictions(), "route_id", "megallo", "pred_ora", "vart_keses_perc", "also_perc", "felso_perc", "megfigyelesek")),
        "missing" => (H("Vonal", "Óra", "Tervezett", "Megfigyelt", "Hiányzik"),
            Map(q.MissingToday(), "vonal", "ora", "tervezett", "megfigyelt", "hianyzik")),
        "data-quality" => (H("Óra (budapesti)", "Feed", "Lekérdezések", "Sikeres", "Hibás", "Perc lefedve", "Átlagos méret (B)"),
            Map(q.QualityHourly(500), "ora", "feed", "lekerdezesek", "sikeres", "hibas", "perc_lefedve", "atlag_meret")),
        "ranking-all-time" => (H("Vonal", "Napok (db)", "Medián késés (perc)", "P90 késés (perc)", ">5 perc (%)", "Pontszám", "Megfigyelés (db)"),
            Map(q.RankingAllTime(), "vonal", "napok", "median_perc", "p90_perc", "pct_gt5", "pontszam", "megfigyeles")),
        "forecast-accuracy" => (H("Vonal", "Óra", "Medián hiba (mp)", "1 percen belül (%)", "Megfigyelések"),
            Map(q.ForecastToday(), "vonal", "ora", "med_hiba_s", "egy_percen_belul_pct", "megfigyelesek")),
        _ => null,
    };

    private string[] H(params string[] keys) => keys.Select(k => l.T(k)).ToArray();

    public static string FileName(string report) => "kesesfigyelo_" + report.Replace('-', '_') + ".csv";

    public static string ToCsv(string[] header, IEnumerable<object?[]> rows)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(';', header.Select(Quote))).Append('\n');
        foreach (var r in rows)
        {
            sb.Append(string.Join(';', r.Select(v => Quote(Fmt.Value(v))))).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>fputcsv quoting with ';' as delimiter.</summary>
    public static string Quote(string s) =>
        s.IndexOfAny([';', '"', '\n', '\r', '\t', ' ']) >= 0 ? "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : s;
}
