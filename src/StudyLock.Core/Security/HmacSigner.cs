using System.Security.Cryptography;
using System.Text;

namespace StudyLock.Core.Security;

/// <summary>
/// 会话状态 HMAC 签名。密钥保存在只有 SYSTEM/管理员可读的文件里（DPAPI 保护），
/// 标准用户既改不了状态也造不出新签名。
/// </summary>
public sealed class HmacSigner
{
    /// <summary>密钥长度（字节）。DPAPI 存储层据此判断文件是否完整。</summary>
    public const int KeyLength = 32;

    private readonly byte[] _key;

    public HmacSigner(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < 16)
        {
            throw new ArgumentException("HMAC 密钥至少需要 16 字节。", nameof(key));
        }

        _key = key.ToArray();
    }

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    public string Sign(string canonical)
    {
        ArgumentNullException.ThrowIfNull(canonical);
        var mac = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(mac);
    }

    public bool Verify(string canonical, string? expectedMac)
    {
        if (string.IsNullOrWhiteSpace(expectedMac))
        {
            return false;
        }

        byte[] expected;
        try
        {
            expected = Convert.FromHexString(expectedMac.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var actual = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(canonical ?? string.Empty));
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>从文件读取密钥；文件不存在时生成并写入（仅限首次初始化）。</summary>
    public static HmacSigner LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 16)
            {
                return new HmacSigner(bytes);
            }

            // 文件存在但内容无效：保守处理，视为被破坏，重新生成会掩盖问题，因此抛错。
            throw new InvalidDataException($"HMAC 密钥文件无效：{path}");
        }

        var key = NewKey();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(path, key);
        return new HmacSigner(key);
    }
}