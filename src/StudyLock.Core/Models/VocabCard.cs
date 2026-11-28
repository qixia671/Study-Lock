namespace StudyLock.Core.Models;

/// <summary>一张词卡。词库内容由使用者提供，软件只负责导入、校验和调度。</summary>
public sealed class VocabCard
{
    /// <summary>稳定主键（小写单词），同一词库内唯一。</summary>
    public string Id { get; set; } = string.Empty;

    public string Word { get; set; } = string.Empty;

    public string Phonetic { get; set; } = string.Empty;

    public string Meaning { get; set; } = string.Empty;

    public string ExampleEn { get; set; } = string.Empty;

    public string ExampleZh { get; set; } = string.Empty;

    /// <summary>等级标签，如 CET6、CET4、IELTS。</summary>
    public string Level { get; set; } = "CET6";

    public List<string> Tags { get; set; } = new();

    public static string MakeId(string word) => word.Trim().ToLowerInvariant();
}

/// <summary>单张卡片的间隔重复状态（简化 SM-2）。</summary>
public sealed class SrsState
{
    public string CardId { get; set; } = string.Empty;

    public double EasinessFactor { get; set; } = 2.5;

    public int IntervalDays { get; set; }

    public int Repetitions { get; set; }

    public int? ReviewStage { get; set; }

    public DateTimeOffset? DueUtc { get; set; }

    public DateTimeOffset? LastReviewedUtc { get; set; }

    public int Lapses { get; set; }

    public int TotalReviews { get; set; }

    public SrsState Clone() => (SrsState)MemberwiseClone();

    public static SrsState New(string cardId) => new() { CardId = cardId };
}

/// <summary>卡片 + 调度状态，返回给界面。</summary>
public sealed class CardWithState
{
    public VocabCard Card { get; set; } = new();

    public SrsState State { get; set; } = new();

    /// <summary>卡片为什么被排进本轮：new / due / retry / reinforce。</summary>
    public string Reason { get; set; } = "new";

    /// <summary>本会话内这张卡已经出现的次数。</summary>
    public int SeenInSession { get; set; }

    /// <summary>本会话内连续答对次数。</summary>
    public int Streak { get; set; }
}