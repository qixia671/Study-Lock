using System.Text;
using System.Text.Json;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;

namespace StudyLock.Core.Security;

internal static class CodeText
{
    public static string Encode(string json) => Base64Url.Encode(Encoding.UTF8.GetBytes(json));

    public static string? Decode(string segment)
    {
        if (!Base64Url.TryDecode(segment, out var bytes))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(bytes);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>去掉用户从聊天软件粘过来的空白/换行，再按点号切开。</summary>
    public static string[]? Split(string? code, string prefix, int expectedParts)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var builder = new StringBuilder(code.Length);
        foreach (var ch in code)
        {
            if (!char.IsWhiteSpace(ch))
            {
                builder.Append(ch);
            }
        }

        var parts = builder.ToString().Split('.');
        if (parts.Length != expectedParts)
        {
            return null;
        }

        return parts[0].Equals(prefix, StringComparison.OrdinalIgnoreCase) ? parts : null;
    }
}

/// <summary>任务码：SLT1.&lt;payload&gt;.&lt;signature&gt;，签名覆盖 "SLT1.&lt;payload&gt;"。</summary>
public static class TaskCodec
{
    public const string Prefix = "SLT1";

    public static string Create(TaskPackage package, string privatePem)
    {
        var payload = CodeText.Encode(JsonDefaults.Serialize(package));
        var signed = $"{Prefix}.{payload}";
        return $"{signed}.{EcdsaKeys.SignPayload(privatePem, signed)}";
    }

    public static bool TryParse(string? code, out TaskEnvelope? envelope, out string? error)
    {
        envelope = null;
        error = null;

        var parts = CodeText.Split(code, Prefix, 3);
        if (parts is null)
        {
            error = "任务码格式不对：应当以 SLT1. 开头，并且包含三段。";
            return false;
        }

        var json = CodeText.Decode(parts[1]);
        if (json is null || !JsonDefaults.TryDeserialize(json, out TaskPackage? package) || package is null)
        {
            error = "任务码内容损坏，读不出任务包。";
            return false;
        }

        var problem = package.Validate();
        if (problem is not null)
        {
            error = problem;
            return false;
        }

        envelope = new TaskEnvelope(package, $"{Prefix}.{parts[1]}", parts[2]);
        return true;
    }

    public static bool Verify(TaskEnvelope envelope, string publicPem) =>
        EcdsaKeys.VerifyPayload(publicPem, envelope.SignedText, envelope.Signature);
}

public sealed record TaskEnvelope(TaskPackage Package, string SignedText, string Signature);

/// <summary>
/// 一次性解锁码：SLK1.&lt;payload&gt;.&lt;signature&gt;，签名覆盖 "SLK1.&lt;payload&gt;"。
/// 监督人提前签好一批，本人被锁时不用再"把挑战码送出去"，直接输入任意一张即可。
/// </summary>
public static class UnlockTicketCodec
{
    public const string Prefix = "SLK1";

    public static string Create(UnlockTicket ticket, string privatePem)
    {
        var payload = CodeText.Encode(JsonDefaults.Serialize(ticket));
        var signed = $"{Prefix}.{payload}";
        return $"{signed}.{EcdsaKeys.SignPayload(privatePem, signed)}";
    }

    public static bool TryParse(
        string? code,
        out UnlockTicket? ticket,
        out string signedText,
        out string signature,
        out string? error)
    {
        ticket = null;
        signedText = string.Empty;
        signature = string.Empty;
        error = null;

        var parts = CodeText.Split(code, Prefix, 3);
        if (parts is null)
        {
            error = "解锁码格式不对：应当以 SLK1. 开头，并且包含三段。";
            return false;
        }

        var json = CodeText.Decode(parts[1]);
        if (json is null || !JsonDefaults.TryDeserialize(json, out UnlockTicket? parsed) || parsed is null)
        {
            error = "解锁码内容损坏，读不出解锁票据。";
            return false;
        }

        if (parsed.Sequence <= 0 || string.IsNullOrWhiteSpace(parsed.Device))
        {
            error = "解锁码内容不完整（缺少设备或序号）。";
            return false;
        }

        ticket = parsed;
        signedText = $"{Prefix}.{parts[1]}";
        signature = parts[2];
        return true;
    }

