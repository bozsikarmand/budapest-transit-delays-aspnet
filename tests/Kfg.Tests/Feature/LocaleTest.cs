using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kfg.Core.Demo;
using Kfg.Core.Metrics;
using Kfg.Tests.Support;

namespace Kfg.Tests.Feature;

/// <summary>
/// Language switch (port of tests/Feature/LocaleTest.php): Hungarian by default, /lang/{locale} switches the UI.
/// Intentional difference: the locale lives in the "kfg-locale" cookie, not in the Laravel session.
/// </summary>
public partial class LocaleTest(PostgresFixture fixture) : WebTestBase(fixture)
{
    [Fact]
    public async Task Hungarian_by_default()
    {
        var html = await GetOk("/");
        Assert.Contains("Késésfigyelő", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Budapest Transit Delays", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Switching_to_english_persists()
    {
        using (var sw = await Client.GetAsync(new Uri("/lang/en", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.Redirect, sw.StatusCode);
        }

        var html = await GetOk("/");
        Assert.Contains("Budapest Transit Delays", html, StringComparison.Ordinal);
        Assert.Contains("lang=\"en\"", html, StringComparison.Ordinal);
        // the language links are there in English too
        Assert.Contains("/lang/hu", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Switching_back_to_hungarian()
    {
        (await Client.GetAsync(new Uri("/lang/en", UriKind.Relative))).Dispose();
        (await Client.GetAsync(new Uri("/lang/hu", UriKind.Relative))).Dispose();

        var html = await GetOk("/");
        Assert.Contains("Késésfigyelő", html, StringComparison.Ordinal);
        Assert.Contains("lang=\"hu\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_locale_is_404()
    {
        using var resp = await Client.GetAsync(new Uri("/lang/de", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Ai_error_message_in_english()
    {
        // without a Groq key the AI answers at once (error JSON), in English too
        (await Client.GetAsync(new Uri("/lang/en", UriKind.Relative))).Dispose();

        using var resp = await PostJson("/api/ai/chat", new { message = "test" });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var reply = JsonElement.Parse(await resp.Content.ReadAsStringAsync()).GetProperty("reply").GetString();
        Assert.Contains("Groq API key", reply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Locale_persists_in_a_separate_request()
    {
        // a new "browser" that only carries the saved locale cookie
        using var first = NewClient(cookies: false);
        using var sw = await first.GetAsync(new Uri("/lang/en", UriKind.Relative));
        var cookie = sw.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).Single(c => c.StartsWith("kfg-locale=", StringComparison.Ordinal));

        using var second = NewClient(cookies: false);
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
        req.Headers.Add("Cookie", cookie);
        using var resp = await second.SendAsync(req);
        var html = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("Budapest Transit Delays", html, StringComparison.Ordinal);
        Assert.Contains("lang=\"en\"", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// No Hungarian UI text may remain on any English page. Runs on demo data; stop names, BKK alert texts (data)
    /// and proper names are filtered out, any other accented word would be Hungarian UI text.
    /// </summary>
    [Fact]
    public async Task English_pages_have_no_hungarian_text()
    {
        await Get<DemoSeeder>().RunAsync(3);

        var data = Query<string?>("select stop_name from kfg_st_stop union all select header_text from kfg_rt_alert")
            .Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).OrderByDescending(s => s.Length).ToList();
        string[] properNames = ["FUTÁR"];

        (await Client.GetAsync(new Uri("/lang/en", UriKind.Relative))).Dispose();
        foreach (var url in Pages)
        {
            var html = await GetOk(url);
            var text = WebUtility.HtmlDecode(Tags().Replace(ScriptOrStyle().Replace(html, ""), ""));
            foreach (var s in data.Concat(properNames))
            {
                text = text.Replace(s, "", StringComparison.Ordinal);
            }

            var words = AccentedWord().Matches(text).Select(m => m.Value).Distinct().ToList();
            Assert.True(words.Count == 0, $"Magyar szoveg az angol oldalon: {url}: {string.Join(", ", words)}");
        }
    }

    [Fact]
    public void Uptime_label_in_the_ui_language()
    {
        var upt = new Uptime(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null, 1, 2, 3, 4, 5, "", 0);

        Assert.Equal("1 nap 2 óra 3 perc 4 mp 5 ezredmp", Reports("hu").UptimeLabel(upt));
        Assert.Equal("1 days 2 hours 3 minutes 4 s 5 ms", Reports("en").UptimeLabel(upt));
        Assert.Equal("No successful recording yet", Reports("en").UptimeLabel(upt with { RunStart = null }));
    }

    [GeneratedRegex(@"<(script|style)\b.*?</\1>", RegexOptions.Singleline)]
    private static partial Regex ScriptOrStyle();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\S*[áéíóöőúüűÁÉÍÓÖŐÚÜŰ]\S*")]
    private static partial Regex AccentedWord();
}
