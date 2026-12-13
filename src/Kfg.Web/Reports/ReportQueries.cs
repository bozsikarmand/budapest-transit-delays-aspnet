using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Kfg.Core.Data;
using Kfg.Core.Metrics;
using Kfg.Core.Notify;
using Kfg.Core.Time;
using Kfg.Web.Infrastructure;
using Npgsql;

namespace Kfg.Web.Reports;

public sealed record Kpi(string Cim, string Ertek, string Felirat, Uptime? Uptime = null);

public sealed record StatusCard(string Cim, string Ertek, string Felirat);

/// <summary>
/// Page queries (port of the Laravel ReportQueries / APEX region SQL). "Today" is the Budapest date; stored times are UTC.
/// Rows are column-name dictionaries, as Laravel's stdClass rows.
/// </summary>
public sealed partial class ReportQueries(KfgDb db, BudapestClock clock, MetricsBuilder metrics, UptimeService uptime, NtfyNotifier ntfy, I18n l)
{
    private static readonly string[] WeatherBuckets = ["nem esett", "gyenge (0-1 mm)", "csapadékos (1 mm felett)"];

    private static readonly string[] DisruptionBuckets = ["zavaros óra", "zavar nélküli óra"];

    public DateOnly Today => clock.Today;

    private NpgsqlConnection Open() => db.Open();

    private List<Row> Rows(string sql, object? param = null)
    {
        using var conn = Open();
        return conn.Query(sql, param).Select(r => new Row((IDictionary<string, object?>)r)).ToList();
    }

    private string[] Chosen()
    {
        using var conn = Open();
        return conn.Query<string>("select route_id from kfg_chosen_route where route_id is not null").ToArray();
    }

    private static string Hm(object? utc) => BudapestClock.ToLocal(ToUtc(utc)).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static DateTimeOffset ToUtc(object? v) => v switch
    {
        DateTimeOffset o => o,
        DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
        _ => throw new InvalidCastException("timestamp expected"),
    };

    [GeneratedRegex(@"^\d+")]
    private static partial Regex LeadingNumber();

    /// <summary>Route LOV: short name → route_id, by leading number then as text.</summary>
    public List<(string Short, string RouteId)> RouteLov()
    {
        using var conn = Open();
        var rows = conn.Query<(string Short, string RouteId)>(
            "select r.route_short_name, c.route_id from kfg_chosen_route c join kfg_st_route r on r.route_id = c.route_id");
        static int Num(string s) => LeadingNumber().Match(s) is { Success: true } m ? int.Parse(m.Value, CultureInfo.InvariantCulture) : 0;
        return rows.OrderBy(r => Num(r.Short)).ThenBy(r => r.Short, StringComparer.Ordinal).ToList();
    }

    /// <summary>route_id of a chosen route by short name (page defaults: 4-6, 1).</summary>
    public string? ChosenRouteId(string shortName)
    {
        using var conn = Open();
        return conn.QueryFirstOrDefault<string?>(
            "select route_id from kfg_chosen_route where route_short_name = @shortName", new { shortName });
    }

    /// <summary>Two hourly series (ora, keses_perc) aligned on the sorted union of hours, null for gaps.</summary>
    public static (List<object?> Labels, List<object?> A, List<object?> B) AlignHours(List<Row> a, List<Row> b)
    {
        var hours = a.Concat(b).Select(r => r["ora"]).Distinct().OrderBy(h => Fmt.Num(h)).ToList();
        List<object?> Map(List<Row> rows) => hours.Select(h => rows.FirstOrDefault(r => Equals(r["ora"], h))?["keses_perc"]).ToList();
        return (hours, Map(a), Map(b));
    }

    // ---------------------------------------------------------------- Home

