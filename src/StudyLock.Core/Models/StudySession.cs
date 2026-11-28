namespace StudyLock.Core.Models;

/// <summary>会话状态。会话一旦结束就不可回到 Active。</summary>
public enum SessionStatus
{
    Active = 0,
    Completed = 1,
    Abandoned = 2,
    EmergencyReleased = 3,
    AutoReleased = 4,
    TimedOut = 5,
    MaintenanceCleared = 6,
}

/// <summary>违约类型。每一种都会写进违约记录，统计界面按类型展示。</summary>
public enum ViolationKind
{
    /// <summary>会话期间学习界面进程被杀。</summary>
    AppKilled = 0,

    /// <summary>学习界面进程还在但不回应心跳（卡死/被挂起）。</summary>
    AppHung = 1,

    /// <summary>会话未完成就重启或关机。</summary>
    RestartDuringSession = 2,

    /// <summary>系统时间被往回调或被大幅前跳。</summary>
    ClockTampered = 3,

    /// <summary>主动放弃（走完冷静期 + 理由）。</summary>
    SessionAbandoned = 4,

    /// <summary>使用紧急出口解锁。</summary>
    EmergencyExitUsed = 5,

    /// <summary>会话状态文件 HMAC 校验失败（被手工改动）。</summary>
    StateTampered = 6,

    /// <summary>契约超时触发的安全解锁。</summary>
    SessionTimeout = 7,

    /// <summary>看门狗发现学习界面可执行文件哈希与配置不符，拒绝拉起。</summary>
    AppBinaryMismatch = 8,
}

public static class ViolationText
{
    public static string Describe(ViolationKind kind) => kind switch
    {
        ViolationKind.AppKilled => "学习界面被强行结束",
        ViolationKind.AppHung => "学习界面失去响应",
        ViolationKind.RestartDuringSession => "会话未完成时重启/关机",
        ViolationKind.ClockTampered => "系统时间被修改",
        ViolationKind.SessionAbandoned => "主动放弃契约",
        ViolationKind.EmergencyExitUsed => "使用紧急出口",
        ViolationKind.StateTampered => "状态文件被篡改",
        ViolationKind.SessionTimeout => "达到单次最长时限（安全解锁）",
        ViolationKind.AppBinaryMismatch => "学习界面文件被替换",
        _ => kind.ToString(),
    };
}

public static class SessionStatusText
{
    public static string Describe(SessionStatus status) => status switch
    {
        SessionStatus.Active => "进行中",
        SessionStatus.Completed => "已完成",
        SessionStatus.Abandoned => "已放弃",
        SessionStatus.EmergencyReleased => "紧急解锁",
        SessionStatus.AutoReleased => "到期自动释放",
        SessionStatus.TimedOut => "超时安全解锁",
        SessionStatus.MaintenanceCleared => "维护模式清除",
        _ => status.ToString(),
    };

    public static bool IsOpen(SessionStatus status) => status == SessionStatus.Active;
}

/// <summary>延迟释放的审批状态。</summary>
public enum ReleaseState
{
    None = 0,

    /// <summary>已提交申请，等待搭子审批或等待期结束。</summary>
    Waiting = 1,

    Approved = 2,

    Rejected = 3,

    /// <summary>等待期内无人响应，到期自动释放。</summary>
    AutoReleased = 4,
}

public enum StudyOrder
{
    Sequential = 0,
    Shuffled = 1,
}

public sealed record DailyWordPlan(string Day, List<string> NewCardIds, List<string> ReviewCardIds);

