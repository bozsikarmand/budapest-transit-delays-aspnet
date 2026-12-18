using System.Globalization;
using Dapper;
using Kfg.Core.Data;
using Kfg.Core.Gtfs;
using Kfg.Core.Notify;
using Kfg.Core.Time;
using Npgsql;

namespace Kfg.Core.Metrics;

/// <summary>
/// Aggregate builders (port of the Laravel MetricsBuilder / Oracle kfg_metrics).
/// The hourly build is incremental: observation-based aggregates rebuild only the hours
/// still covered by the STU window; headway and missing rebuild the last 2 hours.
/// buildAll(full: true) is the nightly full rebuild.
/// Differences from the Laravel version (documented in METHODOLOGY):
///  - the day window is [Budapest 00:00, next Budapest 00:00), so DST days are 23 or 25 hours;
///  - per-event SQL loops (forecast, trip map) are single set-based statements with the same semantics.
/// </summary>
public sealed class MetricsBuilder(
    KfgDb db,
    BudapestClock clock,
    NotificationFanout notify,
    KfgConfig config,
    IDigestMailer? mailer = null) : IScheduledAggregateBuilder
{
    /// <summary>Delay above 5 minutes = 300 s.</summary>
    public const int Gt5ThresholdS = 300;

    /// <summary>Alert: hourly >5 min share is 20 percentage points worse than the daily average.</summary>
    public const double AlertPctDelta = 20.0;

    private const int DeleteBatch = 50000;

    // ------------------------------------------------------------------
    // Shared helpers
    // ------------------------------------------------------------------

    /// <summary>PHP round(): half away from zero.</summary>
    public static double R(double v, int digits = 1) => Math.Round(v, digits, MidpointRounding.AwayFromZero);

    /// <summary>percentile_cont with linear interpolation; null for an empty list.</summary>
    public static double? Percentile(IEnumerable<double> values, double p)
    {
        var v = values.ToArray();
        if (v.Length == 0)
        {
            return null;
        }

        Array.Sort(v);
        if (v.Length == 1)
        {
            return v[0];
        }

        var rank = p * (v.Length - 1);
        var lo = (int)Math.Floor(rank);
        var hi = (int)Math.Ceiling(rank);
        return lo == hi ? v[lo] : v[lo] + ((v[hi] - v[lo]) * (rank - lo));
    }

    /// <summary>Sample standard deviation (n-1), as Oracle STDDEV; null below 2 values.</summary>
    public static double? StddevSample(IReadOnlyList<double> values)
    {
        var n = values.Count;
        if (n < 2)
        {
            return null;
        }

        var mean = values.Sum() / n;
        var sum = values.Sum(x => (x - mean) * (x - mean));
        return Math.Sqrt(sum / (n - 1));
    }

    /// <summary>Least-squares line: (slope, intercept).</summary>
    public static (double Slope, double Intercept) LinFit(IReadOnlyList<double> x, IReadOnlyList<double> y)
    {
        var n = x.Count;
        double sumX = x.Sum(), sumY = y.Sum(), sumXy = 0, sumXx = 0;
        for (var i = 0; i < n; i++)
        {
            sumXy += x[i] * y[i];
            sumXx += x[i] * x[i];
        }

        var denom = (n * sumXx) - (sumX * sumX);
        if (denom == 0.0)
        {
            return (0.0, sumY / n);
        }

        var slope = ((n * sumXy) - (sumX * sumY)) / denom;
        return (slope, (sumY - (slope * sumX)) / n);
    }

    /// <summary>Reliability score 0..100: 100 - min(avg, 600)/600*50 - pct_gt5*50/100; null without data.</summary>
    public double? ReliabilityScore(string routeId, DateOnly nap)
    {
        using var conn = db.Open();
        return ReliabilityScore(conn, routeId, nap);
    }

    private static double? ReliabilityScore(NpgsqlConnection conn, string routeId, DateOnly nap)
    {
        var row = conn.QuerySingle<(double? A, double? P)>(
            "select avg(avg_dep_delay)::float8, avg(pct_dep_gt5)::float8 from kfg_agg_route_hour where route_id = @routeId and nap = @nap",
            new { routeId, nap });
        if (row.A is null)
        {
            return null;
        }

        return R(100 - (Math.Min(row.A.Value, 600) / 600 * 50) - ((row.P ?? 0) / 100 * 50));
    }

    private static string[] Chosen(NpgsqlConnection conn) =>
        conn.Query<string>("select route_id from kfg_chosen_route where route_id is not null").ToArray();

    /// <summary>Earliest Budapest hour of the day still covered by the STU window (0 if the window starts earlier).</summary>
    private int CoveredFromHour(NpgsqlConnection conn, DateOnly nap)
    {
        var min = conn.ExecuteScalar<DateTimeOffset?>("select min(observed_at) from kfg_rt_stop_time_update")
                  ?? clock.UtcNow.AddHours(-26);
        return BudapestClock.LocalDate(min) != nap ? 0 : BudapestClock.LocalHour(min);
    }

    /// <summary>Delays outside −5 minutes to +3 hours are bad data and are dropped.</summary>
    private const double MinDelaySeconds = -300;
    private const double MaxDelaySeconds = 3 * 3600;

    public sealed record DelayObservation(string RouteId, int Ora, double KesesMp, string TripId, string? StopId);

    /// <summary>
    /// Departure-delay observations (kfg_vw_dep_delay_obs). Delay = estimated departure − scheduled departure;
    /// the schedule anchor is (1) the realcity extension sched_departure_time, else (2) static GTFS via kfg_trip_map.
    /// </summary>
    public List<DelayObservation> DepDelayObservations(DateOnly nap, int fromHour = 0)
    {
        using var conn = db.Open();
        return DepDelayObservations(conn, nap, fromHour);
    }

    private static List<DelayObservation> DepDelayObservations(NpgsqlConnection conn, DateOnly nap, int fromHour)
    {
        var (dayStart, dayEnd) = BudapestClock.DayWindowUtc(nap);
        var chosen = Chosen(conn);
        var result = new List<DelayObservation>();
        if (chosen.Length == 0)
        {
            return result;
        }

        var dayStartCache = new Dictionary<string, long?>(StringComparer.Ordinal);
        var rows = conn.Query<(string TripId, string RouteId, string? StopId, string? TripStartDate, long DepartureTime,
            long? SchedDepartureTime, int? DepartureSecs, DateTimeOffset ObservedAt)>(
            """
            select s.trip_id, t.route_id, s.stop_id, t.trip_start_date, s.departure_time, s.sched_departure_time,
                   st2.departure_secs, s.observed_at
            from kfg_rt_stop_time_update s
            join kfg_rt_trip_update t on t.raw_id = s.raw_id and t.trip_id = s.trip_id
            left join kfg_trip_map m on m.rt_trip_id = s.trip_id
            left join kfg_st_stop_time st2 on st2.trip_id = m.static_trip_id and st2.stop_sequence = s.stop_sequence
            where s.departure_time is not null
              and (s.schedule_relationship is null or s.schedule_relationship = 0)
              and t.route_id = any(@chosen)
              and s.observed_at >= @dayStart and s.observed_at < @dayEnd
            order by s.stu_id
            """,
            new { chosen, dayStart, dayEnd },
            buffered: false);

        foreach (var r in rows)
        {
            var menetrendi = r.SchedDepartureTime;
            if (menetrendi is null && r.DepartureSecs is not null && r.TripStartDate is not null)
            {
                if (!dayStartCache.TryGetValue(r.TripStartDate, out var dayStartEpoch))
                {
                    dayStartEpoch = DateOnly.TryParseExact(r.TripStartDate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                        ? BudapestClock.ServiceDayStartUtc(d).ToUnixTimeSeconds()
                        : null;
                    dayStartCache[r.TripStartDate] = dayStartEpoch;
                }

                if (dayStartEpoch is not null)
                {
                    menetrendi = dayStartEpoch + r.DepartureSecs.Value;
                }
            }

            if (menetrendi is null)
            {
                continue;
            }

            var keses = r.DepartureTime - (double)menetrendi.Value;
            if (keses is < MinDelaySeconds or > MaxDelaySeconds)
            {
                continue;
            }

            var ora = BudapestClock.LocalHour(r.ObservedAt);
            if (ora < fromHour)
            {
                continue;
            }

            result.Add(new DelayObservation(r.RouteId, ora, keses, r.TripId, r.StopId));
        }

        return result;
    }

    // ------------------------------------------------------------------
    // 1. Route punctuality per hour (incremental)
    // ------------------------------------------------------------------
    public void BuildRouteHourly(DateOnly? nap = null, int? fromHour = null)
    {
        var day = nap ?? clock.Today;
        using var conn = db.Open();
        var from = fromHour ?? CoveredFromHour(conn, day);

        conn.Execute("delete from kfg_agg_route_hour where nap = @day and ora >= @from", new { day, from });

        var obs = DepDelayObservations(conn, day, from);
        var tuCounts = TuCountsByHour(conn, day, from);

        var rows = obs.GroupBy(o => (o.RouteId, o.Ora)).Select(g =>
        {
            var k = g.Select(o => o.KesesMp).ToList();
            return new
            {
                route_id = g.Key.RouteId,
                nap = day,
                ora = g.Key.Ora,
                obs_count = k.Count,
                tu_count = tuCounts.GetValueOrDefault((g.Key.RouteId, g.Key.Ora)),
                median = R(Percentile(k, 0.5)!.Value),
                p90 = R(Percentile(k, 0.9)!.Value),
                avg = R(k.Sum() / k.Count),
                pct = R(k.Count(x => x > Gt5ThresholdS) / (double)k.Count * 100),
            };
        }).ToList();

        conn.Execute(
            """
            insert into kfg_agg_route_hour (route_id, nap, ora, obs_count, tu_count, median_dep_delay, p90_dep_delay, avg_dep_delay, pct_dep_gt5)
            values (@route_id, @nap, @ora, @obs_count, @tu_count, @median, @p90, @avg, @pct)
            on conflict (route_id, nap, ora) do update set obs_count = excluded.obs_count, tu_count = excluded.tu_count,
              median_dep_delay = excluded.median_dep_delay, p90_dep_delay = excluded.p90_dep_delay,
              avg_dep_delay = excluded.avg_dep_delay, pct_dep_gt5 = excluded.pct_dep_gt5
            """,
            rows);
    }

    /// <summary>Distinct TU trips per route and Budapest hour.</summary>
    private static Dictionary<(string, int), int> TuCountsByHour(NpgsqlConnection conn, DateOnly nap, int fromHour)
    {
        var (dayStart, dayEnd) = BudapestClock.DayWindowUtc(nap);
        var sets = new Dictionary<(string, int), HashSet<string>>();
        foreach (var r in conn.Query<(string RouteId, string TripId, DateTimeOffset ObservedAt)>(
                     "select route_id, trip_id, observed_at from kfg_rt_trip_update where route_id = any(@chosen) and observed_at >= @dayStart and observed_at < @dayEnd",
                     new { chosen = Chosen(conn), dayStart, dayEnd }, buffered: false))
        {
            var ora = BudapestClock.LocalHour(r.ObservedAt);
            if (ora < fromHour)
            {
                continue;
            }

            if (!sets.TryGetValue((r.RouteId, ora), out var s))
            {
                sets[(r.RouteId, ora)] = s = new HashSet<string>(StringComparer.Ordinal);
            }

            s.Add(r.TripId);
        }

        return sets.ToDictionary(kv => kv.Key, kv => kv.Value.Count);
    }

    // ------------------------------------------------------------------
    // 2. Headway on frequent routes, 15-minute UTC slots.
    //    Event: a vehicle's first STOPPED_AT at a stop (per direction). VP is kept 48 h.
    // ------------------------------------------------------------------
    public void BuildHeadway(DateOnly? nap = null, int? hours = null)
    {
        var day = nap ?? clock.Today;
        var (dayStart, dayEnd) = BudapestClock.DayWindowUtc(day);
        using var conn = db.Open();
        var chosen = Chosen(conn);

        DateTimeOffset? cutSlot = null;
        if (hours is not null)
        {
            var t = clock.UtcNow.ToUnixTimeSeconds() - ((hours.Value - 1) * 3600L);
            cutSlot = DateTimeOffset.FromUnixTimeSeconds(t - (t % 900));
        }

        conn.Execute(
            "delete from kfg_agg_headway where nap = @day and (@cut::timestamptz is null or slot >= @cut)",
            new { day, cut = cutSlot });
        if (chosen.Length == 0)
        {
            return;
        }

        var arrivals = new Dictionary<(string Route, int Dir, string Stop, string Vehicle), long>();
        var lastStop = new Dictionary<(string, string, int), string>();
        foreach (var r in conn.Query<(string VehicleId, string RouteId, int? DirectionId, string StopId, DateTimeOffset ObservedAt)>(
                     """
                     select vehicle_id, route_id, direction_id, stop_id, observed_at from kfg_rt_vehicle_position
                     where route_id = any(@chosen) and current_status = 1 and stop_id is not null
                       and observed_at >= @dayStart and observed_at < @dayEnd
                     order by vehicle_id, route_id, direction_id, observed_at
                     """,
                     new { chosen, dayStart, dayEnd }, buffered: false))
        {
            var dir = r.DirectionId ?? -1;
            var vkey = (r.VehicleId, r.RouteId, dir);
            if (lastStop.TryGetValue(vkey, out var prev) && prev == r.StopId)
            {
                continue;
            }

            lastStop[vkey] = r.StopId;
            var akey = (r.RouteId, dir, r.StopId, r.VehicleId);
            var ts = r.ObservedAt.ToUnixTimeSeconds();
            if (!arrivals.TryGetValue(akey, out var old) || ts < old)
            {
                arrivals[akey] = ts;
            }
        }

        var slots = new Dictionary<(string Route, int Dir, long Slot), List<double>>();
        foreach (var g in arrivals.GroupBy(a => (a.Key.Route, a.Key.Dir, a.Key.Stop)))
        {
            var times = g.Select(a => a.Value).Order().ToArray();
            for (var i = 1; i < times.Length; i++)
            {
                var h = times[i] - times[i - 1];
                if (h is < 60 or > 1800)
                {
                    continue; // only 1–30 minute headways are meaningful
                }

                var slotTs = times[i] - (times[i] % 900);
                var key = (g.Key.Route, g.Key.Dir, slotTs);
                if (!slots.TryGetValue(key, out var list))
                {
                    slots[key] = list = [];
                }

                list.Add(h);
            }
        }

        var rows = new List<object>();
        foreach (var (key, hw) in slots)
        {
            var slot = DateTimeOffset.FromUnixTimeSeconds(key.Slot);
            if (cutSlot is not null && slot < cutSlot)
            {
                continue;
            }

            var avg = hw.Sum() / hw.Count;
            var std = StddevSample(hw) ?? 0.0;
            double? cv = avg != 0.0 ? std / avg : null;
            rows.Add(new
            {
                route_id = key.Route,
                nap = day,
                slot,
                direction_id = key.Dir,
                avg = R(avg),
                std = R(std),
                cv = cv is null ? (double?)null : R(cv.Value, 3),
                extra = cv is null ? (double?)null : R(avg / 2 * cv.Value * cv.Value),
                n = hw.Count,
            });
        }

        conn.Execute(
            """
            insert into kfg_agg_headway (route_id, nap, slot, direction_id, headway_avg_s, headway_stddev_s, cv, extra_wait_s, events_count)
            values (@route_id, @nap, @slot, @direction_id, @avg, @std, @cv, @extra, @n) on conflict do nothing
            """,
            rows);
    }

    // ------------------------------------------------------------------
    // Scheduled trips per route and hour from static GTFS: once a day
    // (build-full and after a static load). Night trips (>24h) go to hours 24+ (known limitation).
    // ------------------------------------------------------------------
    public void BuildScheduled() => BuildScheduled(null);

    public void BuildScheduled(DateOnly? nap)
    {
        var day = nap ?? clock.Today;
        using var conn = db.Open();
        BuildScheduled(conn, day);
    }

    private static void BuildScheduled(NpgsqlConnection conn, DateOnly day)
    {
        var chosen = Chosen(conn);
        conn.Execute("delete from kfg_agg_scheduled where nap = @day", new { day });
        if (chosen.Length == 0)
        {
            return;
        }

        conn.Execute(
            """
            insert into kfg_agg_scheduled (route_id, nap, ora, scheduled_trips)
            select t.route_id, @day, st.departure_secs / 3600, count(*)
            from kfg_st_trip t
            join kfg_st_calendar_dates cd on cd.service_id = t.service_id
            join kfg_st_stop_time st on st.trip_id = t.trip_id and st.stop_sequence = 1
            where t.route_id = any(@chosen) and cd.date_str = @dateStr and cd.exception_type = 1
              and st.departure_secs is not null
            group by t.route_id, st.departure_secs / 3600
            on conflict do nothing
            """,
            new { day, chosen, dateStr = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) });
    }

    // ------------------------------------------------------------------
    // 3. Scheduled vs observed trips per route and hour; hours = rebuild only the last N hours.
    // ------------------------------------------------------------------
    public void BuildMissingTrips(DateOnly? nap = null, int? hours = null)
    {
        var day = nap ?? clock.Today;
        var (dayStart, dayEnd) = BudapestClock.DayWindowUtc(day);
        using var conn = db.Open();
        var chosen = Chosen(conn);
        int? cut = hours is null ? null : Math.Max(clock.CurrentHour - hours.Value + 1, 0);

        conn.Execute("delete from kfg_agg_missing where nap = @day and (@cut::int is null or ora >= @cut)", new { day, cut });
        if (chosen.Length == 0)
        {
            return;
        }

        if (!conn.ExecuteScalar<bool>("select exists(select 1 from kfg_agg_scheduled where nap = @day)", new { day }))
        {
            BuildScheduled(conn, day);
        }

        var planned = conn.Query<(string RouteId, int Ora, int N)>(
                "select route_id, ora, scheduled_trips from kfg_agg_scheduled where nap = @day and (@cut::int is null or ora >= @cut)",
                new { day, cut })
            .ToDictionary(r => (r.RouteId, r.Ora), r => r.N);

        var observed = new Dictionary<(string, int), HashSet<string>>();
        var obsCount = new Dictionary<(string, int), int>();
        foreach (var r in conn.Query<(string RouteId, string TripId, DateTimeOffset ObservedAt)>(
                     "select route_id, trip_id, observed_at from kfg_rt_trip_update where route_id = any(@chosen) and observed_at >= @dayStart and observed_at < @dayEnd",
                     new { chosen, dayStart, dayEnd }, buffered: false))
        {
            var ora = BudapestClock.LocalHour(r.ObservedAt);
            if (cut is not null && ora < cut)
            {
                continue;
            }

            var key = (r.RouteId, ora);
            if (!observed.TryGetValue(key, out var s))
            {
                observed[key] = s = new HashSet<string>(StringComparer.Ordinal);
            }

            s.Add(r.TripId);
            obsCount[key] = obsCount.GetValueOrDefault(key) + 1;
        }

        var rows = planned.Keys.Union(observed.Keys).Select(k =>
        {
            var s = planned.GetValueOrDefault(k);
            var o = observed.TryGetValue(k, out var set) ? set.Count : 0;
            return new
            {
                route_id = k.Item1,
                nap = day,
                ora = k.Item2,
                s,
                o,
                missing = Math.Max(s - o, 0), // an extra trip is not "missing"
                n = obsCount.GetValueOrDefault(k),
            };
        }).ToList();

        conn.Execute(
            """
            insert into kfg_agg_missing (route_id, nap, ora, scheduled_trips, observed_trips, missing_trips, obs_count)
            values (@route_id, @nap, @ora, @s, @o, @missing, @n) on conflict do nothing
            """,
            rows);
    }

    // ------------------------------------------------------------------
    // 4. Stop level: hourly staging + daily (median of hourly medians)
    // ------------------------------------------------------------------
    public void BuildStopDay(DateOnly? nap = null, int? fromHour = null)
    {
        var day = nap ?? clock.Today;
        using var conn = db.Open();
        var from = fromHour ?? CoveredFromHour(conn, day);

        conn.Execute("delete from kfg_agg_stop_hour where nap = @day and ora >= @from", new { day, from });

        var rows = DepDelayObservations(conn, day, from)
            .Where(o => o.StopId is not null)
            .GroupBy(o => (o.RouteId, o.Ora, StopId: o.StopId!))
            .Select(g =>
            {
                var k = g.Select(o => o.KesesMp).ToList();
                return new
                {
                    route_id = g.Key.RouteId,
                    nap = day,
                    ora = g.Key.Ora,
                    stop_id = g.Key.StopId,
                    n = k.Count,
                    avg = R(k.Sum() / k.Count),
                    median = R(Percentile(k, 0.5)!.Value),
                    p90 = R(Percentile(k, 0.9)!.Value),
                    pct = R(k.Count(x => x > Gt5ThresholdS) / (double)k.Count * 100),
                };
            }).ToList();

        conn.Execute(
            """
            insert into kfg_agg_stop_hour (route_id, nap, ora, stop_id, obs_count, avg_keses_s, median_keses_s, p90_keses_s, pct_gt5)
            values (@route_id, @nap, @ora, @stop_id, @n, @avg, @median, @p90, @pct)
            on conflict (route_id, nap, ora, stop_id) do update set obs_count = excluded.obs_count, avg_keses_s = excluded.avg_keses_s,
              median_keses_s = excluded.median_keses_s, p90_keses_s = excluded.p90_keses_s, pct_gt5 = excluded.pct_gt5
            """,
            rows);

        conn.Execute("delete from kfg_agg_stop_day where nap = @day", new { day });

        var hourly = conn.Query<(string RouteId, string StopId, int Obs, double? Avg, double? Median, double? P90, double? Pct)>(
            "select route_id, stop_id, obs_count, avg_keses_s::float8, median_keses_s::float8, p90_keses_s::float8, pct_gt5::float8 from kfg_agg_stop_hour where nap = @day",
            new { day });

        // Laravel's ->filter() keeps 0.0 on PostgreSQL (numerics arrive as strings), so only nulls are dropped here.
        var dayRows = hourly.GroupBy(h => (h.RouteId, h.StopId)).Select(g =>
        {
            var obs = g.Sum(h => h.Obs);
            double? avgW = obs > 0 ? g.Sum(h => (h.Avg ?? 0) * h.Obs) / obs : null;
            var pcts = g.Where(h => h.Pct is not null).Select(h => h.Pct!.Value).ToList();
            return new
            {
                route_id = g.Key.RouteId,
                nap = day,
                stop_id = g.Key.StopId,
                n = obs,
                avg = avgW is null ? (double?)null : R(avgW.Value),
                median = R(Percentile(g.Where(h => h.Median is not null).Select(h => h.Median!.Value), 0.5) ?? 0),
                p90 = R(Percentile(g.Where(h => h.P90 is not null).Select(h => h.P90!.Value), 0.5) ?? 0),
                pct = pcts.Count > 0 ? R(pcts.Average()) : 0,
            };
        }).ToList();

        conn.Execute(
            """
            insert into kfg_agg_stop_day (route_id, nap, stop_id, obs_count, avg_keses_s, median_keses_s, p90_keses_s, pct_gt5)
            values (@route_id, @nap, @stop_id, @n, @avg, @median, @p90, @pct) on conflict do nothing
            """,
            dayRows);
    }

    // ------------------------------------------------------------------
    // 5. Daily route summary (median of the hourly values)
    // ------------------------------------------------------------------
    public void BuildRouteDay(DateOnly? nap = null)
    {
        var day = nap ?? clock.Today;
        using var conn = db.Open();
        conn.Execute("delete from kfg_agg_route_day where nap = @day", new { day });

        var hours = conn.Query<(string RouteId, int Obs, double? Median, double? P90, double? Pct)>(
            "select route_id, obs_count, median_dep_delay::float8, p90_dep_delay::float8, pct_dep_gt5::float8 from kfg_agg_route_hour where nap = @day",
            new { day });

        var rows = hours.GroupBy(h => h.RouteId).Select(g =>
        {
            var pcts = g.Where(h => h.Pct is not null).Select(h => h.Pct!.Value).ToList();
            return new
            {
                route_id = g.Key,
                nap = day,
                n = g.Sum(h => h.Obs),
                median = Percentile(g.Where(h => h.Median is not null).Select(h => h.Median!.Value), 0.5),
                p90 = Percentile(g.Where(h => h.P90 is not null).Select(h => h.P90!.Value), 0.5),
                pct = R(pcts.Count > 0 ? pcts.Average() : 0),
                score = ReliabilityScore(conn, g.Key, day),
            };
        }).ToList();

        conn.Execute(
            """
            insert into kfg_agg_route_day (route_id, nap, obs_count, median_delay_s, p90_delay_s, pct_gt5, score)
            values (@route_id, @nap, @n, @median, @p90, @pct, @score) on conflict do nothing
            """,
            rows);
    }

    // ------------------------------------------------------------------
    // 6. Accuracy of the FUTÁR delay estimate. Event: first STOPPED_AT at a stop (VP).
    //    Estimate: latest TU made at least 5 minutes before the event. |error| > 30 min = mismatch, dropped.
    // ------------------------------------------------------------------
    public void BuildForecast(DateOnly? nap = null, int? fromHour = null)
    {
        var day = nap ?? clock.Today;
        var (dayStart, dayEnd) = BudapestClock.DayWindowUtc(day);
        using var conn = db.Open();
        var from = fromHour ?? CoveredFromHour(conn, day);
        var chosen = Chosen(conn);

        conn.Execute("delete from kfg_agg_forecast where nap = @day and ora >= @from", new { day, from });
        if (chosen.Length == 0)
        {
            return;
        }

        var pairs = conn.Query<(string RouteId, DateTimeOffset Tenyleges, long Becsult)>(
            """
            select e.route_id, e.tenyleges, b.departure_time
            from (
              select trip_id, stop_id, route_id, min(observed_at) as tenyleges
              from kfg_rt_vehicle_position
              where current_status = 1 and stop_id is not null and trip_id is not null
                and route_id = any(@chosen) and observed_at >= @dayStart and observed_at < @dayEnd
              group by trip_id, stop_id, route_id
            ) e
            cross join lateral (
              select s.departure_time from kfg_rt_stop_time_update s
              where s.trip_id = e.trip_id and s.stop_id = e.stop_id and s.departure_time is not null
                and s.observed_at <= e.tenyleges - interval '5 minutes'
              order by s.observed_at desc limit 1
            ) b
            """,
            new { chosen, dayStart, dayEnd });

        var groups = new Dictionary<(string, int), List<double>>();
        foreach (var p in pairs)
        {
            var ora = BudapestClock.LocalHour(p.Tenyleges);
            if (ora < from)
            {
                continue;
            }

            var err = Math.Abs(p.Tenyleges.ToUnixTimeSeconds() - p.Becsult);
            if (err > 1800)
            {
                continue; // mismatched pair
            }

            var key = (p.RouteId, ora);
            if (!groups.TryGetValue(key, out var list))
            {
                groups[key] = list = [];
            }

            list.Add(err);
        }

        var rows = groups.Select(g => new
        {
            route_id = g.Key.Item1,
            nap = day,
            ora = g.Key.Item2,
            med = R(Percentile(g.Value, 0.5)!.Value),
            avg = R(g.Value.Sum() / g.Value.Count),
            within = R(g.Value.Count(e => e <= 60) / (double)g.Value.Count * 100),
            n = g.Value.Count,
        }).ToList();

        conn.Execute(
            """
            insert into kfg_agg_forecast (route_id, nap, ora, med_abs_err_s, avg_abs_err_s, within_1min_pct, obs_count)
            values (@route_id, @nap, @ora, @med, @avg, @within, @n)
            on conflict (route_id, nap, ora) do update set med_abs_err_s = excluded.med_abs_err_s,
              avg_abs_err_s = excluded.avg_abs_err_s, within_1min_pct = excluded.within_1min_pct, obs_count = excluded.obs_count
            """,
            rows);
    }

    // ------------------------------------------------------------------
    // 7. RT trip → static GTFS trip mapping (direct id match; null = extra trip)
    // ------------------------------------------------------------------
    public void BuildTripMap()
    {
        var now = clock.UtcNow;
        using var conn = db.Open();
        conn.Execute(
            """
            insert into kfg_trip_map (rt_trip_id, route_id, static_trip_id, mapped_at)
            select distinct on (t.trip_id) t.trip_id, t.route_id, s.trip_id, @now
            from kfg_rt_trip_update t
            left join kfg_st_trip s on s.trip_id = t.trip_id
            where t.observed_at > @since and t.route_id is not null
              and not exists (select 1 from kfg_trip_map m where m.rt_trip_id = t.trip_id)
            order by t.trip_id
            on conflict do nothing
            """,
            new { now, since = now.AddHours(-48) });
    }

    // ------------------------------------------------------------------
    // 8. Alerts: hourly >5 min share vs the route's own daily average; +20 points = alert (+ push for new ones)
    // ------------------------------------------------------------------
    public async Task BuildAlertsAsync(DateOnly? nap = null, CancellationToken ct = default)
    {
        var day = nap ?? clock.Today;
        var conn = await db.OpenAsync(ct).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            var before = conn.Query<(string RouteId, int Ora)>("select route_id, ora from kfg_alert_feed where nap = @day", new { day })
                .ToHashSet();
            conn.Execute("delete from kfg_alert_feed where nap = @day", new { day });

            var rows = conn.Query<(string RouteId, int Ora, double Hourly, double Daily)>(
                """
                select a.route_id, a.ora, round(avg(a.pct_dep_gt5), 1)::float8, d.pct_gt5::float8
                from kfg_agg_route_hour a
                join kfg_agg_route_day d on d.route_id = a.route_id and d.nap = a.nap
                where a.nap = @day and a.route_id = any(@chosen)
                group by a.route_id, a.nap, a.ora, d.pct_gt5
                having avg(a.pct_dep_gt5) > d.pct_gt5 + @delta
                """,
                new { day, chosen = Chosen(conn), delta = (decimal)AlertPctDelta }).ToList();

            foreach (var r in rows)
            {
                conn.Execute(
                    """
                    insert into kfg_alert_feed (route_id, nap, ora, hourly_pct_gt5, daily_pct_gt5, created_at)
                    values (@RouteId, @day, @Ora, @Hourly, @Daily, @now) on conflict do nothing
                    """,
                    new { r.RouteId, day, r.Ora, r.Hourly, r.Daily, now = clock.UtcNow });

                if (before.Contains((r.RouteId, r.Ora)))
                {
                    continue;
                }

                var shortName = conn.ExecuteScalar<string?>(
                    "select route_short_name from kfg_st_route where route_id = @RouteId", new { r.RouteId }) ?? r.RouteId;
                await notify.NotifyAllAsync(
                    NotifyTexts.AlertTitle,
                    NotifyTexts.AlertBody(shortName, r.Ora, R(r.Hourly, 0), R(r.Daily, 0)),
                    ct).ConfigureAwait(false);
            }
        }
    }

    // ------------------------------------------------------------------
    // 9. Next-hour prediction: mean score of earlier days with data in that hour; else today's score so far.
    // ------------------------------------------------------------------
    public void BuildPrediction()
    {
        var ma = clock.Today;
        var kovOra = clock.CurrentHour + 1;
        if (kovOra > 23)
        {
            return; // no prediction across the day boundary
        }

        using var conn = db.Open();
        conn.Execute("delete from kfg_pred_next where pred_nap = @ma and pred_ora = @kovOra", new { ma, kovOra });

        foreach (var routeId in Chosen(conn))
        {
            var days = conn.Query<DateOnly>(
                "select distinct nap from kfg_agg_route_hour where route_id = @routeId and nap < @ma and ora = @kovOra",
                new { routeId, ma, kovOra }).ToList();

            var scores = days.Select(d => ReliabilityScore(conn, routeId, d)).Where(s => s is not null).Select(s => s!.Value).ToList();
            var pred = scores.Count == 0 ? ReliabilityScore(conn, routeId, ma) : scores.Average();

            conn.Execute(
                """
                insert into kfg_pred_next (route_id, pred_nap, pred_ora, pred_score, days_used, computed_at)
                values (@routeId, @ma, @kovOra, @score, @used, @now)
                """,
                new
                {
                    routeId,
                    ma,
                    kovOra,
                    score = pred is null ? (double?)null : R(Math.Max(Math.Min(pred.Value, 100), 0)),
                    used = days.Count,
                    now = clock.UtcNow,
                });
        }
    }

    // ------------------------------------------------------------------
    // 9b. Headway irregularity forecast (next 2×15 min): linear extrapolation of the last 2 hours' CV
    //     per direction; expected extra wait = (H/2)·cv². At least 3 windows.
    // ------------------------------------------------------------------
    public void BuildHeadwayPrediction(DateOnly? nap = null)
    {
        var day = nap ?? clock.Today;
        var now = clock.UtcNow;
        using var conn = db.Open();
        conn.Execute("delete from kfg_pred_headway where nap = @day", new { day });
        var chosen = Chosen(conn);
        if (chosen.Length == 0)
        {
            return;
        }

        var rows = conn.Query<(string RouteId, int DirectionId, DateTimeOffset Slot, double Cv, double? HeadwayAvg)>(
            """
            select route_id, direction_id, slot, cv::float8, headway_avg_s::float8 from kfg_agg_headway
            where nap = @day and route_id = any(@chosen) and cv is not null and slot >= @from and slot <= @now
            order by slot
            """,
            new { day, chosen, from = now.AddHours(-2), now });

        var insert = new List<object>();
        foreach (var g in rows.GroupBy(r => (r.RouteId, r.DirectionId)))
        {
            var group = g.ToList();
            if (group.Count < 3)
            {
                continue; // too few points for a trend
            }

            var x = Enumerable.Range(0, group.Count).Select(i => (double)i).ToList();
            var y = group.Select(r => r.Cv).ToList();
            var avgH = group.Sum(r => r.HeadwayAvg ?? 0) / group.Count;
            var (slope, intercept) = LinFit(x, y);
            var lastSlot = group[^1].Slot;

            foreach (var step in new[] { 1, 2 })
            {
                var cvVar = Math.Max(intercept + (slope * (group.Count - 1 + step)), 0.0);
                insert.Add(new
                {
                    route_id = g.Key.RouteId,
                    nap = day,
                    pred_slot = lastSlot.AddMinutes(15 * step),
                    direction_id = g.Key.DirectionId,
                    cv = R(cvVar, 3),
                    extra = R(avgH / 2 * cvVar * cvVar),
                    used = group.Count,
                    now,
                });
            }
        }

        conn.Execute(
            """
            insert into kfg_pred_headway (route_id, nap, pred_slot, direction_id, vart_cv, vart_extra_wait_s, slots_used, computed_at)
            values (@route_id, @nap, @pred_slot, @direction_id, @cv, @extra, @used, @now) on conflict do nothing
            """,
            insert);
    }

    // ------------------------------------------------------------------
    // 9c. Stop-level next-hour forecast: weighted mean delay of the last two hours ± the
    //     route's FUTÁR estimate error (kfg_agg_forecast med_abs_err_s).
    // ------------------------------------------------------------------
    public void BuildStopPrediction(DateOnly? nap = null, int? aktOra = null)
    {
        var day = nap ?? clock.Today;
        var akt = aktOra ?? clock.CurrentHour;
        var kovOra = akt + 1;
        if (kovOra > 23)
        {
            return;
        }

        using var conn = db.Open();
        conn.Execute("delete from kfg_pred_stop where nap = @day and pred_ora = @kovOra", new { day, kovOra });
        var chosen = Chosen(conn);
        if (chosen.Length == 0)
        {
            return;
        }

        var hiba = conn.ExecuteScalar<double?>(
            "select avg(med_abs_err_s)::float8 from kfg_agg_forecast where nap = @day and route_id = any(@chosen)",
            new { day, chosen }) ?? 120.0; // no history: 2 minutes
        hiba = Math.Max(hiba, 30.0);

        var rows = conn.Query<(string RouteId, string StopId, int Ora, double Avg, int Obs)>(
            """
            select route_id, stop_id, ora, avg_keses_s::float8, obs_count from kfg_agg_stop_hour
            where nap = @day and route_id = any(@chosen) and ora in (@a, @b) and avg_keses_s is not null
            """,
            new { day, chosen, a = akt - 1, b = akt });

        var now = clock.UtcNow;
        var insert = rows
            .Where(r => !(r.Ora == akt - 1 && akt == 0))
            .GroupBy(r => (r.RouteId, r.StopId))
            .Select(g => (g.Key, Sum: g.Sum(r => r.Avg * r.Obs), Obs: g.Sum(r => r.Obs)))
            .Where(g => g.Obs >= 5) // too little data otherwise
            .Select(g =>
            {
                var vart = g.Sum / g.Obs;
                return new
                {
                    route_id = g.Key.RouteId,
                    stop_id = g.Key.StopId,
                    nap = day,
                    kovOra,
                    vart = R(vart),
                    also = R(vart - hiba),
                    felso = R(vart + hiba),
                    n = g.Obs,
                    now,
                };
            }).ToList();

        conn.Execute(
            """
            insert into kfg_pred_stop (route_id, stop_id, nap, pred_ora, vart_keses_s, also_s, felso_s, obs_count, computed_at)
            values (@route_id, @stop_id, @nap, @kovOra, @vart, @also, @felso, @n, @now) on conflict do nothing
            """,
            insert);
    }

    // ------------------------------------------------------------------
    // 9d. Root-cause view of BKK alerts on our routes: the hour's >5 min share vs that hour's average on earlier days.
    // ------------------------------------------------------------------
    public void BuildAlertImpact(DateOnly? nap = null)
    {
        var day = nap ?? clock.Today;
        var (dayStart, dayEnd) = BudapestClock.DayWindowUtc(day);
        using var conn = db.Open();

        var atlagok = conn.Query<(string RouteId, int Ora, double Atlag)>(
                "select route_id, ora, avg(pct_dep_gt5)::float8 from kfg_agg_route_hour where route_id = any(@chosen) and nap < @day and pct_dep_gt5 is not null group by route_id, ora",
                new { chosen = Chosen(conn), day })
            .ToDictionary(r => (r.RouteId, r.Ora), r => r.Atlag);

        var alerts = conn.Query<(long AlertRowId, string RouteId, DateTimeOffset ObservedAt)>(
            """
            select al.alert_row_id, ae.route_id, al.observed_at
            from kfg_rt_alert al join kfg_rt_alert_entity ae on ae.alert_row_id = al.alert_row_id
            where ae.affects_chosen and ae.route_id is not null and al.observed_at >= @dayStart and al.observed_at < @dayEnd
            """,
            new { dayStart, dayEnd }).ToList();

        foreach (var a in alerts)
        {
            if (BudapestClock.LocalDate(a.ObservedAt) != day)
            {
                continue;
            }

            var ora = BudapestClock.LocalHour(a.ObservedAt);
            var zavaros = conn.ExecuteScalar<double?>(
                "select pct_dep_gt5::float8 from kfg_agg_route_hour where route_id = @RouteId and nap = @day and ora = @ora",
                new { a.RouteId, day, ora });
            double? atlag = atlagok.TryGetValue((a.RouteId, ora), out var v) ? v : null;

            conn.Execute(
                """
                insert into kfg_alert_impact (alert_row_id, route_id, nap, ora, pct_gt5_zavaros_ora, pct_gt5_atlag, kulonbseg_pct, computed_at)
                values (@AlertRowId, @RouteId, @day, @ora, @zavaros, @atlag, @diff, @now)
                on conflict (alert_row_id, route_id) do update set nap = excluded.nap, ora = excluded.ora,
                  pct_gt5_zavaros_ora = excluded.pct_gt5_zavaros_ora, pct_gt5_atlag = excluded.pct_gt5_atlag,
                  kulonbseg_pct = excluded.kulonbseg_pct, computed_at = excluded.computed_at
                """,
                new
                {
                    a.AlertRowId,
                    a.RouteId,
                    day,
                    ora,
                    zavaros,
                    atlag = atlag is null ? (double?)null : R(atlag.Value),
                    diff = zavaros is not null && atlag is not null ? R(zavaros.Value - atlag.Value) : (double?)null,
                    now = clock.UtcNow,
                });
        }
    }

    // ------------------------------------------------------------------
    // 10. Daily digest (yesterday) + notifications + optional e-mail
    // ------------------------------------------------------------------
    public async Task BuildDigestAsync(DateOnly? nap = null, CancellationToken ct = default)
    {
        var day = nap ?? clock.Today.AddDays(-1);
        string szoveg;
        string? emailTo;
        var conn = await db.OpenAsync(ct).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            var chosen = Chosen(conn);
            var avg = conn.ExecuteScalar<double?>(
                "select avg(median_delay_s)::float8 from kfg_agg_route_day where nap = @day and route_id = any(@chosen)",
                new { day, chosen });
            double? atlag = avg is null ? null : R(avg.Value / 60);

            const string pick = """
                select r.route_short_name, d.median_delay_s::float8
                from kfg_agg_route_day d join kfg_st_route r on r.route_id = d.route_id
                where d.nap = @day and d.route_id = any(@chosen)
                order by d.score {0} limit 1
                """;
            var best = conn.QueryFirstOrDefault<(string Name, double? Median)?>(string.Format(CultureInfo.InvariantCulture, pick, "desc"), new { day, chosen });
            var worst = conn.QueryFirstOrDefault<(string Name, double? Median)?>(string.Format(CultureInfo.InvariantCulture, pick, "asc"), new { day, chosen });
            if (best is null || worst is null)
            {
                return; // the full day is not there yet
            }

            var hianyzo = conn.ExecuteScalar<int>("select coalesce(sum(missing_trips), 0)::int from kfg_agg_missing where nap = @day", new { day });
            var (dayStart, dayEnd) = BudapestClock.DayWindowUtc(day);
            var riasztas = conn.ExecuteScalar<int>(
                "select count(distinct alert_id)::int from kfg_rt_alert where observed_at >= @dayStart and observed_at < @dayEnd",
                new { dayStart, dayEnd });

            var bestMin = R((best.Value.Median ?? 0) / 60);
            var worstMin = R((worst.Value.Median ?? 0) / 60);
            szoveg = NotifyTexts.DigestBody(day, atlag, best.Value.Name, bestMin, worst.Value.Name, worstMin, hianyzo, riasztas);

            conn.Execute(
                """
                insert into kfg_daily_digest (nap, created_at, atlag_median_perc, legjobb_vonal, legjobb_perc, legrosszabb_vonal,
                  legrosszabb_perc, hianyzo_jaratok, riasztasok, szoveg)
                values (@day, @now, @atlag, @bestName, @bestMin, @worstName, @worstMin, @hianyzo, @riasztas, @szoveg)
                """,
                new
                {
                    day,
                    now = clock.UtcNow,
                    atlag,
                    bestName = best.Value.Name,
                    bestMin,
                    worstName = worst.Value.Name,
                    worstMin,
                    hianyzo,
                    riasztas,
                    szoveg,
                });

            emailTo = Environment.GetEnvironmentVariable("DIGEST_MAIL_TO") is { Length: > 0 } env ? env : config.Get("DIGEST_MAIL_TO");
        }

        await notify.NotifyAllAsync(NotifyTexts.DigestTitle, szoveg, ct).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(emailTo) && mailer is not null && !config.IsDemo())
        {
#pragma warning disable CA1031 // a mail failure must not abort the digest
            try
            {
                await mailer.SendAsync(emailTo, NotifyTexts.DigestMailSubject(day), szoveg, ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
#pragma warning restore CA1031
        }
    }

    /// <summary>Batched delete, 50k rows per statement (PostgreSQL has no DELETE ... LIMIT).</summary>
    private static int ChunkedDelete(NpgsqlConnection conn, string table, string key, string where, object param)
    {
        var total = 0;
        int affected;
        var sql = $"delete from {table} where {key} in (select {key} from {table} where {where} limit {DeleteBatch})";
        do
        {
            affected = conn.Execute(sql, param, commandTimeout: 600);
            total += affected;
        }
        while (affected > 0);

        return total;
    }

    // ------------------------------------------------------------------
    // Retention: STU 26 h, TU/VP/alerts 48 h, payload 3 h, raw metadata 49 h
    // (rows referenced by kfg_gtfs_load are kept), DUPLICATE/ERROR raw rows 7 days.
    // ------------------------------------------------------------------
    public void PurgeOldData()
    {
        var now = clock.UtcNow;
        using var conn = db.Open();
        ChunkedDelete(conn, "kfg_rt_stop_time_update", "stu_id", "observed_at < @t", new { t = now.AddHours(-26) });
        ChunkedDelete(conn, "kfg_rt_trip_update", "trip_update_id", "observed_at < @t", new { t = now.AddHours(-48) });
        ChunkedDelete(conn, "kfg_rt_vehicle_position", "vehicle_pos_id", "observed_at < @t", new { t = now.AddHours(-48) });
        ChunkedDelete(conn, "kfg_rt_alert_entity", "alert_entity_id",
            "alert_row_id in (select alert_row_id from kfg_rt_alert where observed_at < @t)", new { t = now.AddHours(-48) });
        ChunkedDelete(conn, "kfg_rt_alert", "alert_row_id", "observed_at < @t", new { t = now.AddHours(-48) });

        conn.Execute("update kfg_rt_raw set payload = null where payload is not null and parse_status = 'DUPLICATE'");
        conn.Execute("update kfg_rt_raw set payload = null where payload is not null and fetched_at < @t", new { t = now.AddHours(-3) });

        ChunkedDelete(conn, "kfg_rt_raw", "raw_id",
            "fetched_at < @t and not exists (select 1 from kfg_gtfs_load g where g.raw_id = kfg_rt_raw.raw_id)",
            new { t = now.AddHours(-49) });
        ChunkedDelete(conn, "kfg_rt_raw", "raw_id",
            "fetched_at < @t and parse_status in ('DUPLICATE', 'ERROR')", new { t = now.AddDays(-7) });
    }

    /// <summary>All aggregates. Hourly job: incremental; full: nightly complete rebuild of today.</summary>
    public async Task BuildAllAsync(bool full = false, CancellationToken ct = default)
    {
        if (full)
        {
            BuildScheduled(null);
        }

        BuildRouteHourly(null, full ? 0 : null);
        BuildHeadway(null, full ? null : 2);
        BuildTripMap();
        BuildMissingTrips(null, full ? null : 2);
        BuildStopDay(null, full ? 0 : null);
        BuildRouteDay();
        BuildForecast(null, full ? 0 : null);
        await BuildAlertsAsync(null, ct).ConfigureAwait(false);
        BuildPrediction();
        BuildAlertImpact();
        BuildHeadwayPrediction();
        BuildStopPrediction();
        PurgeOldData();
    }
}
