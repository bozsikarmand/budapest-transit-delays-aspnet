using System.Globalization;
using Kfg.Core.Feeds;
using Kfg.Core.Metrics;
using Kfg.Core.Time;
using Kfg.Tests.Support;

namespace Kfg.Tests.Feature;

/// <summary>
/// Aggregation (port of tests/Feature/MetricsBuilderTest.php): median/P90/pct&gt;5, score, missing trips,
/// headway CV, forecast. "Now" is frozen at 12:00 Budapest time (DbTestBase).
/// </summary>
public class MetricsBuilderTest : DbTestBase
{
    private readonly long feedTs;

    public MetricsBuilderTest(PostgresFixture fixture) : base(fixture)
    {
        // static mini content
        InsertRoute("R46", "4-6", 0, choose: true);
        Exec("insert into kfg_st_trip (trip_id, route_id, service_id, direction_id) values ('T1', 'R46', 'S1', 0), ('T2', 'R46', 'S1', 0)");
        Exec("insert into kfg_st_calendar_dates (service_id, date_str, exception_type) values ('S1', @d, 1)",
            new { d = Nap.ToString("yyyyMMdd", CultureInfo.InvariantCulture) });
        Exec("insert into kfg_st_stop_time (trip_id, stop_sequence, stop_id, departure_secs) values ('T1', 1, 'STOP1', @a), ('T2', 1, 'STOP1', @b)",
            new { a = 8 * 3600, b = (8 * 3600) + 900 });

        feedTs = Now.ToUnixTimeSeconds();
    }

    private MetricsBuilder Metrics => Get<MetricsBuilder>();

    private static string Ymd(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    /// <summary>A TU feed with N stops where stop i is delays[i] seconds late; the schedule anchor is the realcity extension.</summary>
    private void FeedWithDelays(string tripId, int[] delays, long? ts = null)
    {
        var t = ts ?? feedTs;
        var stus = delays.Select((delayS, i) =>
        {
            var schedDep = t + 300 + (i * 60); // scheduled departure
            return Pb.StopTimeUpdate(i + 1, "STOP" + (i + 1), null, schedDep + delayS, schedDep);
        }).ToList();
        InsertRaw(FeedTypes.TripUpdates, t, Pb.Feed(t,
            Pb.TripUpdate($"e-{tripId}-{t}", new PbTrip(tripId, null, 0, Ymd(t)), stus, t, "VEH-" + tripId)));
    }

    private void Parse() => Get<FeedParser>().ParsePending();

    private int MostaniOra => BudapestClock.LocalHour(Now);

    [Fact]
    public void Delays_outside_the_window_are_dropped()
    {
        // delays from -5 minutes to +3 hours are accepted; anything else is bad data
        var est = feedTs + 300; // the parser keeps only estimates close to the feed time
        int[] delays = [-300, 10800, -301, 10801, 73750];
        var stus = delays.Select((d, i) => Pb.StopTimeUpdate(i + 1, "STOP" + (i + 1), null, est, est - d)).ToList();
        InsertRaw(FeedTypes.TripUpdates, feedTs, Pb.Feed(feedTs,
            Pb.TripUpdate("e", new PbTrip("T1", null, 0, Ymd(feedTs)), stus, feedTs, "VEH")));
        Parse();

        var obs = Metrics.DepDelayObservations(Nap);

        Assert.Equal([-300.0, 10800.0], obs.Select(o => o.KesesMp).Order());
    }

    /// <summary>The service day starts at noon minus 12 hours, which is not midnight on clock-change days.</summary>
    [Theory]
    [InlineData("20261201", "2026-12-01T07:00:00Z")]
    [InlineData("20261025", "2026-10-25T07:00:00Z")]
    [InlineData("20270328", "2027-03-28T06:00:00Z")]
    public void Static_departure_on_clock_change_days(string startDate, string utc)
    {
        var observed = DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture); // 08:00 in Budapest
        var sched = observed.ToUnixTimeSeconds();
        var rawId = InsertRaw(FeedTypes.TripUpdates, sched, []);
        Exec("insert into kfg_trip_map (rt_trip_id, route_id, static_trip_id, mapped_at) values ('T1', 'R46', 'T1', @observed)", new { observed });
        Exec(
            "insert into kfg_rt_trip_update (raw_id, entity_id, trip_id, route_id, trip_start_date, observed_at) values (@rawId, 'e', 'T1', 'R46', @startDate, @observed)",
            new { rawId, startDate, observed });
        Exec(
            "insert into kfg_rt_stop_time_update (raw_id, trip_id, stop_sequence, stop_id, departure_time, observed_at) values (@rawId, 'T1', 1, 'STOP1', @dep, @observed)",
            new { rawId, dep = sched + 60, observed });

        var obs = Metrics.DepDelayObservations(BudapestClock.LocalDate(observed));

        Assert.Equal(60.0, Assert.Single(obs).KesesMp);
    }

