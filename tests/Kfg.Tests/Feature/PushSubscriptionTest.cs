using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Kfg.Core.Data;
using Kfg.Core.Notify;
using Kfg.Tests.Support;
using Kfg.Worker;

namespace Kfg.Tests.Feature;

/// <summary>Push subscription endpoints and the push-keys command (port of tests/Feature/PushSubscriptionTest.php).</summary>
public class PushSubscriptionTest(PostgresFixture fixture) : WebTestBase(fixture)
{
    private KfgConfig Config => Get<KfgConfig>();

    private void SetVapidKeys()
    {
        var (pub, pem) = WebPushService.GenerateKeys();
        Config.Set("VAPID_PUBLIC_KEY", pub);
        Config.Set("VAPID_PRIVATE_KEY", pem, secret: true);
    }

    [Fact]
    public async Task Push_keys_command_stores_secret()
    {
        var sp = Get<IServiceProvider>();
        Assert.Equal(0, await Cli.RunAsync(sp, "push-keys", []));

        var pub = Config.Get("VAPID_PUBLIC_KEY");
        var priv = Config.Get("VAPID_PRIVATE_KEY");
        Assert.NotNull(pub);
        Assert.NotNull(priv);
        Assert.Matches("^-----BEGIN (EC )?PRIVATE KEY-----", priv);

        // ListSafe (configSafe) masks the private key
        var safe = Config.ListSafe().ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal("<titok>", safe["VAPID_PRIVATE_KEY"]);
        Assert.Equal(pub, safe["VAPID_PUBLIC_KEY"]);

        // a second run without --force is refused
        Assert.NotEqual(0, await Cli.RunAsync(sp, "push-keys", []));
        Assert.Equal(0, await Cli.RunAsync(sp, "push-keys", ["--force"]));
        Assert.NotEqual(pub, Config.Get("VAPID_PUBLIC_KEY"));
    }

    [Fact]
    public async Task Key_endpoint_reports_unconfigured_without_keys()
    {
        var json = JsonElement.Parse(await GetOk("/api/push/key"));
        Assert.False(json.GetProperty("configured").GetBoolean());
    }

    [Fact]
    public async Task Subscribe_and_unsubscribe_flow()
    {
        SetVapidKeys();
        Assert.True(JsonElement.Parse(await GetOk("/api/push/key")).GetProperty("configured").GetBoolean());

        const string endpoint = "https://push.example.com/send/abc123";
        var sub = new
        {
            endpoint,
            keys = new { p256dh = WebPushService.B64Url(RandomNumberGenerator.GetBytes(65)), auth = WebPushService.B64Url(RandomNumberGenerator.GetBytes(16)) },
        };

        using (var resp = await PostJson("/api/push/subscribe", sub))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.True(JsonElement.Parse(await resp.Content.ReadAsStringAsync()).GetProperty("ok").GetBoolean());
        }

        Assert.Equal(1, Count("kfg_push_subscription", "endpoint = @endpoint", new { endpoint }));

        // same endpoint: upsert, no duplicate row
        using (var resp = await PostJson("/api/push/subscribe", sub))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        Assert.Equal(1, Count("kfg_push_subscription"));

        // invalid data: 422
        using (var resp = await PostJson("/api/push/subscribe", new { endpoint = "nem-url" }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
        }

        using (var resp = await PostJson("/api/push/unsubscribe", new { endpoint }))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        Assert.Equal(0, Count("kfg_push_subscription", "endpoint = @endpoint", new { endpoint }));
    }

    [Fact]
    public async Task Subscribe_returns_503_without_vapid()
    {
        var sub = new { endpoint = "https://push.example.com/send/abc123", keys = new { p256dh = "BMxxx", auth = "authsecret" } };

        using var resp = await PostJson("/api/push/subscribe", sub);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
    }

    [Fact]
    public async Task Send_to_all_removes_gone_subscriptions()
    {
        SetVapidKeys();

        // valid EC key pairs for the "browsers" (ECDH needs a real point)
        void InsertSub(string endpoint) => Exec(
            "insert into kfg_push_subscription (endpoint, p256dh, auth, created_at) values (@endpoint, @p256dh, @auth, now())",
            new { endpoint, p256dh = WebPushService.GenerateKeys().Public, auth = WebPushService.B64Url(RandomNumberGenerator.GetBytes(16)) });
        InsertSub("https://push.example.com/gone");
        InsertSub("https://push.example.com/error500");

        Http.Responder = req => new HttpResponseMessage(req.RequestUri!.AbsolutePath == "/gone" ? HttpStatusCode.Gone : HttpStatusCode.InternalServerError);

        await Get<WebPushService>().SendToAllAsync("cim", "szoveg");

        // 410 = the subscription is gone -> deleted; 500 = kept
        Assert.Equal(0, Count("kfg_push_subscription", "endpoint = 'https://push.example.com/gone'"));
        Assert.Equal(1, Count("kfg_push_subscription", "endpoint = 'https://push.example.com/error500'"));
    }

    [Fact]
    public async Task Send_to_all_is_noop_without_keys()
    {
        await Get<WebPushService>().SendToAllAsync("cim", "szoveg");

        Assert.Empty(Http.Requests);
    }
}