    public List<Kpi> HomeKpis()
    {
        var ma = Today;
        var chosen = Chosen();
        using var conn = Open();
        var ossz = conn.QuerySingle<(decimal? MedPerc, long? Obs)>(
            "select round(avg(median_dep_delay)/60, 1), sum(obs_count) from kfg_agg_route_hour where nap = @ma and route_id = any(@chosen)",
            new { ma, chosen });
        var rang = conn.Query<(string Vonal, decimal? MedPerc, decimal? Pct5)>(
            """
            select r.route_short_name, round(avg(a.median_dep_delay)/60, 1), round(avg(a.pct_dep_gt5), 0)
            from kfg_agg_route_hour a join kfg_st_route r on r.route_id = a.route_id
            where a.nap = @ma and a.route_id = any(@chosen) group by r.route_short_name
            """,
            new { ma, chosen }).ToList();
        var worst = rang.OrderByDescending(r => r.MedPerc).Cast<(string, decimal?, decimal?)?>().FirstOrDefault();
        var best = rang.OrderBy(r => r.MedPerc).Cast<(string, decimal?, decimal?)?>().FirstOrDefault();

        var since = clock.UtcNow.AddHours(-1);
        var fetchPerc = conn.ExecuteScalar<long>(
            "select count(distinct date_trunc('minute', fetched_at)) from kfg_rt_raw where feed_type not in ('GTFS_ZIP', 'WEATHER') and fetched_at > @since",
            new { since });
        var jarmu = conn.ExecuteScalar<long>(
            "select count(distinct vehicle_id) from kfg_rt_vehicle_position where observed_at > @t", new { t = clock.UtcNow.AddMinutes(-5) });
        var upt = uptime.Current();

        return
        [
            new(l.T("Átlagos medián késés ma"), ossz.MedPerc is null ? "–" : l.T(":n perc", new { n = ossz.MedPerc }),
                l.T("Átlagos medián késés ma · :n megfigyelés", new { n = ossz.Obs ?? 0 })),
            new(l.T("Legrosszabb vonal ma"),
                worst is { } w ? l.T(":vonal · :n perc", new { vonal = w.Item1, n = w.Item2 }) : "–",
                worst is { } w2 ? l.T("Legrosszabb vonal ma · :n% járat >5 perc késés", new { n = w2.Item3 }) : l.T("Még nincs adat")),
            new(l.T("Legjobb vonal ma"),
                best is { } b ? l.T(":vonal · :n perc", new { vonal = b.Item1, n = b.Item2 }) : "–",
                best is { } b2 ? l.T("Legjobb vonal ma · :n% járat >5 perc késés", new { n = b2.Item3 }) : l.T("Még nincs adat")),
            new(l.T("Adatgyűjtés állapota"), l.T(":n perc", new { n = fetchPerc }),
                l.T("Adatgyűjtés állapota · sikeres lekérdezés az elmúlt órában (perc-lefedettség)")),
            new(l.T("Aktív járművek"), l.T(":n jármű", new { n = jarmu }), l.T("Aktív járművek · a választott vonalakon, elmúlt 5 perc")),
            new(l.T("Folyamatos rögzítés"), UptimeLabel(upt), l.T("Megszakítás nélküli adatrögzítés · ezredmásodperc-pontos"), upt),
        ];
    }

    /// <summary>The uptime text in the UI language.</summary>
    public string UptimeLabel(Uptime u) => u.RunStart is null
        ? l.T("Még nincs sikeres rögzítés")
        : (u.Nap > 0 ? $"{u.Nap} {l.T("nap")} " : "")
          + $"{u.Ora} {l.T("óra")} {u.Perc} {l.T("perc")} {u.Mp} {l.T("mp")} {u.Ezredmp} {l.T("ezredmp")}";

    public List<Row> HomeAlerts() => Rows(
        """
        select r.route_short_name as vonal, af.ora, round(af.hourly_pct_gt5) as orai_pct, round(af.daily_pct_gt5) as napi_atlag_pct
        from kfg_alert_feed af join kfg_st_route r on r.route_id = af.route_id
        where af.nap = @ma order by af.ora desc, af.hourly_pct_gt5 desc limit 10
        """,
        new { ma = Today });

    public Row? LatestDigest() => Rows("select * from kfg_daily_digest order by digest_id desc limit 1").FirstOrDefault();

    public double? NetworkScoreToday()
    {
        using var conn = Open();
        var v = conn.ExecuteScalar<double?>(
            "select avg(score)::float8 from kfg_agg_route_day where nap = @ma and route_id = any(@chosen)",
            new { ma = Today, chosen = Chosen() });
        return v is null ? null : MetricsBuilder.R(v.Value);
    }

    public List<Row> NetworkScoreTrend() => Rows(
        "select nap, round(avg(score), 1) as pontszam from kfg_agg_route_day where route_id = any(@chosen) group by nap order by nap",
        new { chosen = Chosen() });

    public List<Row> RouteScoresToday()
    {
        var ma = Today;
        using var conn = Open();
        var pairs = conn.Query<(string Short, string RouteId)>(
            """
            select r.route_short_name, a.route_id from kfg_agg_route_hour a join kfg_st_route r on r.route_id = a.route_id
            where a.nap = @ma and a.route_id = any(@chosen) group by r.route_short_name, a.route_id
            """,
            new { ma, chosen = Chosen() }).ToList();
        return pairs
            .Select(p => (p.Short, Score: metrics.ReliabilityScore(p.RouteId, ma)))
            .Where(p => p.Score is not null)
            .OrderByDescending(p => p.Score)
            .Select(p => Row.Of(("vonal", p.Short), ("pontszam", p.Score)))
            .ToList();
    }

    public List<Row> RouteSummaryToday() => Rows(
        """
        select r.route_short_name as vonal, sum(a.obs_count) as megfigyelesek, sum(a.tu_count) as jarat_megfigyelesek,
               round(avg(a.median_dep_delay)/60, 1) as atlag_median_perc, round(avg(a.p90_dep_delay)/60, 1) as atlag_p90_perc,
               round(avg(a.pct_dep_gt5), 1) as pct_gt5
        from kfg_agg_route_hour a join kfg_st_route r on r.route_id = a.route_id
        where a.nap = @ma and a.route_id = any(@chosen) group by r.route_short_name
        order by atlag_median_perc desc nulls last
        """,
        new { ma = Today, chosen = Chosen() });