    [Fact]
    public void Median_p90_pct_gt5()
    {
        // 10 observations: 0,10,...,90 s delay (all today)
        FeedWithDelays("T1", [0, 10, 20, 30, 40, 50, 60, 70, 80, 90]);
        Parse();

        Metrics.BuildRouteHourly(Nap);

        var rows = Query<(int Obs, double Median)>("select obs_count, median_dep_delay::float8 from kfg_agg_route_hour where route_id = 'R46'");
        Assert.NotEmpty(rows);

        var total = rows.Sum(r => r.Obs);
        Assert.Equal(10, total);

        // the (continuous) median is 45 s
        var med = rows.Sum(r => r.Median * r.Obs) / total;
        Assert.Equal(45.0, med, 5.0); // approximate because of the hourly split
    }

    [Fact]
    public void Pct_gt5_counts_only_above_300s()
    {
        // 4 observations: 100, 400, 500, 600 -> 75% > 300
        FeedWithDelays("T1", [100, 400, 500, 600]);
        Parse();

        Metrics.BuildRouteHourly(Nap);

        Assert.Equal(75.0, Scalar<double>("select pct_dep_gt5::float8 from kfg_agg_route_hour where route_id = 'R46' limit 1"));
    }

    [Fact]
    public void Reliability_score_formula()
    {
        // ready agg row: average 300 s, 20% > 5 min
        Exec(
            """
            insert into kfg_agg_route_hour (route_id, nap, ora, obs_count, tu_count, median_dep_delay, p90_dep_delay, avg_dep_delay, pct_dep_gt5)
            values ('R46', @nap, 10, 10, 1, 300, 500, 300, 20)
            """,
            new { nap = Nap });

        // 100 - min(300,600)/600*50 - 20/100*50 = 100 - 25 - 10 = 65
        Assert.Equal(65.0, Metrics.ReliabilityScore("R46", Nap));
        // without data: null
        Assert.Null(Metrics.ReliabilityScore("R46", new DateOnly(1999, 1, 1)));
    }

    [Fact]
    public void Missing_trips_counts()
    {
        // scheduled: T1 and T2 in hour 8. Observed: only T1.
        FeedWithDelays("T1", [10]);
        Parse();

        Metrics.BuildMissingTrips(Nap);

        var rows = Query<(int Ora, int Scheduled, int Observed, int Missing)>(
            "select ora, scheduled_trips, observed_trips, missing_trips from kfg_agg_missing where route_id = 'R46'");
        var tervezett = Assert.Single(rows, r => r.Ora == 8);
        Assert.Equal(2, tervezett.Scheduled);
        Assert.Equal(0, tervezett.Observed); // the T1 observation falls into the current hour
        Assert.Equal(2, tervezett.Missing);

        // an extra trip is not "missing" (no negatives)
        var mostani = Assert.Single(rows, r => r.Ora == MostaniOra);
        Assert.Equal(1, mostani.Observed);
        Assert.Equal(0, mostani.Missing);
    }

