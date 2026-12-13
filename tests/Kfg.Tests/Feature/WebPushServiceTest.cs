using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kfg.Core.Data;
using Kfg.Core.Notify;
using Kfg.Tests.Support;

namespace Kfg.Tests.Feature;

/// <summary>
/// Web Push (VAPID, RFC 8291): key generation, JWT, encryption (port of tests/Feature/WebPushServiceTest.php).
/// The PHP helpers rawEcPubToPem / ecCoordToBin / derToRawSignature have no C# counterpart (.NET imports raw
/// points and signs in IEEE P1363 directly), so those cases check the same properties with .NET crypto.
/// </summary>
public partial class WebPushServiceTest(PostgresFixture fixture) : DbTestBase(fixture)
{
    private static ECDsa PublicFromRaw(byte[] raw) => ECDsa.Create(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = raw[1..33], Y = raw[33..65] },
    });

    /// <summary>r||s (64 bytes) to DER, as the PHP test's $toDer closure.</summary>
    private static byte[] RawToDer(byte[] raw)
    {
        static byte[] Int(byte[] v)
        {
            var i = 0;
            while (i < v.Length - 1 && v[i] == 0)
            {
                i++;
            }

            v = v[i..];
            if (v[0] >= 0x80)
            {
                v = [0x00, .. v];
            }

            return [0x02, (byte)v.Length, .. v];
        }

        var body = Pb.Cat(Int(raw[..32]), Int(raw[32..]));
        return [0x30, (byte)body.Length, .. body];
    }

    [Fact]
    public void Vapid_key_generation()
    {
        var (pub, privatePem) = WebPushService.GenerateKeys();

        Assert.Matches("^-----BEGIN (EC )?PRIVATE KEY-----", privatePem);

        // the public key is a 65-byte raw point, base64url encoded
        var raw = WebPushService.B64UrlDecode(pub);
        Assert.Equal(65, raw.Length);
        Assert.Equal(0x04, raw[0]);

        // the private key really signs (the pair is valid)
        using var priv = ECDsa.Create();
        priv.ImportFromPem(privatePem);
        var data = Encoding.UTF8.GetBytes("adat");
        var sig = priv.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        using var verifier = PublicFromRaw(raw);
        Assert.True(verifier.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    }

    [Fact]
    public void Raw_ec_pub_roundtrip()
    {
        // adapted: the raw public point round-trips through SubjectPublicKeyInfo PEM and matches the private key
        var (pub, privatePem) = WebPushService.GenerateKeys();
        var raw = WebPushService.B64UrlDecode(pub);

        using var fromRaw = PublicFromRaw(raw);
        using var again = ECDsa.Create();
        again.ImportFromPem(fromRaw.ExportSubjectPublicKeyInfoPem());
        var q = again.ExportParameters(false).Q;
        Assert.Equal(raw, Pb.Cat([0x04], q.X!, q.Y!));

        using var priv = ECDsa.Create();
        priv.ImportFromPem(privatePem);
        var pq = priv.ExportParameters(false).Q;
        Assert.Equal(raw, Pb.Cat([0x04], pq.X!, pq.Y!));
    }

    [Fact]
    public void Der_signature_to_raw()
    {
        // adapted: an IEEE P1363 (r||s) signature converted to DER as the PHP test does verifies with the public key
        var (pub, privatePem) = WebPushService.GenerateKeys();
        using var priv = ECDsa.Create();
        priv.ImportFromPem(privatePem);
        var data = Encoding.UTF8.GetBytes("hello");

        var raw = priv.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.Equal(64, raw.Length);

        using var verifier = PublicFromRaw(WebPushService.B64UrlDecode(pub));
        Assert.True(verifier.VerifyData(data, RawToDer(raw), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    }

    [Fact]
    public void Vapid_authorization_jwt_structure()
    {
        var (pub, privatePem) = WebPushService.GenerateKeys();
        var config = Get<KfgConfig>();
        config.Set("VAPID_PUBLIC_KEY", pub);
        config.Set("VAPID_PRIVATE_KEY", privatePem, secret: true);
        config.Set("VAPID_SUBJECT", "mailto:test@example.com");

        var service = Get<WebPushService>();
        Assert.True(service.IsConfigured());

        var auth = service.BuildAuthorization("https://push.example.com/send/xyz");
        Assert.StartsWith("vapid t=", auth, StringComparison.Ordinal);
        Assert.Contains(", k=" + pub, auth, StringComparison.Ordinal);

        var jwt = auth["vapid t=".Length..auth.IndexOf(", k=", StringComparison.Ordinal)];
        var parts = jwt.Split('.');
        using var header = JsonDocument.Parse(WebPushService.B64UrlDecode(parts[0]));
        using var payload = JsonDocument.Parse(WebPushService.B64UrlDecode(parts[1]));
        Assert.Equal("ES256", header.RootElement.GetProperty("alg").GetString());
        Assert.Equal("https://push.example.com", payload.RootElement.GetProperty("aud").GetString());
        Assert.Equal("mailto:test@example.com", payload.RootElement.GetProperty("sub").GetString());
        Assert.True(payload.RootElement.GetProperty("exp").GetInt64() > Now.ToUnixTimeSeconds());

        // the signature is raw ES256 (r||s), verifiable with the public key
        var sigRaw = WebPushService.B64UrlDecode(parts[2]);
        Assert.Equal(64, sigRaw.Length);
        using var verifier = PublicFromRaw(WebPushService.B64UrlDecode(pub));
        Assert.True(verifier.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), RawToDer(sigRaw), HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence));
    }

    [GeneratedRegex("dh=([^;]+)")]
    private static partial Regex DhRegex();

    [Fact]
    public void Payload_encryption_produces_decryptable_body()
    {
        // the subscription keys: we generate a "browser" key pair
        using var client = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var cq = client.ExportParameters(false).Q;
        var clientRawPub = Pb.Cat([0x04], cq.X!, cq.Y!);
        var authSecret = RandomNumberGenerator.GetBytes(16);

        var sub = new PushSubscription("https://push.example.com/x", WebPushService.B64Url(clientRawPub), WebPushService.B64Url(authSecret));

        var (body, encryption, cryptoKey) = Get<WebPushService>().Encrypt(sub, Encoding.UTF8.GetBytes("teszt uzenet"));

        Assert.StartsWith("salt=", encryption, StringComparison.Ordinal);
        Assert.Contains("dh=", cryptoKey, StringComparison.Ordinal);

        // decryption with the roles reversed: Crypto-Key dh is the ephemeral SERVER public key;
        // the browser derives the shared secret with its OWN private key
        var ephRawPub = WebPushService.B64UrlDecode(DhRegex().Match(cryptoKey).Groups[1].Value);
        var salt = WebPushService.B64UrlDecode(encryption[5..]);

        using var eph = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = ephRawPub[1..33], Y = ephRawPub[33..65] },
        });
        var shared = client.DeriveRawSecretAgreement(eph.PublicKey);
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, authSecret,
            Pb.Cat(Encoding.ASCII.GetBytes("WebPush: info\0"), clientRawPub, ephRawPub));
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, Encoding.ASCII.GetBytes("Content-Encoding: aesgcm\0"));
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

        var tag = body[^16..];
        var cipher = body[..^16];
        var plain = new byte[cipher.Length];
        using (var aes = new AesGcm(cek, 16))
        {
            aes.Decrypt(nonce, cipher, tag, plain);
        }

        // aesgcm record: 2-byte padding length (0) + plaintext
        Assert.Equal(Pb.Cat([0x00, 0x00], Encoding.UTF8.GetBytes("teszt uzenet")), plain);
    }

    [Fact]
    public void Origin_of()
    {
        Assert.Equal("https://push.example.com", WebPushService.OriginOf("https://push.example.com/send/abc"));
        Assert.Equal("https://example.com:8443", WebPushService.OriginOf("https://example.com:8443/x"));
    }
}
