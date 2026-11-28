using System.Text.Json;
using System.Text.Json.Serialization;
using StudyLock.Core.Models;
using StudyLock.Core.Study;

namespace StudyLock.Core.Protocol;

public static class ProtocolVersion
{
    public const int Current = 1;

    public const string ServiceName = "StudyLockGuard";

    public const string DisplayName = "StudyLock 学习锁定";

    public const string ServicePipe = "StudyLock.Guard.v1";

    public const string AdminPipe = "StudyLock.Admin.v1";
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static readonly JsonSerializerOptions Pretty = new(Options) { WriteIndented = true };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static JsonElement SerializeToElement(object? payload) =>
        JsonSerializer.SerializeToElement(payload, payload?.GetType() ?? typeof(object), Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    public static T? DeserializeElement<T>(JsonElement? element) =>
        element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? default
            : element.Value.Deserialize<T>(Options);

    public static bool TryDeserialize<T>(string json, out T? value)
    {
        try
        {
            value = Deserialize<T>(json);
            return value is not null;
        }
        catch (JsonException)
        {
            value = default;
            return false;
        }
    }
}

/// <summary>管道里的一问一答。Data 里放具体负载的 JSON。</summary>
public sealed class RpcRequest
{
    public int Version { get; set; } = ProtocolVersion.Current;

    public string Action { get; set; } = string.Empty;

    /// <summary>管理口令/会话令牌，按 Action 决定是否需要。</summary>
    public string? Token { get; set; }

    public JsonElement? Data { get; set; }

    public long ClientMonotonicMs { get; set; }

    public static RpcRequest Create(string action, object? payload = null, string? token = null) => new()
    {
        Action = action,
        Token = token,
        Data = payload is null ? null : JsonDefaults.SerializeToElement(payload),
    };
}

public sealed class RpcResponse
{
    public bool Ok { get; set; }

    public string? Code { get; set; }

    public string? Error { get; set; }

    public JsonElement? Data { get; set; }

    public static RpcResponse Success(object? payload = null) => new()
    {
        Ok = true,
        Data = payload is null ? null : JsonDefaults.SerializeToElement(payload),
    };

    public static RpcResponse Fail(string code, string error) => new() { Ok = false, Code = code, Error = error };

    public T? GetData<T>() => JsonDefaults.DeserializeElement<T>(Data);
}

/// <summary>动作名常量，服务和客户端共用，避免拼写漂移。</summary>
public static class Actions
{
    public const string Ping = "ping";
    public const string Bootstrap = "bootstrap";
    public const string StartSession = "session.start";
    public const string SubmitAnswer = "session.answer";
    public const string DeckImport = "deck.import";
    public const string DeckSelect = "deck.select";
    public const string DeckDelete = "deck.delete";
    public const string TestState = "test.state";
    public const string TestStart = "test.start";
    public const string TestAnswer = "test.answer";
    public const string Heartbeat = "session.heartbeat";
    public const string SessionView = "session.view";
    public const string StartAbandon = "session.abandon.start";
    public const string CancelAbandon = "session.abandon.cancel";
    public const string AbandonState = "session.abandon.state";
    public const string ConfirmAbandon = "session.abandon.confirm";
    public const string RequestRelease = "release.request";
    public const string Stats = "stats";
    public const string Decks = "decks";
    public const string Schedule = "schedule";

    /// <summary>学生自己设置每日锁定时段：仅在未武装、无进行中会话时允许。</summary>
    public const string SetScheduleUser = "schedule.set";

    /// <summary>设置每日背诵词量与每次武装的时间上限。</summary>
    public const string LearningSettings = "settings.learning";

