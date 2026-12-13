using System.Globalization;
using Dapper;
using Kfg.Core.Data;
using Kfg.Core.Feeds;
using Kfg.Core.Metrics;
using Kfg.Core.Time;
using Npgsql;

namespace Kfg.Core.Demo;

/// <summary>
/// Keyless DEMO data: synthetic, deterministic (fixed seed) days for the 12+1 chosen routes, so that every page
/// shows charts without a BKK API key. Primary aggregates are generated; derived tables (daily score, alerts,
/// alert impact, digest, predictions) are built by the real MetricsBuilder. DEMO_MODE=1 stops scheduled jobs and
/// notifications. The generator uses System.Random, so values differ from the PHP mt_rand sequence.
/// </summary>
public sealed class DemoSeeder(KfgDb db, KfgConfig config, MetricsBuilder metrics, BudapestClock clock)
{
    public const int Seed = 20260101;

    /// <summary>Data tables to wipe (children first because of the FKs).</summary>
    public static readonly string[] Tables =
    [
        "kfg_alert_impact", "kfg_rt_alert_entity", "kfg_rt_alert", "kfg_rt_trip_update",
        "kfg_rt_stop_time_update", "kfg_rt_vehicle_position", "kfg_gtfs_load", "kfg_rt_raw",
        "kfg_agg_route_hour", "kfg_agg_route_day", "kfg_agg_stop_hour", "kfg_agg_stop_day",
        "kfg_agg_headway", "kfg_agg_missing", "kfg_agg_scheduled", "kfg_agg_forecast",
        "kfg_alert_feed", "kfg_trip_map", "kfg_weather_hour", "kfg_pred_next", "kfg_pred_headway",
        "kfg_pred_stop", "kfg_daily_digest", "kfg_api_status",
        "kfg_st_stop_time", "kfg_st_trip", "kfg_st_calendar", "kfg_st_calendar_dates",
        "kfg_st_stop", "kfg_st_route",
    ];

    private static readonly Dictionary<string, (string Name, double Lat, double Lon)> Stops = new()
    {
        ["D01"] = ("Kelenföld vasútállomás", 47.4646, 19.0201), ["D02"] = ("Etele út / Fehérvári út", 47.4636, 19.0430),
        ["D03"] = ("Infopark", 47.4700, 19.0560), ["D04"] = ("Népliget", 47.4777, 19.0948),
        ["D05"] = ("Puskás Ferenc Stadion", 47.5004, 19.1027), ["D06"] = ("Árpád híd", 47.5363, 19.0629),
        ["D07"] = ("Jászai Mari tér", 47.5129, 19.0480), ["D08"] = ("Kossuth Lajos tér", 47.5070, 19.0470),
        ["D09"] = ("Vigadó tér", 47.4960, 19.0480), ["D10"] = ("Fővám tér", 47.4870, 19.0580),
        ["D11"] = ("Zsil utca", 47.4810, 19.0630), ["D12"] = ("Közvágóhíd", 47.4720, 19.0731),
        ["D13"] = ("Széll Kálmán tér", 47.5075, 19.0236), ["D14"] = ("Margit híd, budai hídfő", 47.5115, 19.0390),
        ["D15"] = ("Oktogon", 47.5056, 19.0636), ["D16"] = ("Blaha Lujza tér", 47.4964, 19.0704),
        ["D17"] = ("Corvin-negyed", 47.4864, 19.0705), ["D18"] = ("Újbuda-központ", 47.4744, 19.0475),
        ["D19"] = ("Deák Ferenc tér", 47.4975, 19.0544), ["D20"] = ("Kálvin tér", 47.4895, 19.0615),
        ["D21"] = ("Szent Gellért tér", 47.4840, 19.0530), ["D22"] = ("Móricz Zsigmond körtér", 47.4778, 19.0464),
        ["D23"] = ("Budafok, Városház tér", 47.4310, 19.0350), ["D24"] = ("Csepel, Szent Imre tér", 47.4290, 19.0700),
        ["D25"] = ("Csepel, Karácsony Sándor utca", 47.4330, 19.0830), ["D26"] = ("Pesterzsébet, Határ út", 47.4450, 19.1050),
        ["D27"] = ("Pesterzsébet, Baross utca", 47.4360, 19.1120), ["D28"] = ("Bosnyák tér", 47.5130, 19.1160),
        ["D29"] = ("Keleti pályaudvar", 47.5005, 19.0838), ["D30"] = ("Astoria", 47.4935, 19.0605),
        ["D31"] = ("Albertfalva", 47.4470, 19.0370), ["D32"] = ("Kosztolányi Dezső tér", 47.4736, 19.0390),
        ["D33"] = ("Clark Ádám tér", 47.4985, 19.0402), ["D34"] = ("Apor Vilmos tér", 47.4970, 19.0130),
        ["D35"] = ("Gyöngyvirág út", 47.4990, 18.9800), ["D36"] = ("Szondi utca", 47.5110, 19.0650),
        ["D37"] = ("Thököly út", 47.5070, 19.0900), ["D38"] = ("Erzsébet királyné útja", 47.5200, 19.1000),
        ["D39"] = ("Zugló vasútállomás", 47.5160, 19.1050), ["D40"] = ("Arany János utca", 47.5030, 19.0560),
        ["D41"] = ("Hungária körút", 47.4950, 19.1030), ["D42"] = ("Ferencváros vasútállomás", 47.4690, 19.0880),
    };

