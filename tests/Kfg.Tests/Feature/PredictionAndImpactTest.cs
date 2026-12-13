using Kfg.Core.Feeds;
using Kfg.Core.Metrics;
using Kfg.Core.Time;
using Kfg.Tests.Support;
using Kfg.Web.Infrastructure;

namespace Kfg.Tests.Feature;

/// <summary>
/// Headway forecast (CV trend), stop-level forecast (interval from the FUTÁR error), alert root-cause view
/// (port of tests/Feature/PredictionAndImpactTest.php).
/// </summary>
public class PredictionAndImpactTest : DbTestBase
{
    public PredictionAndImpactTest(PostgresFixture fixture) : base(fixture) => InsertRoute("R46", "4-6", 0, choose: true);

    private MetricsBuilder Metrics => Get<MetricsBuilder>();

    private int Ora => BudapestClock.LocalHour(Now);

    private void InsertHeadwaySlot(DateTimeOffset slotUtc, double cv, double avgH = 120) =>
        Exec(
            """
            insert into kfg_agg_headway (route_id, nap, slot, direction_id, headway_avg_s, headway_stddev_s, cv, extra_wait_s, events_count)
            values ('R46', @nap, @slotUtc, 0, @avgH, @std, @cv, @extra, 10) on conflict do nothing
            """,
            new { nap = Nap, slotUtc, avgH, std = cv * avgH, cv, extra = avgH / 2 * cv * cv });

    [Fact]
    public void Lin_fit()
    {
        // exact line: y = 2x + 1
        var (slope, intercept) = MetricsBuilder.LinFit([0, 1, 2, 3], [1, 3, 5, 7]);
        Assert.Equal(2.0, slope, 1e-9);
        Assert.Equal(1.0, intercept, 1e-9);

        // vertical (all x equal) -> slope 0, intercept = mean
        (slope, intercept) = MetricsBuilder.LinFit([5, 5, 5], [2, 4, 6]);
        Assert.Equal(0.0, slope, 1e-9);
        Assert.Equal(4.0, intercept, 1e-9);
    }

    private sealed record PredRow(DateTimeOffset PredSlot, double VartCv, double VartExtraWaitS, int SlotsUsed);

    [Fact]
    public void Headway_prediction_extrapolates_cv_trend()
    {
        // rising CV trend in the last 4 windows: 0.10, 0.20, 0.30, 0.40
        double[] cvs = [0.10, 0.20, 0.30, 0.40];
        for (var i = 0; i < cvs.Length; i++)
        {
            InsertHeadwaySlot(Now.AddMinutes(-15 * (4 - i)), cvs[i]);
        }

        Metrics.BuildHeadwayPrediction(Nap);

        var rows = Query<PredRow>(
            "select pred_slot as PredSlot, vart_cv::float8 as VartCv, vart_extra_wait_s::float8 as VartExtraWaitS, slots_used as SlotsUsed from kfg_pred_headway order by pred_slot");
        Assert.Equal(2, rows.Count);
        // the trend continues: 0.50, 0.60 (x = 4, 5)
        Assert.Equal(0.5, rows[0].VartCv, 0.01);
        Assert.Equal(0.6, rows[1].VartCv, 0.01);
        // extra wait = (H/2)*cv^2, H = 120 s
        Assert.Equal(60 * 0.25, rows[0].VartExtraWaitS, 0.5);
        Assert.Equal(4, rows[0].SlotsUsed);

        // pred_slot = last existing window + 15 minutes
        var lastSlot = Now.AddMinutes(-15);
        Assert.Equal(lastSlot.AddMinutes(15), rows[0].PredSlot);
    }

    [Fact]
    public void Headway_prediction_requires_min_three_slots()
    {
        InsertHeadwaySlot(Now.AddMinutes(-15), 0.3);
        InsertHeadwaySlot(Now.AddMinutes(-30), 0.4);

        Metrics.BuildHeadwayPrediction(Nap);
        Assert.Equal(0, Count("kfg_pred_headway"));
    }

