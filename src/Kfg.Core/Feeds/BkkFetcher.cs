using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Kfg.Core.Data;
using Kfg.Core.Gtfs;

namespace Kfg.Core.Feeds;

/// <summary>
/// Downloads the BKK GTFS-RT feeds, the static GTFS zip and the weather, and
/// probes the external APIs. Never throws: every failure becomes an ERROR row.
/// </summary>
public sealed class BkkFetcher(IHttpClientFactory http, KfgConfig config, KfgDb db, RawLog raw, TimeProvider time)
{
    public const string HttpClientName = "kfg";
    private const string WeatherBase = "https://api.open-meteo.com/v1/forecast?latitude=47.4979&longitude=19.0402";

    public bool ApiKeyConfigured() => !string.IsNullOrEmpty(config.BkkApiKey());

    public async Task<string> FetchRtFeedAsync(string feedType, CancellationToken ct = default)
    {
        var key = config.BkkApiKey() ?? "";
        try
        {
            var url = config.FeedUrl(feedType);
            if (string.IsNullOrEmpty(url))
            {
                raw.Insert(feedType, null, null, null, "ERROR", "KFG config hianyzik: URL_" + feedType);
                return "ERROR";
            }

            var fullUrl = url + "?" + config.Get("API_KEY_PARAM", "key") + "=" + key;
            var (status, payload, error) = await GetAsync(fullUrl, TimeSpan.FromSeconds(20), key, ct);

            long? feedTs = payload is { Length: > 0 } ? GtfsRealtimeDecoder.ExtractFeedTimestamp(payload) : null;

            if (error is null && feedTs is not null)
            {
                using var conn = db.Open();
                var exists = conn.ExecuteScalar<bool>(
                    "select exists(select 1 from kfg_rt_raw where feed_type = @feedType and feed_timestamp = @feedTs and parse_status <> 'DUPLICATE')",
                    new { feedType, feedTs });
                if (exists)
                {
                    raw.Insert(feedType, status, feedTs, null, "DUPLICATE");
                    return "DUPLICATE";
                }
            }

            if (error is not null || feedTs is null)
            {
                raw.Insert(feedType, status, feedTs, null, "ERROR", error ?? "A feed_timestamp nem dekodolhato");
                return "ERROR";
            }

            raw.Insert(feedType, status, feedTs, payload, "NEW");
            return "NEW";
        }
#pragma warning disable CA1031 // the fetcher must never throw towards the scheduler
        catch (Exception e)
        {
            TryInsertError(feedType, "Varatlan fetch hiba: " + Redact(e.Message, key));
            return "ERROR";
        }
#pragma warning restore CA1031
    }

    public async Task<string> FetchStaticGtfsAsync(CancellationToken ct = default)
    {
        try
        {
            var url = config.Get("URL_GTFS_ZIP");
            if (string.IsNullOrEmpty(url))
            {
                raw.Insert(FeedTypes.GtfsZip, null, null, null, "ERROR", "KFG config hianyzik: URL_GTFS_ZIP");
                return "ERROR";
            }

            var (status, payload, error) = await GetAsync(url, TimeSpan.FromSeconds(120), null, ct);
            if (error is not null || payload is null)
            {
                raw.Insert(FeedTypes.GtfsZip, status, null, null, "ERROR", error ?? "ures valasz");
                return "ERROR";
            }

            raw.Insert(FeedTypes.GtfsZip, status, null, payload, "NEW");
            return "NEW";
        }
#pragma warning disable CA1031
        catch (Exception e)
        {
            TryInsertError(FeedTypes.GtfsZip, "Varatlan fetch hiba: " + e.Message);
            return "ERROR";
        }
#pragma warning restore CA1031
    }