    /// <summary>Routes: short name → (route_type, long name, base median delay s, headway s, stops). 0 tram, 3 bus, 11 trolley.</summary>
    private static readonly (string Short, int Type, string Long, int Base, int Hw, string[] Stops)[] Routes =
    [
        ("1", 0, "Kelenföld vasútállomás – Árpád híd", 110, 360, ["D01", "D02", "D03", "D04", "D05", "D06"]),
        ("2", 0, "Jászai Mari tér – Közvágóhíd", 60, 480, ["D07", "D08", "D09", "D10", "D11", "D12"]),
        ("4-6", 0, "Széll Kálmán tér – Újbuda-központ (közös pálya)", 95, 150, ["D13", "D14", "D15", "D16", "D17", "D18"]),
        ("4", 0, "Széll Kálmán tér – Újbuda-központ", 115, 600, ["D13", "D14", "D15", "D16", "D17", "D18"]),
        ("6", 0, "Széll Kálmán tér – Móricz Zsigmond körtér", 100, 300, ["D13", "D14", "D15", "D16", "D17", "D22"]),
        ("47", 0, "Deák Ferenc tér – Budafok, Városház tér", 140, 480, ["D19", "D20", "D21", "D22", "D23"]),
        ("51", 0, "Csepel – Pesterzsébet", 80, 900, ["D24", "D25", "D26", "D27"]),
        ("7", 3, "Bosnyák tér – Albertfalva", 230, 240, ["D28", "D29", "D16", "D30", "D21", "D18", "D31"]),
        ("8E", 3, "Keleti pályaudvar – Kelenföld vasútállomás", 190, 420, ["D29", "D30", "D21", "D32", "D01"]),
        ("105", 3, "Deák Ferenc tér – Gyöngyvirág út", 260, 600, ["D19", "D33", "D34", "D35"]),
        ("70", 11, "Kossuth Lajos tér – Erzsébet királyné útja", 150, 540, ["D08", "D36", "D37", "D38"]),
        ("72", 11, "Arany János utca – Zugló vasútállomás", 130, 600, ["D40", "D36", "D37", "D39"]),
        ("79", 11, "Keleti pályaudvar – Ferencváros vasútállomás", 170, 600, ["D29", "D41", "D04", "D42"]),
    ];

    private static readonly string[] AlertTexts =
    [
        "Forgalmi akadály miatt késések a(z) {0} vonalon",
        "Járműhiba miatt ritkábban járnak a(z) {0} járatai",
        "Pályakarbantartás: lassújel a(z) {0} vonalán",
        "Rendezvény miatt terelés a(z) {0} vonalon",
    ];

#pragma warning disable CA5394 // deterministic synthetic data, not security-relevant
    private Random rng = new(Seed);

    private double Rnd(double min = 0, double max = 1) => min + (rng.NextDouble() * (max - min));

    private int RandInt(int min, int max) => rng.Next(min, max + 1);
#pragma warning restore CA5394

    private static double R(double v, int d = 1) => MetricsBuilder.R(v, d);

