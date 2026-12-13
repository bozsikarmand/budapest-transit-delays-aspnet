using System.Text;
using Kfg.Core.Data;
using Kfg.Core.Feeds;

namespace Kfg.Core.Notify;

/// <summary>Sends a notification to the configured ntfy topic (disabled when the topic is empty).</summary>
public sealed class NtfyNotifier(IHttpClientFactory http, KfgConfig config)
{
    public string Topic() => (config.Get("NTFY_TOPIC", "") ?? "").Trim();

    public bool Enabled() => Topic().Length > 0;

    public async Task<bool> SendAsync(string title, string message, CancellationToken ct = default)
    {
        if (!Enabled())
        {
            return false;
        }

        var url = (config.Get("NTFY_BASE_URL", "https://ntfy.sh") ?? "").TrimEnd('/') + "/" + Topic();
        using var client = http.CreateClient(BkkFetcher.HttpClientName);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(url))
        {
            Content = new StringContent(message, Encoding.UTF8, "text/plain"),
        };
        var t = title.Length > 200 ? title[..200] : title;
        // RFC 2047 keeps accented titles valid in an HTTP header; ntfy decodes it
        req.Headers.TryAddWithoutValidation("Title", "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(t)) + "?=");
        req.Headers.TryAddWithoutValidation("Priority", "3");
        using var resp = await client.SendAsync(req, cts.Token);
        return (int)resp.StatusCode is 200 or 307;
    }
}