    [Fact]
    public void Headway_cv_and_extra_wait()
    {
        // 4 vehicles reach one stop: 10:00, 10:04, 10:08, 10:12 -> headways 240,240,240 (CV=0)
        var baseTs = BudapestTime(Nap, 10).ToUnixTimeSeconds();
        for (var i = 0; i < 4; i++)
        {
            var ts = baseTs + (i * 240);
            InsertRaw(FeedTypes.VehiclePositions, ts, Pb.Feed(ts,
                Pb.VehiclePosition("e" + i, "VEH" + i, 47.5f, 19.05f, 1, "STOP1", new PbTrip("T1", null, 0), ts)));
        }

        Parse();

        Metrics.BuildHeadway(Nap);

        var row = Assert.Single(Query<(double Avg, double Cv, double Extra, int Events)>(
            "select headway_avg_s::float8, cv::float8, extra_wait_s::float8, events_count from kfg_agg_headway where route_id = 'R46'"));
        Assert.Equal(240.0, row.Avg, 0.1);
        Assert.Equal(0.0, row.Cv, 0.001);    // regular following
        Assert.Equal(0.0, row.Extra, 0.001);
        Assert.Equal(3, row.Events);
    }

    private void InsertForecastPair(long eventTs, long estTs)
    {
        InsertRaw(FeedTypes.VehiclePositions, eventTs, Pb.Feed(eventTs,
            Pb.VehiclePosition("ev1", "VEH1", 47.5f, 19.05f, 1, "STOP1", new PbTrip("T1", null, 0), eventTs)));
        InsertRaw(FeedTypes.TripUpdates, estTs, Pb.Feed(estTs,
            Pb.TripUpdate("et1", new PbTrip("T1", null, 0, Ymd(estTs)), [Pb.StopTimeUpdate(1, "STOP1", null, eventTs + 30)], estTs, "VEH1")));
        Parse();
    }

    [Fact]
    public void Forecast_accuracy_pairs()
    {
        // event: vehicle STOPPED_AT STOP1 at 10:00 (VP). Estimate: TU estimated departure 10:00:30,
        // made at 9:54 (5+ minutes before the event -> honest). |error| = 30 s.
        var eventTs = BudapestTime(Nap, 10).ToUnixTimeSeconds();
        InsertForecastPair(eventTs, eventTs - 360);

        Metrics.BuildForecast(Nap);

        var row = Assert.Single(Query<(double Med, double Within, int Obs)>(
            "select med_abs_err_s::float8, within_1min_pct::float8, obs_count from kfg_agg_forecast where route_id = 'R46'"));
        Assert.Equal(30.0, row.Med, 0.1);
        Assert.Equal(100.0, row.Within);
        Assert.Equal(1, row.Obs);
    }

    [Fact]
    public void Forecast_drops_dishonest_estimates()
    {
        // the estimate was made ONLY 1 minute before the event -> not honest, not paired
        var eventTs = BudapestTime(Nap, 10).ToUnixTimeSeconds();
        InsertForecastPair(eventTs, eventTs - 60);

        Metrics.BuildForecast(Nap);

        Assert.Equal(0, Count("kfg_agg_forecast"));
    }

    [Fact]
    public void Build_route_day_aggregates_hours()
    {
        Exec(
            """
            insert into kfg_agg_route_hour (route_id, nap, ora, obs_count, tu_count, median_dep_delay, p90_dep_delay, avg_dep_delay, pct_dep_gt5) values
              ('R46', @nap, 8, 10, 2, 100, 200, 100, 10),
              ('R46', @nap, 9, 10, 2, 300, 400, 300, 30)
            """,
            new { nap = Nap });

        Metrics.BuildRouteDay(Nap);

        var row = Assert.Single(Query<(int Obs, double Median, double Pct, double? Score)>(
            "select obs_count, median_delay_s::float8, pct_gt5::float8, score::float8 from kfg_agg_route_day where route_id = 'R46'"));
        Assert.Equal(20, row.Obs);
        Assert.Equal(200.0, row.Median, 0.1); // median of the two hourly medians
        Assert.Equal(20.0, row.Pct, 0.1);
        Assert.NotNull(row.Score);
    }