    // ---------------------------------------------------------------- Route detail

    public List<Row> RouteHourlyToday(string routeId, DateOnly? nap = null) => Rows(
        "select ora, round(median_dep_delay/60, 1) as keses_perc from kfg_agg_route_hour where route_id = @routeId and nap = @nap order by ora",
        new { routeId, nap = nap ?? Today });

    public List<Row> RouteDaily(string routeId) => Rows(
        "select to_char(nap, 'MM-DD') as nap, round(median_delay_s/60, 1) as keses_perc, score as pontszam from kfg_agg_route_day where route_id = @routeId order by kfg_agg_route_day.nap",
        new { routeId });

    public List<Row> RouteStopDay(string routeId) => Rows(
        """
        select st.stop_name as megallo, a.obs_count as megfigyelesek, round(a.avg_keses_s/60, 1) as atlag_kes_perc,
               round(a.median_keses_s/60, 1) as median_kes_perc, round(a.pct_gt5, 1) as pct_gt5
        from kfg_agg_stop_day a join kfg_st_stop st on st.stop_id = a.stop_id
        where a.route_id = @routeId and a.nap = @ma order by a.avg_keses_s desc nulls last limit 30
        """,
        new { routeId, ma = Today });

    public List<Row> RouteHeadway(string routeId)
    {
        var rows = Rows(
            """
            select slot, round(headway_avg_s/60, 1) as atlag_kovetes_perc, round(cv, 2) as cv, round(extra_wait_s) as plusz_varakozas_s,
                   events_count as megfigyelesek
            from kfg_agg_headway where route_id = @routeId and nap = @ma order by slot desc limit 12
            """,
            new { routeId, ma = Today });
        rows.ForEach(r => r["ablak"] = Hm(r["slot"]));
        return rows;
    }

    public List<Row> RouteHeadwayPrediction(string routeId)
    {
        var rows = Rows(
            """
            select pred_slot, direction_id, round(vart_cv, 2) as vart_cv, round(vart_extra_wait_s) as vart_plusz_varakozas_s, slots_used
            from kfg_pred_headway where route_id = @routeId and nap = @ma order by pred_slot
            """,
            new { routeId, ma = Today });
        rows.ForEach(r => r["ablak"] = Hm(r["pred_slot"]));
        return rows;
    }

    public List<Row> RouteStopPrediction(string routeId) => Rows(
        """
        select st.stop_name as megallo, p.pred_ora, round(p.vart_keses_s/60, 1) as vart_keses_perc, round(p.also_s/60, 1) as also_perc,
               round(p.felso_s/60, 1) as felso_perc, p.obs_count as megfigyelesek
        from kfg_pred_stop p join kfg_st_stop st on st.stop_id = p.stop_id
        where p.route_id = @routeId and p.nap = @ma order by p.vart_keses_s desc nulls last limit 30
        """,
        new { routeId, ma = Today });

    public List<Row> AllStopPredictions(int limit = 1000) => Rows(
        """
        select p.route_id, st.stop_name as megallo, p.pred_ora, round(p.vart_keses_s/60, 1) as vart_keses_perc,
               round(p.also_s/60, 1) as also_perc, round(p.felso_s/60, 1) as felso_perc, p.obs_count as megfigyelesek
        from kfg_pred_stop p join kfg_st_stop st on st.stop_id = p.stop_id
        where p.nap = @ma order by p.vart_keses_s desc nulls last limit @limit
        """,
        new { ma = Today, limit });

    // ---------------------------------------------------------------- Map

    public List<Row> MapStops() => Rows(
            """
            select st.stop_id as id, st.stop_name as name, round(a.avg_keses_s/60, 1) as keses_perc, st.stop_lat as lat, st.stop_lon as lon
            from kfg_agg_stop_day a join kfg_st_stop st on st.stop_id = a.stop_id
            where a.nap = @ma and st.stop_lat is not null and st.stop_lon is not null and a.route_id = any(@chosen) and a.obs_count >= 10
            """,
            new { ma = Today, chosen = Chosen() })
        .Select(r => Row.Of(
            ("id", r["id"]), ("name", r["name"]), ("lat", Fmt.Num(r["lat"])), ("lon", Fmt.Num(r["lon"])),
            ("keses_perc", Fmt.Num(r["keses_perc"]) ?? 0),
            ("tooltip", l.T(":nev – átlagos késés ma: :n perc", new { nev = r["name"], n = r["keses_perc"] }))))
        .ToList();

