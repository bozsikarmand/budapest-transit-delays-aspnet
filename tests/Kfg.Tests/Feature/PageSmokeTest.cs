using System.Net;
using System.Text.Json;
using Kfg.Core.Data;
using Kfg.Core.Metrics;
using Kfg.Tests.Support;

namespace Kfg.Tests.Feature;

/// <summary>Smoke test of every page with seed + minimal aggregate data (port of tests/Feature/PageSmokeTest.php).</summary>
public class PageSmokeTest : WebTestBase
{
    public PageSmokeTest(PostgresFixture fixture) : base(fixture)
    {
        // minimal content: one route + one hourly aggregate row
        InsertRoute("R46", "4-6", 0, choose: true);
        Exec(
            """
            insert into kfg_agg_route_hour (route_id, nap, ora, obs_count, tu_count, median_dep_delay, p90_dep_delay, avg_dep_delay, pct_dep_gt5)
            values ('R46', @nap, 8, 100, 5, 120, 300, 130, 5.0)
            """,
            new { nap = Nap });
        Exec(
            """
            insert into kfg_agg_route_day (route_id, nap, obs_count, median_delay_s, p90_delay_s, pct_gt5, score)
            values ('R46', @nap, 100, 120, 300, 5.0, 85.0)
            """,
            new { nap = Nap });
        Exec(
            "insert into kfg_rt_raw (feed_type, fetched_at, http_status, feed_timestamp, parse_status) values ('TRIP_UPDATES', @now, 200, @ts, 'OK')",
            new { now = Now, ts = Now.ToUnixTimeSeconds() });
    }

    [Fact]
    public async Task All_pages_return_200()
    {
        foreach (var url in Pages)
        {
            using var resp = await Client.GetAsync(new Uri(url, UriKind.Relative));
            Assert.True(resp.StatusCode == HttpStatusCode.OK, $"Az oldal nem 200: {url} ({(int)resp.StatusCode})");
        }
    }

    [Fact]
    public async Task Csv_export()
    {
        using var resp = await Client.GetAsync(new Uri("/export/routes.csv", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("text/csv", resp.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);
        Assert.Contains("4-6", await resp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/vonal?route=4-6&nap=2026-12-01", "/route?route=4-6&nap=2026-12-01")]
    [InlineData("/adatminoseg", "/data-quality")]
    [InlineData("/nyelv/en", "/lang/en")]
    [InlineData("/export/vonalak.csv", "/export/routes.csv")]
    public async Task Old_hungarian_paths_redirect_permanently(string old, string target)
    {
        // relative Location headers, so the browser keeps https behind the tunnel
        using var resp = await Client.GetAsync(new Uri(old, UriKind.Relative));
        Assert.Equal(HttpStatusCode.MovedPermanently, resp.StatusCode);
        Assert.Equal(target, resp.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Export_unknown_report_is_404()
    {
        using var resp = await Client.GetAsync(new Uri("/export/nem_letezik.csv", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Ai_chat_without_key_is_friendly()
    {
        using var resp = await PostJson("/api/ai/chat", new { message = "Melyik vonal a legpontosabb ma?" });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("Groq", await Reply(resp), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ai_chat_with_groq_happy_path()
    {
        Get<KfgConfig>().Set("GROQ_API_KEY", "teszt-groq-kulcs-1234567890", secret: true);
        var sent = new List<string>();
        Http.Responder = req =>
        {
            if (req.RequestUri!.Host == "api.groq.com")
            {
                lock (sent)
                {
                    sent.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                }
            }

            return FakeHttpHandler.Response(HttpStatusCode.OK,
                """{"choices":[{"message":{"content":"A 4-6 a legpontosabb ma (1,2 perc medián)."}}]}""");
        };

        using var resp = await PostJson("/api/ai/chat", new { message = "Melyik vonal a legpontosabb ma?" });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("4-6", await Reply(resp), StringComparison.Ordinal);

        // the tool data went into the system prompt (augmentSystemPrompt pattern)
        var body = JsonElement.Parse(Assert.Single(sent));
        Assert.Contains("keses_adatok", body.GetProperty("messages")[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Equal("openai/gpt-oss-120b", body.GetProperty("model").GetString());
    }

    [Fact]
    public void Uptime_service_with_gap()
    {
        Exec("delete from kfg_rt_raw");
        const string sql = "insert into kfg_rt_raw (feed_type, fetched_at, http_status, parse_status) values (@feed, @t, 200, 'OK')";
        // a 3-hour "good" run every minute, then a gap, then 30 more minutes
        for (var minAgo = 180; minAgo >= 121; minAgo--)
        {
            Exec(sql, new { feed = "TRIP_UPDATES", t = Now.AddMinutes(-minAgo) });
        }

        for (var minAgo = 30; minAgo >= 0; minAgo--)
        {
            Exec(sql, new { feed = "VEHICLE_POSITIONS", t = Now.AddMinutes(-minAgo) });
        }

        var uptime = Get<UptimeService>().Current();
        // the run starts at the first successful fetch after the gap (30 minutes ago)
        Assert.InRange(uptime.ElteltMp, (30 * 60) - 65, (30 * 60) + 65);
        Assert.Equal(0, uptime.Nap);
        Assert.Equal(0, uptime.Ora);
    }

    [Fact]
    public void Config_secret_masking()
    {
        var config = Get<KfgConfig>();
        config.Set("BKK_API_KEY", "titkos-kulcs-1234567890", secret: true);

        var safe = config.ListSafe().ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal("<titok>", safe["BKK_API_KEY"]);

        // normal reads return it (the collector uses it)
        Assert.Equal("titkos-kulcs-1234567890", config.BkkApiKey());
    }

    private static async Task<string> Reply(HttpResponseMessage resp) =>
        JsonElement.Parse(await resp.Content.ReadAsStringAsync()).GetProperty("reply").GetString() ?? "";
}
