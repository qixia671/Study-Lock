using System.Security.Cryptography;
using System.Text;

namespace StudyLock.Core.Security;

/// <summary>
/// 紧急出口用的 ECDSA（P-256 / SHA-256）密钥工具。
/// 私钥只在搭子手里（StudyLock.Signer），服务端只保存公钥：
/// 即使有人把整台机器的数据读走，也伪造不出有效应答码。
/// </summary>
public static class EcdsaKeys
{
    public const string PublicKeyFileName = "buddy-public.pem";

    public const string PrivateKeyFileName = "buddy-private.pem";

    public static (string PrivatePem, string PublicPem) GenerateP256()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (ec.ExportPkcs8PrivateKeyPem(), ec.ExportSubjectPublicKeyInfoPem());
    }

    public static bool LooksLikePublicKey(string? pem)
        => !string.IsNullOrWhiteSpace(pem) &&
           pem.Contains("BEGIN PUBLIC KEY", StringComparison.OrdinalIgnoreCase);

    public static bool LooksLikePrivateKey(string? pem)
        => !string.IsNullOrWhiteSpace(pem) &&
           pem.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase);

    public static ECDsa ImportPublic(string pem)
    {
        var ec = ECDsa.Create();
        try
        {
            ec.ImportFromPem(Normalize(pem));
            return ec;
        }
        catch
        {
            ec.Dispose();
            throw;
        }
    }

    public static ECDsa ImportPrivate(string pem)
    {
        var ec = ECDsa.Create();
        try
        {
            ec.ImportFromPem(Normalize(pem));
            return ec;
        }
        catch
        {
            ec.Dispose();
            throw;
        }
    }

    /// <summary>用私钥对挑战码签名，返回可直接输入界面的应答码。</summary>
    public static string SignPayload(string privatePem, string payload)
    {
        using var ec = ImportPrivate(privatePem);
        var signature = ec.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256);
        return Base64Url.Encode(signature);
    }

    /// <summary>用公钥校验应答码。任何解析异常都当作校验失败。</summary>
    public static bool VerifyPayload(string publicPem, string payload, string? signature)
    {
        if (string.IsNullOrWhiteSpace(publicPem) || !Base64Url.TryDecode(signature, out var sig) || sig.Length < 8)
        {
            return false;
        }

        try
        {
            using var ec = ImportPublic(publicPem);
            var data = Encoding.UTF8.GetBytes(payload);

            // .NET 自己签出来的是 DER；浏览器 WebCrypto 签出来的是裸 r||s（P1363，64 字节）。
            // 两种都接受，网页里就不必手写 ASN.1 转换了。
            if (ec.VerifyData(data, sig, HashAlgorithmName.SHA256))
            {
                return true;
            }

            return sig.Length == 64 && ec.VerifyData(data, RawSignatureToDer(sig), HashAlgorithmName.SHA256);
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>P1363（r||s，各 32 字节）转 DER 的 SEQUENCE{INTEGER r, INTEGER s}。</summary>
    internal static byte[] RawSignatureToDer(byte[] raw)
    {
        static byte[] ToInteger(ReadOnlySpan<byte> value)
        {
            var start = 0;
            while (start < value.Length - 1 && value[start] == 0)
            {
                start++;
            }

            var trimmed = value[start..];
            var needsPad = (trimmed[0] & 0x80) != 0;
            var body = new byte[trimmed.Length + (needsPad ? 1 : 0)];
            if (needsPad)
            {
                trimmed.CopyTo(body.AsSpan(1));
            }
            else
            {
                trimmed.CopyTo(body);
            }

            var result = new byte[body.Length + 2];
            result[0] = 0x02;
            result[1] = (byte)body.Length;
            body.CopyTo(result, 2);
            return result;
        }

        var r = ToInteger(raw.AsSpan(0, 32));
        var s = ToInteger(raw.AsSpan(32, 32));
        var der = new byte[r.Length + s.Length + 2];
        der[0] = 0x30;
        der[1] = (byte)(r.Length + s.Length);
        r.CopyTo(der, 2);
        s.CopyTo(der, 2 + r.Length);
        return der;
    }

    /// <summary>把用户从聊天软件粘过来的 PEM 规整一下（去掉多余空白、全角空格）。</summary>
    public static string Normalize(string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem))
        {
            return string.Empty;
        }

        return pem.Replace("\u3000", " ").Replace("\r\n", "\n").Replace("\r", "\n").Trim() + "\n";
    }

    /// <summary>公钥指纹（SHA-256 前 16 位十六进制），用于界面上核对"这把是不是搭子那把"。</summary>
    public static string Fingerprint(string publicPem)
    {
        try
        {
            using var ec = ImportPublic(publicPem);
            var hash = SHA256.HashData(ec.ExportSubjectPublicKeyInfo());
            return Convert.ToHexString(hash)[..16];
        }
        catch
        {
            return "INVALID";
        }
    }
}