/// <summary>一次学习会话。服务端唯一可信来源，所有字段都可被 HMAC 保护。</summary>
public sealed class StudySession
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public DateTimeOffset StartedUtc { get; set; }

    public DateTimeOffset? EndedUtc { get; set; }

    public ContractSpec Contract { get; set; } = ContractSpec.Default;

    public SessionStatus Status { get; set; } = SessionStatus.Active;

    public string DeckId { get; set; } = string.Empty;

    public string DeckName { get; set; } = string.Empty;

    /// <summary>训练模式：不锁定、不记违约，仅用于演示和自动化测试。</summary>
    public bool TrainingMode { get; set; }

    public DailyWordPlan? WordPlan { get; set; }

    public StudyOrder StudyOrder { get; set; }

    public bool IsDailyReview { get; set; }

    public bool IsExtraStudy { get; set; }

    public bool StudyWithoutLock { get; set; }

    /// <summary>本会话累计违约次数。</summary>
    public int Violations { get; set; }

    public int Answered { get; set; }

    public int Correct { get; set; }

    /// <summary>有效学习秒数（只看服务端认可的心跳，不看界面自报）。</summary>
    public int StudiedSeconds { get; set; }

    /// <summary>距本次会话自动结束还剩多少毫秒（单调递减，重启后按持久化值继续）。</summary>
    public long RemainingMs { get; set; }

    /// <summary>放弃冷静期剩余毫秒。</summary>
    public long CooldownRemainingMs { get; set; }

    /// <summary>是否已提交放弃申请（冷静期倒计时中或等待输入理由）。</summary>
    public bool AbandonPending { get; set; }

    public DateTimeOffset? AbandonStartedUtc { get; set; }

    /// <summary>上一次放弃时填写过的理由，用于防止重复使用同一句。</summary>
    public string? LastAbandonReason { get; set; }

    public byte[]? ChallengeNonce { get; set; }

    public DateTimeOffset? ChallengeIssuedUtc { get; set; }

    public DateTimeOffset? ChallengeExpiresUtc { get; set; }

    public bool ChallengeUsed { get; set; }

    public DateTimeOffset? LastAnswerUtc { get; set; }

    public DateTimeOffset? LastHeartbeatUtc { get; set; }

    public int HeartbeatMisses { get; set; }

    /// <summary>界面最近一次上报的"用户空闲秒数"，用于有效学习判定。</summary>
    public int LastClientIdleSeconds { get; set; } = 999;

    /// <summary>会话内看门狗已尝试拉起的次数。</summary>
    public int AppLaunchAttempts { get; set; }

    public DateTimeOffset? LastLaunchUtc { get; set; }

    /// <summary>延迟释放状态。</summary>
    public ReleaseState ReleaseState { get; set; }

    public DateTimeOffset? ReleaseRequestedUtc { get; set; }

    public DateTimeOffset? ReleaseDeadlineUtc { get; set; }

    public string? ReleaseReason { get; set; }

    public string? ReleaseDecisionNote { get; set; }

    /// <summary>HMAC 校验值。</summary>
    public string Integrity { get; set; } = string.Empty;

    /// <summary>加载时 HMAC 是否通过。false 表示状态文件被改过。</summary>
    public bool IntegrityValid { get; set; } = true;

    // ---- 严格测试（背完词后的验收考试，通过才算完成） ----

    /// <summary>是否已通过严格测试。只有通过的会话才算完成。</summary>
    public bool TestPassed { get; set; }

    /// <summary>开考次数。</summary>
    public int TestAttempts { get; set; }

    public DateTimeOffset? TestStartedUtc { get; set; }

    /// <summary>当前题号（0 基）。</summary>
    public int TestIndex { get; set; }

    public int TestCorrect { get; set; }

    public int TestWrong { get; set; }

    /// <summary>本轮测试的题目（JSON），由服务端生成，客户端只拿得到题目本身。</summary>
    public string? TestQuestionsJson { get; set; }

    /// <summary>上一轮测试答错的卡片：重新测试前必须先复习它们。</summary>
    public List<string> TestWrongCardIds { get; set; } = new();

    /// <summary>当前题的下发时间，用来判断是否超时。</summary>
    public DateTimeOffset? TestQuestionUtc { get; set; }

    /// <summary>本轮测试是否已经开始、还没结束。</summary>
    public bool TestActive { get; set; }

    public bool IsOpen => Status == SessionStatus.Active;

    public long EffectiveRemainingMs => Math.Max(0, RemainingMs);

    /// <summary>用于 HMAC 的规范字符串。</summary>
    public string Canonical()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var canonical = string.Join('|',
            "sess1",
            Id.ToString("N"),
            StartedUtc.ToUnixTimeSeconds().ToString(inv),
            EndedUtc?.ToUnixTimeSeconds().ToString(inv) ?? "-",
            ((int)Status).ToString(inv),
            DeckId,
            TrainingMode ? "T" : "N",
            Violations.ToString(inv),
            Answered.ToString(inv),
            Correct.ToString(inv),
            StudiedSeconds.ToString(inv),
            RemainderBucket().ToString(inv),
            ((int)ReleaseState).ToString(inv),
            ReleaseDeadlineUtc?.ToUnixTimeSeconds().ToString(inv) ?? "-",
            TestPassed ? "T" : "N",
            TestAttempts.ToString(inv),
            TestIndex.ToString(inv),
            TestCorrect.ToString(inv),
            TestWrong.ToString(inv),
            Contract.Canonical());

        var withPlan = WordPlan is null && !IsDailyReview
            ? canonical
            : $"{canonical}|daily|{IsDailyReview}|{Protocol.JsonDefaults.Serialize(WordPlan)}";
        var withExtra = IsExtraStudy ? $"{withPlan}|extra" : withPlan;
        var withOrder = StudyOrder == StudyOrder.Shuffled ? $"{withExtra}|shuffled" : withExtra;
        return StudyWithoutLock ? $"{withOrder}|unlocked" : withOrder;
    }

    /// <summary>剩余时间按 5 秒取整参与校验，避免每次 tick 都重写 HMAC。</summary>
    public long RemainderBucket() => RemainingMs / 5000;

    public StudySession Clone() => (StudySession)MemberwiseClone();
}