    public List<Row> MapVehicles() => Rows(
            """
            select v.vehicle_id as id, r.route_short_name as name, r.route_type, v.vehicle_label, v.latitude as lat, v.longitude as lon
            from kfg_rt_vehicle_position v left join kfg_st_route r on r.route_id = v.route_id
            where v.observed_at > @t and v.latitude is not null and v.longitude is not null
              and v.latitude between 47 and 48 and v.longitude between 18 and 20
            """,
            new { t = clock.UtcNow.AddMinutes(-3) })
        .Select(r => Row.Of(
            ("id", r["id"]), ("name", r["name"]), ("lat", Fmt.Num(r["lat"])), ("lon", Fmt.Num(r["lon"])),
            ("route_type", r["route_type"]),
            ("tooltip", ($"{r["name"]} {r["vehicle_label"]}").Trim())))
        .ToList();

    // ---------------------------------------------------------------- Analysis

    public List<Row> Top3Bottom3()
    {
        var rows = Rows(
            """
            select r.route_short_name as vonal, round(avg(d.score), 1) as pontszam, round(avg(d.median_delay_s)/60, 1) as median_perc,
                   sum(d.obs_count) as megfigyeles
            from kfg_agg_route_day d join kfg_st_route r on r.route_id = d.route_id
            where d.nap = @ma and d.score is not null group by r.route_short_name order by pontszam desc
            """,
            new { ma = Today });
        var result = new List<Row>();
        for (var i = 0; i < rows.Count; i++)
        {
            var helyezes = i + 1;
            if (helyezes <= 3)
            {
                rows[i]["csoport"] = "Top " + helyezes.ToString(CultureInfo.InvariantCulture);
            }
            else if (helyezes > rows.Count - 3)
            {
                rows[i]["csoport"] = "Bottom " + (rows.Count - helyezes + 1).ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                continue;
            }

            result.Add(rows[i]);
        }

        return result;
    }

    public List<Row> RankingToday()
    {
        var ma = Today;
        var rows = Rows(
            """
            select r.route_short_name as vonal, a.route_id, sum(a.obs_count) as megfigyelesek,
                   round(avg(a.median_dep_delay)/60, 1) as median_perc, round(avg(a.pct_dep_gt5), 1) as pct_gt5
            from kfg_agg_route_hour a join kfg_st_route r on r.route_id = a.route_id
            where a.nap = @ma and a.route_id = any(@chosen) group by r.route_short_name, a.route_id
            """,
            new { ma, chosen = Chosen() });
        rows.ForEach(r => r["pontszam"] = metrics.ReliabilityScore((string)r["route_id"]!, ma));
        return rows.OrderByDescending(r => (double?)r["pontszam"] ?? -1).ToList();
    }

    public List<Row> RouteHourlyMedianByShortName(string shortName) => Rows(
        """
        select a.ora, round(avg(a.median_dep_delay)/60, 1) as keses_perc
        from kfg_agg_route_hour a join kfg_st_route r on r.route_id = a.route_id
        where r.route_short_name = @shortName and a.nap = @ma group by a.ora order by a.ora
        """,
        new { shortName, ma = Today });

    /// <summary>Only the newest (pred_nap, pred_ora) prediction.</summary>
    public List<Row> Predictions() => Rows(
        """
        with latest as (select pred_nap, pred_ora from kfg_pred_next order by pred_nap desc, pred_ora desc limit 1)
        select r.route_short_name as vonal, p.pred_score as vart_pontszam, p.days_used as elozmeny_napok
        from kfg_pred_next p join latest l on l.pred_nap = p.pred_nap and l.pred_ora = p.pred_ora
        join kfg_st_route r on r.route_id = p.route_id
        order by p.pred_score desc nulls last
        """);

    public List<Row> WeatherImpact()
    {
        using var conn = Open();
        var rows = conn.Query<(double? Precip, double? Pct)>(
            """
            select w.precip_mm::float8, a.pct_dep_gt5::float8 from kfg_agg_route_hour a
            join kfg_weather_hour w on w.nap = a.nap and w.ora = a.ora where a.route_id = any(@chosen)
            """,
            new { chosen = Chosen() });
        var buckets = WeatherBuckets.ToDictionary(k => k, _ => new List<double?>());
        foreach (var r in rows)
        {
            // PHP loose "== 0": null precipitation counts as no rain
            var bucket = (r.Precip ?? 0) == 0 ? "nem esett" : (r.Precip < 1 ? "gyenge (0-1 mm)" : "csapadékos (1 mm felett)");
            buckets[bucket].Add(r.Pct);
        }

        return buckets.Where(b => b.Value.Count > 0).Select(b => Row.Of(
            ("csapadek", l.T(b.Key)),
            ("atlag_gt5_pct", MetricsBuilder.R(b.Value.Sum(v => v ?? 0) / b.Value.Count)),
            ("ora_megfigyelesek", b.Value.Count))).ToList();
    }