    private static string RouteId(string shortName) => "DEMO-" + shortName;

    /// <summary>Real data: a raw BKK payload or a loaded static GTFS, outside demo mode.</summary>
    public bool HasRealData()
    {
        if (config.IsDemo())
        {
            return false;
        }

        using var conn = db.Open();
        return conn.ExecuteScalar<bool>(
            "select exists(select 1 from kfg_rt_raw where payload is not null) or exists(select 1 from kfg_st_trip)");
    }

    public bool HasAggregates()
    {
        using var conn = db.Open();
        return conn.ExecuteScalar<bool>("select exists(select 1 from kfg_agg_route_day)");
    }

    /// <summary>Empties every data table; configuration and chosen routes stay.</summary>
    public void Wipe()
    {
        using var conn = db.Open();
        using var tx = conn.BeginTransaction();
        Wipe(conn, tx);
        tx.Commit();
    }

    public void Clear()
    {
        Wipe();
        config.Delete("DEMO_MODE");
    }

    private static void Wipe(NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        foreach (var t in Tables)
        {
            conn.Execute($"delete from {t}", transaction: tx);
        }

        conn.Execute("update kfg_chosen_route set route_id = null", transaction: tx);
    }

    public async Task RunAsync(int days = 7, CancellationToken ct = default)
    {
        rng = new Random(Seed);

        // the flag first: in demo mode MetricsBuilder sends no notifications
        config.Set("DEMO_MODE", "1");

        var today = clock.Today;
        using (var conn = db.Open())
        using (var tx = conn.BeginTransaction())
        {
            Wipe(conn, tx);
            LoadStatic(conn, tx);

            var nowHour = clock.CurrentHour;
            var alertRows = new List<(string Route, DateOnly Nap, int Ora, string Text)>();
            for (var i = days - 1; i >= 0; i--)
            {
                // today: up to the current hour, but at least until noon
                var lastHour = i == 0 ? Math.Min(23, Math.Max(nowHour, 12)) : 23;
                GenerateDay(conn, tx, today.AddDays(-i), i, lastHour, i == 0, alertRows);
            }

            GenerateRawAndLive(conn, tx);
            InsertAlerts(conn, tx, alertRows);
            GenerateApiStatus(conn, tx);
            tx.Commit();
        }

        // derived tables with the real MetricsBuilder (own connections, after the commit)
        for (var i = days - 1; i >= 0; i--)
        {
            var nap = today.AddDays(-i);
            metrics.BuildRouteDay(nap);
            await metrics.BuildAlertsAsync(nap, ct).ConfigureAwait(false);
            metrics.BuildAlertImpact(nap);
            if (i > 0)
            {
                await metrics.BuildDigestAsync(nap, ct).ConfigureAwait(false);
            }
        }

        metrics.BuildPrediction();
        metrics.BuildHeadwayPrediction(today);
        // at night (no trips today yet) predict from the morning data so the table is not empty
        var h = clock.CurrentHour;
        metrics.BuildStopPrediction(today, h >= 5 ? h : 11);
    }

    private static void LoadStatic(NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        conn.Execute(
            "insert into kfg_st_stop (stop_id, stop_name, stop_lat, stop_lon) values (@Id, @Name, @Lat, @Lon)",
            Stops.Select(s => new { Id = s.Key, s.Value.Name, Lat = (decimal)s.Value.Lat, Lon = (decimal)s.Value.Lon }), tx);
        foreach (var r in Routes)
        {
            conn.Execute(
                "insert into kfg_st_route (route_id, agency_id, route_short_name, route_long_name, route_type) values (@id, 'DEMO', @Short, @Long, @Type)",
                new { id = RouteId(r.Short), r.Short, r.Long, r.Type }, tx);
            conn.Execute("update kfg_chosen_route set route_id = @id where route_short_name = @Short", new { id = RouteId(r.Short), r.Short }, tx);
        }
    }

    /// <summary>Time-of-day profile: morning and afternoon peaks.</summary>
    private static double Profile(int ora) =>
        1 + (0.6 * Math.Exp(-Math.Pow(ora - 8, 2) / 3)) + (0.7 * Math.Exp(-Math.Pow(ora - 17, 2) / 4)) - (ora >= 21 ? 0.2 : 0);

