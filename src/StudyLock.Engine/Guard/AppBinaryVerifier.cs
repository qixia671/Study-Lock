using System.Security.Cryptography;
using System.Text;

namespace StudyLock.Engine.Guard;

/// <summary>
/// 学习界面二进制的哈希清单校验。
///
/// 发布/安装脚本在 <c>StudyLock.App.exe</c> 旁边生成 <c>StudyLock.App.exe.sha256</c>，
/// 每行一条 <c>小写HEX  文件名</c>（兼容老格式：只有一行裸 HEX，表示 exe 自己）。
/// 服务在看门狗拉起界面前逐条核对；任一文件缺失或哈希不符就拒绝拉起，
/// 并让引擎记一次 <c>AppBinaryMismatch</c> 违约。
///
/// 为什么要连 dll 一起校验：WPF 程序真正的代码在 <c>StudyLock.App.dll</c>，
/// 只校验 exe 时替换 dll 就能绕过。
/// </summary>
public static class AppBinaryVerifier
{
    /// <summary>清单文件名：exe 路径 + ".sha256"。</summary>
    public static string ManifestPath(string executablePath) => executablePath + ".sha256";

    /// <summary>
    /// 校验清单里的每个文件。没有清单视为未启用校验（便携版），返回 true。
    /// 失败时 <paramref name="error"/> 一定包含"哈希"二字，供引擎识别并记违约。
    /// </summary>
    public static bool Verify(string executablePath, out string? error)
    {
        error = null;
        var manifest = ManifestPath(executablePath);
        if (!File.Exists(manifest))
        {
            return true;
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(manifest, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "读取界面哈希清单失败：" + ex.Message;
            return false;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(executablePath)) ?? ".";
        var verified = 0;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (!TryParseLine(line, out var expected, out var fileName))
            {
                error = "学习界面哈希清单格式不正确，拒绝拉起：" + manifest;
                return false;
            }

            // 老格式的裸哈希表示 exe 自己。
            var name = string.IsNullOrEmpty(fileName) ? Path.GetFileName(executablePath) : fileName;
            var target = Path.Combine(directory, name);
            if (!File.Exists(target))
            {
                error = $"界面哈希校验失败：清单里的 {name} 不存在，拒绝拉起。";
                return false;
            }

            string actual;
            try
            {
                using var stream = File.OpenRead(target);
                actual = Convert.ToHexString(SHA256.HashData(stream));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = "校验界面哈希失败：" + ex.Message;
                return false;
            }

            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                error = $"学习界面二进制哈希与清单不一致，拒绝拉起（{name}）。"
                        + $"期望 {Short(expected)}，实际 {Short(actual)}。";
                return false;
            }

            verified++;
        }

        if (verified == 0)
        {
            // 空清单等于没配，不阻塞（安装脚本正常会写至少一条）。
            return true;
        }

        return true;
    }

    /// <summary>按 sha256sum 的格式生成清单行；<paramref name="hash"/> 会转小写。</summary>
    public static string FormatLine(string hashHex, string fileName)
        => hashHex.ToLowerInvariant() + "  " + fileName;

    private static bool TryParseLine(string line, out string expected, out string fileName)
    {
        expected = string.Empty;
        fileName = string.Empty;

        var separator = line.IndexOfAny([' ', '\t']);
        if (separator < 0)
        {
            // 老格式：单行裸哈希，表示 exe 自己。
            if (!IsHex64(line))
            {
                return false;
            }

            expected = line;
            fileName = string.Empty;
            return true;
        }

        var hash = line[..separator].Trim();
        var name = line[(separator + 1)..].Trim();
        if (name.StartsWith('*'))
        {
            name = name[1..].Trim();
        }

        if (!IsHex64(hash) || name.Length == 0)
        {
            return false;
        }

        expected = hash;
        fileName = name;
        return true;
    }

    private static bool IsHex64(string value)
        => value.Length == 64 && value.All(Uri.IsHexDigit);

    private static string Short(string hash)
        => hash.Length <= 16 ? hash : hash[..16] + "…";

    /// <summary>便于测试：对文件算小写 HEX。</summary>
    public static string ComputeHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>写成清单文本（每行一条）。</summary>
    public static string BuildManifest(IEnumerable<(string Hash, string FileName)> entries)
    {
        var builder = new StringBuilder();
        foreach (var (hash, name) in entries)
        {
            builder.AppendLine(FormatLine(hash, name));
        }

        return builder.ToString();
    }
}