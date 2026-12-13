using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kfg.Core.Data;
using Kfg.Core.Feeds;
using Kfg.Web.Reports;

namespace Kfg.Web.Infrastructure;

public sealed record AiMessage(string? Role, string? Content);

public sealed record AiRequest(string? Message, List<AiMessage>? History);

/// <summary>AI assistant over Groq (openai/gpt-oss-120b); the four tool datasets go into the system prompt.</summary>
public sealed class AiAssistant(KfgConfig config, ReportQueries q, I18n l, IHttpClientFactory http)
{
    public const string Model = "openai/gpt-oss-120b";

    public static readonly Uri Endpoint = new("https://api.groq.com/openai/v1/chat/completions");

    private const string SystemPrompt = """
        Te a Késésfigyelő budapesti közlekedési elemző rendszer AI asszisztense vagy.
        A rendszer percenként gyűjti a BKK GTFS-RT adatait (12 választott vonal: villamos 1, 2, 4-6, 47, 51; busz 7, 8E, 105; trolibusz 70, 72, 79).

        A rendelkezésedre álló adat (kfg_agg_route_hour tábla, vonal+nap+óra bontásban):
        - median_dep_delay: indulási késés másodpercben (medián)
        - p90_dep_delay: 90. percentilis késés
        - pct_dep_gt5: az 5 percnél nagyobb késések aránya százalékban
        - obs_count: megfigyelésszám (mindig említsd meg, ha számolsz valamit)
        - reliability pontszám: 0–100 (100 = pontos)

        Szabályok:
        - __NYELV_SZABALY__
        - Soha ne fabrikálj adatot: csak a mellékelt JSON-ban szereplő számokra hivatkozz; ha nincs adat, azt mondd.
        - Mindig jelezd, ha a kérdéshez nincs elég adat (pl. az adat gyűjtése most indult).
        - Percben fogalmazz, ne másodpercben.
        - A keses_adatok eszköz válasza az utolsó három budapesti nap összegzése (JSON-tömb, 'nap' mező: yyyy-mm-dd).
        - A kovetesi_adatok eszköz a mai követési szabálytalanságot adja (CV: minél magasabb, annál jobban összetorlódnak a járművek; 'plusz_varakozas_perc' az utasra eső többletvárakozás).
        - A hianyzo_jaratok eszköz a mai tervezett vs. látott járatokat adja vonalanként ('hianyzo' = nem jelent meg).
        - Az idojaras_hatas eszköz a mai óránkénti csapadékot és a hozzá tartozó késésarányt adja - ebből lehet esős vs. száraz összevetést válaszolni. 'Ma', 'tegnap' és intervallumos kérdésekre (pl. 'az utolsó 3 napban') is ebből válaszolj; ha a kérdés intervallumos, az érintett napok adatait aggregáld fejben, és jelezd, ha valamelyik nap hiányzik.
        """;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Validation errors (field → message), empty when valid. Mirrors the Laravel rules.</summary>
    public static Dictionary<string, string> Validate(AiRequest? r)
    {
        var e = new Dictionary<string, string>(StringComparer.Ordinal);
        if (r is null || string.IsNullOrEmpty(r.Message))
        {
            e["message"] = "required";
        }
        else if (r.Message.Length > 1000)
        {
            e["message"] = "max:1000";
        }

        if (r?.History is { } h)
        {
            if (h.Count > 20)
            {
                e["history"] = "max:20";
            }

            for (var i = 0; i < h.Count; i++)
            {
                if (h[i].Role is not ("user" or "assistant"))
                {
                    e[$"history.{i}.role"] = "in:user,assistant";
                }

                if (h[i].Content is null || h[i].Content!.Length > 4000)
                {
                    e[$"history.{i}.content"] = "string|max:4000";
                }
            }
        }

        return e;
    }

    public async Task<string> ReplyAsync(AiRequest request, CancellationToken ct)
    {
        var apiKey = config.GroqApiKey();
        if (string.IsNullOrEmpty(apiKey))
        {
            return l.T("Az AI-asszisztenshez nincs beállítva Groq API-kulcs (php artisan kfg:set-key --groq). A többi oldal működik nélküle.");
        }

        var tools = new Dictionary<string, object>
        {
            ["keses_adatok"] = q.AiKesesAdatok(),
            ["kovetesi_adatok"] = q.AiKovetesiAdatok(),
            ["hianyzo_jaratok"] = q.AiHianyzoJaratok(),
            ["idojaras_hatas"] = q.AiIdojarasHatas(),
        };
        var rule = l.IsEnglish
            ? "Always answer in English, concisely, in plain language (lay passengers read it). Use the exact same response format in every language."
            : "Magyarul, tömören, közérthetően válaszolj (laikus utasok olvassák). Minden nyelven mindig ugyanolyan formátumú választ adj.";
        var system = SystemPrompt.Replace("__NYELV_SZABALY__", rule, StringComparison.Ordinal)
                     + "\n\nAktuális adatok (JSON):\n" + JsonSerializer.Serialize(tools, Json);

        var messages = new List<object> { new { role = "system", content = system } };
        messages.AddRange((request.History ?? []).Select(m => new { role = m.Role, content = m.Content }));
        messages.Add(new { role = "user", content = request.Message });

        try
        {
            using var client = http.CreateClient(BkkFetcher.HttpClientName);
            using var msg = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = JsonContent.Create(new { model = Model, messages, temperature = 0.3, max_tokens = 800 }, options: Json),
            };
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            using var resp = await client.SendAsync(msg, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return l.T("Az AI-szolgáltatás most nem elérhető (HTTP :status). Próbáld később!", new { status = (int)resp.StatusCode });
            }

            var body = await resp.Content.ReadFromJsonAsync<JsonNode>(cts.Token).ConfigureAwait(false);
            return body?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? l.T("Nem érkezett válasz.");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return l.T("Hálózati hiba az AI-hívás közben.");
        }
    }
}