    public const string InviteCreate = "invite.create";
    public const string InviteRegister = "invite.register";
    public const string TaskImport = "task.import";
    public const string GoalToday = "goal.today";
    public const string GoalSet = "goal.set";
    public const string ForcedStatus = "forced.status";
    public const string ForcedEnable = "forced.enable";
    public const string ForcedPreview = "forced.preview";
    public const string ForcedEndDate = "forced.enddate";
    public const string CloseChallenge = "forced.close.challenge";
    public const string CloseSubmit = "forced.close.submit";
    public const string UnlockTicket = "forced.unlock.ticket";

/// <summary>用被解除者本人签发的解除码，解除一位监督人或发布人。</summary>
public const string RevokeKey = "forced.key.revoke";
    public const string AdminStatus = "admin.status";
    public const string AdminMaintenance = "admin.maintenance";
    public const string AdminPublish = "admin.publish";
    public const string AdminSetSchedule = "admin.schedule.set";
    public const string AdminReleaseInfo = "admin.release.info";
    public const string AdminClearRelease = "admin.release.clear";
    public const string AdminApproveRelease = "admin.release.approve";
    public const string AdminRejectRelease = "admin.release.reject";
    public const string AdminSetConfig = "admin.config.set";

    public const string AdminSetLock = "admin.lock";
    public const string AppReady = "app.ready";
    public const string AppClosing = "app.closing";
}

// ------------------------------------------------------------------ 会话与学习

public sealed class StartSessionRequest
{
    public bool UseLearningDefaults { get; set; }

    public bool RepeatDailyTask { get; set; }

    public int? ExtraNewWords { get; set; }

    public ContractTarget Goal { get; set; } = ContractTarget.MasteryWords;

    public int TargetWords { get; set; } = 30;

    public double MinAccuracy { get; set; } = 0.8;

    public int TargetMinutes { get; set; } = 45;

    public int? MaxDurationMinutes { get; set; }

    public string? DeckId { get; set; }

    public string? DeckCardsJson { get; set; }

    public bool TrainingMode { get; set; }

    public ContractSpec ToSpec() => new()
    {
        Target = Goal,
        TargetWords = TargetWords,
        MinAccuracy = MinAccuracy,
        TargetMinutes = TargetMinutes,
        MaxDurationMinutes = MaxDurationMinutes ?? 240,
    };
}

public sealed record DailyWordCountsDto(int NewWords, int ReviewWords)
{
    public int Total => NewWords + ReviewWords;

    public static DailyWordCountsDto? From(DailyWordPlan? plan) =>
        plan is null ? null : new(plan.NewCardIds.Count, plan.ReviewCardIds.Count);
}

public sealed class SessionDto
{
    public DailyWordCountsDto? WordCounts { get; set; }

    public bool IsDailyReview { get; set; }

    public bool IsExtraStudy { get; set; }
    public string Id { get; set; } = string.Empty;

    public string ContractSummary { get; set; } = string.Empty;

    public ContractSpec Target { get; set; } = new();

    public string DeckId { get; set; } = string.Empty;

    public string DeckName { get; set; } = string.Empty;

    public DateTimeOffset StartedUtc { get; set; }

    public SessionStatus Status { get; set; }

    public string StatusText { get; set; } = string.Empty;

    public long RemainingMs { get; set; }

    public long MaxDurationMs { get; set; }

    public long CooldownRemainingMs { get; set; }

    public int ViolationCount { get; set; }

    public bool TrainingMode { get; set; }

    public DateTimeOffset? HardLockEndUtc { get; set; }

    public string? ReleaseAccount { get; set; }
}

public sealed class ProgressDto
{
    public int Total { get; set; }

    public int Mastered { get; set; }

    public int TargetWords { get; set; }

    public int Answered { get; set; }

    public int Correct { get; set; }

    public int Wrong { get; set; }

    public long StudiedSeconds { get; set; }

    public double Accuracy { get; set; }

    public double Percent { get; set; }

    public bool Achieved { get; set; }

    public string Headline { get; set; } = string.Empty;

    public string Detail { get; set; } = string.Empty;

