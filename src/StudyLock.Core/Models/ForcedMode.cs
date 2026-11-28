using System.Globalization;

namespace StudyLock.Core.Models;

/// <summary>监督人可以发布任务、签名解锁；发布者只能发布任务，不能解锁（v4 方案）。</summary>
public enum KeyRole
{
    Supervisor = 0,
    Publisher = 1,
}

public static class KeyRoleText
{
    public static string Describe(KeyRole role) => role == KeyRole.Supervisor ? "监督人" : "发布者";

    public static bool TryParse(string? text, out KeyRole role)
    {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "supervisor":
            case "监督人":
            case "监督者":
                role = KeyRole.Supervisor;
                return true;
            case "publisher":
            case "发布者":
                role = KeyRole.Publisher;
                return true;
            default:
                role = KeyRole.Supervisor;
                return false;
        }
    }
}

/// <summary>已经登记到本机的公钥。私钥永远不进服务。</summary>
public sealed class RegisteredKey
{
    public string Fingerprint { get; set; } = string.Empty;

    public string PublicKeyPem { get; set; } = string.Empty;

    public KeyRole Role { get; set; } = KeyRole.Supervisor;

    public string Name { get; set; } = string.Empty;

    public DateTimeOffset RegisteredUtc { get; set; }

    public string RoleText => KeyRoleText.Describe(Role);

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Fingerprint : $"{Name}（{Fingerprint}）";
}

/// <summary>每日目标。任务包与本人自设目标都折算成它，然后按"取最严"合并。</summary>
public sealed class GoalSpec
{
    public int Words { get; set; }

    public double Accuracy { get; set; }

    public int Minutes { get; set; }

    public string? DeckId { get; set; }

    public bool IsEmpty => Words <= 0 && Minutes <= 0 && Accuracy <= 0 && string.IsNullOrEmpty(DeckId);

    public string Describe()
    {
        var parts = new List<string>();
        if (Words > 0)
        {
            parts.Add(Accuracy > 0 ? $"{Words} 词 / {Accuracy * 100:0.#}%" : $"{Words} 词");
        }

        if (Minutes > 0)
        {
            parts.Add($"有效学习 {Minutes} 分钟");
        }

        if (!string.IsNullOrEmpty(DeckId))
        {
            parts.Add($"词库 {DeckId}");
        }

        return parts.Count == 0 ? "未设置" : string.Join("；", parts);
    }

    public string Canonical() =>
        string.Create(CultureInfo.InvariantCulture, $"goal1|{Words}|{Accuracy:0.########}|{Minutes}|{DeckId ?? "-"}");
}

public static class GoalMath
{
    /// <summary>取最严：词数、正确率、分钟数都取最大值；词库取最严目标带过来的那个。</summary>
    public static GoalSpec Merge(params GoalSpec?[] goals)
    {
        var merged = new GoalSpec();
        var bestWords = -1;
        foreach (var goal in goals)
        {
            if (goal is null)
            {
                continue;
            }

            if (goal.Words > merged.Words)
            {
                merged.Words = goal.Words;
            }

            if (goal.Accuracy > merged.Accuracy)
            {
                merged.Accuracy = goal.Accuracy;
            }

            if (goal.Minutes > merged.Minutes)
            {
                merged.Minutes = goal.Minutes;
            }

            if (!string.IsNullOrWhiteSpace(goal.DeckId) && goal.Words > bestWords)
            {
                bestWords = goal.Words;
                merged.DeckId = goal.DeckId;
            }
        }

        return merged;
    }

    public static GoalSpec FromContract(ContractSpec contract) => new()
    {
        Words = contract.Target == ContractTarget.MasteryWords ? contract.TargetWords : 0,
        Accuracy = contract.Target == ContractTarget.MasteryWords ? contract.StrictTestAccuracy : 0,
        Minutes = contract.EffectiveStudyMinutes,
    };
}

