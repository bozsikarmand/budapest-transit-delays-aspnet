using System.Net;
using Kfg.Core.Data;
using Kfg.Core.Feeds;
using Kfg.Core.Notify;
using Kfg.Tests.Support;

namespace Kfg.Tests.Feature;

/// <summary>Fetcher (port of tests/Feature/BkkFetcherTest.php): HTTP-error tolerance, duplicate guard, secret hygiene.</summary>
public class BkkFetcherTest : DbTestBase
{
    private const string ApiKey = "teszt-kulcs-1234567890";

    public BkkFetcherTest(PostgresFixture fixture) : base(fixture) =>
        Get<KfgConfig>().Set("BKK_API_KEY", ApiKey, secret: true);

    private sealed record RawRow(int? HttpStatus, long? FeedTimestamp, byte[]? Payload, string ParseStatus, string? ErrorMsg);

    private const string RawSelect =
        "select http_status as HttpStatus, feed_timestamp as FeedTimestamp, payload as Payload, parse_status as ParseStatus, error_msg as ErrorMsg from kfg_rt_raw order by raw_id";

    private RawRow SoleRaw() => Assert.Single(Query<RawRow>(RawSelect));

    [Fact]
    public async Task Successful_fetch_stores_raw_row()
    {
        const long ts = 1760000000;
        Http.Responder = _ => FakeHttpHandler.Response(HttpStatusCode.OK, Pb.Feed(ts));

        var result = await Get<BkkFetcher>().FetchRtFeedAsync(FeedTypes.TripUpdates);

        Assert.Equal("NEW", result);
        var raw = SoleRaw();
        Assert.Equal(200, raw.HttpStatus);
        Assert.Equal(ts, raw.FeedTimestamp);
        Assert.NotNull(raw.Payload);
    }

    [Fact]
    public async Task Duplicate_feed_timestamp_is_marked_without_payload()
    {
        const long ts = 1760000000;
        Http.Responder = _ => FakeHttpHandler.Response(HttpStatusCode.OK, Pb.Feed(ts));

        var fetcher = Get<BkkFetcher>();
        await fetcher.FetchRtFeedAsync(FeedTypes.TripUpdates);
        var result = await fetcher.FetchRtFeedAsync(FeedTypes.TripUpdates); // the same feed again

        Assert.Equal("DUPLICATE", result);
        var rows = Query<RawRow>(RawSelect);
        Assert.Equal(2, rows.Count);
        Assert.Equal("NEW", rows[0].ParseStatus);
        Assert.Equal("DUPLICATE", rows[1].ParseStatus);
        Assert.Null(rows[1].Payload); // the duplicate stores no payload
    }

    [Fact]
    public async Task Http_error_is_logged_and_fetch_continues()
    {
        Http.Responder = _ => FakeHttpHandler.Response(HttpStatusCode.InternalServerError, "Szerverhiba");

        var result = await Get<BkkFetcher>().FetchRtFeedAsync(FeedTypes.TripUpdates);

        Assert.Equal("ERROR", result);
        var raw = SoleRaw();
        Assert.Equal("ERROR", raw.ParseStatus);
        Assert.Equal(500, raw.HttpStatus);
        Assert.Equal("HTTP 500", raw.ErrorMsg);
    }

    [Fact]
    public async Task Network_failure_never_throws()
    {
        Http.Responder = _ => throw new HttpRequestException("DNS hiba");

        var result = await Get<BkkFetcher>().FetchRtFeedAsync(FeedTypes.TripUpdates);

        Assert.Equal("ERROR", result);
        Assert.Contains("HTTP/SSL hiba", SoleRaw().ErrorMsg, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Api_key_never_lands_in_error_message()
    {
        // the exception text could contain the URL; the fetcher must never store the key
        Http.Responder = req => throw new HttpRequestException("hiba a " + req.RequestUri + " cimnel");

        await Get<BkkFetcher>().FetchRtFeedAsync(FeedTypes.TripUpdates);

        Assert.DoesNotContain(ApiKey, SoleRaw().ErrorMsg ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Probe_apis_isolates_failures()
    {
        Get<KfgConfig>().Set("NTFY_TOPIC", "teszt-topic");
        Http.Responder = req => req.RequestUri!.Host switch
        {
            "api.groq.com" => FakeHttpHandler.Response(HttpStatusCode.Unauthorized, ""), // 401 = reachable (auth is app-side)
            "ntfy.sh" => FakeHttpHandler.Response(HttpStatusCode.OK, "{}"),
            "api.open-meteo.com" => throw new HttpRequestException("timeout"),
            _ => throw new InvalidOperationException("unexpected host"),
        };

        await Get<BkkFetcher>().ProbeApisAsync();

        var statuses = Query<(string Service, bool Ok)>("select service, ok_flag from kfg_api_status").ToDictionary(r => r.Service, r => r.Ok);
        Assert.True(statuses["GROQ"]);       // 401 counts as "up"
        Assert.True(statuses["NTFY"]);
        Assert.False(statuses["OPENMETEO"]); // failed, but the others ran
    }

    [Fact]
    public async Task Ntfy_is_disabled_without_topic()
    {
        Get<KfgConfig>().Set("NTFY_TOPIC", "");
        Http.Responder = _ => FakeHttpHandler.Response(HttpStatusCode.OK, "{}");

        Assert.False(await Get<NtfyNotifier>().SendAsync("cim", "uzenet"));
        await Get<BkkFetcher>().ProbeApisAsync();

        Assert.DoesNotContain(Http.Requests, u => u.Host == "ntfy.sh");
        Assert.Equal(0, Count("kfg_api_status", "service = 'NTFY'"));
    }

    [Fact]
    public async Task Ntfy_sends_to_configured_topic()
    {
        Get<KfgConfig>().Set("NTFY_TOPIC", "teszt-topic");
        Http.Responder = _ => FakeHttpHandler.Response(HttpStatusCode.OK, "{}");

        Assert.True(await Get<NtfyNotifier>().SendAsync("cim", "uzenet"));
        Assert.Contains(Http.Requests, u => u.AbsoluteUri == "https://ntfy.sh/teszt-topic");
    }

    [Fact]
    public async Task Weather_upserts_budapest_hours()
    {
        Http.Responder = req => req.RequestUri!.Host == "api.open-meteo.com"
            ? FakeHttpHandler.Response(HttpStatusCode.OK,
                """{"hourly":{"time":["2026-10-19T00:00","2026-10-19T01:00"],"precipitation":[0.0,0.4],"temperature_2m":[11.2,10.8]}}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound);

        var ok = await Get<BkkFetcher>().FetchWeatherAsync(3);

        Assert.True(ok);
        Assert.Equal(2, Count("kfg_weather_hour"));
        Assert.Equal(0.4, Scalar<double>("select precip_mm::float8 from kfg_weather_hour where nap = '2026-10-19' and ora = 1"));
    }
}
