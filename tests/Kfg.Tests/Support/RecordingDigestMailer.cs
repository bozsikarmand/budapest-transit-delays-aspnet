using Kfg.Core.Notify;

namespace Kfg.Tests.Support;

/// <summary>Mail::fake replacement for the digest e-mail.</summary>
public sealed class RecordingDigestMailer : IDigestMailer
{
    public List<(string To, string Subject, string Body)> Sent { get; } = [];

    public Task SendAsync(string recipient, string subject, string body, CancellationToken ct = default)
    {
        Sent.Add((recipient, subject, body));
        return Task.CompletedTask;
    }
}