    private static DateTimeOffset BpToUtc(DateOnly nap, int ora, int perc = 0) =>
        new(TimeZoneInfo.ConvertTimeToUtc(nap.ToDateTime(new TimeOnly(ora, perc), DateTimeKind.Unspecified), BudapestClock.Zone), TimeSpan.Zero);

    private void GenerateDay(NpgsqlConnection conn, NpgsqlTransaction tx, DateOnly nap, int dayIndex, int lastHour, bool isToday,
        List<(string Route, DateOnly Nap, int Ora, string Text)> alertRows)
    {
        var hours = Enumerable.Range(4, lastHour - 4 + 1).ToArray();

        // weather: December temperatures, afternoon rain on some days
        var rain = new Dictionary<int, double>();
        if (Rnd() < 0.45)
        {
            var start = RandInt(11, 17);
            var end = start + RandInt(1, 3);
            for (var h = start; h <= end; h++)
            {
                rain[h] = R(Rnd(0.2, 2.8));
            }
        }

        var weather = Enumerable.Range(0, (isToday ? lastHour : 23) + 1).Select(h => new
        {
            nap,
            ora = h,
            precip = rain.GetValueOrDefault(h),
            temp = R(1.5 + (3.5 * Math.Sin((h - 9) / 24.0 * 2 * Math.PI)) + Rnd(-1, 1)),
        }).ToList();
        conn.Execute("insert into kfg_weather_hour (nap, ora, precip_mm, temp_c) values (@nap, @ora, @precip, @temp)", weather, tx);

        // disruptions: 1–2 per day on the chosen routes (that hour gets worse)
        var zavarok = new HashSet<(string, int)>();
        var nZavar = RandInt(1, 2);
        for (var k = 0; k < nZavar; k++)
        {
            var shortName = Routes[RandInt(0, Routes.Length - 1)].Short;
            var ora = RandInt(7, Math.Min(19, lastHour));
            zavarok.Add((shortName, ora));
            alertRows.Add((shortName, nap, ora, string.Format(CultureInfo.InvariantCulture, AlertTexts[RandInt(0, AlertTexts.Length - 1)], shortName)));
        }

        var dayFactor = Rnd(0.85, 1.2) * (dayIndex == 2 ? 1.3 : 1.0); // one worse day in the series
        var routeHour = new List<object>();
        var missing = new List<object>();
        var forecast = new List<object>();
        var headway = new List<object>();
        var stopDay = new List<object>();
        var stopHour = new List<object>();

        foreach (var route in Routes)
        {
            var routeId = RouteId(route.Short);
            var routeDayFactor = Rnd(0.8, 1.25);
            var medians = new Dictionary<int, double>();

            foreach (var h in hours)
            {
                var p = Profile(h);
                var zavar = zavarok.Contains((route.Short, h));
                var median = route.Base * 0.75 * p * dayFactor * routeDayFactor * (1 + (0.15 * rain.GetValueOrDefault(h))) * Rnd(0.85, 1.15);
                if (zavar || Rnd() < 0.02)
                {
                    median *= Rnd(2.0, 2.6); // outlier hour (disruption or random)
                }

                medians[h] = median;
                var trips = Math.Max(1, (int)Math.Round(3600.0 / route.Hw * Math.Min(p, 1.4), MidpointRounding.AwayFromZero));

                routeHour.Add(new
                {
                    route_id = routeId,
                    nap,
                    ora = h,
                    obs = trips * route.Stops.Length * RandInt(4, 7),
                    tu = trips * 2,
                    median = R(median),
                    p90 = R((median * 2.1) + Rnd(60, 150)),
                    avg = R((median * 1.15) + 15),
                    // in a disrupted hour the >5 min share jumps (this becomes an alert)
                    pct = R(Math.Max(0.5, Math.Min(85, ((median - 30) / 9) + Rnd(-2, 2) + (zavar ? 30 : 0)))),
                });

                var tervezett = trips * 2;
                var r = Rnd();
                var hiany = Math.Min(r < 0.7 ? 0 : (r < 0.92 ? 1 : RandInt(2, 3)), tervezett);
                missing.Add(new
                {
                    route_id = routeId,
                    nap,
                    ora = h,
                    s = tervezett,
                    o = tervezett - hiany,
                    m = hiany,
                    n = trips * 2 * RandInt(8, 15),
                });

                var err = 35 + (median * 0.22) + Rnd(0, 30);
                forecast.Add(new
                {
                    route_id = routeId,
                    nap,
                    ora = h,
                    med = R(err),
                    avg = R(err * 1.3),
                    within = R(Math.Max(15, Math.Min(95, 100 - (err * 0.55) + Rnd(-5, 5)))),
                    n = RandInt(20, 120),
                });

                foreach (var perc in new[] { 0, 15, 30, 45 })
                {
                    foreach (var dir in new[] { 0, 1 })
                    {
                        var avg = route.Hw * Rnd(0.9, 1.15);
                        var cv = Math.Max(0.05, Math.Min(1.2, 0.15 + (0.3 * (p - 1)) + Rnd(0, 0.25)
                            + (route.Short == "4-6" ? 0.1 : 0) + (zavar ? 0.4 : 0)));
                        headway.Add(new
                        {
                            route_id = routeId,
                            nap,
                            slot = BpToUtc(nap, h, perc),
                            dir,
                            avg = R(avg),
                            std = R(avg * cv),
                            cv = R(cv, 3),
                            extra = R(avg / 2 * cv * cv),
                            n = Math.Max(2, (int)Math.Round(900 / avg, MidpointRounding.AwayFromZero) + RandInt(0, 2)),
                        });
                    }
                }
            }

            // stops: the delay accumulates along the route
            var napiMedian = medians.Values.Average();
            var n = route.Stops.Length;
            for (var k = 0; k < n; k++)
            {
                var stopId = route.Stops[k];
                var f = 0.5 + ((double)k / Math.Max(1, n - 1));
                var avg = napiMedian * f * Rnd(0.9, 1.1);
                stopDay.Add(new
                {
                    route_id = routeId,
                    nap,
                    stop_id = stopId,
                    n = RandInt(60, 320),
                    avg = R(avg),
                    median = R(avg * 0.9),
                    p90 = R((avg * 2.2) + 60),
                    pct = R(Math.Max(0.5, Math.Min(85, (avg - 30) / 9))),
                });
                if (!isToday)
                {
                    continue;
                }

                foreach (var h in hours)
                {
                    var ah = medians[h] * f * Rnd(0.9, 1.1);
                    stopHour.Add(new
                    {
                        route_id = routeId,
                        nap,
                        ora = h,
                        stop_id = stopId,
                        n = RandInt(8, 30),
                        avg = R(ah),
                        median = R(ah * 0.9),
                        p90 = R((ah * 2.2) + 60),
                        pct = R(Math.Max(0.5, Math.Min(85, (ah - 30) / 9))),
                    });
                }
            }
        }

        conn.Execute(
            "insert into kfg_agg_route_hour (route_id, nap, ora, obs_count, tu_count, median_dep_delay, p90_dep_delay, avg_dep_delay, pct_dep_gt5) values (@route_id, @nap, @ora, @obs, @tu, @median, @p90, @avg, @pct)",
            routeHour, tx);
        conn.Execute(
            "insert into kfg_agg_missing (route_id, nap, ora, scheduled_trips, observed_trips, missing_trips, obs_count) values (@route_id, @nap, @ora, @s, @o, @m, @n)",
            missing, tx);
        conn.Execute(
            "insert into kfg_agg_forecast (route_id, nap, ora, med_abs_err_s, avg_abs_err_s, within_1min_pct, obs_count) values (@route_id, @nap, @ora, @med, @avg, @within, @n)",
            forecast, tx);
        conn.Execute(
            "insert into kfg_agg_headway (route_id, nap, slot, direction_id, headway_avg_s, headway_stddev_s, cv, extra_wait_s, events_count) values (@route_id, @nap, @slot, @dir, @avg, @std, @cv, @extra, @n)",
            headway, tx);
        conn.Execute(
            "insert into kfg_agg_stop_day (route_id, nap, stop_id, obs_count, avg_keses_s, median_keses_s, p90_keses_s, pct_gt5) values (@route_id, @nap, @stop_id, @n, @avg, @median, @p90, @pct)",
            stopDay, tx);
        conn.Execute(
            "insert into kfg_agg_stop_hour (route_id, nap, ora, stop_id, obs_count, avg_keses_s, median_keses_s, p90_keses_s, pct_gt5) values (@route_id, @nap, @ora, @stop_id, @n, @avg, @median, @p90, @pct)",
            stopHour, tx);
    }

