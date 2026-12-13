using System.Data;
using System.Globalization;
using System.Text;
using Dapper;
using Kfg.Core.Data;
using Kfg.Core.Feeds;
using Kfg.Core.Gtfs;
using Kfg.Core.Metrics;
using Kfg.Core.Time;

namespace Kfg.Core.Jobs;

/// <summary>The scheduled jobs and CLI commands (ports of the kfg:* artisan commands). Each returns a status line.</summary>
public sealed class KfgJobs(
    BkkFetcher fetcher, FeedParser parser, GtfsStaticLoader loader, MetricsBuilder metrics, UptimeService uptime,
    KfgDb db, BudapestClock clock)
{
    public async Task<string> FetchRtAsync(CancellationToken ct = default)
    {
        if (!fetcher.ApiKeyConfigured())
        {
            return "A BKK API kulcs nincs beallitva (set-key) - a gyujtes kihagyva.";
        }

        var tu = await fetcher.FetchRtFeedAsync(FeedTypes.TripUpdates, ct).ConfigureAwait(false);
        var vp = await fetcher.FetchRtFeedAsync(FeedTypes.VehiclePositions, ct).ConfigureAwait(false);
        string? alerts = null;
        if (clock.UtcNow.Minute % 5 == 0) // UTC minute, as in Laravel
        {
            alerts = await fetcher.FetchRtFeedAsync(FeedTypes.Alerts, ct).ConfigureAwait(false);
        }

        return $"TU: {tu}, VP: {vp}" + (alerts is null ? "" : $", Alerts: {alerts}");
    }

    public string Parse(int limit = 100, long? reparse = null)
    {
        if (reparse is not null)
        {
            parser.Reparse(reparse.Value);
            return $"Ujrafeldolgozva: {reparse}";
        }

        var n = parser.ParsePending(limit);
        return n > 0 ? $"{n} nyers sor feldolgozva." : "Nincs feldolgozando nyers sor.";
    }

    /// <summary>Watchdog: no successful TU/VP fetch in 3 minutes → fetch again (self-healing).</summary>
    public async Task<string> WatchdogAsync(CancellationToken ct = default)
    {
        DateTimeOffset? last;
        using (var conn = db.Open())
        {
            last = conn.ExecuteScalar<DateTimeOffset?>(
                "select max(fetched_at) from kfg_rt_raw where feed_type in ('TRIP_UPDATES', 'VEHICLE_POSITIONS') and http_status = 200");
        }

        if (last is not null && last >= clock.UtcNow.AddMinutes(-3))
        {
            return "OK";
        }

        if (fetcher.ApiKeyConfigured())
        {
            await fetcher.FetchRtFeedAsync(FeedTypes.TripUpdates, ct).ConfigureAwait(false);
            await fetcher.FetchRtFeedAsync(FeedTypes.VehiclePositions, ct).ConfigureAwait(false);
        }

        return "Nem erkezett sikeres fetch 3 perce - a gyujto ujrainditasa.";
    }

    public async Task<string> FetchStaticAsync(CancellationToken ct = default)
    {
        var result = await fetcher.FetchStaticGtfsAsync(ct).ConfigureAwait(false);
        var sb = new StringBuilder($"GTFS_ZIP letoltes: {result}");
        if (result != "NEW")
        {
            return sb.ToString();
        }

        using var conn = db.Open();
        var rawId = conn.ExecuteScalar<long?>("select max(raw_id) from kfg_rt_raw where feed_type = 'GTFS_ZIP' and parse_status = 'NEW'");
        if (rawId is null)
        {
            return sb.ToString();
        }

        loader.LoadFromRaw(rawId.Value);
        var status = conn.ExecuteScalar<string>("select parse_status from kfg_rt_raw where raw_id = @rawId", new { rawId });
        return sb.Append(CultureInfo.InvariantCulture, $"; betoltes eredmenye: {status}").ToString();
    }

    /// <summary>Hourly incremental build; with a day: full rebuild of that day.</summary>
    public async Task<string> BuildMetricsAsync(DateOnly? nap = null, bool full = false, CancellationToken ct = default)
    {
        if (nap is null)
        {
            await metrics.BuildAllAsync(full, ct).ConfigureAwait(false);
            return full ? "A teljes napi ujraepites lefutott." : "Az orankenti aggregacio lefutott.";
        }

        metrics.BuildScheduled(nap);
        metrics.BuildRouteHourly(nap, 0);
        metrics.BuildHeadway(nap);
        metrics.BuildTripMap();
        metrics.BuildMissingTrips(nap);
        metrics.BuildStopDay(nap, 0);
        metrics.BuildRouteDay(nap);
        metrics.BuildForecast(nap, 0);
        await metrics.BuildAlertsAsync(nap, ct).ConfigureAwait(false);
        metrics.BuildAlertImpact(nap);
        metrics.BuildHeadwayPrediction(nap);
        metrics.BuildStopPrediction(nap);
        return $"Ujraepitve (teljes): {nap:yyyy-MM-dd}";
    }

    public async Task<string> FetchWeatherAsync(int days = 3, CancellationToken ct = default) =>
        await fetcher.FetchWeatherAsync(days, ct).ConfigureAwait(false) ? "Idojaras frissitve." : "Az idojaras-lekerdezes hibas volt (naplozva).";

    public async Task<string> ProbeApisAsync(CancellationToken ct = default)
    {
        await fetcher.ProbeApisAsync(ct).ConfigureAwait(false);
        return "API-probak lefutottak.";
    }

    public async Task<string> DigestAsync(CancellationToken ct = default)
    {
        await metrics.BuildDigestAsync(null, ct).ConfigureAwait(false);
        return "Napi osszefoglalo lefutott.";
    }

    private static readonly string[] SampleTables =
    [
        "kfg_agg_route_hour", "kfg_agg_route_day", "kfg_agg_stop_day", "kfg_agg_headway", "kfg_agg_missing",
        "kfg_agg_forecast", "kfg_daily_digest",
    ];

    /// <summary>Aggregate export to CSV (samples/ package).</summary>
    public string ExportSamples(string dir)
    {
        Directory.CreateDirectory(dir);
        var report = new StringBuilder();
        using var conn = db.Open();
        foreach (var table in SampleTables)
        {
            using var reader = conn.ExecuteReader($"select * from {table}");
            var n = WriteCsv(Path.Combine(dir, table + ".csv"), reader);
            report.AppendLine(CultureInfo.InvariantCulture, $"  {table}.csv: {n} sor");
        }

        using (var reader = conn.ExecuteReader(
                   """
                   select feed_type, fetched_at, http_status, feed_timestamp, payload_bytes, parse_status from kfg_rt_raw
                   where feed_type not in ('GTFS_ZIP', 'WEATHER') order by fetched_at desc limit 10000
                   """))
        {
            var n = WriteCsv(Path.Combine(dir, "kfg_vw_quality_hourly.csv"), reader);
            report.AppendLine(CultureInfo.InvariantCulture, $"  kfg_vw_quality_hourly.csv: {n} sor");
        }

        var u = uptime.Current();
        WriteRows(Path.Combine(dir, "kfg_vw_uptime.csv"),
            ["RUN_START_UTC", "RUN_START_BUDAPEST", "NAP", "ORA", "PERC", "MP", "EZREDMP", "SZOVEG"],
            [[Fmt(u.RunStart), Fmt(u.RunStartLocal), Fmt(u.Nap), Fmt(u.Ora), Fmt(u.Perc), Fmt(u.Mp), Fmt(u.Ezredmp), u.Szoveg]]);
        report.AppendLine("  kfg_vw_uptime.csv: 1 sor");
        report.Append(CultureInfo.InvariantCulture, $"A minta-csomag exportalva a {dir} konyvtarba.");
        return report.ToString();
    }

    private static int WriteCsv(string path, IDataReader reader)
    {
        var header = Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetName(i).ToUpperInvariant()).ToArray();
        var rows = new List<string?[]>();
        while (reader.Read())
        {
            rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : Fmt(reader.GetValue(i))).ToArray());
        }

        WriteRows(path, header, rows);
        return rows.Count;
    }

    private static void WriteRows(string path, string[] header, IEnumerable<string?[]> rows)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(false));
        w.Write(string.Join(',', header.Select(Csv)) + "\n");
        foreach (var r in rows)
        {
            w.Write(string.Join(',', r.Select(Csv)) + "\n");
        }
    }

    public static string? Fmt(object? v) => v switch
    {
        null => null,
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        bool b => b ? "1" : "0",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString(),
    };

    /// <summary>fputcsv-like quoting.</summary>
    public static string Csv(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return "";
        }

        return s.IndexOfAny([',', '"', '\n', '\r', ' ', '\t']) >= 0 ? "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : s;
    }
}
