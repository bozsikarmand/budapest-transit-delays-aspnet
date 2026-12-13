using System.Net;

namespace Kfg.Tests.Support;

/// <summary>Http::fake replacement: records every request and answers with <see cref="Responder"/>.</summary>
public sealed class FakeHttpHandler : HttpMessageHandler
{
    private readonly List<Uri> requests = [];
    private readonly Lock gate = new();

    public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

    public IReadOnlyList<Uri> Requests
    {
        get
        {
            lock (gate)
            {
                return [.. requests];
            }
        }
    }

    public static HttpResponseMessage Response(HttpStatusCode status, byte[] body) =>
        new(status) { Content = new ByteArrayContent(body) };

    public static HttpResponseMessage Response(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            requests.Add(request.RequestUri!);
        }

        return Task.FromResult(Responder(request));
    }
}
