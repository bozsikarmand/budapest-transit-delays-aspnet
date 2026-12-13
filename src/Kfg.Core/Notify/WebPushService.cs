using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Kfg.Core.Data;
using Microsoft.Extensions.Logging;

namespace Kfg.Core.Notify;

public sealed record PushSubscription(string Endpoint, string P256dh, string Auth);

/// <summary>
/// In-app Web Push without third-party libraries (RFC 8030 + RFC 8291, aesgcm content encoding):
/// VAPID ES256 JWT, ECDH + HKDF-derived CEK/nonce, AES-128-GCM. 404/410 = subscription gone, deleted.
/// Keys live in kfg_config (VAPID_PUBLIC_KEY, secret VAPID_PRIVATE_KEY); only the public key is ever shown.
/// </summary>
public sealed partial class WebPushService(KfgDb db, KfgConfig config, IHttpClientFactory http, TimeProvider time, ILogger<WebPushService> logger)
    : IWebPushBroadcaster
{
    private const int JwtTtl = 43200; // 12 hours

    public bool IsConfigured() => PublicKey() is not null && PrivateKeyPem() is not null;

    /// <summary>Public key for the browser: base64url of the 65-byte raw point.</summary>
    public string? PublicKey() => NonEmpty(config.Get("VAPID_PUBLIC_KEY"));

    public string Subject() =>
        NonEmpty(config.Get("VAPID_SUBJECT")) ?? NonEmpty(Environment.GetEnvironmentVariable("VAPID_SUBJECT")) ?? "mailto:admin@kesesfigyelo.local";

    private string? PrivateKeyPem() => NonEmpty(config.Get("VAPID_PRIVATE_KEY"));

    /// <summary>New P-256 key pair: (base64url raw public point, EC PRIVATE KEY PEM).</summary>
    public static (string Public, string PrivatePem) GenerateKeys()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (B64Url(RawPublic(ec.ExportParameters(false))), ec.ExportECPrivateKeyPem());
    }

    public void Subscribe(string endpoint, string p256dh, string auth, string? userAgent)
    {
        using var conn = db.Open();
        conn.Execute(
            """
            insert into kfg_push_subscription (endpoint, p256dh, auth, user_agent, created_at)
            values (@endpoint, @p256dh, @auth, @ua, @now)
            on conflict (endpoint) do update set p256dh = excluded.p256dh, auth = excluded.auth,
              user_agent = excluded.user_agent, created_at = excluded.created_at
            """,
            new { endpoint, p256dh, auth, ua = Cut(userAgent ?? "", 512), now = time.GetUtcNow() });
    }

    public void Unsubscribe(string endpoint)
    {
        using var conn = db.Open();
        conn.Execute("delete from kfg_push_subscription where endpoint = @endpoint", new { endpoint });
    }

    /// <summary>Sends to every subscriber; returns the number of accepted deliveries. Failures are logged, never thrown.</summary>
    public async Task<int> SendToAllAsync(string title, string body, CancellationToken ct = default)
    {
        if (!IsConfigured())
        {
            return 0;
        }

        var payload = JsonSerializer.Serialize(new { title, body }, JsonOptions);
        List<PushSubscription> subs;
        using (var conn = db.Open())
        {
            subs = conn.Query<PushSubscription>(
                "select endpoint as Endpoint, coalesce(p256dh, '') as P256dh, coalesce(auth, '') as Auth from kfg_push_subscription").AsList();
        }

        var sent = 0;
        foreach (var sub in subs)
        {
            try
            {
                var status = await SendToSubscriptionAsync(sub, payload, ct).ConfigureAwait(false);
                if (status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    Unsubscribe(sub.Endpoint); // expired subscription
                }
                else if ((int)status >= 400)
                {
                    LogPushStatus(logger, (int)status, Cut(sub.Endpoint, 120));
                }
                else
                {
                    sent++;
                }
            }
            catch (Exception e) when (e is HttpRequestException or CryptographicException or FormatException or TaskCanceledException)
            {
                LogPushError(logger, e.Message);
            }
        }

        return sent;
    }

    public async Task<HttpStatusCode> SendToSubscriptionAsync(PushSubscription sub, string payload, CancellationToken ct = default)
    {
        var (cipher, encryption, cryptoKey) = Encrypt(sub, Encoding.UTF8.GetBytes(payload));
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(sub.Endpoint));
        req.Headers.TryAddWithoutValidation("TTL", "2419200");
        req.Headers.TryAddWithoutValidation("Authorization", BuildAuthorization(sub.Endpoint));
        req.Headers.TryAddWithoutValidation("Encryption", encryption);
        req.Headers.TryAddWithoutValidation("Crypto-Key", cryptoKey);
        req.Content = new ByteArrayContent(cipher);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        req.Content.Headers.ContentEncoding.Add("aesgcm");

        using var client = http.CreateClient("kfg");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var resp = await client.SendAsync(req, cts.Token).ConfigureAwait(false);
        return resp.StatusCode;
    }

    /// <summary>VAPID: "vapid t=&lt;ES256 JWT&gt;, k=&lt;public key&gt;".</summary>
    public string BuildAuthorization(string endpoint)
    {
        var header = B64Url(Encoding.UTF8.GetBytes("""{"typ":"JWT","alg":"ES256"}"""));
        var claims = B64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = OriginOf(endpoint),
            exp = time.GetUtcNow().ToUnixTimeSeconds() + JwtTtl,
            sub = Subject(),
        }));
        var data = header + "." + claims;

        using var ec = ECDsa.Create();
        ec.ImportFromPem(PrivateKeyPem() ?? throw new InvalidOperationException("VAPID kulcs nincs beallitva"));
        // IEEE P1363 = raw r||s, as JWS requires
        var sig = ec.SignData(Encoding.ASCII.GetBytes(data), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"vapid t={data}.{B64Url(sig)}, k={PublicKey()}";
    }

    /// <summary>RFC 8291 aesgcm encryption: (body, Encryption header, Crypto-Key header).</summary>
    public (byte[] Body, string Encryption, string CryptoKey) Encrypt(PushSubscription sub, byte[] plaintext, byte[]? salt = null)
    {
        var clientRaw = B64UrlDecode(sub.P256dh);
        var authSecret = B64UrlDecode(sub.Auth);
        if (clientRaw.Length != 65 || clientRaw[0] != 0x04)
        {
            throw new FormatException("Ervenytelen p256dh kulcs");
        }

        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ephRaw = RawPublic(eph.ExportParameters(false));
        using var client = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = clientRaw[1..33], Y = clientRaw[33..65] },
        });
        var shared = eph.DeriveRawSecretAgreement(client.PublicKey);

        // IKM = HKDF(auth_secret, shared, "WebPush: info" || 0x00 || client || server, 32)
        var info = Concat(Encoding.ASCII.GetBytes("WebPush: info\0"), clientRaw, ephRaw);
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, authSecret, info);

        salt ??= RandomNumberGenerator.GetBytes(16);
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, Encoding.ASCII.GetBytes("Content-Encoding: aesgcm\0"));
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

        // aesgcm record: 2-byte padding length (0) + plaintext; tag appended
        var record = Concat([0, 0], plaintext);
        var cipher = new byte[record.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(cek, 16))
        {
            aes.Encrypt(nonce, record, cipher, tag);
        }

        return (Concat(cipher, tag), "salt=" + B64Url(salt), $"dh={B64Url(ephRaw)}; p256ecdsa={PublicKey()}");
    }

    /// <summary>Origin of the endpoint (scheme://host[:port]) = the VAPID aud claim.</summary>
    public static string OriginOf(string endpoint)
    {
        var u = new Uri(endpoint);
        return u.IsDefaultPort ? $"{u.Scheme}://{u.Host}" : $"{u.Scheme}://{u.Host}:{u.Port}";
    }

    public static string B64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] B64UrlDecode(string data)
    {
        var s = data.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - (s.Length % 4)) % 4));
    }

    private static byte[] RawPublic(ECParameters p) => Concat([0x04], p.Q.X!, p.Q.Y!);

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        var o = 0;
        foreach (var p in parts)
        {
            p.CopyTo(result, o);
            o += p.Length;
        }

        return result;
    }

    private static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private static string Cut(string s, int max) => s.Length > max ? s[..max] : s;

    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [LoggerMessage(Level = LogLevel.Warning, Message = "WebPush hiba ({Status}): {Endpoint}")]
    private static partial void LogPushStatus(ILogger logger, int status, string endpoint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "WebPush kuldesi hiba: {Message}")]
    private static partial void LogPushError(ILogger logger, string message);
}
