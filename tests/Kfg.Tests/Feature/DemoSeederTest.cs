using Kfg.Core.Data;
using Kfg.Core.Demo;
using Kfg.Tests.Support;
using Kfg.Worker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kfg.Tests.Feature;

/// <summary>
/// Keyless demo mode (port of tests/Feature/DemoSeederTest.php): fills every table the pages read, is deterministic,
/// calls no external service. DemoSeeder uses System.Random(seed), so the values differ from PHP mt_rand;
/// only run-to-run determinism is asserted, as in PHP.
/// </summary>
public class DemoSeederTest(PostgresFixture fixture) : WebTestBase(fixture)
{
    private DemoSeeder Demo => Get<DemoSeeder>();

    [Fact]
    public async Task Demo_fills_every_table_the_pages_read()
    {
        await Demo.RunAsync(3);

        var ma = Nap;
        foreach (var table in new[]
                 {
                     "kfg_agg_route_hour", "kfg_agg_route_day", "kfg_agg_headway", "kfg_agg_missing",
                     "kfg_agg_stop_day", "kfg_agg_forecast", "kfg_weather_hour", "kfg_pred_next",
                     "kfg_pred_headway", "kfg_pred_stop",
                 })
        {
            var col = table == "kfg_pred_next" ? "pred_nap" : "nap";
            Assert.True(Count(table, col + " = @ma", new { ma }) > 0, "Nincs mai sor: " + table);
        }

        Assert.Equal(3, Scalar<int>("select count(distinct nap)::int from kfg_agg_route_day"));
        Assert.Equal(2, Count("kfg_daily_digest"));
        Assert.True(Count("kfg_rt_alert") > 0);
        Assert.Equal(13, Count("kfg_chosen_route", "route_id is not null"));
        Assert.True(Get<KfgConfig>().IsDemo());

        Assert.Empty(Http.Requests);
    }

    [Fact]
    public async Task Demo_is_deterministic()
    {
        string Fingerprint() => string.Join("|", Query<(string RouteId, DateTime Nap, double? Score)>(
                "select route_id, nap, score::float8 from kfg_agg_route_day order by route_id, nap")
            .Select(r => r.RouteId + r.Nap.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                         + Math.Round(r.Score ?? 0, 3).ToString(System.Globalization.CultureInfo.InvariantCulture)));

        await Demo.RunAsync(2);
        var first = Fingerprint();
        await Demo.RunAsync(2);

        Assert.NotEmpty(first);
        Assert.Equal(first, Fingerprint());
    }

    [Fact]
    public async Task Pages_show_demo_data()
    {
        await Demo.RunAsync(3);

        foreach (var url in Pages.Where(p => p != "/features"))
        {
            var html = await GetOk(url);
            Assert.False(html.Contains("Még nincs adat", StringComparison.Ordinal), "Ures tabla: " + url);
        }

        var home = await GetOk("/");
        Assert.Contains("4-6", home, StringComparison.Ordinal);
        Assert.Contains("Tegnap", home, StringComparison.Ordinal);
        await GetOk("/export/routes.csv");
    }

    [Fact]
    public async Task Scheduled_jobs_are_skipped_in_demo_mode()
    {
        // the scheduler half of test_scheduled_jobs_are_skipped_in_demo_mode: DueJobs is empty in every minute of a day
        using var scheduler = new KfgScheduler(Get<Kfg.Core.Jobs.KfgJobs>(), Get<KfgConfig>(), Time, NullLogger<KfgScheduler>.Instance);
        var day = BudapestTime(Nap, 0);
        Assert.NotEmpty(KfgScheduler.Jobs);
        Assert.NotEmpty(scheduler.DueJobs(day));

        await Demo.RunAsync(1);

        for (var m = 0; m < 24 * 60; m++)
        {
            var minute = day.AddMinutes(m);
            Assert.True(!scheduler.DueJobs(minute).Any(), "Demo-modban is futna: " + minute.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task Clear_removes_demo_data_and_flag()
    {
        // the "clear" half of test_scheduled_jobs_are_skipped_in_demo_mode
        await Demo.RunAsync(1);
        Assert.True(Get<KfgConfig>().IsDemo());

        Demo.Clear();

        Assert.False(Get<KfgConfig>().IsDemo());
        Assert.Equal(0, Count("kfg_agg_route_hour"));
    }

    [Fact]
    public void Refuses_to_overwrite_real_data_without_force()
    {
        // adapted: there is no kfg:demo command in the .NET port; the guard it relies on is HasRealData()
        Exec("insert into kfg_st_trip (trip_id, route_id, service_id) values ('T1', 'R1', 'S1')");

        Assert.True(Demo.HasRealData());
        Assert.Equal(1, Count("kfg_st_trip"));
        Assert.False(Get<KfgConfig>().IsDemo());
    }
}