    public List<Row> AlertCorrelation()
    {
        using var conn = Open();
        var zavarOrak = conn.Query<DateTimeOffset>(
                "select al.observed_at from kfg_rt_alert_entity ae join kfg_rt_alert al on al.alert_row_id = ae.alert_row_id where ae.affects_chosen")
            .Select(t => (BudapestClock.LocalDate(t), BudapestClock.LocalHour(t)))
            .ToHashSet();
        var rows = conn.Query<(DateOnly Nap, int Ora, double? Pct)>(
            "select nap, ora, pct_dep_gt5::float8 from kfg_agg_route_hour where route_id = any(@chosen)", new { chosen = Chosen() });
        var buckets = DisruptionBuckets.ToDictionary(k => k, _ => new List<double?>());
        foreach (var r in rows)
        {
            buckets[zavarOrak.Contains((r.Nap, r.Ora)) ? "zavaros óra" : "zavar nélküli óra"].Add(r.Pct);
        }

        return buckets.Where(b => b.Value.Count > 0).Select(b => Row.Of(
            ("allapot", l.T(b.Key)),
            ("atlag_gt5_pct", MetricsBuilder.R(b.Value.Sum(v => v ?? 0) / b.Value.Count)),
            ("ora_megfigyelesek", b.Value.Count))).ToList();
    }

    public List<Row> AlertImpactList(int limit = 20) => Rows(
        """
        select i.nap, i.ora, r.route_short_name as vonal, al.header_text as zavar, round(i.pct_gt5_zavaros_ora) as zavaros_ora_pct,
               round(i.pct_gt5_atlag) as atlag_pct, round(i.kulonbseg_pct) as elteres_pct
        from kfg_alert_impact i join kfg_rt_alert al on al.alert_row_id = i.alert_row_id join kfg_st_route r on r.route_id = i.route_id
        order by i.impact_id desc limit @limit
        """,
        new { limit });

    public List<Row> HeadwayCvToday(string shortName = "4-6")
    {
        using var conn = Open();
        return conn.Query<(DateTimeOffset Slot, double Cv)>(
                """
                select h.slot, avg(h.cv)::float8 from kfg_agg_headway h join kfg_st_route r on r.route_id = h.route_id
                where r.route_short_name = @shortName and h.nap = @ma and h.cv is not null group by h.slot order by h.slot
                """,
                new { shortName, ma = Today })
            .Select(r => Row.Of(("slot", Hm(r.Slot)), ("cv", MetricsBuilder.R(r.Cv, 3))))
            .ToList();
    }

    public List<Row> MissingToday() => Rows(
        """
        select r.route_short_name as vonal, m.ora, m.scheduled_trips as tervezett, m.observed_trips as megfigyelt, m.missing_trips as hianyzik
        from kfg_agg_missing m join kfg_st_route r on r.route_id = m.route_id
        where m.nap = @ma and m.route_id = any(@chosen) order by r.route_short_name, m.ora
        """,
        new { ma = Today, chosen = Chosen() });

    public List<Row> RouteScoresByDay(int daysBack = 2)
    {
        var ma = Today;
        var suffix = l.T(" (előző nap)");
        using var conn = Open();
        return conn.Query<(string Vonal, DateOnly Nap, decimal? Pontszam)>(
                """
                select r.route_short_name, d.nap, d.score from kfg_agg_route_day d join kfg_st_route r on r.route_id = d.route_id
                where d.nap >= @from and d.route_id = any(@chosen) order by d.nap, d.score desc nulls last
                """,
                new { from = ma.AddDays(-daysBack), chosen = Chosen() })
            .Select(r => Row.Of(("vonal", r.Vonal + (r.Nap < ma ? suffix : "")), ("pontszam", r.Pontszam)))
            .ToList();
    }

    public List<Row> ForecastToday() => Rows(
        """
        select r.route_short_name as vonal, f.ora, round(f.med_abs_err_s) as med_hiba_s, f.within_1min_pct as egy_percen_belul_pct,
               f.obs_count as megfigyelesek
        from kfg_agg_forecast f join kfg_st_route r on r.route_id = f.route_id
        where f.nap = @ma order by f.med_abs_err_s desc nulls last limit 20
        """,
        new { ma = Today });

    // ---------------------------------------------------------------- Compare

    public List<object?[]> CompareToday(string routeA, string routeB)
    {
        var ma = Today;
        using var conn = Open();
        Row? Day(string rid) => conn.Query("select * from kfg_agg_route_day where route_id = @rid and nap = @ma", new { rid, ma })
            .Select(r => new Row((IDictionary<string, object?>)r)).FirstOrDefault();
        long Missing(string rid) => conn.ExecuteScalar<long>(
            "select coalesce(sum(missing_trips), 0) from kfg_agg_missing where route_id = @rid and nap = @ma", new { rid, ma });
        double? F(object? v, double div = 1) => v is null ? null : MetricsBuilder.R(Fmt.Num(v)!.Value / div);

        var a = Day(routeA);
        var b = Day(routeB);
        return
        [
            [l.T("Átlagos medián késés (perc)"), F(a?["median_delay_s"], 60), F(b?["median_delay_s"], 60)],
            [l.T("P90 késés (perc)"), F(a?["p90_delay_s"], 60), F(b?["p90_delay_s"], 60)],
            [l.T(">5 perc késés aránya (%)"), F(a?["pct_gt5"]), F(b?["pct_gt5"])],
            [l.T("Megbízhatósági pontszám"), F(a?["score"]), F(b?["score"])],
            [l.T("Hiányzó járatok (db)"), Missing(routeA), Missing(routeB)],
            [l.T("Megfigyelések (db)"), a?["obs_count"] ?? 0, b?["obs_count"] ?? 0],
        ];
    }