    public async Task<bool> FetchWeatherAsync(int days = 3, CancellationToken ct = default)
    {
        var url = WeatherBase + "&hourly=precipitation,temperature_2m&timezone=Europe%2FBudapest&past_days="
                  + Math.Min(days, 90).ToString(CultureInfo.InvariantCulture);
        try
        {
            using var client = http.CreateClient(HttpClientName);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            using var resp = await client.GetAsync(new Uri(url), cts.Token);
            if (!resp.IsSuccessStatusCode || (int)resp.StatusCode != 200)
            {
                raw.Insert(FeedTypes.Weather, (int)resp.StatusCode, null, null, "ERROR", "HTTP " + (int)resp.StatusCode);
                return false;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            if (doc.RootElement.TryGetProperty("hourly", out var hourly) && hourly.TryGetProperty("time", out var times))
            {
                hourly.TryGetProperty("precipitation", out var precip);
                hourly.TryGetProperty("temperature_2m", out var temps);
                using var conn = db.Open();
                var i = 0;
                foreach (var t in times.EnumerateArray())
                {
                    var iso = t.GetString() ?? "";
                    conn.Execute(
                        """
                        insert into kfg_weather_hour (nap, ora, precip_mm, temp_c) values (@nap, @ora, @p, @t)
                        on conflict (nap, ora) do update set precip_mm = excluded.precip_mm, temp_c = excluded.temp_c
                        """,
                        new
                        {
                            nap = DateOnly.ParseExact(iso[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture),
                            ora = int.Parse(iso.AsSpan(11, 2), CultureInfo.InvariantCulture),
                            p = NumberAt(precip, i),
                            t = NumberAt(temps, i),
                        });
                    i++;
                }
            }

            raw.Insert(FeedTypes.Weather, 200, null, null, "OK");
            return true;
        }
#pragma warning disable CA1031
        catch (Exception e)
        {
            TryInsertError(FeedTypes.Weather, "HTTP/SSL hiba: " + e.Message);
            return false;
        }
#pragma warning restore CA1031
    }

    public async Task ProbeApisAsync(CancellationToken ct = default)
    {
        var topic = (config.Get("NTFY_TOPIC", "") ?? "").Trim();
        var probes = new List<(string Service, string Url, bool Accept401)>
        {
            ("GROQ", "https://api.groq.com/openai/v1/models", true),
        };
        if (topic.Length > 0)
        {
            probes.Add(("NTFY", (config.Get("NTFY_BASE_URL", "https://ntfy.sh") ?? "").TrimEnd('/') + "/" + topic + "/json?poll=1", false));
        }

        probes.Add(("OPENMETEO", WeatherBase + "&current=temperature_2m", false));

        using var client = http.CreateClient(HttpClientName);
        foreach (var (service, url, accept401) in probes)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(20));
                var sw = Stopwatch.StartNew();
                using var resp = await client.GetAsync(new Uri(url), HttpCompletionOption.ResponseHeadersRead, cts.Token);
                var latency = (int)Math.Round(sw.Elapsed.TotalMilliseconds);
                var status = (int)resp.StatusCode;
                var ok = status is >= 200 and < 300 || (accept401 && status == 401);
                var note = accept401 && status == 401 ? "elerheto (401: az auth az app oldalan ellenorzott)" : null;
                InsertApiStatus(service, status, latency, ok, note);
            }
#pragma warning disable CA1031 // one failing probe must not stop the others
            catch (Exception e)
            {
                try
                {
                    InsertApiStatus(service, null, null, false, "hiba: " + e.Message);
                }
                catch (Npgsql.NpgsqlException)
                {
                    // nothing else to do
                }
            }
#pragma warning restore CA1031
        }
    }

    private async Task<(int? Status, byte[]? Payload, string? Error)> GetAsync(string url, TimeSpan timeout, string? secret, CancellationToken ct)
    {
        try
        {
            using var client = http.CreateClient(HttpClientName);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
            using var resp = await client.SendAsync(req, cts.Token);
            var status = (int)resp.StatusCode;
            return status == 200
                ? (status, await resp.Content.ReadAsByteArrayAsync(cts.Token), null)
                : (status, null, "HTTP " + status.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            // never log the URL or the key
            return (null, null, "HTTP/SSL hiba: " + Redact(e.Message, secret));
        }
    }

    private void InsertApiStatus(string service, int? status, int? latency, bool ok, string? note)
    {
        using var conn = db.Open();
        conn.Execute(
            "insert into kfg_api_status (service, checked_at, http_status, latency_ms, ok_flag, note) values (@service, @at, @status, @latency, @ok, @note)",
            new { service, at = time.GetUtcNow(), status, latency, ok, note = note is { Length: > 400 } ? note[..400] : note });
    }

    private void TryInsertError(string feedType, string message)
    {
        try
        {
            raw.Insert(feedType, null, null, null, "ERROR", message);
        }
        catch (Npgsql.NpgsqlException)
        {
            // logging failed as well - nothing left to do
        }
    }

    private static decimal? NumberAt(JsonElement arr, int i) =>
        arr.ValueKind == JsonValueKind.Array && i < arr.GetArrayLength() && arr[i].ValueKind == JsonValueKind.Number
            ? arr[i].GetDecimal()
            : null;

    private static string Redact(string message, string? secret) =>
        string.IsNullOrEmpty(secret) ? message : message.Replace(secret, "***", StringComparison.Ordinal);
}