    public static ProgressDto From(StudyProgress p, int totalCards) => new()
    {
        Total = totalCards,
        Mastered = p.MasteredWords,
        TargetWords = p.TargetWords,
        Answered = p.Answered,
        Correct = p.Correct,
        Wrong = Math.Max(0, p.Answered - p.Correct),
        StudiedSeconds = p.StudiedSeconds,
        Accuracy = p.Accuracy,
        Percent = p.Percent,
        Achieved = p.IsComplete,
        Headline = p.Headline,
        Detail = p.Detail,
    };
}

public sealed class QaCard
{
    public string Id { get; set; } = string.Empty;

    public string Word { get; set; } = string.Empty;

    public string Phonetic { get; set; } = string.Empty;

    public string Meaning { get; set; } = string.Empty;

    public string ExampleEn { get; set; } = string.Empty;

    public string ExampleZh { get; set; } = string.Empty;

    public string Level { get; set; } = string.Empty;

    public List<string> Tags { get; set; } = new();

    public SrsState State { get; set; } = new();

    public string Reason { get; set; } = string.Empty;

    public int SessionSeenCount { get; set; }

    public int SessionStreak { get; set; }

    public static QaCard From(CardWithState c) => new()
    {
        Id = c.Card.Id,
        Word = c.Card.Word,
        Phonetic = c.Card.Phonetic,
        Meaning = c.Card.Meaning,
        ExampleEn = c.Card.ExampleEn,
        ExampleZh = c.Card.ExampleZh,
        Level = c.Card.Level,
        Tags = c.Card.Tags,
        State = c.State,
        Reason = c.Reason,
        SessionSeenCount = c.SeenInSession,
        SessionStreak = c.Streak,
    };
}

public sealed class SessionViewDto
{
    public SessionDto Session { get; set; } = new();

    public ProgressDto Progress { get; set; } = new();

    public QaCard? Card { get; set; }

    public bool CanComplete { get; set; }

    /// <summary>严格测试的状态（背完词才能考）。</summary>
    public TestStateDto Test { get; set; } = new();

    public bool IsLocked { get; set; }

    public int DeckRemaining { get; set; }

    public int DeckMastered { get; set; }

    public long ServerMonotonicMs { get; set; }

    public DateTimeOffset ServerUtc { get; set; }
}

public sealed class AnswerRequest
{
    public string SessionId { get; set; } = string.Empty;

    public string CardId { get; set; } = string.Empty;

    public int Quality { get; set; }

    public long ReactionMs { get; set; }

    public long ClientMonotonicMs { get; set; }
}

public sealed class AnswerResult
{
    public bool Accepted { get; set; }

    public string? RejectedReason { get; set; }

    public QaCard? NextCard { get; set; }

    public ProgressDto Progress { get; set; } = new();

    public bool SessionCompleted { get; set; }

    public SessionStatus Status { get; set; }

    public long RemainingMs { get; set; }

    public bool Correct { get; set; }

    public string? Feedback { get; set; }
}

public sealed class TestStateDto
{
    /// <summary>所属会话（提交答案时要用）。</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>现在能不能开考（背够词了、没有未复习的错词）。</summary>
    public bool Available { get; set; }

    /// <summary>不能开考时的原因。</summary>
    public string? Reason { get; set; }

    /// <summary>已经考过一次（用于首页显示"重新测试"）。</summary>
    public bool Attempted { get; set; }

    public bool Passed { get; set; }

    public int Total { get; set; }

    public int Answered { get; set; }

    public int Correct { get; set; }

    public int Wrong { get; set; }

    public int PassLine { get; set; }

    public int MaxWrong { get; set; }

    /// <summary>还需要先复习的错词数量。</summary>
    public int WrongToReview { get; set; }

    /// <summary>本会话已经过过的词数（背诵进度）。</summary>
    public int Introduced { get; set; }

    public int Reviewed { get; set; }

    public int StudySecondsRemaining { get; set; }

    public int RemainingSeconds { get; set; }

    public TestQuestionDto? Current { get; set; }
}

public sealed class TestQuestionDto
{
    public string Id { get; set; } = string.Empty;