    /// <summary>Raw fetch log (no payload) for the last 6 hours with a 9-minute gap, plus live VP/TU rows for the last 20 minutes.</summary>
    private void GenerateRawAndLive(NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        var now = clock.UtcNow;
        now = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero);
        const int gapFrom = 200, gapTo = 191; // 9 minutes missing (data quality + continuity demo)

        var rows = new List<RawRow>();
        for (var m = 360; m >= 21; m--)
        {
            if (m <= gapFrom && m >= gapTo)
            {
                continue;
            }

            var t = now.AddMinutes(-m).AddSeconds(RandInt(1, 20));
            foreach (var feed in new[] { FeedTypes.TripUpdates, FeedTypes.VehiclePositions })
            {
                rows.Add(RawRowFor(feed, t, Rnd() < 0.006 ? 503 : 200));
            }

            if (m % 5 == 0)
            {
                rows.Add(RawRowFor(FeedTypes.Alerts, t, 200));
            }
        }

        // static GTFS zip: the latest 03:40 download
        var zip = BpToUtc(BudapestClock.LocalDate(now), 3, 40);
        if (zip > now)
        {
            zip = zip.AddDays(-1);
        }

        rows.Add(RawRowFor(FeedTypes.GtfsZip, zip, 200, 74_000_000));
        foreach (var r in rows)
        {
            InsertRaw(conn, tx, r);
        }

