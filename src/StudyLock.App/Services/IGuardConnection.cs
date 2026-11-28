using StudyLock.Core.Protocol;

namespace StudyLock.App.Services;

/// <summary>
/// 界面与"守卫"之间的抽象。正常情况走命名管道连服务；
/// 服务没安装/没运行时退化为进程内的「本机守护」，规则相同但强度更弱。
/// </summary>
public interface IGuardConnection : IAsyncDisposable
{
    /// <summary>true = 该连接会按规则强制锁定（服务或本机守护都一样）。</summary>
    bool EnforcesLock { get; }

    /// <summary>true = 背后有真正的 Windows 服务（有看门狗与数据目录 ACL）。</summary>
    bool ServiceBacked { get; }

    string ModeName { get; }

    Task<string?> PingAsync(CancellationToken cancellationToken = default);

    Task<BootstrapDto> BootstrapAsync(CancellationToken cancellationToken = default);

    Task<SessionViewDto> StartSessionAsync(StartSessionRequest request, CancellationToken cancellationToken = default);

    Task<AnswerResult> AnswerAsync(AnswerRequest request, CancellationToken cancellationToken = default);

    Task<HeartbeatResult> HeartbeatAsync(string sessionId, long clientMonotonicMs, int idleSeconds, CancellationToken cancellationToken = default);

    Task<SessionViewDto?> ViewAsync(CancellationToken cancellationToken = default);

    Task<AbandonStateDto> StartAbandonAsync(CancellationToken cancellationToken = default);

    Task<AbandonStateDto> CancelAbandonAsync(CancellationToken cancellationToken = default);

    Task<AbandonStateDto> AbandonStateAsync(CancellationToken cancellationToken = default);

    Task<SimpleResultDto> ConfirmAbandonAsync(string reason, CancellationToken cancellationToken = default);

    Task<StatsDto> StatsAsync(CancellationToken cancellationToken = default);

    Task<List<DeckInfoDto>> DecksAsync(CancellationToken cancellationToken = default);

    Task<SimpleResultDto> SelectDeckAsync(DeckSelectionRequest request, CancellationToken cancellationToken = default);

    Task<SimpleResultDto> DeleteDeckAsync(DeckDeleteRequest request, CancellationToken cancellationToken = default);

    Task<ScheduleDto> ScheduleAsync(CancellationToken cancellationToken = default);

    /// <summary>学生本人设置每日锁定时段（契约武装后服务端会拒绝）。</summary>
    Task<ScheduleDto> SetScheduleAsync(SetScheduleRequest request, CancellationToken cancellationToken = default);

    /// <summary>设置每日背诵词量与每次武装的时间上限。</summary>
    Task<LearningSettingsDto> SetLearningSettingsAsync(LearningSettingsDto request, CancellationToken cancellationToken = default);

    // ---- 严格测试与词库导入 ----

    Task<TestStateDto> TestStateAsync(CancellationToken cancellationToken = default);

    Task<TestStateDto> StartTestAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<TestAnswerResult> AnswerTestAsync(TestAnswerRequest request, CancellationToken cancellationToken = default);

    Task<DeckInfoDto> ImportDeckAsync(DeckImportRequest request, CancellationToken cancellationToken = default);
    // ---- v4：强制模式 / 任务包 / 监督人 ----

    Task<InviteDto> CreateInvitationAsync(InviteRequest request, CancellationToken cancellationToken = default);

    Task<RegisterInviteResultDto> RegisterInvitationAsync(RegisterInviteRequest request, CancellationToken cancellationToken = default);

    Task<TaskImportResultDto> ImportTaskAsync(TaskImportRequest request, CancellationToken cancellationToken = default);

    Task<GoalDto> GoalTodayAsync(CancellationToken cancellationToken = default);

    Task<GoalDto> SetSelfGoalAsync(SelfGoalRequest request, CancellationToken cancellationToken = default);

    Task<ForcedModeStatusDto> ForcedStatusAsync(CancellationToken cancellationToken = default);

    Task<ForcedModePreviewDto> PreviewForcedModeAsync(ForcedModeEnableRequest request, CancellationToken cancellationToken = default);

    Task<ForcedModeStatusDto> EnableForcedModeAsync(ForcedModeEnableRequest request, CancellationToken cancellationToken = default);

    Task<ForcedModeStatusDto> ExtendEndDateAsync(EndDateRequest request, CancellationToken cancellationToken = default);

    Task<CloseChallengeDto> CreateCloseChallengeAsync(CancellationToken cancellationToken = default);

    Task<CloseResultDto> SubmitCloseResponseAsync(CloseSubmitRequest request, CancellationToken cancellationToken = default);

    /// <summary>用监督人提前签好的一次性解锁码（SLK1...）解开。</summary>
    Task<UnlockTicketResultDto> UnlockWithTicketAsync(UnlockTicketRequest request, CancellationToken cancellationToken = default);

    /// <summary>用被解除者本人签发的解除码（SLD1...）解除一位监督人或发布人。</summary>
    Task<RevokeKeyResultDto> RevokeKeyAsync(RevokeKeyRequest request, CancellationToken cancellationToken = default);
}