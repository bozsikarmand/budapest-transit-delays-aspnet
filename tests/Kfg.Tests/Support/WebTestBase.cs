using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Kfg.Tests.Support;

/// <summary>Database test with the web app on top (Laravel HTTP tests): one host per test, cookies kept per client.</summary>
public abstract partial class WebTestBase(PostgresFixture fixture) : DbTestBase(fixture)
{
    public static readonly string[] Pages = ["/", "/route", "/map", "/compare", "/calendar", "/analysis", "/data-quality", "/three-days", "/features"];

    private KfgWebFactory? factory;
    private HttpClient? client;

    protected KfgWebFactory Factory => factory ??= new KfgWebFactory(ConnectionString, Time, Http);

    /// <summary>The "browser" of the test: keeps cookies, does not follow redirects.</summary>
    protected HttpClient Client => client ??= NewClient();

    protected HttpClient NewClient(bool cookies = true) =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = cookies });

    protected async Task<string> GetOk(string url, HttpClient? c = null)
    {
        using var resp = await (c ?? Client).GetAsync(new Uri(url, UriKind.Relative));
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"{url}: HTTP {(int)resp.StatusCode}\n{body[..Math.Min(body.Length, 2000)]}");
        return body;
    }

    /// <summary>postJson with the CSRF token of a page (meta csrf-token + antiforgery cookie), sent as X-CSRF-TOKEN.</summary>
    protected async Task<HttpResponseMessage> PostJson(string url, object body)
    {
        var html = await GetOk("/");
        var token = CsrfMeta().Match(html).Groups[1].Value;
        Assert.NotEmpty(token);
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(url, UriKind.Relative)) { Content = JsonContent.Create(body) };
        req.Headers.Add("X-CSRF-TOKEN", token);
        return await Client.SendAsync(req);
    }

    [GeneratedRegex("""<meta name="csrf-token" content="([^"]+)"\s*/?>""")]
    private static partial Regex CsrfMeta();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            client?.Dispose();
            factory?.Dispose();
        }

        base.Dispose(disposing);
    }
}
