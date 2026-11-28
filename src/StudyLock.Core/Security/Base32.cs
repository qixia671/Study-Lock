using System.Text;

namespace StudyLock.Core.Security;

/// <summary>无填充的 Base64Url，用于搭子应答码（避免 + / = 在聊天软件里被转义）。</summary>
public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool TryDecode(string? text, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var s = text.Trim().Replace("-", "+").Replace("_", "/").Replace(" ", string.Empty)
            .Replace("\r", string.Empty).Replace("\n", string.Empty).Replace("\t", string.Empty);
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
            case 1: return false;
        }

        try
        {
            data = Convert.FromBase64String(s);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>RFC 4648 Base32（无填充、大写），用于挑战码——比 Base64 更适合口头/短信传递。</summary>
public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>把手抄的挑战码规整成标准形式：去掉空格、连字符、下划线，统一大写。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToUpperInvariant(ch));
            }
        }

        return sb.ToString();
    }

    public static string Encode(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0;
        var bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 0x1F]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            sb.Append(Alphabet[(buffer << (5 - bits)) & 0x1F]);
        }

        return sb.ToString();
    }

    public static bool TryDecode(string? text, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var s = text.Trim().Replace("-", string.Empty).Replace(" ", string.Empty).ToUpperInvariant();
        var output = new List<byte>(s.Length * 5 / 8);
        int buffer = 0;
        var bits = 0;
        foreach (var c in s)
        {
            var idx = Alphabet.IndexOf(c);
            if (idx < 0)
            {
                return false;
            }

            buffer = (buffer << 5) | idx;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
            }
        }

        data = output.ToArray();
        return true;
    }
}