    [Fact]
    public void Headway_prediction_clamps_negative_cv()
    {
        // falling trend that would go negative: 0.50, 0.20, 0.10 -> cv >= 0
        double[] cvs = [0.50, 0.20, 0.10];
        for (var i = 0; i < cvs.Length; i++)
        {
            InsertHeadwaySlot(Now.AddMinutes(-15 * (3 - i)), cvs[i]);
        }

        Metrics.BuildHeadwayPrediction(Nap);
        var predicted = Query<double>("select vart_cv::float8 from kfg_pred_headway");
        Assert.NotEmpty(predicted);
        Assert.All(predicted, cv => Assert.True(cv >= 0.0));
    }

    [Fact]
    public void Stop_prediction_uses_weighted_average_and_forecast_error()
    {
        // forecast for the next hour; ora is the "current" hour, ora-1 the previous one
        Exec(
            """
            insert into kfg_agg_stop_hour (route_id, nap, ora, stop_id, obs_count, avg_keses_s, median_keses_s, p90_keses_s, pct_gt5) values
              ('R46', @nap, @prev, 'STOP_A', 10, 120, 120, 200, 10),
              ('R46', @nap, @ora, 'STOP_A', 20, 240, 240, 400, 30)
            """,
            new { nap = Nap, prev = Ora - 1, ora = Ora });

        // FUTÁR estimate error: 60 s -> the interval is +-60 s
        Exec(
            """
            insert into kfg_agg_forecast (route_id, nap, ora, med_abs_err_s, avg_abs_err_s, within_1min_pct, obs_count)
            values ('R46', @nap, @ora, 60, 70, 80, 50)
            """,
            new { nap = Nap, ora = Ora });

        Metrics.BuildStopPrediction(Nap, Ora);

        var row = Assert.Single(Query<(int PredOra, double Vart, double Also, double Felso, int Obs)>(
            "select pred_ora, vart_keses_s::float8, also_s::float8, felso_s::float8, obs_count from kfg_pred_stop where stop_id = 'STOP_A'"));
        Assert.Equal(Ora + 1, row.PredOra);
        // weighted mean: (120*10 + 240*20) / 30 = 200 s
        Assert.Equal(200.0, row.Vart, 0.1);
        Assert.Equal(140.0, row.Also, 0.1);
        Assert.Equal(260.0, row.Felso, 0.1);
        Assert.Equal(30, row.Obs);
    }

    [Fact]
    public void Stop_prediction_skips_low_observation_stops()
    {
        Exec(
            """
            insert into kfg_agg_stop_hour (route_id, nap, ora, stop_id, obs_count, avg_keses_s, median_keses_s, p90_keses_s, pct_gt5)
            values ('R46', @nap, @ora, 'STOP_B', 2, 500, 500, 900, 90)
            """,
            new { nap = Nap, ora = Ora });

        Metrics.BuildStopPrediction(Nap, Ora);
        Assert.Equal(0, Count("kfg_pred_stop"));
    }