    public List<Row> CompareHeadway(string routeA, string routeB) => Rows(
        """
        select r.route_short_name as vonal, round(avg(h.extra_wait_s)/60, 2) as tobbletvarakozas_perc, round(max(h.cv), 3) as max_cv,
               sum(h.events_count) as esemenyek
        from kfg_agg_headway h join kfg_st_route r on r.route_id = h.route_id
        where h.nap = @ma and h.route_id in (@routeA, @routeB) group by h.route_id, r.route_short_name order by max(h.cv) desc nulls last
        """,
        new { ma = Today, routeA, routeB });

    // ---------------------------------------------------------------- Calendar

    public static string ScoreClass(double? score) => score >= 90 ? "kfg-jol" : (score >= 70 ? "kfg-kozepes" : "kfg-rossz");

    public List<Row> CalendarScores(int maxDays = 30) =>
        Rows(
                """
                select d.nap, r.route_short_name as vonal, d.score, d.obs_count from kfg_agg_route_day d join kfg_st_route r on r.route_id = d.route_id
                where d.route_id = any(@chosen) and d.nap >= @from order by d.nap
                """,
                new { chosen = Chosen(), from = Today.AddDays(-(maxDays - 1)) })
            .Select(r => Row.Of(
                ("nap", r["nap"]), ("vonal", r["vonal"]), ("score", r["score"]),
                ("title", $"{r["vonal"]}: {Fmt.Value(r["score"])} {l.T("pont")} · {Fmt.Value(r["obs_count"])} {l.T("megfigyelés")}"),
                ("css_class", ScoreClass(Fmt.Num(r["score"])))))
            .ToList();

    public List<Row> CalendarNetworkAvg(int maxDays = 30) => Rows(
        "select nap, round(avg(score), 1) as atlag from kfg_agg_route_day where route_id = any(@chosen) and nap >= @from group by nap order by nap",
        new { chosen = Chosen(), from = Today.AddDays(-(maxDays - 1)) });

    // ---------------------------------------------------------------- Data quality

