using System.IO;
using StudyLock.Core.Config;
using StudyLock.Core.Protocol;
using StudyLock.Core.Time;
using StudyLock.Engine.Guard;
using StudyLock.Engine.Security;
using StudyLock.Engine.Storage;

namespace StudyLock.App.Services;

/// <summary>
/// 后台服务没安装时的本机降级方案：在用户会话里内嵌一个引擎。
/// 规则与服务版一致（该锁就锁、该记违约就记），区别只是没有服务级的看门狗与
/// 数据目录 ACL，因此界面上标注为「本机守护」，不能让人误以为和保护服务等强。
/// </summary>
public sealed class EmbeddedGuard : IGuardConnection
{
    private readonly GuardEngine _engine;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private string? _sessionId;

    private EmbeddedGuard(GuardEngine engine)
    {
        _engine = engine;
        _loop = Task.Run(TickLoopAsync);
    }

    public bool EnforcesLock => true;

    public bool ServiceBacked => false;

    public string ModeName => "本机守护（未安装后台服务，保护力较弱）";

    public static EmbeddedGuard Create()
    {
        var paths = AppPaths.Resolve();
        paths.EnsureCreated();

        var options = GuardOptions.LoadOrDefault(paths);
        options.AllowTrainingMode = false;

        ISecretStore secrets;
        try
        {
            var dpapi = new DpapiHmacKeyStore(paths);
            dpapi.GetOrCreateHmacKey();
            secrets = dpapi;
        }
        catch (Exception)
        {
            // 某些受策略限制的机器上 DPAPI 不可用；训练模式的数据无强制力，退回普通密钥文件即可。
            secrets = new PlainFileSecretStore(Path.Combine(paths.Root, "guard.local.key"));
        }

        var store = new SqliteStore(paths);
        store.Initialize();

        var engine = new GuardEngine(paths, options, store, secrets, new SystemClock());
        engine.Start();
        return new EmbeddedGuard(engine);
    }

    public Task<string?> PingAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(Environment.MachineName);

    public Task<BootstrapDto> BootstrapAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.Bootstrap());

    public Task<SessionViewDto> StartSessionAsync(StartSessionRequest request, CancellationToken cancellationToken = default)
    {
        var view = _engine.StartSession(request);
        _sessionId = view.Session.Id;
        return Task.FromResult(view);
    }

    public Task<AnswerResult> AnswerAsync(AnswerRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.Answer(request));

    public Task<HeartbeatResult> HeartbeatAsync(string sessionId, long clientMonotonicMs, int idleSeconds, CancellationToken cancellationToken = default)
    {
        var result = _engine.Heartbeat(new HeartbeatRequest
        {
            SessionId = sessionId,
            ClientMonotonicMs = clientMonotonicMs,
            IdleSeconds = idleSeconds,
        });

        return Task.FromResult(result);
    }

    public Task<SessionViewDto?> ViewAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var view = _engine.View();
            _sessionId = view.Session.Id;
            return Task.FromResult<SessionViewDto?>(view);
        }
        catch (GuardException ex) when (ex.Code == "no_session")
        {
            return Task.FromResult<SessionViewDto?>(null);
        }
    }

    public Task<AbandonStateDto> StartAbandonAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.StartAbandon());

    public Task<AbandonStateDto> CancelAbandonAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.CancelAbandon());

    public Task<AbandonStateDto> AbandonStateAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.AbandonState());

    public Task<SimpleResultDto> ConfirmAbandonAsync(string reason, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.ConfirmAbandon(new AbandonRequest { Reason = reason }));



    public Task<StatsDto> StatsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.Stats());

    public Task<List<DeckInfoDto>> DecksAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.Decks());

    public Task<SimpleResultDto> SelectDeckAsync(DeckSelectionRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.SelectDeck(request));

    public Task<SimpleResultDto> DeleteDeckAsync(DeckDeleteRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.DeleteDeck(request));

    public Task<ScheduleDto> ScheduleAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.Schedule());

    // ---- v4：强制模式 / 任务包 / 监督人（训练模式只做本地演示，不产生强制效果） ----

    public Task<InviteDto> CreateInvitationAsync(InviteRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.CreateInvitation(request));

    public Task<RegisterInviteResultDto> RegisterInvitationAsync(RegisterInviteRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.RegisterInvitation(request));

    public Task<TaskImportResultDto> ImportTaskAsync(TaskImportRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.ImportTask(request));

    public Task<GoalDto> GoalTodayAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.GoalToday());

    public Task<GoalDto> SetSelfGoalAsync(SelfGoalRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.SetSelfGoal(request));

    public Task<ForcedModeStatusDto> ForcedStatusAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.ForcedStatus());

    public Task<ForcedModePreviewDto> PreviewForcedModeAsync(ForcedModeEnableRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.PreviewForcedMode(request));

    public Task<ForcedModeStatusDto> EnableForcedModeAsync(ForcedModeEnableRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.EnableForcedMode(request));

    public Task<ForcedModeStatusDto> ExtendEndDateAsync(EndDateRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.ExtendEndDate(request));

    public Task<CloseChallengeDto> CreateCloseChallengeAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.CreateCloseChallenge());

    public Task<CloseResultDto> SubmitCloseResponseAsync(CloseSubmitRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.SubmitCloseResponse(request));

    public Task<UnlockTicketResultDto> UnlockWithTicketAsync(UnlockTicketRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.UnlockWithTicket(request));

    public Task<RevokeKeyResultDto> RevokeKeyAsync(RevokeKeyRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.RevokeKey(request));
    public Task<ScheduleDto> SetScheduleAsync(SetScheduleRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.SetScheduleByUser(request));

    public Task<LearningSettingsDto> SetLearningSettingsAsync(LearningSettingsDto request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.SetLearningSettings(request));
    public Task<TestStateDto> TestStateAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.TestState());

    public Task<TestStateDto> StartTestAsync(string sessionId, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.StartTest(new TestStartRequest { SessionId = sessionId }));

    public Task<TestAnswerResult> AnswerTestAsync(TestAnswerRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.AnswerTest(request));

    public Task<DeckInfoDto> ImportDeckAsync(DeckImportRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(_engine.ImportDeck(request));

    private async Task TickLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                try
                {
                    _engine.Tick();
                }
                catch (Exception)
                {
                    // 训练模式下的 tick 异常不应结束界面；下一周期继续。
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
        _engine.Dispose();
    }
}