    public int Index { get; set; }

    public int Total { get; set; }

    /// <summary>"meaning"（选释义）或 "spelling"（拼写）。</summary>
    public string Kind { get; set; } = TestKinds.Meaning;

    public string Prompt { get; set; } = string.Empty;

    public string? Phonetic { get; set; }

    public List<string> Options { get; set; } = new();

    public int SecondsLeft { get; set; }

    public int SecondsPerQuestion { get; set; }
}

public static class TestKinds
{
    public const string Meaning = "meaning";
    public const string Spelling = "spelling";
}

public sealed class TestStartRequest
{
    public string SessionId { get; set; } = string.Empty;
}

public sealed class TestAnswerRequest
{
    public string SessionId { get; set; } = string.Empty;

    public string QuestionId { get; set; } = string.Empty;

    /// <summary>选择题选中的下标；拼写题留 -1。</summary>
    public int OptionIndex { get; set; } = -1;

    public string? Spelling { get; set; }

    /// <summary>客户端计时（毫秒），服务端仍以自己的时钟为准。</summary>
    public long ElapsedMs { get; set; }
}

public sealed class TestAnswerResult
{
    public bool Accepted { get; set; }

    public string? RejectedReason { get; set; }

    public bool Correct { get; set; }

    public string? Expected { get; set; }

    public bool TimedOut { get; set; }

    public bool Finished { get; set; }

    public bool Passed { get; set; }

    public bool Failed { get; set; }

    public bool SessionCompleted { get; set; }

    public TestStateDto State { get; set; } = new();
}

public sealed class HeartbeatRequest
{
    public string SessionId { get; set; } = string.Empty;

    public long ClientMonotonicMs { get; set; }

    /// <summary>界面通过 GetLastInputInfo 得到的"用户空闲秒数"，服务端据此判断是否计入有效学习时长。</summary>
    public int IdleSeconds { get; set; }

    /// <summary>界面自己观察到的状态（例如用户点了关闭），仅作参考。</summary>
    public string? ClientState { get; set; }
}

public sealed class HeartbeatResult
{
    public bool Active { get; set; }

    public SessionStatus Status { get; set; }

    public long RemainingMs { get; set; }

    public long MaxDurationMs { get; set; }

    public long CooldownRemainingMs { get; set; }

    public string? Message { get; set; }

    public bool ForceQuit { get; set; }

    public long ServerMonotonicMs { get; set; }

    public DateTimeOffset ServerUtc { get; set; }

    public ProgressDto? Progress { get; set; }
}

public sealed class AbandonRequest
{
    public string SessionId { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;
}

public sealed class AbandonStateDto
{
    public bool Pending { get; set; }

    public long CooldownRemainingMs { get; set; }

    public bool CanConfirm { get; set; }

    public string? Message { get; set; }
}

// ------------------------------------------------------------------ 启动与状态

public sealed class BootstrapDto
{
    public int ProtocolVersion { get; set; } = StudyLock.Core.Protocol.ProtocolVersion.Current;

    public bool ServiceReachable { get; set; }

    public bool HasActiveSession { get; set; }

    public bool Locked { get; set; }

    public string? LockReason { get; set; }

    public SessionDto? Session { get; set; }

    public ProgressDto? Progress { get; set; }

    public QaCard? Card { get; set; }

    public List<DeckInfoDto> Decks { get; set; } = new();

    public ScheduleDto Schedule { get; set; } = new();

    public DateTimeOffset ServerUtc { get; set; }

    public string? LastError { get; set; }

    public bool TrainingMode { get; set; }

    public bool WaitingForRelease { get; set; }

    public string? ReleaseMessage { get; set; }

    public long PendingReleaseRemainingMs { get; set; }

    /// <summary>每日背诵词量（自动会话与首页默认值）。</summary>
    public int DailyWords { get; set; } = 30;

    /// <summary>每次武装的时间上限（分钟，0 = 不限）。</summary>
    public int ArmLimitMinutes { get; set; }