    public static bool Verify(string signedText, string signature, string publicPem) =>
        EcdsaKeys.VerifyPayload(publicPem, signedText, signature);
}

/// <summary>
/// 解除码：SLD1.&lt;payload&gt;.&lt;signature&gt;，签名覆盖 "SLD1.&lt;payload&gt;"。
/// 由被解除者本人（监督人/发布人）签发，服务端用其已登记公钥验签。
/// </summary>
public static class KeyRevokeCodec
{
    public const string Prefix = "SLD1";

    public static string Create(KeyRevokeTicket ticket, string privatePem)
    {
        var payload = CodeText.Encode(JsonDefaults.Serialize(ticket));
        var signed = $"{Prefix}.{payload}";
        return $"{signed}.{EcdsaKeys.SignPayload(privatePem, signed)}";
    }

    public static bool TryParse(
        string? code,
        out KeyRevokeTicket? ticket,
        out string signedText,
        out string signature,
        out string? error)
    {
        ticket = null;
        signedText = string.Empty;
        signature = string.Empty;
        error = null;

        var parts = CodeText.Split(code, Prefix, 3);
        if (parts is null)
        {
            error = "解除码格式不对：应当以 SLD1. 开头，并且包含三段。";
            return false;
        }

        var json = CodeText.Decode(parts[1]);
        if (json is null || !JsonDefaults.TryDeserialize(json, out KeyRevokeTicket? parsed) || parsed is null)
        {
            error = "解除码内容损坏，读不出解除票据。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Device) || string.IsNullOrWhiteSpace(parsed.Nonce))
        {
            error = "解除码内容不完整（缺少设备或一次性标识）。";
            return false;
        }

        ticket = parsed;
        signedText = $"{Prefix}.{parts[1]}";
        signature = parts[2];
        return true;
    }

    public static bool Verify(string signedText, string signature, string publicPem) =>
        EcdsaKeys.VerifyPayload(publicPem, signedText, signature);
}

/// <summary>邀请码：SLI1.&lt;payload&gt;。不带签名，服务端只认自己保存的邀请记录。</summary>
public static class InvitationCodec
{
    public const string Prefix = "SLI1";

    public static string Create(Invitation invitation) =>
        $"{Prefix}.{CodeText.Encode(JsonDefaults.Serialize(invitation))}";

    public static bool TryParse(string? code, out Invitation? invitation, out string? error)
    {
        invitation = null;
        error = null;

        var parts = CodeText.Split(code, Prefix, 2);
        if (parts is null)
        {
            error = "邀请码格式不对：应当以 SLI1. 开头。";
            return false;
        }

        var json = CodeText.Decode(parts[1]);
        if (json is null || !JsonDefaults.TryDeserialize(json, out Invitation? parsed) || parsed is null)
        {
            error = "邀请码内容损坏。";
            return false;
        }

        invitation = parsed;
        return true;
    }

    public static string ToLink(string invitationCode) =>
        $"studylock://invite?code={Uri.EscapeDataString(invitationCode)}";
}

/// <summary>确认码：SLC1.&lt;payload&gt;.&lt;signature&gt;，由网页里新生成的私钥自签名。</summary>
public static class ConfirmationCodec
{
    public const string Prefix = "SLC1";

    public static string Create(Confirmation confirmation, string privatePem)
    {
        var payload = CodeText.Encode(JsonDefaults.Serialize(confirmation));
        var signed = $"{Prefix}.{payload}";
        return $"{signed}.{EcdsaKeys.SignPayload(privatePem, signed)}";
    }

    public static bool TryParse(
        string? code,
        out Confirmation? confirmation,
        out string? signedText,
        out string? signature,
        out string? error)
    {
        confirmation = null;
        signedText = null;
        signature = null;
        error = null;

        var parts = CodeText.Split(code, Prefix, 3);
        if (parts is null)
        {
            error = "确认码格式不对：应当以 SLC1. 开头，并且包含三段。";
            return false;
        }

        var json = CodeText.Decode(parts[1]);
        if (json is null || !JsonDefaults.TryDeserialize(json, out Confirmation? parsed) || parsed is null)
        {
            error = "确认码内容损坏。";
            return false;
        }

        if (!EcdsaKeys.LooksLikePublicKey(parsed.PublicKeyPem))
        {
            error = "确认码里没有有效的公钥。";
            return false;
        }

        confirmation = parsed;
        signedText = $"{Prefix}.{parts[1]}";
        signature = parts[2];
        return true;
    }
}

/// <summary>
/// 解锁应答码：SLU1.&lt;base64url(挑战码)&gt;.&lt;base64url(签名)&gt;。
/// 直接把监督人页面生成的结果整体粘回来，不用再分字段填。
/// </summary>
public static class UnlockResponseCodec
{
    public const string Prefix = "SLU1";

