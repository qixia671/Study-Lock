using System.Security.Cryptography;
using StudyLock.Core.Config;
using StudyLock.Core.Security;

namespace StudyLock.Engine.Security;

/// <summary>HMAC 密钥的存取。生产环境用 DPAPI（LocalMachine）保护，单独拿走数据库文件也伪造不了状态。</summary>
public interface ISecretStore
{
    byte[] GetOrCreateHmacKey();
}

public sealed class DpapiHmacKeyStore : ISecretStore
{
    private static readonly byte[] Entropy = "StudyLock.Guard.v1"u8.ToArray();

    private readonly AppPaths _paths;

    private readonly object _gate = new();

    private byte[]? _cached;

    public DpapiHmacKeyStore(AppPaths paths)
    {
        _paths = paths;
    }

    public byte[] GetOrCreateHmacKey()
    {
        lock (_gate)
        {
            if (_cached is not null)
            {
                return _cached;
            }

            var file = _paths.HmacKeyFile;
            if (File.Exists(file))
            {
                var raw = File.ReadAllBytes(file);
                try
                {
                    var key = Unprotect(raw);
                    if (key.Length == HmacSigner.KeyLength)
                    {
                        _cached = key;
                        return key;
                    }

                    throw new InvalidDataException("密钥长度不对，可能被替换。");
                }
                catch (CryptographicException)
                {
                    throw new InvalidDataException("密钥文件无法解密（可能来自另一台机器或被改动）。");
                }
            }

            var fresh = HmacSigner.NewKey();
            File.WriteAllBytes(file, Protect(fresh));
            _cached = fresh;
            return fresh;
        }
    }

    private static byte[] Protect(byte[] key)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Protect(key, Entropy, DataProtectionScope.LocalMachine);
        }

        // 非 Windows（仅开发/测试）退化为原样保存，并在日志里提示。
        return key;
    }

    private static byte[] Unprotect(byte[] blob)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.LocalMachine);
        }

        return blob;
    }
}

/// <summary>测试用：把密钥直接写在文件里，不做 DPAPI 保护。</summary>
public sealed class PlainFileSecretStore : ISecretStore
{
    private readonly string _path;

    private byte[]? _cached;

    public PlainFileSecretStore(string path)
    {
        _path = path;
    }

    public byte[] GetOrCreateHmacKey()
    {
        if (_cached is not null)
        {
            return _cached;
        }

        if (File.Exists(_path))
        {
            var raw = File.ReadAllBytes(_path);
            if (raw.Length != HmacSigner.KeyLength)
            {
                throw new InvalidDataException("测试密钥长度不对。");
            }

            _cached = raw;
            return raw;
        }

        var key = HmacSigner.NewKey();
        File.WriteAllBytes(_path, key);
        _cached = key;
        return key;
    }
}