    /// <summary>本次武装还剩多少毫秒（未武装或未计时为 0）。</summary>
    public long ArmRemainingMs { get; set; }

    public ContractSpec? PlannedContract { get; set; }

    public string? PlannedDeckName { get; set; }

    public TestQuestionKind TestMode { get; set; } = TestQuestionKind.Meaning;

    public StudyOrder StudyOrder { get; set; }

    public string? PlannedContractError { get; set; }

    public bool Armed { get; set; }

    /// <summary>今天的任务是否已经完成（完成后武装解除）。</summary>
    public bool TodayCompleted { get; set; }

    public bool CanReviewToday { get; set; }

    public bool ForcedModeEnabled { get; set; }

    public bool InMaintenance { get; set; }

    public int ExtraWordLimit { get; set; }

    public string? ExtraDeckName { get; set; }

    public string? ExtraStudyUnavailableReason { get; set; }

    public DailyWordCountsDto? WordCounts { get; set; }

    /// <summary>完成任务后是否每天自动重新武装。</summary>
    public bool AutoRearmDaily { get; set; } = true;
}

public sealed class DeckInfoDto
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public int CardCount { get; set; }

    public DateTimeOffset ImportedUtc { get; set; }

    public bool IsBuiltIn { get; set; }

    public bool IsSelected { get; set; }

    public int DueCount { get; set; }

    public int MasteredCount { get; set; }
}

public sealed class ScheduleDto
{
    public bool Enabled { get; set; }

    /// <summary>HH:mm，本地时间。</summary>
    public string StartTime { get; set; } = "20:00";

    public string EndTime { get; set; } = "22:00";

    /// <summary>1=周一 … 7=周日。</summary>
    public List<int> Days { get; set; } = new() { 1, 2, 3, 4, 5, 6, 7 };

    public bool InWindow { get; set; }

    public DateTimeOffset? NextWindowUtc { get; set; }

    public long MinutesUntilNextWindow { get; set; }

    /// <summary>当前是否允许学生本人修改（契约武装后只能由管理员改）。</summary>
    public bool Editable { get; set; } = true;

    /// <summary>不可修改时的原因，界面直接显示。</summary>
    public string? LockedReason { get; set; }

    /// <summary>当前是否处于武装状态（用于提示词量与上限"武装中怎么改"）。</summary>
    public bool Armed { get; set; }
}

public sealed class StatsDto
{
    public string DeckName { get; set; } = string.Empty;

    public long Answered { get; set; }

    public int TotalSessions { get; set; }

    public int CompletedSessions { get; set; }

    public int AbandonedSessions { get; set; }

    public int Violations { get; set; }

    public long TotalStudiedSeconds { get; set; }

    public double AverageAccuracy { get; set; }

    public int MasteredWords { get; set; }

    public int TotalWords { get; set; }

    public int CurrentStreakDays { get; set; }

    public List<DayStatDto> Last7Days { get; set; } = new();

    public List<ViolationDto> RecentViolations { get; set; } = new();

    public List<ReviewWordDto> FrequentlyMissed { get; set; } = new();

    public List<ReviewWordDto> DueToday { get; set; } = new();

    public int DueTodayCount { get; set; }

    public int RetestAnswered { get; set; }

    public int RetestCorrect { get; set; }
}

public sealed class ReviewWordDto
{
    public string Word { get; set; } = string.Empty;

    public string DeckName { get; set; } = string.Empty;

    public int Misses { get; set; }

    public DateTimeOffset? DueUtc { get; set; }
}

public sealed class DayStatDto
{
    public int StudiedWords { get; set; }

    public string Date { get; set; } = string.Empty;

    public long StudiedSeconds { get; set; }

    public int Answered { get; set; }

    public int Correct { get; set; }
}

public sealed class ViolationDto
{
    public long Id { get; set; }

