using System.Globalization;
using System.Text.Json.Serialization;

namespace StudyLock.Core.Models;

/// <summary>契约目标类型。</summary>
public enum ContractTarget
{
    /// <summary>掌握 N 个词且正确率不低于 X%。</summary>
    MasteryWords = 0,

    /// <summary>有效学习 N 分钟。</summary>
    StudyMinutes = 1,
}

/// <summary>
/// 一次学习契约。契约在开始后不可修改，只能被服务端结束。
/// 所有字段都是"可序列化 + 可比较"的纯数据，便于写进 SQLite 并做 HMAC 校验。
/// </summary>
public sealed record ContractSpec
{
    /// <summary>默认契约：掌握 30 词、正确率 80%、单次最长 4 小时。</summary>
    public static ContractSpec Default { get; } = new();

    public ContractTarget Target { get; init; } = ContractTarget.MasteryWords;

    /// <summary>要掌握的词数（仅 MasteryWords 有效）。</summary>
    public int TargetWords { get; init; } = 30;

    /// <summary>允许的最低正确率 0.5 ~ 1.0（仅 MasteryWords 有效）。</summary>
    public double MinAccuracy { get; init; } = 0.8;

    /// <summary>有效学习分钟数（仅 StudyMinutes 有效）。</summary>
    public int TargetMinutes { get; init; } = 45;

    /// <summary>背词测试之外还须满足的有效学习分钟数。</summary>
    public int RequiredStudyMinutes { get; init; }

    [JsonIgnore]
    public int EffectiveStudyMinutes => Target == ContractTarget.StudyMinutes ? Math.Max(TargetMinutes, RequiredStudyMinutes) : RequiredStudyMinutes;

    [JsonIgnore]
    public double StrictTestAccuracy => Math.Max(0.9, MinAccuracy);

    public int RequiredCorrectAnswers(int questionCount) =>
        (int)Math.Ceiling(questionCount * StrictTestAccuracy - 1e-9);

    public int RemainingStudySeconds(long studiedSeconds) =>
        (int)Math.Max(0, EffectiveStudyMinutes * 60L - Math.Max(0, studiedSeconds));

    /// <summary>单次契约最长时限，到点自动结束（安全阀，防止永久锁死）。</summary>
    public int MaxDurationMinutes { get; init; } = 240;

    /// <summary>本次会话内"掌握"所需的连续答对次数。</summary>
    public int MasteryStreakRequired { get; init; } = 2;

    /// <summary>正确率统计的最少答题数，样本太少时不允许判定完成。</summary>
    public int MinAnswersForAccuracy { get; init; } = 12;

    /// <summary>整个硬锁模式的总到期日；到点自动停用锁定。</summary>
    public DateTimeOffset? HardLockEndUtc { get; init; }

    public IReadOnlyList<string> Validate(DateTimeOffset now)
    {
        var errors = new List<string>();

        if (!Enum.IsDefined(Target))
        {
            errors.Add("目标类型无效。");
        }

        if (MasteryStreakRequired is < 1 or > 4)
        {
            errors.Add("连续答对次数必须在 1~4 之间。");
        }

        if (MinAnswersForAccuracy is < 5 or > 400)
        {
            errors.Add("最少答题数必须在 5~400 之间。");
        }

        if (MaxDurationMinutes is < 10 or > 720)
        {
            errors.Add("单次最长时限必须在 10~720 分钟之间。");
        }

        if (Target == ContractTarget.MasteryWords)
        {
            if (TargetWords is < 3 or > 500)
            {
                errors.Add("目标词数必须在 3~500 之间。");
            }

            if (MinAccuracy is < 0.5 or > 1.0)
            {
                errors.Add("正确率要求必须在 50%~100% 之间。");
            }
        }
        else
        {
            if (TargetMinutes is < 5 or > 480)
            {
                errors.Add("有效学习时长必须在 5~480 分钟之间。");
            }

            if (TargetMinutes > MaxDurationMinutes)
            {
                errors.Add("有效学习时长不能超过单次最长时限。");
            }
        }

        if (RequiredStudyMinutes is < 0 or > 600 || RequiredStudyMinutes > MaxDurationMinutes)
        {
            errors.Add("附加的有效学习时长必须在 0~600 分钟之间且不能超过单次最长时限。");
        }

        if (HardLockEndUtc is { } end && end <= now)
        {
            errors.Add("总到期日必须晚于当前时间。");
        }

        return errors;
    }

    /// <summary>一句话描述契约，用于界面和服务端日志。</summary>
    public string Summary()
    {
        var maxDur = DescribeDuration(MaxDurationMinutes);
        if (Target == ContractTarget.MasteryWords)
        {
            var time = RequiredStudyMinutes > 0 ? $" · 有效学习 {RequiredStudyMinutes} 分钟" : string.Empty;
            return $"背 {TargetWords} 词（测试 ≥ {StrictTestAccuracy * 100:0.#}%，答对 {RequiredCorrectAnswers(TargetWords)} / {TargetWords}）{time} · 单次最长 {maxDur}";
        }

        return $"有效学习 {EffectiveStudyMinutes} 分钟 · 单次最长 {maxDur}";
    }

    /// <summary>契约要求的短描述，用于完成条件校验的日志。</summary>
    public string ShortLabel() => Target == ContractTarget.MasteryWords
        ? $"{TargetWords} 词 / {Math.Round(MinAccuracy * 100)}%"
        : $"{EffectiveStudyMinutes} 分钟";

    private static string DescribeDuration(int minutes)
    {
        if (minutes < 60)
        {
            return $"{minutes} 分钟";
        }

        var h = minutes / 60;
        var m = minutes % 60;
        return m == 0 ? $"{h} 小时" : $"{h} 小时 {m} 分";
    }

    /// <summary>用于 HMAC 的规范字符串：字段顺序固定、数字用不变文化。</summary>
    public string Canonical()
    {
        var inv = CultureInfo.InvariantCulture;
        var canonical = string.Join('|',
            "v1",
            ((int)Target).ToString(inv),
            TargetWords.ToString(inv),
            MinAccuracy.ToString("R", inv),
            TargetMinutes.ToString(inv),
            MaxDurationMinutes.ToString(inv),
            MasteryStreakRequired.ToString(inv),
            MinAnswersForAccuracy.ToString(inv),
            HardLockEndUtc?.ToUnixTimeSeconds().ToString(inv) ?? "-");

        return RequiredStudyMinutes == 0 ? canonical : $"{canonical}|{RequiredStudyMinutes.ToString(inv)}";
    }
}