    public List<Row> QualityHourly(int limit = 100)
    {
        using var conn = Open();
        var raw = conn.Query<(string Feed, DateTimeOffset FetchedAt, int? Status, int? Bytes)>(
            "select feed_type, fetched_at, http_status, payload_bytes from kfg_rt_raw where feed_type not in ('GTFS_ZIP', 'WEATHER') order by fetched_at desc limit @n",
            new { n = limit * 40 });
        var groups = new Dictionary<(string Ora, string Feed), (int N, int Ok, int Bad, HashSet<string> Percek, List<int> Meretek)>();
        foreach (var r in raw)
        {
            var bp = BudapestClock.ToLocal(r.FetchedAt);
            var key = (bp.ToString("yyyy-MM-dd HH:00", CultureInfo.InvariantCulture), r.Feed);
            if (!groups.TryGetValue(key, out var g))
            {
                g = (0, 0, 0, [], []);
            }

            g.N++;
            if (r.Status == 200)
            {
                g.Ok++;
            }
            else
            {
                g.Bad++;
            }

            g.Percek.Add(bp.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            if (r.Bytes > 0)
            {
                g.Meretek.Add(r.Bytes.Value);
            }

            groups[key] = g;
        }

        return groups
            .OrderByDescending(kv => kv.Key.Ora, StringComparer.Ordinal).ThenBy(kv => kv.Key.Feed, StringComparer.Ordinal)
            .Take(limit)
            .Select(kv => Row.Of(
                ("ora", kv.Key.Ora), ("feed", kv.Key.Feed), ("lekerdezesek", kv.Value.N), ("sikeres", kv.Value.Ok), ("hibas", kv.Value.Bad),
                ("perc_lefedve", kv.Value.Percek.Count),
                ("atlag_meret", kv.Value.Meretek.Count > 0 ? MetricsBuilder.R(kv.Value.Meretek.Average(), 0) : null)))
            .ToList();
    }

    public List<Row> QualityObsHourly(int hours = 48)
    {
        var from = clock.UtcNow.AddHours(-hours);
        using var conn = Open();
        static string Ora(DateTimeOffset t) => BudapestClock.ToLocal(t).ToString("yyyy-MM-dd HH:00", CultureInfo.InvariantCulture);
        var result = new List<Row>();
        foreach (var g in conn.Query<(DateTimeOffset T, string V)>(
                         "select observed_at, vehicle_id from kfg_rt_vehicle_position where observed_at >= @from", new { from })
                     .GroupBy(r => Ora(r.T)))
        {
            result.Add(Row.Of(("ora", g.Key), ("tipus", "JARMU"), ("darab", g.Select(x => x.V).Distinct().Count())));
        }

        var tu = conn.Query<(DateTimeOffset T, string Trip)>(
            "select observed_at, trip_id from kfg_rt_trip_update where observed_at >= @from", new { from }).GroupBy(r => Ora(r.T)).ToList();
        result.AddRange(tu.Select(g => Row.Of(("ora", g.Key), ("tipus", "JARAT"), ("darab", g.Select(x => x.Trip).Distinct().Count()))));
        result.AddRange(tu.Select(g => Row.Of(("ora", g.Key), ("tipus", "TU_SOR"), ("darab", g.Count()))));
        return result.OrderByDescending(r => (string)r["ora"]!, StringComparer.Ordinal).ThenBy(r => (string)r["tipus"]!, StringComparer.Ordinal).Take(100).ToList();
    }

    public List<Row> QualityGaps() => QualityHourly(500)
        .Where(r => (int)r["sikeres"]! < 45)
        .Select(r => Row.Of(("ora", r["ora"]), ("feed", r["feed"]), ("sikeres", r["sikeres"]), ("perc_lefedve", r["perc_lefedve"]), ("allapot", "LYUK")))
        .ToList();

    public List<StatusCard> ApiStatusCards()
    {
        var cards = new List<StatusCard>();
        var now = clock.UtcNow;
        using var conn = Open();
        var rt = conn.QuerySingle<(long? Ok, long? Bad)>(
            """
            select sum(case when http_status = 200 then 1 else 0 end), sum(case when http_status <> 200 or http_status is null then 1 else 0 end)
            from kfg_rt_raw where feed_type in ('TRIP_UPDATES', 'VEHICLE_POSITIONS', 'ALERTS') and fetched_at > @t
            """,
            new { t = now.AddDays(-1) });
        cards.Add(Card(l.T("BKK GTFS-RT gyűjtő"), (int)(rt.Ok ?? 0), (int)(rt.Bad ?? 0),
            l.T(":ok sikeres / :bad hibás hívás az elmúlt 24 órában", new { ok = rt.Ok ?? 0, bad = rt.Bad ?? 0 })));

        var lastZip = conn.ExecuteScalar<DateTimeOffset?>("select max(fetched_at) from kfg_rt_raw where feed_type = 'GTFS_ZIP' and http_status = 200");
        var zipOk = lastZip is not null && lastZip > now.AddHours(-36);
        var lastZipBp = lastZip is null ? l.T("soha") : BudapestClock.ToLocal(lastZip.Value).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        var zipStatus = zipOk ? l.T("✓ működik") : l.T("⚠ régi");
        cards.Add(new(l.T("BKK statikus menetrend (GTFS zip)"), zipStatus,
            l.T(":status · utolsó sikeres letöltés: :ido", new { status = zipStatus, ido = lastZipBp })));

        foreach (var (svc, cim) in new[]
                 {
                     ("GROQ", l.T("Groq (AI-asszisztens)")), ("NTFY", l.T("ntfy.sh (push-értesítés)")), ("OPENMETEO", l.T("open-meteo (időjárás)")),
                 })
        {
            if (svc == "NTFY" && !ntfy.Enabled())
            {
                cards.Add(new(cim, l.T("– kikapcsolva"), l.T("Az NTFY_TOPIC nincs beállítva, az ntfy-értesítés ki van kapcsolva.")));
                continue;
            }

            var rows = conn.Query<(bool Ok, DateTimeOffset At, int? Latency)>(
                "select ok_flag, checked_at, latency_ms from kfg_api_status where service = @svc and checked_at > @t",
                new { svc, t = now.AddDays(-1) }).ToList();
            if (rows.Count == 0)
            {
                cards.Add(new(cim, l.T("– nincs még próba"), l.T("A próbák 15 percenként futnak (kfg:probe-apis).")));
                continue;
            }

            var okN = rows.Count(r => r.Ok);
            var lastOk = rows.Where(r => r.Ok).Select(r => (DateTimeOffset?)r.At).Max();
            var latency = rows.Max(r => r.Latency);
            cards.Add(Card(cim, okN, rows.Count - okN, l.T(":ok sikeres / :bad sikertelen próba · utolsó: :ido · :latency ms", new
            {
                ok = okN,
                bad = rows.Count - okN,
                ido = lastOk is null ? "–" : BudapestClock.ToLocal(lastOk.Value).ToString("HH:mm", CultureInfo.InvariantCulture),
                latency = (object?)latency ?? "–",
            })));
        }

        return cards;
    }

    private StatusCard Card(string cim, int okN, int badN, string felirat)
    {
        var ertek = badN == 0 && okN > 0 ? l.T("✓ működik") : okN > 0 ? l.T("⚠ részleges hiba") : l.T("✗ hiba");
        return new(cim, ertek, ertek + " · " + felirat);
    }

    // ---------------------------------------------------------------- Three days (whole collection period)

    public List<Row> RankingAllTime() => Rows(
        """
        select r.route_short_name as vonal, count(distinct d.nap) as napok, round(avg(d.median_delay_s)/60, 1) as median_perc,
               round(avg(d.p90_delay_s)/60, 1) as p90_perc, round(avg(d.pct_gt5), 1) as pct_gt5, round(avg(d.score), 1) as pontszam,
               sum(d.obs_count) as megfigyeles
        from kfg_agg_route_day d join kfg_st_route r on r.route_id = d.route_id
        where d.route_id = any(@chosen) group by r.route_short_name order by avg(d.score) desc nulls last
        """,
        new { chosen = Chosen() });

    public List<Row> MissingAllTime() => Rows(
        """
        select m.nap, r.route_short_name as vonal, sum(m.scheduled_trips) as tervezett, sum(m.observed_trips) as lathato,
               sum(m.missing_trips) as hianyzo
        from kfg_agg_missing m join kfg_st_route r on r.route_id = m.route_id
        group by m.nap, r.route_short_name order by m.nap desc, sum(m.missing_trips) desc limit 60
        """);

    public List<Row> HourlyAllTime() => Rows(
        "select ora, round(avg(median_dep_delay)/60, 1) as keses from kfg_agg_route_hour where route_id = any(@chosen) group by ora order by ora",
        new { chosen = Chosen() });

    public List<Row> HeadwayAllTime() => Rows(
        """
        select r.route_short_name as vonal, count(distinct h.nap) as napok, round(avg(h.extra_wait_s)/60, 2) as tobblet_perc,
               round(max(h.cv), 3) as max_cv, sum(h.events_count) as esemenyek
        from kfg_agg_headway h join kfg_st_route r on r.route_id = h.route_id
        group by r.route_short_name order by max(h.cv) desc nulls last
        """);

    public List<Row> ForecastAllTime() => Rows(
        """
        select r.route_short_name as vonal, count(distinct f.nap) as napok, round(avg(f.med_abs_err_s), 1) as median_hiba_mp,
               round(avg(f.within_1min_pct), 1) as percen_belul_pct, sum(f.obs_count) as megfigyeles
        from kfg_agg_forecast f join kfg_st_route r on r.route_id = f.route_id
        group by r.route_short_name order by avg(f.med_abs_err_s)
        """);

    // ---------------------------------------------------------------- AI tool data

    public List<Row> AiKesesAdatok() => Rows(
        """
        select to_char(a.nap, 'YYYY-MM-DD') as nap, r.route_short_name as vonal, round(avg(a.median_dep_delay)/60, 1) as median_perc,
               round(avg(a.pct_dep_gt5), 1) as pct_gt5
        from kfg_agg_route_hour a join kfg_st_route r on r.route_id = a.route_id
        where a.nap >= @from group by a.nap, r.route_short_name order by a.nap, avg(a.median_dep_delay) desc nulls last
        """,
        new { from = Today.AddDays(-2) });

    public List<Row> AiKovetesiAdatok() => Rows(
        """
        select r.route_short_name as vonal, round(max(h.cv), 3) as max_cv, round(avg(h.extra_wait_s)/60, 2) as atlagos_plusz_varakozas_perc,
               sum(h.events_count) as esemenyek
        from kfg_agg_headway h join kfg_st_route r on r.route_id = h.route_id
        where h.nap = @ma group by r.route_short_name order by max(h.cv) desc nulls last
        """,
        new { ma = Today });

    public List<Row> AiHianyzoJaratok() => Rows(
        """
        select r.route_short_name as vonal, sum(m.scheduled_trips) as tervezett, sum(m.observed_trips) as lathato, sum(m.missing_trips) as hianyzo
        from kfg_agg_missing m join kfg_st_route r on r.route_id = m.route_id
        where m.nap = @ma group by r.route_short_name order by sum(m.missing_trips) desc
        """,
        new { ma = Today });

    public List<Row> AiIdojarasHatas() => Rows(
        """
        select w.ora, w.precip_mm as csapadek_mm, w.temp_c as homerseklet_c, round(avg(a.pct_dep_gt5), 1) as atlagos_gt5_pct,
               sum(a.obs_count) as megfigyeles
        from kfg_weather_hour w join kfg_agg_route_hour a on a.nap = w.nap and a.ora = w.ora
        where w.nap = @ma group by w.ora, w.precip_mm, w.temp_c order by w.ora
        """,
        new { ma = Today });
}

/// <summary>A result row: column name → value (Laravel stdClass equivalent).</summary>
public sealed class Row : Dictionary<string, object?>
{
    public Row()
        : base(StringComparer.Ordinal)
    {
    }

    public Row(IDictionary<string, object?> source)
        : base(source, StringComparer.Ordinal)
    {
    }

    public static Row Of(params (string Key, object? Value)[] values)
    {
        var r = new Row();
        foreach (var (k, v) in values)
        {
            r[k] = v;
        }

        return r;
    }

    public object? Get(string key) => TryGetValue(key, out var v) ? v : null;
}