    public string Kind { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public DateTimeOffset AtUtc { get; set; }

    public string? SessionId { get; set; }
}

// ------------------------------------------------------------------ 管理工具

public sealed class AdminStatusDto
{
    public string MachineName { get; set; } = string.Empty;

    public string ServiceVersion { get; set; } = string.Empty;

    public bool ServiceRunning { get; set; }

    public string DataDirectory { get; set; } = string.Empty;

    public bool Locked { get; set; }

    public string? LockReason { get; set; }

    public SessionDto? Session { get; set; }

    public ProgressDto? Progress { get; set; }

    public ScheduleDto Schedule { get; set; } = new();

    public int ViolationCount { get; set; }

    public List<ViolationDto> RecentViolations { get; set; } = new();

    public DateTimeOffset? HardLockEndUtc { get; set; }

    public bool PendingRelease { get; set; }

    public long PendingReleaseRemainingMs { get; set; }

    public string? ReleaseReason { get; set; }

    public string? EmergencyPublicKeyFingerprint { get; set; }

    public bool EmergencyKeyConfigured { get; set; }

    public string? LastError { get; set; }

    public DateTimeOffset ServerUtc { get; set; }

    public string? IntegrityStatus { get; set; }

    public List<DeckInfoDto> Decks { get; set; } = new();

    public bool WatchdogRunning { get; set; }

    public DateTimeOffset? AppLastSeenUtc { get; set; }
}

public sealed class MaintenanceRequest
{
    public bool Enabled { get; set; }

    public int Minutes { get; set; } = 30;

    public string Reason { get; set; } = string.Empty;
}

public sealed class MaintenanceResultDto
{
    public bool Enabled { get; set; }

    public DateTimeOffset? UntilUtc { get; set; }

    public string Message { get; set; } = string.Empty;
}

/// <summary>管理员手动武装/解除硬锁模式。解除后不再自动锁定，可随时重新武装。</summary>
public sealed class LockAdminRequest
{
    public bool Armed { get; set; } = true;

    /// <summary>武装时硬锁模式的总到期天数（1~365），留空沿用已存值或默认值。</summary>
    public int? Days { get; set; }

    public string? Reason { get; set; }
}

public sealed class DeckSelectionRequest
{
    public string DeckId { get; set; } = string.Empty;
}

public sealed class DeckDeleteRequest
{
    public string DeckId { get; set; } = string.Empty;
}

public sealed class DeckImportRequest
{
    public string DeckName { get; set; } = string.Empty;

    public string? FileName { get; set; }

    /// <summary>TXT、CSV 或 JSON 原文，由界面读取文件后发过来。</summary>
    public string CardsJson { get; set; } = string.Empty;

    public bool ReplaceExisting { get; set; }
}

public sealed class PublishRequest
{
    public string DeckName { get; set; } = string.Empty;

    public string? FileName { get; set; }

    public string CardsJson { get; set; } = string.Empty;

    public string ReleasePublicKeyPem { get; set; } = string.Empty;

    public string? Notes { get; set; }

    public bool ReplaceExisting { get; set; }
}

public sealed class PublishResultDto
{
    public bool Ok { get; set; }

    public string DeckId { get; set; } = string.Empty;

    public int CardCount { get; set; }

    public int Skipped { get; set; }

    public string Message { get; set; } = string.Empty;

    public string? KeyFingerprint { get; set; }
}

public sealed class SetScheduleRequest
{
    public bool Enabled { get; set; }

    public string StartTime { get; set; } = "20:00";

    public string EndTime { get; set; } = "22:00";

    public List<int> Days { get; set; } = new() { 1, 2, 3, 4, 5, 6, 7 };
}

public sealed class ReleaseDecisionRequest
{
    public string? Note { get; set; }
}

/// <summary>本人申请延迟释放（需要搭子或管理员审批，或有等待期兜底）。</summary>
public sealed class ReleaseRequestDto
{
    public string SessionId { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;

    /// <summary>申请等待天数；不填用配置里的默认值。</summary>
    public int? Days { get; set; }
}

/// <summary>管理工具整体替换配置。</summary>
public sealed class SetConfigRequest
{
    public string OptionsJson { get; set; } = string.Empty;
}

public sealed class SimpleResultDto
{
    public bool Ok { get; set; }

