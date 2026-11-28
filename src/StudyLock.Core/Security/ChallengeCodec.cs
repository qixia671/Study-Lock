using System.Globalization;
using System.Text;

namespace StudyLock.Core.Security;

/// <summary>挑战码的结构化表示。</summary>
public sealed record ChallengeParts(string SessionShort, string NonceBase32, long IssuedUnix)
{
    public DateTimeOffset IssuedUtc => DateTimeOffset.FromUnixTimeSeconds(IssuedUnix);
}

/// <summary>
/// 紧急出口挑战码的编解码。
/// 形如 <c>SL1.1A2B3C4D.JBSWY3DPEBLW64TMMQ======.1732512345</c>（无填充）。
/// 挑战码由服务端签发，一次性、默认 10 分钟过期（<c>GuardOptions.EmergencyChallengeMinutes</c>）；
/// 搭子对它做 ECDSA 签名得到应答码。
/// </summary>
public static class ChallengeCodec
{
    public const string Prefix = "SL1";

    public static string Create(Guid sessionId, byte[] nonce, DateTimeOffset issuedUtc)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        var inv = CultureInfo.InvariantCulture;
        return string.Join('.',
            Prefix,
            SessionShort(sessionId),
            Base32.Encode(nonce),
            issuedUtc.ToUnixTimeSeconds().ToString(inv));
    }

    public static string SessionShort(Guid id) => id.ToString("N")[..8].ToUpperInvariant();

    /// <summary>去掉空格、换行、连字符，并统一大写。用户从聊天软件粘贴时常带这些。</summary>
    public static string Normalize(string? challenge)
    {
        if (string.IsNullOrWhiteSpace(challenge))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(challenge.Length);
        foreach (var c in challenge)
        {
            if (char.IsWhiteSpace(c) || c is '-' or '—' or '–' or '\u3000' or '\u00A0' or '|')
            {
                continue;
            }

            sb.Append(char.ToUpperInvariant(c));
        }

        return sb.ToString();
    }

    public static bool TryParse(string? challenge, out ChallengeParts parts)
    {
        parts = new ChallengeParts(string.Empty, string.Empty, 0);
        var normalized = Normalize(challenge);
        var segments = normalized.Split('.');
        if (segments.Length != 4)
        {
            return false;
        }

        if (!string.Equals(segments[0], Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (segments[1].Length != 8)
        {
            return false;
        }

        if (!Base32.TryDecode(segments[2], out var nonce) || nonce.Length < 8)
        {
            return false;
        }

        if (!long.TryParse(segments[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var issued))
        {
            return false;
        }

        parts = new ChallengeParts(segments[1], segments[2], issued);
        return true;
    }

    /// <summary>按每 4 个字符分组，便于抄写或口述。</summary>
    public static string FormatForReading(string challenge, int group = 4)
    {
        var normalized = Normalize(challenge);
        if (normalized.Length == 0 || group <= 0)
        {
            return normalized;
        }

        var sb = new StringBuilder(normalized.Length + normalized.Length / group + 4);
        var count = 0;
        foreach (var c in normalized)
        {
            if (c == '.')
            {
                // 点号两侧留空，读的时候有停顿。
                sb.Append(" . ");
                count = 0;
                continue;
            }

            if (count > 0 && count % group == 0)
            {
                sb.Append(' ');
            }

            sb.Append(c);
            count++;
        }

        return sb.ToString();
    }
}