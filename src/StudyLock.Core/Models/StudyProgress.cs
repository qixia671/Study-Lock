namespace StudyLock.Core.Models;

/// <summary>一次会话的进度。完全由服务端根据答题记录与 SRS 状态计算。</summary>
public sealed record StudyProgress
{
    public ContractTarget Target { get; init; }

    public int MasteredWords { get; init; }

    public int TargetWords { get; init; }

    public int Answered { get; init; }

    public int Correct { get; init; }

    public double Accuracy { get; init; }

    public int StudiedSeconds { get; init; }

    public int TargetSeconds { get; init; }

    /// <summary>0~1 的完成度，用于进度条。</summary>
    public double Percent { get; init; }

    public bool IsComplete { get; init; }

    /// <summary>一行标题，例如"已掌握 12 / 30 词"。</summary>
    public string Headline { get; init; } = string.Empty;

    /// <summary>副标题，例如"正确率 85%（要求 ≥ 80%），答题 24 次"。</summary>
    public string Detail { get; init; } = string.Empty;

    public static StudyProgress Empty(ContractSpec contract) => new()
    {
        Target = contract.Target,
        TargetWords = contract.TargetWords,
        TargetSeconds = contract.TargetMinutes * 60,
    };
}