    public string Message { get; set; } = string.Empty;
}

public sealed class AppReadyDto
{
    public int ProcessId { get; set; }

    public string? WindowTitle { get; set; }

    public string? UserSid { get; set; }
}

/// <summary>延迟释放审批状态。</summary>
/// <summary>学习目标与保护时长（设置页可改）。</summary>
public sealed class LearningSettingsDto
{
    public int DailyWords { get; set; } = 30;

    /// <summary>留空时保留已保存的测试模式，兼容旧版客户端。</summary>
    public TestQuestionKind? TestMode { get; set; }

    /// <summary>留空时沿用已保存的背词顺序。</summary>
    public StudyOrder? StudyOrder { get; set; }

    /// <summary>每次武装的时间上限（分钟，0 = 不限）。</summary>
    public int ArmLimitMinutes { get; set; } = 240;

    public bool AutoRearmDaily { get; set; } = true;

    public string? Message { get; set; }
}

public sealed class ReleaseInfoDto
{
    public ReleaseState State { get; set; }

    public DateTimeOffset? DeadlineUtc { get; set; }

    public long RemainingMs { get; set; }

    public string? Reason { get; set; }

    public string? BuddyName { get; set; }

    public string? BuddyContact { get; set; }

    public bool CanBeVetoed { get; set; }

    public string? DecisionNote { get; set; }
}
// ---------------------------------------------------------------------------
// v4：强制模式、任务包、监督人
// ---------------------------------------------------------------------------

public sealed class InviteRequest
{
    public KeyRole Role { get; set; } = KeyRole.Supervisor;

    public string? Name { get; set; }

    /// <summary>邀请有效期（天）。0 表示用配置里的默认值；服务端会夹在 1~30 之间。</summary>
    public int ValidityDays { get; set; }
}

public sealed class InviteDto
{
    public bool Ok { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Link { get; set; } = string.Empty;

    public DateTimeOffset ExpiresUtc { get; set; }

    public KeyRole Role { get; set; }

    public string RoleText { get; set; } = string.Empty;

    public string Instructions { get; set; } = string.Empty;

    public string? Error { get; set; }
}

public sealed class RegisterInviteRequest
{
    public string Code { get; set; } = string.Empty;
}

public sealed class RegisterInviteResultDto
{
    public bool Ok { get; set; }

    public string Message { get; set; } = string.Empty;

    public string Fingerprint { get; set; } = string.Empty;