    [Fact]
    public void Alert_impact_compares_alert_hour_with_baseline()
    {
        const string hourSql =
            """
            insert into kfg_agg_route_hour (route_id, nap, ora, obs_count, tu_count, median_dep_delay, p90_dep_delay, avg_dep_delay, pct_dep_gt5)
            values ('R46', @nap, @ora, 100, 5, @median, @p90, @avg, @pct)
            """;
        // the disrupted hour today: >5 min share 40%
        Exec(hourSql, new { nap = Nap, ora = Ora, median = 400, p90 = 700, avg = 420, pct = 40.0 });
        // the same hour yesterday: 10% -> the difference is 30 points
        Exec(hourSql, new { nap = Nap.AddDays(-1), ora = Ora, median = 100, p90 = 200, avg = 110, pct = 10.0 });

        // a live BKK alert today affecting R46
        var rawId = Scalar<long>(
            """
            insert into kfg_rt_raw (feed_type, fetched_at, feed_timestamp, http_status, payload_bytes, payload, parse_status, entities_count, skipped_count, parsed_at)
            values (@t, @now, @ts, 200, 100, null, 'OK', 1, 0, @now) returning raw_id
            """,
            new { t = FeedTypes.Alerts, now = Now, ts = Now.ToUnixTimeSeconds() });
        var alertRowId = Scalar<long>(
            """
            insert into kfg_rt_alert (raw_id, alert_id, cause, effect, header_text, description_text, observed_at)
            values (@rawId, 'alert-1', 1, 5, 'Forgalmi zavar a 4-6 vonalon', null, @now) returning alert_row_id
            """,
            new { rawId, now = Now });
        Exec("insert into kfg_rt_alert_entity (raw_id, alert_row_id, route_id, affects_chosen) values (@rawId, @alertRowId, 'R46', true)",
            new { rawId, alertRowId });

        Metrics.BuildAlertImpact(Nap);

        var row = Assert.Single(Query<(string RouteId, double Zavaros, double Atlag, double Kulonbseg)>(
            "select route_id, pct_gt5_zavaros_ora::float8, pct_gt5_atlag::float8, kulonbseg_pct::float8 from kfg_alert_impact"));
        Assert.Equal("R46", row.RouteId);
        Assert.Equal(40.0, row.Zavaros, 0.1);
        Assert.Equal(10.0, row.Atlag, 0.1);
        Assert.Equal(30.0, row.Kulonbseg, 0.1);

        // idempotent: a rerun does not duplicate
        Metrics.BuildAlertImpact(Nap);
        Assert.Equal(1, Count("kfg_alert_impact"));
    }

    [Fact]
    public void Report_queries_read_the_new_tables()
    {
        var q = Reports();

        InsertHeadwaySlot(Now.AddMinutes(-45), 0.2);
        InsertHeadwaySlot(Now.AddMinutes(-30), 0.3);
        InsertHeadwaySlot(Now.AddMinutes(-15), 0.4);
        Metrics.BuildHeadwayPrediction(Nap);

        Exec("insert into kfg_st_stop (stop_id, stop_name) values ('STOP_A', 'Fő utca')");
        Exec(
            """
            insert into kfg_agg_stop_hour (route_id, nap, ora, stop_id, obs_count, avg_keses_s, median_keses_s, p90_keses_s, pct_gt5)
            values ('R46', @nap, @ora, 'STOP_A', 10, 180, 180, 300, 20)
            """,
            new { nap = Nap, ora = Ora });
        Metrics.BuildStopPrediction(Nap, Ora);

        var headwayPred = q.RouteHeadwayPrediction("R46");
        Assert.Equal(2, headwayPred.Count);
        Assert.Matches(@"^\d{2}:\d{2}$", (string)headwayPred[0]["ablak"]!);
        Assert.NotNull(headwayPred[0]["vart_cv"]);

        var stopPred = Assert.Single(q.RouteStopPrediction("R46"));
        Assert.Equal("Fő utca", stopPred["megallo"]);
        Assert.Equal(3.0, Fmt.Num(stopPred["vart_keses_perc"])!.Value, 0.1);
        Assert.True(Fmt.Num(stopPred["vart_keses_perc"]) < Fmt.Num(stopPred["felso_perc"]));
    }

    [Fact]
    public void Predictions_show_only_the_newest_forecast()
    {
        Exec("delete from kfg_pred_next");
        const string sql =
            """
            insert into kfg_pred_next (route_id, pred_nap, pred_ora, pred_score, days_used, computed_at)
            values ('R46', @nap, @ora, @score, 1, now())
            """;
        Exec(sql, new { nap = Nap.AddDays(-1), ora = 13, score = 50.0 });
        Exec(sql, new { nap = Nap, ora = 12, score = 60.0 });
        Exec(sql, new { nap = Nap, ora = 13, score = 70.0 });

        var row = Assert.Single(Reports().Predictions());
        Assert.Equal(70.0, Fmt.Num(row["vart_pontszam"])!.Value, 0.001);
    }
}