        // last 20 minutes: TU + VP rows per minute, vehicles moving along the routes
        for (var m = 20; m >= 0; m--)
        {
            var t = now.AddMinutes(-m).AddSeconds(5);
            var tuRaw = InsertRaw(conn, tx, RawRowFor(FeedTypes.TripUpdates, t, 200));
            var vpRaw = InsertRaw(conn, tx, RawRowFor(FeedTypes.VehiclePositions, t, 200));
            var vp = new List<object>();
            var tu = new List<object>();
            foreach (var route in Routes)
            {
                for (var v = 0; v < 3; v++)
                {
                    var tripId = $"DEMO-{route.Short}-T{v}";
                    var vehicleId = $"DEMO-{route.Short}-V{v}";
                    var (lat, lon, stopId) = Along(route.Stops, ((v / 3.0) + ((20 - m) * 0.012)) % 1.0);
                    vp.Add(new
                    {
                        raw_id = vpRaw,
                        entity_id = vehicleId,
                        trip_id = tripId,
                        route_id = RouteId(route.Short),
                        dir = v % 2,
                        vehicle_id = vehicleId,
                        label = "D" + (100 + v).ToString(CultureInfo.InvariantCulture),
                        lat = Math.Round((decimal)lat, 6),
                        lon = Math.Round((decimal)lon, 6),
                        stop_id = stopId,
                        t,
                    });
                    tu.Add(new
                    {
                        raw_id = tuRaw,
                        entity_id = tripId,
                        trip_id = tripId,
                        route_id = RouteId(route.Short),
                        dir = v % 2,
                        vehicle_id = vehicleId,
                        delay = (int)Math.Round(route.Base * Rnd(0.5, 1.6), MidpointRounding.AwayFromZero),
                        t,
                    });
                }
            }

            conn.Execute(
                """
                insert into kfg_rt_vehicle_position (raw_id, entity_id, trip_id, route_id, direction_id, vehicle_id, vehicle_label,
                  latitude, longitude, stop_id, current_status, observed_at)
                values (@raw_id, @entity_id, @trip_id, @route_id, @dir, @vehicle_id, @label, @lat, @lon, @stop_id, 2, @t)
                """,
                vp, tx);
            conn.Execute(
                """
                insert into kfg_rt_trip_update (raw_id, entity_id, trip_id, route_id, direction_id, vehicle_id, tu_delay, observed_at)
                values (@raw_id, @entity_id, @trip_id, @route_id, @dir, @vehicle_id, @delay, @t)
                """,
                tu, tx);
        }
    }

    private sealed record RawRow(string Feed, DateTimeOffset FetchedAt, int Status, long? FeedTs, int? Bytes, string? Error, string ParseStatus);

    private RawRow RawRowFor(string feed, DateTimeOffset fetchedAt, int status, int? bytes = null)
    {
        bytes ??= feed switch
        {
            FeedTypes.TripUpdates => RandInt(380_000, 460_000),
            FeedTypes.VehiclePositions => RandInt(95_000, 130_000),
            _ => RandInt(8_000, 15_000),
        };
        var ok = status == 200;
        return new RawRow(feed, fetchedAt, status, ok ? fetchedAt.ToUnixTimeSeconds() : null, ok ? bytes : null,
            ok ? null : $"HTTP {status} (demo)", ok ? "OK" : "ERROR");
    }

    private static long InsertRaw(NpgsqlConnection conn, NpgsqlTransaction tx, RawRow r) =>
        conn.ExecuteScalar<long>(
            """
            insert into kfg_rt_raw (feed_type, fetched_at, http_status, feed_timestamp, payload, payload_bytes, error_msg, parse_status, parsed_at)
            values (@Feed, @FetchedAt, @Status, @FeedTs, null, @Bytes, @Error, @ParseStatus, @FetchedAt) returning raw_id
            """,
            r, tx);

    /// <summary>Point on the polyline between the stops at fraction t (0..1).</summary>
    private static (double Lat, double Lon, string StopId) Along(string[] stops, double t)
    {
        var seg = t * (stops.Length - 1);
        var i = Math.Min((int)Math.Floor(seg), stops.Length - 2);
        var f = seg - i;
        var a = Stops[stops[i]];
        var b = Stops[stops[i + 1]];
        return (a.Lat + ((b.Lat - a.Lat) * f), a.Lon + ((b.Lon - a.Lon) * f), stops[i + 1]);
    }

    private void InsertAlerts(NpgsqlConnection conn, NpgsqlTransaction tx, List<(string Route, DateOnly Nap, int Ora, string Text)> alertRows)
    {
        for (var k = 0; k < alertRows.Count; k++)
        {
            var a = alertRows[k];
            // seconds differ from the per-minute rows (1–20 s): unique feed_timestamp
            var t = BpToUtc(a.Nap, a.Ora, 20).AddSeconds(30 + (k % 30));
            if (t > clock.UtcNow)
            {
                continue; // a disruption in the future is not recorded
            }

            var rawId = InsertRaw(conn, tx, RawRowFor(FeedTypes.Alerts, t, 200));
            var alertRowId = conn.ExecuteScalar<long>(
                """
                insert into kfg_rt_alert (raw_id, alert_id, cause, effect, header_text, description_text, observed_at)
                values (@rawId, @alertId, 1, 8, @text, 'Szintetikus demó-zavar (nem valódi BKK-közlemény).', @t) returning alert_row_id
                """,
                new { rawId, alertId = "DEMO-ALERT-" + k.ToString(CultureInfo.InvariantCulture), text = a.Text, t }, tx);
            conn.Execute(
                "insert into kfg_rt_alert_entity (raw_id, alert_row_id, agency_id, route_id, affects_chosen) values (@rawId, @alertRowId, 'DEMO', @routeId, true)",
                new { rawId, alertRowId, routeId = RouteId(a.Route) }, tx);
        }
    }

    /// <summary>External API probes for the last 24 hours (Groq, open-meteo).</summary>
    private void GenerateApiStatus(NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        var now = clock.UtcNow;
        now = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero);
        var rows = new List<object>();
        for (var m = 24 * 60; m >= 0; m -= 15)
        {
            var t = now.AddMinutes(-m);
            rows.Add(new { service = "GROQ", t, status = 401, ms = RandInt(120, 380), ok = true, note = (string?)"elerheto (401: az auth az app oldalan ellenorzott)" });
            var good = Rnd() > 0.02;
            rows.Add(new { service = "OPENMETEO", t, status = good ? 200 : 503, ms = RandInt(70, 220), ok = good, note = (string?)null });
        }

        conn.Execute(
            "insert into kfg_api_status (service, checked_at, http_status, latency_ms, ok_flag, note) values (@service, @t, @status, @ms, @ok, @note)",
            rows, tx);
    }
}