/// <summary>
/// 发布者/监督人签名的任务包。码的形式是 <c>SLT1.&lt;base64url(JSON)&gt;.&lt;base64url(sig)&gt;</c>，
/// 签名覆盖 <c>SLT1.&lt;base64url(JSON)&gt;</c> 这段 ASCII 文本，因此与 JSON 序列化细节无关。
/// </summary>
public sealed class TaskPackage
{
    /// <summary>签发者公钥指纹（必须已在本机登记）。</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>现在固定为 local，预留给以后跨设备/跨人分享。</summary>
    public string Audience { get; set; } = "local";

    /// <summary>本机设备标识：发到别的设备的任务码在这里对不上。</summary>
    public string Device { get; set; } = string.Empty;

    /// <summary>同一个签发者的版本号，必须递增；旧码不能回放覆盖新码。</summary>
    public int Version { get; set; } = 1;

    public DateTimeOffset ValidFrom { get; set; }

    public DateTimeOffset ValidTo { get; set; }

    public int Words { get; set; }

    public double Accuracy { get; set; }

    public int Minutes { get; set; }

    public string? DeckId { get; set; }

    /// <summary>监督人可选：把强制模式的总到期日提前（提前结束必须签名）。</summary>
    public DateTimeOffset? HardEndUtc { get; set; }

    public string? Note { get; set; }

    public DateTimeOffset IssuedUtc { get; set; }

    public GoalSpec ToGoal() => new()
    {
        Words = Words,
        Accuracy = Accuracy,
        Minutes = Minutes,
        DeckId = DeckId,
    };

    /// <summary>返回 null 表示通过，否则是给人看的中文错误。</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Issuer))
        {
            return "任务包缺少签发者指纹。";
        }

        if (string.IsNullOrWhiteSpace(Device))
        {
            return "任务包缺少设备标识。";
        }

        if (Version < 1)
        {
            return "任务包版本号必须大于 0。";
        }

        if (ValidTo <= ValidFrom)
        {
            return "任务包的有效期不正确：结束时间必须晚于开始时间。";
        }

        if (Words is < 0 or > 500)
        {
            return "任务包的每日词数应在 0~500 之间。";
        }

        if (Accuracy is < 0 or > 1)
        {
            return "任务包的正确率应在 0~100% 之间。";
        }

        if (Minutes is < 0 or > 600)
        {
            return "任务包的有效学习分钟数应在 0~600 之间。";
        }

        if (Words <= 0 && Minutes <= 0 && string.IsNullOrEmpty(DeckId))
        {
            return "任务包没有给出任何目标（词数、分钟、词库都为空）。";
        }

        return null;
    }

    public string Canonical() => string.Create(
        CultureInfo.InvariantCulture,
        $"task1|{Issuer}|{Audience}|{Device}|{Version}|{ValidFrom.ToUnixTimeSeconds()}|{ValidTo.ToUnixTimeSeconds()}|{Words}|{Accuracy:0.########}|{Minutes}|{DeckId ?? "-"}|{HardEndUtc?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) ?? "-"}|{IssuedUtc.ToUnixTimeSeconds()}");
}

/// <summary>本机生成、交给监督人打开网页的邀请。码本身不签名，服务端只认自己保存的那条记录。</summary>
public sealed class Invitation
{
    public string InviteId { get; set; } = string.Empty;

    public string Device { get; set; } = string.Empty;

    public KeyRole Role { get; set; } = KeyRole.Supervisor;

    public string Name { get; set; } = string.Empty;

    public string Nonce { get; set; } = string.Empty;

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset ExpiresUtc { get; set; }

    public string Canonical() =>
        string.Create(CultureInfo.InvariantCulture, $"invite1|{InviteId}|{Device}|{(int)Role}|{Name}|{Nonce}|{ExpiresUtc.ToUnixTimeSeconds()}");
}

/// <summary>网页生成密钥对后回填的确认码内容：带公钥和邀请信息的自签名。</summary>
public sealed class Confirmation
{
    public string InviteId { get; set; } = string.Empty;

    public string Device { get; set; } = string.Empty;

    public string Nonce { get; set; } = string.Empty;

