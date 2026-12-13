using Kfg.Core.Data;

namespace Kfg.Core.Notify;

/// <summary>In-app Web Push broadcast (implemented by WebPushService).</summary>
public interface IWebPushBroadcaster
{
    Task<int> SendToAllAsync(string title, string body, CancellationToken ct = default);
}

/// <summary>Optional digest e-mail (DIGEST_MAIL_TO).</summary>
public interface IDigestMailer
{
    Task SendAsync(string recipient, string subject, string body, CancellationToken ct = default);
}

/// <summary>Sends to every channel (ntfy + Web Push). Never throws; silent in demo mode.</summary>
public sealed class NotificationFanout(NtfyNotifier ntfy, KfgConfig config, IWebPushBroadcaster? webPush = null)
{
    public async Task NotifyAllAsync(string title, string message, CancellationToken ct = default)
    {
        if (config.IsDemo())
        {
            return;
        }

#pragma warning disable CA1031 // a notification failure must not abort the alert or digest
        try
        {
            await ntfy.SendAsync(title, message, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        if (webPush is null)
        {
            return;
        }

        try
        {
            await webPush.SendToAllAsync(title, message, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
#pragma warning restore CA1031
    }
}