    public static string Create(string challengeCode, string privatePem)
    {
        var normalized = ChallengeCodec.Normalize(challengeCode);
        var payload = Base64Url.Encode(Encoding.UTF8.GetBytes(normalized));
        return $"{Prefix}.{payload}.{EcdsaKeys.SignPayload(privatePem, normalized)}";
    }

    public static bool TryParse(string? code, out string? challengeCode, out string? signature)
    {
        challengeCode = null;
        signature = null;

        var parts = CodeText.Split(code, Prefix, 3);
        if (parts is null)
        {
            return false;
        }

        var decoded = CodeText.Decode(parts[1]);
        if (string.IsNullOrWhiteSpace(decoded))
        {
            return false;
        }

        challengeCode = ChallengeCodec.Normalize(decoded);
        signature = parts[2];
        return true;
    }

    /// <summary>顺手兼容：用户只贴了裸签名时仍按旧方式处理。</summary>
    public static bool LooksLikeResponseCode(string? code)
    {
        var parts = CodeText.Split(code, Prefix, 3);
        return parts is not null;
    }
}

/// <summary>任务码/确认码共用的 JSON 解析小工具（给界面预览用）。</summary>
public static class ForcedModePreview
{
    public static string? TryDescribeTask(string? code)
    {
        if (!TaskCodec.TryParse(code, out var envelope, out var error) || envelope is null)
        {
            return error;
        }

        var package = envelope.Package;
        var goal = package.ToGoal().Describe();
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"签发者 {package.Issuer} · 版本 {package.Version} · {goal} · 有效期至 {package.ValidTo.ToLocalTime():yyyy-MM-dd HH:mm}");
    }
}

internal static class JsonElementExtensions
{
    public static bool IsNullOrUndefined(this JsonElement? element) =>
        element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
}

/// <summary>
/// 从"studylock://...?code=..."链接或聊天记录里，把真正的码抠出来。
/// 手抄场景下用户经常整段粘贴链接，服务端统一在这里容错。
/// </summary>
public static class ProtocolLink
{
    public const string Scheme = "studylock";

    private static readonly System.Text.RegularExpressions.Regex CodePattern = new(
        @"(?:SLT1|SLI1|SLC1|SLU1|SLK1)\.[A-Za-z0-9_\-\.]+",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>去掉空白后返回码本身；支持整段链接（自动取 code 参数并做 URL 解码）。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var raw = text.Trim();

        var marker = raw.IndexOf("code=", StringComparison.OrdinalIgnoreCase);
        if (marker >= 0)
        {
            raw = raw[(marker + 5)..];
            var end = raw.IndexOfAny(new[] { '&', '#', '\r', '\n', ' ', '\t' });
            if (end >= 0)
            {
                raw = raw[..end];
            }

            try
            {
                raw = Uri.UnescapeDataString(raw);
            }
            catch (UriFormatException)
            {
                // 保持原样，让后面的正则再试一次。
            }
        }

        var match = CodePattern.Match(raw);
        return match.Success ? match.Value : raw.Trim();
    }

    /// <summary>判断一段文本是不是 studylock:// 链接。</summary>
    public static bool IsLink(string? text) =>
        !string.IsNullOrWhiteSpace(text) &&
        text.TrimStart().StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase);

    /// <summary>取链接里的动作（invite / task / unlock），不是链接时返回 null。</summary>
    public static string? ActionOf(string? text)
    {
        if (!IsLink(text))
        {
            return null;
        }

        var rest = text!.TrimStart()[(Scheme.Length + 3)..];
        var cut = rest.IndexOfAny(new[] { '?', '/', '#' });
        return (cut >= 0 ? rest[..cut] : rest).ToLowerInvariant();
    }
}