    public KeyRole Role { get; set; } = KeyRole.Supervisor;

    public string Name { get; set; } = string.Empty;

    public string PublicKeyPem { get; set; } = string.Empty;

    public DateTimeOffset IssuedUtc { get; set; }

    public string Canonical() => string.Create(
        CultureInfo.InvariantCulture,
        $"confirm1|{InviteId}|{Device}|{Nonce}|{(int)Role}|{Name}|{IssuedUtc.ToUnixTimeSeconds()}");
}

/// <summary>
/// 一次性解锁码的内容：由监督人提前用私钥签好，绑定本机设备与序号。
/// 面向"被锁的人没法把挑战码发出去"的场景——监督人可以在方便的时候
/// 一次生成若干张，本人拿到任意一张就能解锁，每张只能用一次。
/// </summary>
public sealed class UnlockTicket
{
    /// <summary>签发者（已登记监督人的指纹），方便服务端快速定位公钥。</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>绑定的设备标识，发到别的机器上无效。</summary>
    public string Device { get; set; } = string.Empty;

    /// <summary>同一签发者内唯一的序号，用过的序号会被记下来，不能再用。</summary>
    public int Sequence { get; set; }

    public DateTimeOffset IssuedUtc { get; set; }

    /// <summary>可选的有效期；为空表示长期有效（直到被用掉）。</summary>
    public DateTimeOffset? ValidUntilUtc { get; set; }

    public string? Note { get; set; }

    public IReadOnlyList<string> Validate(DateTimeOffset now)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Device))
        {
            errors.Add("解锁码没有绑定设备。");
        }

        if (Sequence <= 0)
        {
            errors.Add("解锁码序号必须大于 0。");
        }

        if (ValidUntilUtc is { } until && until <= now)
        {
            errors.Add("这张解锁码已经过期。");
        }

        return errors;
    }

    public string Describe() => string.Create(
        CultureInfo.InvariantCulture,
        $"#{Sequence} · {(ValidUntilUtc is { } until ? "有效期至 " + until.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "长期有效")}{(string.IsNullOrWhiteSpace(Note) ? string.Empty : " · " + Note)}");
}

/// <summary>
/// 解除码的内容：由被解除的那位（监督人或发布人）用自己的私钥签发，
/// 声明"我同意解除我在本机上的身份"。服务端只认已登记公钥的签名，
/// 因此别人（包括本人）伪造不了。
/// </summary>
public sealed class KeyRevokeTicket
{
    /// <summary>签发者指纹（已登记公钥的指纹），服务端据此找公钥验签。</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>绑定的设备标识，发到别的机器上无效。</summary>
    public string Device { get; set; } = string.Empty;

    public KeyRole Role { get; set; } = KeyRole.Supervisor;

    /// <summary>一次性随机串，防止同一张解除码被重复使用。</summary>
    public string Nonce { get; set; } = string.Empty;

    public DateTimeOffset IssuedUtc { get; set; }

    /// <summary>可选的有效期；为空表示长期有效（直到被用掉）。</summary>
    public DateTimeOffset? ValidUntilUtc { get; set; }

    public string? Note { get; set; }

    public IReadOnlyList<string> Validate(DateTimeOffset now)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Device))
        {
            errors.Add("解除码没有绑定设备。");
        }

        if (!Enum.IsDefined(Role))
        {
            errors.Add("解除码里的身份不对。");
        }

        if (string.IsNullOrWhiteSpace(Nonce))
        {
            errors.Add("解除码缺少一次性标识。");
        }

        if (ValidUntilUtc is { } until && until <= now)
        {
            errors.Add("这张解除码已经过期。");
        }

        return errors;
    }

    public string Describe() => string.Create(
        CultureInfo.InvariantCulture,
        $"解除 {KeyRoleText.Describe(Role)} · {(ValidUntilUtc is { } until ? "有效期至 " + until.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "长期有效")}{(string.IsNullOrWhiteSpace(Note) ? string.Empty : " · " + Note)}");
}