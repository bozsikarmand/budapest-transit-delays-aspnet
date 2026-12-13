using System.Text;
using Kfg.Core.Notify;
using Kfg.Web.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;

namespace Kfg.Web;

public sealed record PushKeys(string? P256dh, string? Auth);

public sealed record PushSubscribeRequest(string? Endpoint, PushKeys? Keys);

public sealed record PushEndpointRequest(string? Endpoint);

/// <summary>Non-page endpoints: health, language switch, legacy redirects, CSV export, AI chat, push.</summary>
public static class Endpoints
{
    private static readonly (string Old, string New)[] Legacy =
    [
        ("/vonal", "/route"), ("/terkep", "/map"), ("/osszehasonlitas", "/compare"), ("/naptar", "/calendar"),
        ("/elemzes", "/analysis"), ("/adatminoseg", "/data-quality"), ("/haromnap", "/three-days"), ("/funkciok", "/features"),
    ];

    public static WebApplication MapKfgEndpoints(this WebApplication app)
    {
        app.MapGet("/up", () => Results.Text("OK"));

        app.MapGet("/lang/{locale}", (string locale, HttpContext ctx) =>
        {
            if (!I18n.Supported.Contains(locale))
            {
                return Results.NotFound();
            }

            ctx.Response.Cookies.Append(I18n.CookieName, locale, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Lax, MaxAge = TimeSpan.FromDays(365), IsEssential = true,
            });
            var back = ctx.Request.Headers.Referer.ToString();
            return Results.Redirect(Uri.TryCreate(back, UriKind.Absolute, out var u) && u.Host == ctx.Request.Host.Host ? u.PathAndQuery : "/");
        });

        foreach (var (oldPath, newPath) in Legacy)
        {
            app.MapGet(oldPath, (HttpContext ctx) => Moved(ctx, newPath + ctx.Request.QueryString));
        }

        app.MapGet("/nyelv/{locale}", (string locale, HttpContext ctx) => Moved(ctx, "/lang/" + Uri.EscapeDataString(locale) + ctx.Request.QueryString));

        app.MapGet("/export/{file}", (string file, HttpContext ctx, CsvExport csv) =>
        {
            if (!file.EndsWith(".csv", StringComparison.Ordinal))
            {
                return Results.NotFound();
            }

            var report = file[..^4];
            if (CsvExport.Renamed.TryGetValue(report, out var renamed))
            {
                return Moved(ctx, "/export/" + renamed + ".csv");
            }

            if (csv.Build(report) is not { } built)
            {
                return Results.NotFound();
            }

            var body = Encoding.UTF8.GetBytes(CsvExport.ToCsv(built.Header, built.Rows));
            return Results.File(body, "text/csv; charset=utf-8", CsvExport.FileName(report));
        });

        var api = app.MapGroup("/api");
        api.MapPost("/ai/chat", async (HttpContext ctx, IAntiforgery af, AiAssistant ai, AiRequest? request) =>
        {
            await af.ValidateRequestAsync(ctx);
            var errors = AiAssistant.Validate(request);
            if (errors.Count > 0)
            {
                return Results.Json(new { message = "The given data was invalid.", errors }, statusCode: 422);
            }

            return Results.Json(new { reply = await ai.ReplyAsync(request!, ctx.RequestAborted) });
        });

        api.MapGet("/push/key", (WebPushService push) => Results.Json(new { configured = push.IsConfigured(), publicKey = push.PublicKey() }));

        api.MapPost("/push/subscribe", async (HttpContext ctx, IAntiforgery af, WebPushService push, PushSubscribeRequest? r) =>
        {
            await af.ValidateRequestAsync(ctx);
            if (!push.IsConfigured())
            {
                return Results.Json(new { message = "Push nincs beállítva" }, statusCode: 503);
            }

            var errors = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!IsUrl(r?.Endpoint) || r!.Endpoint!.Length > 2048)
            {
                errors["endpoint"] = "url|max:2048";
            }

            if (string.IsNullOrEmpty(r?.Keys?.P256dh) || r.Keys.P256dh.Length > 512)
            {
                errors["keys.p256dh"] = "required|max:512";
            }

            if (string.IsNullOrEmpty(r?.Keys?.Auth) || r.Keys.Auth.Length > 128)
            {
                errors["keys.auth"] = "required|max:128";
            }

            if (errors.Count > 0)
            {
                return Results.Json(new { message = "The given data was invalid.", errors }, statusCode: 422);
            }

            push.Subscribe(r!.Endpoint!, r.Keys!.P256dh!, r.Keys.Auth!, ctx.Request.Headers.UserAgent.ToString());
            return Results.Json(new { ok = true });
        });

        api.MapPost("/push/unsubscribe", async (HttpContext ctx, IAntiforgery af, WebPushService push, PushEndpointRequest? r) =>
        {
            await af.ValidateRequestAsync(ctx);
            if (!IsUrl(r?.Endpoint))
            {
                return Results.Json(new { message = "The given data was invalid.", errors = new { endpoint = "url" } }, statusCode: 422);
            }

            push.Unsubscribe(r!.Endpoint!);
            return Results.Json(new { ok = true });
        });

        return app;
    }

    /// <summary>301 with an empty body and a relative Location that keeps the raw query string.</summary>
    private static IResult Moved(HttpContext ctx, string location)
    {
        ctx.Response.StatusCode = StatusCodes.Status301MovedPermanently;
        ctx.Response.Headers.Location = location;
        return Results.Empty;
    }

    private static bool IsUrl(string? s) =>
        Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp);
}