    [Fact]
    public void Purge_retention()
    {
        // old rows are deleted, fresh ones stay
        var rawOld = InsertRaw(FeedTypes.TripUpdates, feedTs, Pb.Feed(feedTs));
        var rawNew = InsertRaw(FeedTypes.TripUpdates, feedTs + 1, Pb.Feed(feedTs + 1));
        Exec("insert into kfg_rt_trip_update (raw_id, trip_id, observed_at) values (@rawOld, 'OLD', @regi), (@rawNew, 'NEW', @friss)",
            new { rawOld, rawNew, regi = Now.AddHours(-50), friss = Now });

        Metrics.PurgeOldData();

        Assert.Equal(["NEW"], Query<string>("select trip_id from kfg_rt_trip_update"));
    }

    [Fact]
    public void Build_scheduled_populates_table()
    {
        Metrics.BuildScheduled(Nap);

        var row = Assert.Single(Query<(int Ora, int Scheduled)>("select ora, scheduled_trips from kfg_agg_scheduled where route_id = 'R46'"));
        Assert.Equal(8, row.Ora);
        Assert.Equal(2, row.Scheduled); // T1 + T2 from the setup
    }

    [Fact]
    public void Missing_uses_scheduled_table()
    {
        // scheduled is built separately, then missing works from it
        Metrics.BuildScheduled(Nap);
        Exec("update kfg_agg_scheduled set scheduled_trips = 5 where route_id = 'R46'");

        Metrics.BuildMissingTrips(Nap);

        Assert.Equal(5, Assert.Single(Query<int>("select scheduled_trips from kfg_agg_missing where route_id = 'R46' and ora = 8")));
    }

    [Fact]
    public void Incremental_missing_keeps_older_hours()
    {
        Metrics.BuildScheduled(Nap);
        // an older hour with a manual row (outside the hourly window)
        Exec(
            """
            insert into kfg_agg_missing (route_id, nap, ora, scheduled_trips, observed_trips, missing_trips, obs_count)
            values ('R46', @nap, 1, 3, 1, 2, 1)
            """,
            new { nap = Nap });

        // an observation in the current hour, so there is a row to build in the window
        FeedWithDelays("T1", [10]);
        Parse();

        Metrics.BuildMissingTrips(Nap, hours: 2);

        // the ora=1 row stayed (outside the window)
        Assert.Equal(1, Count("kfg_agg_missing", "route_id = 'R46' and ora = 1"));
        // the current hour was rebuilt (the observation falls here)
        Assert.Equal(1, Assert.Single(Query<int>("select observed_trips from kfg_agg_missing where route_id = 'R46' and ora = @o", new { o = MostaniOra })));
    }

    [Fact]
    public void Purge_stu_26h_and_raw_49h()
    {
        // STU: 30 hours old is deleted, 20 hours old stays
        var rawId = InsertRaw(FeedTypes.TripUpdates, feedTs, Pb.Feed(feedTs));
        Exec("insert into kfg_rt_stop_time_update (raw_id, trip_id, observed_at) values (@rawId, 'OLD30', @a), (@rawId, 'NEW20', @b)",
            new { rawId, a = Now.AddHours(-30), b = Now.AddHours(-20) });

        // raw: 50 hours old is deleted, but the one referenced by kfg_gtfs_load stays
        var rawRegi = InsertRaw(FeedTypes.TripUpdates, feedTs + 2, Pb.Feed(feedTs + 2));
        var rawNaplos = InsertRaw(FeedTypes.TripUpdates, feedTs + 3, Pb.Feed(feedTs + 3));
        Exec("update kfg_rt_raw set fetched_at = @t where raw_id in (@rawRegi, @rawNaplos)", new { t = Now.AddHours(-50), rawRegi, rawNaplos });
        Exec("insert into kfg_gtfs_load (raw_id, loaded_at) values (@rawNaplos, @now)", new { rawNaplos, now = Now });

        Metrics.PurgeOldData();

        Assert.Equal(["NEW20"], Query<string>("select trip_id from kfg_rt_stop_time_update"));
        var rawMegvan = Query<long>("select raw_id from kfg_rt_raw");
        Assert.DoesNotContain(rawRegi, rawMegvan);
        Assert.Contains(rawNaplos, rawMegvan);
    }
}