    public string RoleText { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

public sealed class TaskImportRequest
{
    public string Code { get; set; } = string.Empty;
}

public sealed class TaskImportResultDto
{
    public bool Ok { get; set; }

    public string Message { get; set; } = string.Empty;

    public string? Issuer { get; set; }

    public string? IssuerName { get; set; }

    public int Version { get; set; }

    public string? GoalDescription { get; set; }

    public DateTimeOffset? ValidTo { get; set; }

    public DateTimeOffset? HardEndUtc { get; set; }
}

public sealed class GoalDto
{
    public int Words { get; set; }

    public double Accuracy { get; set; }

    public int Minutes { get; set; }

    public string? DeckId { get; set; }

    public string Description { get; set; } = string.Empty;

    public List<string> Sources { get; set; } = new();

    public bool RaisedByTask { get; set; }
}

public sealed class SelfGoalRequest
{
    public int Words { get; set; }

    public double Accuracy { get; set; }

    public int Minutes { get; set; }
}

public sealed class ForcedModeStatusDto
{
    public bool ModeEnabled { get; set; }

    public bool Armed { get; set; }

    public DateTimeOffset? EndDateUtc { get; set; }

    public bool HasSupervisor { get; set; }

    public int SupervisorCount { get; set; }

    public List<RegisteredKeyDto> Keys { get; set; } = new();

    public List<PendingInviteDto> PendingInvites { get; set; } = new();

    public List<ActiveTaskDto> Tasks { get; set; } = new();

    public ScheduleDto? Schedule { get; set; }

    public string Summary { get; set; } = string.Empty;

    public string? LockedReason { get; set; }

    public bool ServiceAvailable { get; set; }

    public string DeviceId { get; set; } = string.Empty;

    public DateTimeOffset ServerUtc { get; set; }

    public bool InMaintenance { get; set; }
}

public sealed class RegisteredKeyDto
{
    public string Fingerprint { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string RoleText { get; set; } = string.Empty;

    public DateTimeOffset RegisteredUtc { get; set; }

    public string DisplayName { get; set; } = string.Empty;
}

public sealed class PendingInviteDto
{
    public string InviteId { get; set; } = string.Empty;

    public string RoleText { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public DateTimeOffset ExpiresUtc { get; set; }

    public string Code { get; set; } = string.Empty;
}

public sealed class ActiveTaskDto
{
    public string Issuer { get; set; } = string.Empty;

    public string IssuerName { get; set; } = string.Empty;

    public int Version { get; set; }

    public DateTimeOffset ValidFrom { get; set; }

    public DateTimeOffset ValidTo { get; set; }

    public string GoalDescription { get; set; } = string.Empty;

    public DateTimeOffset ImportedUtc { get; set; }

    public DateTimeOffset? HardEndUtc { get; set; }
}

public sealed class ForcedModeEnableRequest
{
    public bool? UseWindow { get; set; }

    public DateTimeOffset? EndDateUtc { get; set; }

    public string? StartTime { get; set; }

    public string? EndTime { get; set; }

    public List<int>? Days { get; set; }

    public string? Reason { get; set; }
}

public sealed class ForcedModePreviewDto
{
    public DateTimeOffset? FirstLockUtc { get; set; }

    public bool LocksImmediately { get; set; }

    public int MaxLockMinutes { get; set; }

    public DateTimeOffset? EndsUtc { get; set; }
}

public sealed class EndDateRequest
{
    public DateTimeOffset EndDateUtc { get; set; }
}

public sealed class CloseChallengeDto
{
    public string SessionId { get; set; } = string.Empty;

    public string ChallengeCode { get; set; } = string.Empty;

    public DateTimeOffset ExpiresUtc { get; set; }

    public string Instructions { get; set; } = string.Empty;

    public string? SupervisorHint { get; set; }
}

public sealed class CloseSubmitRequest
{
    public string SessionId { get; set; } = string.Empty;

    public string ResponseCode { get; set; } = string.Empty;

    public string? Reason { get; set; }
}

public sealed class CloseResultDto
{
    public bool Released { get; set; }

    public string Message { get; set; } = string.Empty;

    public int ViolationCount { get; set; }
}

/// <summary>输入一张监督人提前签好的一次性解锁码（SLK1...）。</summary>
public sealed class UnlockTicketRequest
{
    public string Code { get; set; } = string.Empty;
}

public sealed class UnlockTicketResultDto
{
    public bool Released { get; set; }

    public string Message { get; set; } = string.Empty;

    public int ViolationCount { get; set; }

    public int Sequence { get; set; }
}

/// <summary>输入一张被解除者本人签发的解除码（SLD1...）。</summary>
public sealed class RevokeKeyRequest
{
    public string Code { get; set; } = string.Empty;
}

public sealed class RevokeKeyResultDto
{
    /// <summary>被解除的身份（监督人/发布人）。</summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>被解除者的显示名或指纹。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>解除后还剩几位同身份的人。</summary>
    public int RemainingSameRole { get; set; }

    /// <summary>本机是否已没有任何登记身份。</summary>
    public bool NoKeysLeft { get; set; }

    public bool Disarmed { get; set; }

    public string Message { get; set; } = string.Empty;
}
