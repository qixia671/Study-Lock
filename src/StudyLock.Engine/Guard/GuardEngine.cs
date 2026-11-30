using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using StudyLock.Core.Config;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;
using StudyLock.Core.Security;
using StudyLock.Core.Srs;
using StudyLock.Core.Time;
using StudyLock.Engine.Net;
using StudyLock.Engine.Notify;
using StudyLock.Engine.Security;
using StudyLock.Engine.Storage;

namespace StudyLock.Engine.Guard;

/// <summary>服务端拒绝请求时抛出的业务异常；管道层会把它转成 RpcResponse.Fail。</summary>
public sealed class GuardException : Exception
{
    public GuardException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>拉起/检查学习界面的抽象。服务端用 WTS + CreateProcessAsUser 实现，测试用假实现。</summary>
public interface IAppLauncher
{
    bool IsRunning();

    bool TryLaunch(out string? error);
}

public sealed class NullAppLauncher : IAppLauncher
{
    public bool IsRunning() => false;

    public bool TryLaunch(out string? error)
    {
        error = "当前环境没有配置学习界面启动器。";
        return false;
    }
}

/// <summary>
/// 守卫引擎：锁定状态的唯一权威。服务进程里跑一个，界面在没有服务时也能用内嵌实例做训练模式。
/// 所有对外方法都在同一把锁内执行，可以被多个管道连接并发调用。
/// </summary>
public sealed partial class GuardEngine : IDisposable
{
    private const string MetaArmed = "lock.armed";
    private const string MetaHardLockEnd = "lock.hard_end";
    private const string MetaMaintenanceUntil = "maintenance.until";
    private const string MetaHighWater = "clock.high_water";
    private const string MetaLastClockWarn = "clock.warned";
    private const string MetaLastNetSync = "net.last_sync";
    private const string MetaAutoSessionDay = "session.auto_day";
    private const string MetaSelectedDeck = "study.deck";
    private const string MetaFloorWords = "target.floor.words";
    private const string MetaFloorMinutes = "target.floor.minutes";
    private const string MetaIntegrityWarned = "integrity.warned";
    private const string MetaLastViolationAt = "violation.last_at";
    private const string MetaReleaseReminderDay = "release.reminder_day";

    // 武装计时与"今日已完成"：完成任务后解除武装，下个时段再按配置自动重新武装。
    private const string MetaArmLimitedDay = "arm.limited_day";
    private const string MetaArmStarted = "arm.started_at";
    private const string MetaDoneDay = "session.done_day";
    private const string MetaAutoArm = "lock.auto_arm";

    // 开发构建专用（--dev-arm）：标记存在说明上次临时锁定没有正常解除，启动时必须立即撤防。
    private const string MetaDevArmMarker = "dev.arm_marker";
    private const string MetaDevArmUntil = "dev.arm_until";

    private readonly object _gate = new();
    private readonly AppPaths _paths;
    private readonly SqliteStore _store;
    private readonly HmacSigner _signer;
    private readonly IClock _clock;
    private readonly ILogger<GuardEngine>? _log;
    private readonly TimeGuard _time;
    private readonly NetworkTimeProvider? _network;
    private readonly Dictionary<string, DateTimeOffset> _recentNotifications = new(StringComparer.Ordinal);

    private GuardOptions _options;
    private INotifier _notifier;
    private IAppLauncher _launcher;
    private StudySession? _session;
    private DateTimeOffset? _appLastSeen;
    private DateTimeOffset? _missingSince;
    private bool _missingReported;
    private bool _appSeenRunning;
    private Guid _appSessionId;
    private DateTimeOffset? _lastNetSyncAttempt;
    private long _lastTickMono = -1;
    private long _studiedCarryMs;
    private Guid _studyTimeSessionId;
    private string? _lastError;
    private bool _started;
    private long _devArmDeadlineMono = -1;
    private DateTimeOffset? _devArmUntilUtc;
    private ScheduleOptions? _devScheduleBackup;

    public GuardEngine(
        AppPaths paths,
        GuardOptions options,
        SqliteStore store,
        ISecretStore secretStore,
        IClock? clock = null,
        ILogger<GuardEngine>? logger = null,
        IAppLauncher? launcher = null,
        INotifier? notifier = null,
        NetworkTimeProvider? networkTime = null)
    {
        _paths = paths;
        _options = options;
        _store = store;
        _store.Initialize();
        _signer = new HmacSigner(secretStore.GetOrCreateHmacKey());
        _clock = clock ?? new SystemClock();
        _log = logger;
        _launcher = launcher ?? new NullAppLauncher();
        _network = networkTime;
        _notifier = notifier ?? CompositeNotifier.FromOptions(options, paths, (channel, ex) => _log?.LogWarning(ex, "通知渠道 {Channel} 发送失败", channel));
        _time = new TimeGuard(_store.GetMetaTime(MetaHighWater) ?? DateTimeOffset.MinValue.AddYears(1));
        _lastTickMono = _clock.MonotonicMs;
    }

    public AppPaths Paths => _paths;

    public GuardOptions Options => _options;

    public DateTimeOffset Now => _clock.UtcNow;

    public bool HasActiveSession
    {
        get
        {
            lock (_gate)
            {
                return _session is { IsOpen: true };
            }
        }
    }

    public string? LastError
    {
        get
        {
            lock (_gate)
            {
                return _lastError;
            }
        }
    }

    public void SetLauncher(IAppLauncher launcher)
    {
        lock (_gate)
        {
            _launcher = launcher;
        }
    }

    public void SetNotifier(INotifier notifier)
    {
        lock (_gate)
        {
            _notifier = notifier;
        }
    }

    /// <summary>是否处于开发构建的临时锁定中（--dev-arm）。Release 构建永远是 false。</summary>
    public bool IsDevArmed
    {
        get
        {
            lock (_gate)
            {
                return _devArmDeadlineMono >= 0;
            }
        }
    }

    /// <summary>开发锁定自动解除的时刻；未启用时为 null。</summary>
    public DateTimeOffset? DevArmUntil
    {
        get
        {
            lock (_gate)
            {
                return _devArmUntilUtc;
            }
        }
    }

#if DEBUG
    /// <summary>
    /// 【仅 Debug 构建】武装一个带自动解除的临时锁定，用于在本机体验/调试全屏锁定。
    /// 同时把时间窗临时改成全天，避免"武装了但不在窗口内"的误判；解除时恢复原时间窗。
    /// 只有服务宿主（且必须是 --console + 独立 --data 目录）会调用它；Release 构建里这个方法不存在。
    /// </summary>
    public string DevArm(int minutes)
    {
        lock (_gate)
        {
            minutes = Math.Clamp(minutes, 1, 30);
            var now = _clock.UtcNow;

            _devScheduleBackup ??= _options.Schedule.Clone();
            _options.Schedule = new ScheduleOptions
            {
                Enabled = true,
                StartTime = "00:00",
                EndTime = "23:59",
                Days = new List<int> { 1, 2, 3, 4, 5, 6, 7 },
            };

            _store.SetMetaTime(MetaMaintenanceUntil, null);
            SetArmedLocked(true, now);
            _devArmDeadlineMono = _clock.MonotonicMs + minutes * 60_000L;
            _devArmUntilUtc = now.AddMinutes(minutes);
            _store.SetMeta(MetaDevArmMarker, "1");
            _store.SetMetaTime(MetaDevArmUntil, _devArmUntilUtc.Value);

            // 今天可能已经锁过一次；开发锁定要立刻生效，所以清掉当天标记。
            _store.SetMeta(MetaAutoSessionDay, null);
            EnsureAutoSessionLocked(now);

            _log?.LogWarning("开发锁定已启用：{Minutes} 分钟后自动解除（{Until:HH:mm:ss}）。", minutes, _devArmUntilUtc.Value.ToLocalTime());
            return $"开发锁定已启用：{minutes} 分钟后自动解除（{_devArmUntilUtc.Value.ToLocalTime():HH:mm:ss} 本地时间）。";
        }
    }
#endif

    /// <summary>解除开发锁定（到期、启动时发现残留标记、或停止服务时调用）。不会记违约。</summary>
    private void DisarmDevLocked(string reason, bool endSession)
    {
        _devArmDeadlineMono = -1;
        _devArmUntilUtc = null;

        if (_devScheduleBackup is not null)
        {
            _options.Schedule = _devScheduleBackup;
            _devScheduleBackup = null;
        }

        if (endSession && _session is { IsOpen: true } session)
        {
            session.Status = SessionStatus.MaintenanceCleared;
            session.EndedUtc = _clock.UtcNow;
            session.LastAbandonReason = "开发锁定自动解除";
            SaveSessionLocked(session);
            _session = null;
            _missingSince = null;
            _missingReported = false;
        }

        SetArmedLocked(false, _clock.UtcNow);
        _store.SetMetaTime(MetaHardLockEnd, null);
        _store.SetMeta(MetaDevArmMarker, null);
        _store.SetMetaTime(MetaDevArmUntil, null);

        _log?.LogWarning("开发锁定已解除：{Reason}", reason);
        NotifyLocked(new GuardNotification(
            "开发锁定已解除",
            reason,
            NotificationLevel.Warning,
            DedupKey: "dev-disarm"));
    }

    /// <summary>
    /// 启动引擎。服务重启时若还有未完成会话，按方案记一次"会话期间重启"违约并继续锁定。
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started)
            {
                return;
            }

            _store.Initialize();
            SeedBuiltInDeckLocked();

            // 开发锁定如果没正常解除（服务被杀/崩溃），启动时立即撤防，绝不让临时锁定变成常驻。
            var devMarkerRecovered = !string.IsNullOrEmpty(_store.GetMeta(MetaDevArmMarker));
            if (devMarkerRecovered)
            {
                _log?.LogWarning("检测到上次开发锁定未正常解除，启动时自动撤防。");
            }

            var stored = _store.GetOpenSession();
            if (stored is not null)
            {
                LoadSessionIntegrityLocked(stored);
            }

            _session = stored;
            RestoreSupervisorRequirementLocked(_clock.UtcNow);
            EnforceHardEndLocked(_clock.UtcNow);
            stored = _session;
            if (stored is not null)
            {
                // 训练会话没有契约效力：跨天还挂着只会让「今日」显示昨天的进度，
                // 也会让设置页误以为有会话在跑。换个本地日期或超过 12 小时没继续
                // 就悄悄结束（不记违约）。
                if (stored is { TrainingMode: true })
                {
                    var lastTouched = stored.LastHeartbeatUtc ?? stored.StartedUtc;
                    var stale = _clock.UtcNow - lastTouched > TimeSpan.FromHours(12)
                        || stored.StartedUtc.ToLocalTime().Date < _clock.UtcNow.ToLocalTime().Date;
                    if (stale)
                    {
                        stored.Status = SessionStatus.Abandoned;
                        stored.EndedUtc = _clock.UtcNow;
                        stored.LastAbandonReason = "训练会话超过 12 小时没有继续，启动时自动结束。";
                        SaveSessionLocked(stored);
                        _log?.LogInformation("已结束过期的训练会话 {SessionId}", stored.Id);
                        _session = null;
                        stored = null;
                    }
                }

                if (stored is { TrainingMode: false, StudyWithoutLock: false } && !devMarkerRecovered)
                {
                    // 方案要求：Windows 更新等"系统发起的正常关机/重启"不计违约。
                    // 依据事件日志 1074（进程请求关机）与 6006（事件日志服务正常停止）判断。
                    var lastAlive = stored.LastHeartbeatUtc ?? stored.StartedUtc;
                    var cleanShutdown = WasSystemShutdownSince(lastAlive);
                    if (cleanShutdown)
                    {
                        _log?.LogInformation("检测到系统正常关机/重启（事件 1074/6006），本次恢复不计违约。");
                    }
                    else
                    {
                        RecordViolationLocked(
                            ViolationKind.RestartDuringSession,
                            "守卫服务启动时发现会话尚未完成（重启/关机或服务被停止），继续锁定并记一次违约。",
                            stored);
                    }
                }

                if (stored is not null)
                {
                    _log?.LogWarning("恢复未完成会话 {SessionId}，状态 {Status}，剩余 {Remaining} 分钟",
                        stored.Id, stored.Status, stored.RemainingMs / 60000);

                    // 服务重启后立刻把界面拉回来，别等看门狗去"发现进程不在"。
                    TryStartAppLocked(stored, _clock.UtcNow);
                }
            }

            if (devMarkerRecovered)
            {
                DisarmDevLocked("上次开发锁定未正常解除（服务被杀/崩溃），启动时已自动撤防。", endSession: _session is { IsOpen: true });
            }

            _started = true;
            EnsureAutoSessionLocked(_clock.UtcNow);
        }
    }

    /// <summary>由服务主循环每 TickSeconds 调用。</summary>
    public void Tick()
    {
        lock (_gate)
        {
            var wall = _clock.UtcNow;
            var mono = _clock.MonotonicMs;
            var elapsedMs = _lastTickMono < 0 ? 0 : Math.Max(0, mono - _lastTickMono);
            _lastTickMono = mono;
            elapsedMs = Math.Min(elapsedMs, 10 * 60_000L);

            ObserveClockLocked(wall, mono);

            // 开发锁定的硬超时：到点一定撤防，避免把开发机锁死。
            if (_devArmDeadlineMono >= 0 && mono >= _devArmDeadlineMono)
            {
                DisarmDevLocked("开发锁定已到期，自动解除武装并结束当前会话。", endSession: true);
            }

            // 武装时间上限：到点必须解除，否则用户会被无限期锁着。
            EnforceHardEndLocked(wall);
            EnforceArmLimitLocked(wall);

            if (_session is { IsOpen: true } review && (review.IsDailyReview || review.StudyWithoutLock) && IsSessionStale(review, wall))
            {
                CloseStaleSessionLocked(review, wall);
            }

            if (_session is { IsOpen: true } session)
            {
                ProcessSessionTickLocked(session, elapsedMs, wall);
            }
            else if (_session is not null && !_session.IsOpen)
            {
                _session = null;
                _missingSince = null;
                _missingReported = false;
            }

            if (_session is null)
            {
                EnsureDailyArmLocked(wall);
                EnsureAutoSessionLocked(wall);
            }

            var lastNet = _store.GetMetaTime(MetaLastNetSync);
            if (_network is not null
                && (lastNet is null || wall - lastNet.Value > TimeSpan.FromMinutes(Math.Max(1, _options.NetworkTimeSyncMinutes)))
                && (_lastNetSyncAttempt is null || wall - _lastNetSyncAttempt.Value > TimeSpan.FromMinutes(5)))
            {
                _lastNetSyncAttempt = wall;
                _ = Task.Run(() => SyncNetworkTimeAsync());
            }
        }
    }

    private void EnforceHardEndLocked(DateTimeOffset now)
    {
        var extra = _session is { IsOpen: true, IsExtraStudy: true } ? _session : null;
        var end = extra is null ? HardLockEndLocked() : GetExtraHardEndLocked(extra);
        if ((extra is not null || IsArmedNow(now)) && end is { } deadline && now >= deadline)
        {
            SetArmedLocked(false, now);
            ReleaseOpenLockedSession(now, "强制模式已到期，自动解除。");
        }
    }

    private bool ReleaseOpenLockedSession(DateTimeOffset now, string reason)
    {
        if (_session is not { IsOpen: true, TrainingMode: false, StudyWithoutLock: false } session)
        {
            return false;
        }

        session.Status = SessionStatus.AutoReleased;
        session.EndedUtc = now;
        session.AbandonPending = false;
        session.CooldownRemainingMs = 0;
        session.LastAbandonReason = reason;
        SaveSessionLocked(session);
        _session = null;
        return true;
    }

    /// <summary>单轮锁定到达武装上限时自动解除。</summary>
    private void EnforceArmLimitLocked(DateTimeOffset now)
    {
        if (!IsLockedNowLocked(now) || _options.ArmLimitMinutes <= 0)
        {
            return;
        }

        var started = _session is { IsExtraStudy: true } extra ? extra.StartedUtc : _store.GetMetaTime(MetaArmStarted);
        if (started is null)
        {
            _store.SetMetaTime(MetaArmStarted, now);
            return;
        }

        if (now - started.Value < TimeSpan.FromMinutes(_options.ArmLimitMinutes))
        {
            return;
        }

        // 今天不再重新武装：否则解除后下一秒又会自动武装回去。
        if (!UsesManualForcedModeLocked() && _session?.IsExtraStudy != true)
        {
            _store.SetMeta(MetaArmLimitedDay, ScheduleMath.DayKey(now));
            _store.SetMeta(MetaAutoSessionDay, string.Empty);
        }

        SetArmedLocked(false, now);

        ReleaseOpenLockedSession(now, "本次武装到达时间上限，自动解除。");

        _log?.LogInformation("武装到达时间上限（{Minutes} 分钟），已自动解除。", _options.ArmLimitMinutes);
        NotifyLocked(new GuardNotification(
            "本次锁定已到时间上限",
            $"这次武装已经持续 {_options.ArmLimitMinutes} 分钟，已自动解除。",
            NotificationLevel.Warning,
            DedupKey: "arm-limit-" + ScheduleMath.DayKey(now)));
    }

    /// <summary>
    /// 今天完成过任务、第二天又进入锁定时段：自动重新武装（除非用户手动关掉了强制模式）。
    /// </summary>
    private void EnsureDailyArmLocked(DateTimeOffset now)
    {
        // 注意：这里不能看 StartAppOnLock —— 那是"要不要自动拉起界面"，与武装无关。
        if (UsesManualForcedModeLocked() || IsArmedNow(now) || InMaintenanceNow(now) || !_options.AutoRearmDaily)
        {
            return;
        }

        if (!string.Equals(_store.GetMeta(MetaAutoArm) ?? "1", "1", StringComparison.Ordinal))
        {
            return;
        }

        var end = HardLockEndLocked();
        if (end is null || now >= end.Value)
        {
            return;
        }

        var day = ScheduleMath.DayKey(now);
        if (_store.GetMeta(MetaDoneDay) == day || _store.GetMeta(MetaArmLimitedDay) == day
            || !ScheduleMath.InWindow(_options, now))
        {
            return;
        }

        SetArmedLocked(true, now);
        _log?.LogInformation("进入锁定时段，自动重新武装。");
        NotifyLocked(new GuardNotification(
            "进入锁定时段",
            "到了你设定的锁定时段，强制模式已重新开启。完成今天的任务后会自动解除。",
            NotificationLevel.Info,
            DedupKey: "auto-arm-" + ScheduleMath.DayKey(now)));
    }

    private void ProcessSessionTickLocked(StudySession session, long elapsedMs, DateTimeOffset wall)
    {
        if (elapsedMs > 0)
        {
            session.RemainingMs = Math.Max(0, session.RemainingMs - elapsedMs);
        }

        if (session.AbandonPending)
        {
            session.CooldownRemainingMs = Math.Max(0, session.CooldownRemainingMs - elapsedMs);
        }

        if (_studyTimeSessionId != session.Id)
        {
            _studyTimeSessionId = session.Id;
            _studiedCarryMs = 0;
        }

        IReadOnlyList<(string Day, int Seconds)>? studyTime = null;
        // 只有"界面活着 + 用户没有闲置"的时间才算有效学习时长。
        var heartbeatFresh = session.LastHeartbeatUtc is { } hb
            && wall - hb <= TimeSpan.FromSeconds(Math.Max(5, _options.HeartbeatTimeoutSeconds));
        if (heartbeatFresh && session.LastClientIdleSeconds < _options.IdlePauseSeconds)
        {
            _studiedCarryMs += elapsedMs;
            var whole = (int)(_studiedCarryMs / 1000);
            if (whole > 0)
            {
                session.StudiedSeconds += whole;
                _studiedCarryMs -= whole * 1000L;
                var localWall = wall.ToLocalTime();
                var day = ScheduleMath.DayKey(wall);
                var todaySeconds = Math.Min(whole, (int)localWall.TimeOfDay.TotalSeconds);
                if (todaySeconds == whole)
                {
                    studyTime = [(day, whole)];
                }
                else
                {
                    var previousDay = localWall.Date.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    studyTime = todaySeconds == 0
                        ? [(previousDay, whole)]
                        : [(previousDay, whole - todaySeconds), (day, todaySeconds)];
                }
            }
        }

        if (session.Contract.RemainingStudySeconds(session.StudiedSeconds) == 0
            && (session.TestPassed || session.Contract.Target == ContractTarget.StudyMinutes))
        {
            CompleteSessionLocked(session, wall, "契约目标已达成");
            SaveSessionLocked(session, studyTime: studyTime);
            return;
        }

        WatchdogLocked(session, wall);
        CheckReleaseDeadlineLocked(session, wall);
        MaybeRemindReleaseLocked(session, wall);
        CheckTimeoutLocked(session, wall);
        SaveSessionLocked(session, studyTime: studyTime);
    }

    /// <summary>
    /// 会话开始（以及服务重启恢复会话）时立刻拉起界面。
    /// 之前的实现只等看门狗发现"进程不在"，结果会话建立后 5 秒内就会被记一次
    /// AppKilled —— 那时界面根本还没来得及启动。
    /// </summary>
    private void TryStartAppLocked(StudySession session, DateTimeOffset now)
    {
        if (!_options.StartAppOnLock || session.TrainingMode || session.StudyWithoutLock)
        {
            return;
        }

        if (_launcher.IsRunning())
        {
            _appSeenRunning = true;
            _missingSince = null;
            return;
        }

        if (_launcher.TryLaunch(out var error))
        {
            session.AppLaunchAttempts++;
            session.LastLaunchUtc = now;
            _missingSince = null;
            _log?.LogInformation("会话开始，已拉起学习界面");
            return;
        }

        if (!string.IsNullOrEmpty(error))
        {
            _lastError = "拉起学习界面失败：" + error;
            _log?.LogWarning("会话开始时未能拉起学习界面：{Error}", error);
            if (error.Contains("哈希", StringComparison.Ordinal))
            {
                RecordViolationLocked(ViolationKind.AppBinaryMismatch, error, session);
            }
        }
    }

    private void WatchdogLocked(StudySession session, DateTimeOffset wall)
    {
        if (!_options.StartAppOnLock || session.TrainingMode || session.StudyWithoutLock)
        {
            return;
        }

        // 每个会话单独统计"界面是否真的运行过"：只有先看到它跑起来，
        // 之后的消失才算"被强杀/崩溃"，否则只是还没启动成功（不能记违约）。
        if (_appSessionId != session.Id)
        {
            _appSessionId = session.Id;
            _appSeenRunning = false;
        }

        if (_launcher.IsRunning())
        {
            _appSeenRunning = true;
            _missingSince = null;
            _missingReported = false;
            return;
        }

        _missingSince ??= wall;
        var missingFor = wall - _missingSince.Value;
        if (missingFor < TimeSpan.FromSeconds(3))
        {
            return;
        }

        var backoff = TimeSpan.FromSeconds(Math.Min(_options.WatchdogMaxBackoffSeconds, 5 + session.AppLaunchAttempts * 5));
        if (session.LastLaunchUtc is { } lastLaunch && wall - lastLaunch < backoff)
        {
            return;
        }

        if (!_missingReported)
        {
            _missingReported = true;

            // 只有"本来在运行、然后消失"才算被强杀。还没启动成功（例如登录桌面
            // 过程较慢、或第一次拉起失败）时消失，只是启动问题，不该记违约。
            if (_appSeenRunning)
            {
                RecordViolationLocked(
                    ViolationKind.AppKilled,
                    "学习界面不在运行（被结束或崩溃），看门狗已重新拉起。",
                    session);
                NotifyLocked(new GuardNotification(
                    "学习界面被结束",
                    "看门狗检测到学习界面进程消失，已重新拉起并记录一次违约。",
                    NotificationLevel.Critical,
                    DedupKey: "app-killed"));
            }
            else
            {
                _log?.LogWarning("学习界面迟迟没有启动，看门狗重新拉起（不计违约）。");
            }
        }

        if (_launcher.TryLaunch(out var error))
        {
            session.AppLaunchAttempts++;
            session.LastLaunchUtc = wall;
            _log?.LogInformation("看门狗拉起学习界面（第 {Attempt} 次）", session.AppLaunchAttempts);
        }
        else
        {
            _lastError = "拉起学习界面失败：" + error;
            _log?.LogError("拉起学习界面失败：{Error}", error);
            if (error is not null && error.Contains("哈希", StringComparison.Ordinal))
            {
                RecordViolationLocked(ViolationKind.AppBinaryMismatch, error, session);
            }
        }
    }

    private void CheckTimeoutLocked(StudySession session, DateTimeOffset wall)
    {
        if (session.RemainingMs > 0 || !session.IsOpen)
        {
            return;
        }

        if (session.IsDailyReview || session.StudyWithoutLock)
        {
            CloseStaleSessionLocked(session, wall);
            return;
        }

        session.Status = SessionStatus.TimedOut;
        session.EndedUtc = wall;
        RecordViolationLocked(
            ViolationKind.SessionTimeout,
            $"达到单次最长时限 {session.Contract.MaxDurationMinutes} 分钟，安全解锁。",
            session);
        if (session.IsExtraStudy)
        {
            SetArmedLocked(false, wall);
        }
        else
        {
            _store.SetMeta(MetaAutoSessionDay, ScheduleMath.DayKey(wall));
        }
        NotifyLocked(new GuardNotification(
            "达到单次最长时限",
            $"本次契约 {session.Contract.Summary()} 已到达 {session.Contract.MaxDurationMinutes} 分钟上限，已自动解锁。",
            NotificationLevel.Warning,
            DedupKey: "session-timeout"));
        SaveSessionLocked(session);
    }

    private void CheckReleaseDeadlineLocked(StudySession session, DateTimeOffset wall)
    {
        if (session.ReleaseState != ReleaseState.Waiting || session.ReleaseDeadlineUtc is not { } deadline)
        {
            return;
        }

        if (wall < deadline)
        {
            return;
        }

        session.ReleaseState = ReleaseState.AutoReleased;
        session.ReleaseDecisionNote = "等待期内无人否决，到期自动释放。";
        session.Status = SessionStatus.AutoReleased;
        session.EndedUtc = wall;
        SetArmedLocked(false, wall);
        NotifyLocked(new GuardNotification(
            "等待期结束，已自动释放",
            "延迟释放申请在等待期内没有被否决，锁定模式已解除。",
            NotificationLevel.Warning,
            DedupKey: "release-auto"));
        SaveSessionLocked(session);
    }

    /// <summary>等待期内每天提醒一次搭子（方案要求"等待期每天通知搭子"）。</summary>
    private void MaybeRemindReleaseLocked(StudySession session, DateTimeOffset wall)
    {
        if (session.ReleaseState != ReleaseState.Waiting || !_options.DailyBuddyReminder)
        {
            return;
        }

        var day = ScheduleMath.DayKey(wall);
        if (string.Equals(_store.GetMeta(MetaReleaseReminderDay), day, StringComparison.Ordinal))
        {
            return;
        }

        _store.SetMeta(MetaReleaseReminderDay, day);
        var remain = session.ReleaseDeadlineUtc is { } deadline
            ? $"距离自动释放还有 {Math.Max(0, (int)Math.Ceiling((deadline - wall).TotalDays))} 天。"
            : "等待搭子确认。";
        NotifyLocked(new GuardNotification(
            "延迟释放申请仍在等待",
            $"有人提交了延迟释放申请，{remain}如果认为理由不成立，请用管理工具否决。",
            NotificationLevel.Warning,
            DedupKey: "release-reminder-" + day));
    }

    /// <summary>
    /// 检查系统日志里是否有"正常关机/重启"记录（1074 进程请求、6006 事件日志服务停止）。
    /// 读不到或没有权限时一律返回 false（宁可多记一次违约，也不放过强杀）。
    /// </summary>
    private static bool WasSystemShutdownSince(DateTimeOffset since)
    {
        try
        {
            var from = since.UtcDateTime.AddMinutes(-2);
            using var log = new EventLog("System", Environment.MachineName);
            var entries = log.Entries;
            var checkedCount = 0;
            for (var i = entries.Count - 1; i >= 0 && checkedCount < 500; i--, checkedCount++)
            {
                var entry = entries[i];
                if (entry.TimeGenerated < from)
                {
                    break;
                }

                if (entry.InstanceId is 1074 or 6006 or 1075)
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
            // 没有读取系统日志的权限（标准用户）时，保守地按"非正常关机"处理。
        }

        return false;
    }

    // ------------------------------------------------------------------ 会话开始

    public SessionViewDto StartSession(StartSessionRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            if (_session is { IsOpen: true } existing)
            {
                if (!IsSessionStale(existing, now))
                {
                    if (request.ExtraNewWords is not null)
                    {
                        throw new GuardException("session_in_progress", "请先结束当前学习再开始加练。");
                    }

                    return BuildViewLocked(existing, now);
                }

                // 开场超过 12 小时还没结束的会话不能继续用，也不能一直占着"进行中"
                // 把下一次"开始训练"挡回去。这里直接结束它，下面照常新建会话。
                CloseStaleSessionLocked(existing, now);
            }

            if (request.ExtraNewWords is { } count)
            {
                var extra = CreateExtraStudyLocked(count, now);
                SaveSessionLocked(extra);
                _session = extra;
                TryStartAppLocked(extra, now);
                return BuildViewLocked(extra, now);
            }

            if (request.RepeatDailyTask)
            {
                var review = CreateDailyReviewLocked(now);
                SaveSessionLocked(review);
                _session = review;
                return BuildViewLocked(review, now);
            }

            var training = request.TrainingMode;
            if (training && !_options.AllowTrainingMode)
            {
                throw new GuardException("training_disabled", "管理员已关闭训练模式。");
            }

            var lockRound = !training && !InMaintenanceNow(now) && (IsArmedNow(now)
                || (UsesManualForcedModeLocked() && IsModeEnabledLocked(now)));
            if (!training && !lockRound && !request.UseLearningDefaults)
            {
                throw new GuardException("not_armed", "请从「今日」开始学习。");
            }

            if (request.UseLearningDefaults && !training && _store.GetMeta(MetaDoneDay) == ScheduleMath.DayKey(now))
            {
                throw new GuardException("today_completed", "今日任务已完成，可以再次复习或加练新词。");
            }

            var session = CreateSessionLocked(request.UseLearningDefaults && !training ? DefaultSessionRequest() : request,
                training, now, studyWithoutLock: !training && !lockRound);

            SaveSessionLocked(session);
            _session = session;
            if (lockRound)
            {
                SetArmedLocked(true, now);
            }
            TryStartAppLocked(session, now);
            _log?.LogInformation("开始会话 {SessionId}：{Contract}", session.Id, session.Contract.Summary());
            return BuildViewLocked(session, now);
        }
    }

    private StudySession CreateSessionLocked(StartSessionRequest request, bool training, DateTimeOffset now, bool studyWithoutLock = false)
    {
        // v4：本人自设目标 + 任务包取最严；武装后这些下限只能加不能减。
        var goal = training ? null : BuildGoalLocked(now, includeFloorFallback: false);
        var goalDeckId = string.IsNullOrWhiteSpace(goal?.DeckId) ? null : goal!.DeckId;
        var deck = ResolveDeckLocked(goalDeckId ?? request.DeckId, request.DeckCardsJson);
        var spec = BuildContractLocked(request, training, now, goal, deck, includeEndDate: !studyWithoutLock);
        if (!training && !studyWithoutLock && UsesManualForcedModeLocked()
            && spec.EffectiveStudyMinutes >= SessionLockLimitMinutes(spec))
        {
            throw new GuardException("study_time_exceeds_lock_limit",
                $"有效学习目标至少需要 {spec.EffectiveStudyMinutes} 分钟，请先提高单次锁定上限。");
        }

        DailyWordPlan? plan = null;
        if (!training && spec.Target == ContractTarget.MasteryWords)
        {
            plan = BuildDailyWordPlanLocked(deck, spec.TargetWords, now, _options.StudyOrder);
            if (plan.NewCardIds.Count + plan.ReviewCardIds.Count == 0)
            {
                throw new GuardException("no_words_today", "这个词库今天没有新词或到期复习词。");
            }

            _store.SetMeta(DailyPlanPrefix + deck.Id, JsonDefaults.Serialize(plan));
        }

        // 目标只增不减：记住本轮使用过的目标。
        if (!training)
        {
            _store.SetMeta(MetaFloorWords, spec.TargetWords.ToString(CultureInfo.InvariantCulture));
            _store.SetMeta(MetaFloorMinutes, spec.EffectiveStudyMinutes.ToString(CultureInfo.InvariantCulture));
        }

        return new StudySession
        {
            Id = Guid.NewGuid(),
            StartedUtc = now,
            Contract = spec,
            DeckId = deck.Id,
            DeckName = deck.Name,
            TrainingMode = training,
            StudyWithoutLock = studyWithoutLock,
            StudyOrder = _options.StudyOrder,
            WordPlan = plan,
            Status = SessionStatus.Active,
            RemainingMs = spec.MaxDurationMinutes * 60_000L,
            LastClientIdleSeconds = 999,
        };
    }

    private ContractSpec BuildContractLocked(StartSessionRequest request, bool training, DateTimeOffset now, GoalDto? goal, DeckRecord deck, bool includeEndDate = true)
    {
        if (deck.Cards.Count < 3)
        {
            throw new GuardException("deck_too_small", "词库中的有效卡片少于 3 张，无法开始学习。");
        }

        if (goal?.RaisedByTask == true && goal.Words > deck.Cards.Count)
        {
            throw new GuardException("task_deck_too_small", $"任务要求 {goal.Words} 词，但词库「{deck.Name}」只有 {deck.Cards.Count} 词。");
        }

        var floorWords = training ? 0 : ReadIntMetaLocked(MetaFloorWords);
        var floorMinutes = training ? 0 : ReadIntMetaLocked(MetaFloorMinutes);
        var goalWords = goal?.Words ?? 0;
        var goalMinutes = goal?.Minutes ?? 0;
        var goalAccuracy = goal?.Accuracy ?? 0;
        var target = goalWords > 0 || goalAccuracy > 0
            ? ContractTarget.MasteryWords
            : goalMinutes > 0 ? ContractTarget.StudyMinutes : request.Goal;

        var targetWords = Math.Clamp(Math.Max(Math.Max(request.TargetWords, floorWords), goalWords), 3, Math.Min(500, deck.Cards.Count));
        var targetMinutes = Math.Clamp(Math.Max(request.TargetMinutes, floorMinutes), 5, 480);
        var requiredStudyMinutes = goalMinutes;
        var effectiveMinutes = target == ContractTarget.StudyMinutes
            ? Math.Max(targetMinutes, requiredStudyMinutes)
            : requiredStudyMinutes;
        var maxDuration = Math.Max(
            Math.Clamp(request.MaxDurationMinutes ?? _options.DefaultMaxDurationMinutes, 10, 720),
            effectiveMinutes > 0 ? effectiveMinutes + 5 : 0);

        const int masteryStreak = 2;

        // 需要的最小答题量不能超过"词库容量 × 掌握所需连对次数"，否则小词库永远做不完。
        var capacity = Math.Max(5, deck.Cards.Count * masteryStreak);
        var minAnswers = Math.Clamp(Math.Min(12, targetWords * masteryStreak), 5, capacity);

        var spec = new ContractSpec
        {
            Target = target,
            TargetWords = targetWords,
            MinAccuracy = Math.Clamp(Math.Max(request.MinAccuracy, goalAccuracy), 0.5, 1.0),
            TargetMinutes = targetMinutes,
            RequiredStudyMinutes = requiredStudyMinutes,
            MaxDurationMinutes = maxDuration,
            MasteryStreakRequired = masteryStreak,
            MinAnswersForAccuracy = minAnswers,
            HardLockEndUtc = includeEndDate ? HardLockEndLocked() : null,
        };

        var errors = spec.Validate(now);
        if (errors.Count > 0)
        {
            throw new GuardException("invalid_contract", string.Join(" ", errors));
        }

        return spec;
    }

    private DeckRecord ResolveDeckLocked(string? deckId, string? cardsJson)
    {
        if (!string.IsNullOrWhiteSpace(deckId))
        {
            var deck = FindDeckLocked(deckId);
            if (deck is null)
            {
                throw new GuardException("deck_not_found", $"找不到词库 {deckId}。");
            }

            return deck;
        }

        if (!string.IsNullOrWhiteSpace(cardsJson))
        {
            var result = Core.Import.VocabImporter.ImportText(cardsJson!, "inline");
            if (result.HasErrors || result.Cards.Count < 3)
            {
                throw new GuardException("deck_invalid", "临时词库内容无效：" + result.Summary());
            }

            return new DeckRecord { Id = "inline-" + Guid.NewGuid().ToString("N")[..8], Name = "临时词库", Cards = result.Cards, ImportedUtc = _clock.UtcNow };
        }

        return SelectedDeckLocked();
    }

    private DeckRecord? FindDeckLocked(string id) => BuiltInDeck.HasCatalogId(id)
        ? BuiltInDeck.Catalog.First(deck => deck.Id == id)
        : _store.GetDeck(id);

    private IEnumerable<DeckRecord> ListAvailableDecksLocked() =>
        BuiltInDeck.Catalog.Concat(_store.ListDecks().Where(deck => !BuiltInDeck.HasCatalogId(deck.Id)));

    private DeckRecord SelectedDeckLocked()
    {
        var selected = _store.GetMeta(MetaSelectedDeck);
        if (!string.IsNullOrWhiteSpace(selected) && FindDeckLocked(selected) is { Cards.Count: >= 3 } deck)
        {
            return deck;
        }

        // 升级时沿用旧版默认词库；已选词库失效时回到四级。
        var legacy = string.IsNullOrWhiteSpace(selected) ? _store.ListDecks()
            .Where(d => !d.IsBuiltIn && d.Cards.Count >= 3 && !BuiltInDeck.HasCatalogId(d.Id))
            .OrderBy(d => d.Name, StringComparer.Ordinal)
            .FirstOrDefault() : null;
        var fallback = legacy ?? BuiltInDeck.Catalog[0];
        _store.SetMeta(MetaSelectedDeck, fallback.Id);
        return fallback;
    }

    private void SeedBuiltInDeckLocked()
    {
        try
        {
            if (_store.ListDecks().Count > 0)
            {
                return;
            }

            var cards = Core.Import.VocabImporter.FromCsv(BuiltInDeck.Csv).Cards;
            _store.UpsertDeck(new DeckRecord
            {
                Id = BuiltInDeck.Id,
                Name = BuiltInDeck.Name,
                Cards = cards,
                ImportedUtc = _clock.UtcNow,
                IsBuiltIn = true,
            });
            _log?.LogInformation("初始化内置词库 {Name}（{Count} 词）", BuiltInDeck.Name, cards.Count);
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "初始化内置词库失败");
        }
    }

    // ------------------------------------------------------------------ 答题

    public AnswerResult Answer(AnswerRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = RequireSession(request.SessionId);
            if (!session.IsOpen)
            {
                return new AnswerResult
                {
                    Accepted = false,
                    RejectedReason = "会话已经结束：" + SessionStatusText.Describe(session.Status),
                    Status = session.Status,
                    SessionCompleted = session.Status == SessionStatus.Completed,
                    RemainingMs = session.RemainingMs,
                };
            }

            if (IsSessionStale(session, now))
            {
                // 超龄会话不再接受答题：结束它并告诉界面为什么，用户回「今日」重新开始即可。
                var staleMessage = CloseStaleSessionLocked(session, now);
                return new AnswerResult
                {
                    Accepted = false,
                    RejectedReason = staleMessage,
                    Status = session.Status,
                    RemainingMs = session.RemainingMs,
                };
            }

            var deck = GetDeckOrThrowLocked(session);
            var card = CardsInSession(session, deck).FirstOrDefault(c => string.Equals(c.Id, request.CardId, StringComparison.OrdinalIgnoreCase));
            if (card is null)
            {
                throw new GuardException("card_not_found", "这张卡片不在本轮学习任务中。");
            }

            var sessionId = session.Id.ToString("N");
            var quality = Math.Clamp(request.Quality, 0, 5);
            var reaction = Math.Clamp(request.ReactionMs, 0, 10 * 60_000);
            var tooFast = reaction > 0 && reaction < _options.MinAnswerIntervalMs;
            var serverTooFast = session.LastAnswerUtc is { } lastAt
                && (now - lastAt).TotalMilliseconds < _options.MinAnswerIntervalMs;
            var counted = !tooFast && !serverTooFast;
            var correct = quality >= 3;

            var sessionCards = _store.GetSessionCards(sessionId);
            sessionCards.TryGetValue(card.Id, out var cardState);
            cardState ??= new SessionCardState { CardId = card.Id };

            if (!counted)
            {
                // 点得太快（比如按住回车连点）：既不记进度、也不换卡 ——
                // 否则用户会看到"单词/计数在乱跳，但什么都没算"。
                EnsureIntroducedLocked(session, card.Id, now);
                _store.AddAnswer(new AnswerRecord
                {
                    SessionId = sessionId,
                    CardId = card.Id,
                    Quality = quality,
                    Correct = correct,
                    Counted = false,
                    AtUtc = now,
                    ReactionMs = reaction,
                });
                SaveSessionLocked(session);

                var currentState = _store.GetCardStates(deck.Id).GetValueOrDefault(card.Id) ?? SrsState.New(card.Id);
                return new AnswerResult
                {
                    Accepted = true,
                    Correct = correct,
                    Status = session.Status,
                    RemainingMs = session.RemainingMs,
                    NextCard = QaCard.From(new CardWithState
                    {
                        Card = card,
                        State = currentState,
                        Reason = "current",
                        SeenInSession = cardState.Seen,
                        Streak = cardState.Streak,
                    }),
                    Feedback = tooFast || serverTooFast
                        ? $"这次点得太快（间隔不足 {_options.MinAnswerIntervalMs} 毫秒），这张卡不计入统计；同一张卡会留在屏幕上，慢一点再点一次。"
                        : "这张卡不计入统计。",
                };
            }

            SrsState? newState = null;
            if (counted)
            {
                if (!session.TrainingMode)
                {
                    var states = _store.GetCardStates(deck.Id);
                    states.TryGetValue(card.Id, out var srs);
                    srs ??= SrsState.New(card.Id);
                    newState = EbbinghausScheduler.Review(srs, quality, now);
                    if (!ReferenceEquals(srs, newState))
                    {
                        _store.SaveCardState(deck.Id, newState, srs.LastReviewedUtc ?? now);
                    }
                }

                session.Answered++;
                if (correct)
                {
                    session.Correct++;
                }

                if (correct)
                {
                    cardState.Streak++;
                    if (cardState.Streak >= session.Contract.MasteryStreakRequired)
                    {
                        cardState.Mastered = true;
                    }
                }
                else
                {
                    cardState.Streak = 0;
                }

                cardState.LastCorrect = correct;
            }

            // 同一张卡只算一次"已引入"，不能用 ++，否则 Seen 会随着复习次数一路涨。
            cardState.Seen = Math.Max(1, cardState.Seen);
            cardState.LastShownUtc = now;
            _store.SaveSessionCard(sessionId, cardState);

            _store.AddAnswer(new AnswerRecord
            {
                SessionId = sessionId,
                CardId = card.Id,
                Quality = quality,
                Correct = correct,
                Counted = counted,
                AtUtc = now,
                ReactionMs = reaction,
            });

            if (counted)
            {
                session.LastAnswerUtc = now;
            }

            if (counted)
            {
                _store.AddDailyStats(ScheduleMath.DayKey(now), 0, 1, correct ? 1 : 0);
            }

            var progress = RecomputeProgressLocked(session, deck, out var complete);
            if (complete && session.IsOpen)
            {
                CompleteSessionLocked(session, now, "契约目标已达成");
            }

            SaveSessionLocked(session);

            var next = session.IsOpen ? PickCardLocked(session, deck, now, includeMastered: true) : null;
            if (next is not null)
            {
                EnsureIntroducedLocked(session, next.Card.Id, now);
            }

            return new AnswerResult
            {
                Accepted = true,
                Correct = correct,
                Status = session.Status,
                SessionCompleted = session.Status == SessionStatus.Completed,
                Progress = ProgressDto.From(progress, deck.Cards.Count),
                RemainingMs = session.RemainingMs,
                NextCard = next is null ? null : QaCard.From(next),
                Feedback = BuildFeedback(counted, correct, newState, session),
            };
        }
    }

    private static string BuildFeedback(bool counted, bool correct, SrsState? state, StudySession session)
    {
        if (!counted)
        {
            return "这次答得太快，不计入统计（慢一点，想清楚再答）。";
        }

        if (!correct)
        {
            return "没关系，这张卡稍后会再出现。";
        }

        if (state is null)
        {
            return "记住啦。";
        }

        return state.IntervalDays <= 1
            ? "记住啦，明天再来一次。"
            : $"记住啦，{state.IntervalDays} 天后再复习。";
    }

    // ------------------------------------------------------------------ 心跳与视图

    public HeartbeatResult Heartbeat(HeartbeatRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = _session;
            if (session is null || !SameId(session.Id, request.SessionId))
            {
                return new HeartbeatResult
                {
                    Active = false,
                    ForceQuit = true,
                    Status = session?.Status ?? SessionStatus.Abandoned,
                    Message = "会话不存在或已在服务端结束。",
                    ServerUtc = now,
                    ServerMonotonicMs = _clock.MonotonicMs,
                };
            }

            if (!session.IsOpen)
            {
                return new HeartbeatResult
                {
                    Active = false,
                    ForceQuit = true,
                    Status = session.Status,
                    Message = "会话已结束：" + SessionStatusText.Describe(session.Status),
                    ServerUtc = now,
                    ServerMonotonicMs = _clock.MonotonicMs,
                };
            }

            if (IsSessionStale(session, now))
            {
                // 界面还停在这个会话上时也要主动收尾，否则它每隔 2 秒心跳一次，
                // 会话会一直"活着"，用户却连一次答题都记不进去。
                var staleMessage = CloseStaleSessionLocked(session, now);
                return new HeartbeatResult
                {
                    Active = false,
                    ForceQuit = true,
                    Status = session.Status,
                    Message = staleMessage,
                    ServerMonotonicMs = _clock.MonotonicMs,
                    ServerUtc = now,
                };
            }

            session.LastHeartbeatUtc = now;
            session.HeartbeatMisses = 0;
            session.LastClientIdleSeconds = Math.Clamp(request.IdleSeconds, 0, 86_400);
            _appLastSeen = now;

            var deck = GetDeckOrThrowLocked(session);
            var progress = RecomputeProgressLocked(session, deck, out var complete);
            if (complete)
            {
                CompleteSessionLocked(session, now, "契约目标已达成");
            }

            SaveSessionLocked(session);

            var message = session.ReleaseState switch
            {
                ReleaseState.Waiting => $"延迟释放申请已提交，等待至 {session.ReleaseDeadlineUtc?.ToLocalTime():yyyy-MM-dd HH:mm}。",
                ReleaseState.Approved => "释放申请已通过。",
                ReleaseState.Rejected => "释放申请被否决，锁定继续。",
                _ => null,
            };

            return new HeartbeatResult
            {
                Active = session.IsOpen,
                Status = session.Status,
                RemainingMs = session.RemainingMs,
                MaxDurationMs = session.Contract.MaxDurationMinutes * 60_000L,
                CooldownRemainingMs = session.AbandonPending ? session.CooldownRemainingMs : 0,
                Message = message,
                ForceQuit = !session.IsOpen,
                ServerMonotonicMs = _clock.MonotonicMs,
                ServerUtc = now,
                Progress = ProgressDto.From(progress, deck.Cards.Count),
            };
        }
    }

    public SessionViewDto View()
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            if (_session is { IsOpen: true } session)
            {
                if (!IsSessionStale(session, now))
                {
                    return BuildViewLocked(session, now);
                }

                CloseStaleSessionLocked(session, now);
            }

            EnsureAutoSessionLocked(now);
            if (_session is { IsOpen: true } created)
            {
                return BuildViewLocked(created, now);
            }

            throw new GuardException("no_session", "当前没有进行中的学习会话。");
        }
    }

    private SessionViewDto BuildViewLocked(StudySession session, DateTimeOffset now)
    {
        var deck = GetDeckOrThrowLocked(session);
        var progress = RecomputeProgressLocked(session, deck, out var canComplete);
        var counts = _store.DeckCounts(deck.Id, now);
        var card = session.IsOpen ? PickCardLocked(session, deck, now, includeMastered: true) : null;
        if (card is not null)
        {
            // 展示出去的第一张卡也要算"已引入"，否则进度会从第 0 张开始，
            // 答完第一张又同时标记下一张，数字看起来一次跳两个。
            EnsureIntroducedLocked(session, card.Card.Id, now);
        }

        return new SessionViewDto
        {
            Session = ToDtoLocked(session),
            Progress = ProgressDto.From(progress, deck.Cards.Count),
            Card = card is null ? null : QaCard.From(card),
            CanComplete = canComplete,
            Test = TestStateLocked(session, now),
            IsLocked = IsLockedNowLocked(now) && !session.TrainingMode,
            DeckRemaining = Math.Max(0, deck.Cards.Count - counts.Mastered),
            DeckMastered = counts.Mastered,
            ServerMonotonicMs = _clock.MonotonicMs,
            ServerUtc = now,
        };
    }

    private SessionDto ToDtoLocked(StudySession session) => new()
    {
        Id = session.Id.ToString("N"),
        ContractSummary = session.Contract.Summary(),
        Target = session.Contract,
        DeckId = session.DeckId,
        DeckName = session.DeckName,
        StartedUtc = session.StartedUtc,
        Status = session.Status,
        StatusText = SessionStatusText.Describe(session.Status),
        RemainingMs = session.RemainingMs,
        MaxDurationMs = session.Contract.MaxDurationMinutes * 60_000L,
        CooldownRemainingMs = session.AbandonPending ? session.CooldownRemainingMs : 0,
        ViolationCount = session.Violations,
        TrainingMode = session.TrainingMode,
        IsDailyReview = session.IsDailyReview,
        IsExtraStudy = session.IsExtraStudy,
        WordCounts = DailyWordCountsDto.From(session.WordPlan),
        HardLockEndUtc = session.IsExtraStudy ? GetExtraHardEndLocked(session) : HardLockEndLocked(),
        ReleaseAccount = session.ReleaseState == ReleaseState.Waiting ? _options.BuddyName : null,
    };

    // ------------------------------------------------------------------ 卡片选择

    private CardWithState? PickCardLocked(StudySession session, DeckRecord deck, DateTimeOffset now, bool includeMastered = false)
    {
        var states = _store.GetCardStates(deck.Id);
        var sessionCards = _store.GetSessionCards(session.Id.ToString("N"));
        var all = new List<(VocabCard Card, SessionCardState? State)>();
        var candidates = new List<(VocabCard Card, SessionCardState? State)>();

        foreach (var card in CardsInStudyOrder(session, deck))
        {
            if (string.IsNullOrWhiteSpace(card.Id))
            {
                continue;
            }

            sessionCards.TryGetValue(card.Id, out var sc);
            all.Add((card, sc));
            if (sc is not { Mastered: true })
            {
                candidates.Add((card, sc));
            }
        }

        // 全部掌握但契约还没达成（例如正确率不够）时，允许复现已掌握的卡片来把正确率拉回来。
        if (candidates.Count == 0 && includeMastered)
        {
            candidates = all;
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        static DateTimeOffset ShownAt(SessionCardState? sc) => sc?.LastShownUtc ?? DateTimeOffset.MinValue;

        // 0) 已经展示出去、还没作答的那张卡：它此刻就显示在屏幕上，必须继续返回它。
        //    否则每次刷新视图都会挑下一张"新卡"，进度数字一次跳两个、单词在手指头还没动时就变了。
        var pending = candidates
            .Where(c => c.State is { Seen: > 0, LastCorrect: null })
            .OrderByDescending(c => ShownAt(c.State))
            .FirstOrDefault();
        if (pending.Card is not null)
        {
            return ToCardWithState(pending.Card, states, pending.State, "current");
        }

        if (session.WordPlan is not null)
        {
            // 先过完固定清单，再巩固答错的词，避免一个生词挡住后面的词。
            var untouched = candidates.FirstOrDefault(c => c.State is null || c.State.Seen == 0);
            if (untouched.Card is not null)
            {
                var reason = session.IsDailyReview ? "reinforce"
                    : session.WordPlan.ReviewCardIds.Contains(untouched.Card.Id) ? "due" : "new";
                return ToCardWithState(untouched.Card, states, untouched.State, reason);
            }
        }

        // 1) 本会话答错过的卡优先重来。
        var retry = candidates.Where(c => c.State is { LastCorrect: false }).OrderBy(c => ShownAt(c.State)).FirstOrDefault();
        if (retry.Card is not null)
        {
            return ToCardWithState(retry.Card, states, retry.State, "retry");
        }

        // 2) 本次会话的"工作集"还没凑够目标词数时，先引入这个会话要攻的卡：
        //    到期的旧卡优先，其次是全新的卡。超过目标词数后不再无限引入新卡，
        //    否则一个 64 张的词库会先把 64 张都过一遍，反而迟迟凑不齐 4 个"掌握"。
        var target = Math.Max(1, session.Contract.TargetWords);
        var introduced = sessionCards.Values.Count(s => s.Seen > 0);
        if (session.WordPlan is null && introduced < target)
        {
            var dueNew = candidates
                .Where(c => c.State is null
                    && states.TryGetValue(c.Card.Id, out var s) && Sm2Scheduler.IsDue(s, now))
                .OrderBy(c => states[c.Card.Id].DueUtc ?? DateTimeOffset.MinValue)
                .FirstOrDefault();
            if (dueNew.Card is not null)
            {
                return ToCardWithState(dueNew.Card, states, dueNew.State, "due");
            }

            var freshNew = candidates.FirstOrDefault(c => c.State is null && !states.ContainsKey(c.Card.Id));
            if (freshNew.Card is not null)
            {
                return ToCardWithState(freshNew.Card, states, freshNew.State, "new");
            }

            // 词库里的卡以前学过、但这会儿还没到期（例如刚复习过、下次要过几个月），
            // 目标却还没凑够——这时必须从"本次还没出现过的卡"里继续取，否则会一直
            // 重复考已经出现的 6 张卡，进度永远停在 6 / 10。按复习时间最早的先来。
            var unseen = candidates
                .Where(c => c.State is null || c.State.Seen == 0)
                .OrderBy(c => states.TryGetValue(c.Card.Id, out var s) ? s.DueUtc ?? DateTimeOffset.MinValue : DateTimeOffset.MinValue)
                .FirstOrDefault();
            if (unseen.Card is not null)
            {
                var reason = states.ContainsKey(unseen.Card.Id) ? "due" : "new";
                return ToCardWithState(unseen.Card, states, unseen.State, reason);
            }
        }

        // 3) 工作集里"答对过一次、还没连续答对够次数"的卡：轮流把它们送到掌握。
        var inProgress = candidates
            .Where(c => c.State is { Mastered: false, LastCorrect: true } && c.State.Streak > 0)
            .OrderBy(c => ShownAt(c.State))
            .FirstOrDefault();
        if (inProgress.Card is not null)
        {
            return ToCardWithState(inProgress.Card, states, inProgress.State, "strengthen");
        }

        // 4) 到期的复习卡。
        var due = candidates
            .Where(c => states.TryGetValue(c.Card.Id, out var s) && Sm2Scheduler.IsDue(s, now))
            .OrderBy(c => states[c.Card.Id].DueUtc ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
        if (due.Card is not null)
        {
            return ToCardWithState(due.Card, states, due.State, "due");
        }

        // 5) 从没见过的新卡。
        var fresh = candidates.FirstOrDefault(c => !states.ContainsKey(c.Card.Id));
        if (fresh.Card is not null)
        {
            return ToCardWithState(fresh.Card, states, fresh.State, "new");
        }

        // 6) 其余按最近到期排序（巩固）。
        var reinforce = candidates.OrderBy(c => states[c.Card.Id].DueUtc ?? DateTimeOffset.MinValue).First();
        return ToCardWithState(reinforce.Card, states, reinforce.State, "reinforce");
    }

    private static CardWithState ToCardWithState(
        VocabCard card,
        Dictionary<string, SrsState> states,
        SessionCardState? sessionCard,
        string reason)
    {
        states.TryGetValue(card.Id, out var state);
        return new CardWithState
        {
            Card = card,
            State = state ?? SrsState.New(card.Id),
            Reason = reason,
            SeenInSession = sessionCard?.Seen ?? 0,
            Streak = sessionCard?.Streak ?? 0,
        };
    }

    /// <summary>
    /// 把一张卡标记为"本会话已经出现过"。
    /// 只有第一次展示时才算引入（Seen 0 → 1）；重复调用不会把 Seen 越加越大，
    /// 也不需要每 5 次心跳刷新视图时都改一次数据库。
    /// </summary>
    private void EnsureIntroducedLocked(StudySession session, string cardId, DateTimeOffset now)
    {
        var sessionId = session.Id.ToString("N");
        var cards = _store.GetSessionCards(sessionId);
        cards.TryGetValue(cardId, out var sc);
        sc ??= new SessionCardState { CardId = cardId };
        if (sc.Seen > 0)
        {
            return;
        }

        sc.Seen = 1;
        sc.LastShownUtc = now;
        _store.SaveSessionCard(sessionId, sc);
    }

    // ------------------------------------------------------------------ 会话推进

    private StudyProgress RecomputeProgressLocked(StudySession session, DeckRecord deck, out bool complete)
    {
        var mastered = _store.CountSessionMastered(session.Id.ToString("N"));
        var progressContract = session.WordPlan is null ? session.Contract
            : session.Contract with { TargetWords = RequiredWordCountLocked(session, deck) };
        var progress = Core.Study.ProgressCalculator.Compute(
            progressContract,
            mastered,
            session.Answered,
            session.Correct,
            session.StudiedSeconds);
        // 按词数计的契约必须通过"严格测试"才算完成：背单词阶段只是准备，
        // 否则用户点几次"认识"就能结束一天，测试就白设计了。
        // 按分钟计的契约仍以有效学习时长为准。
        complete = session.Contract.Target == ContractTarget.StudyMinutes
            ? progress.IsComplete
            : session.TestPassed && session.Contract.RemainingStudySeconds(session.StudiedSeconds) == 0 && session.IsOpen;
        return progress with
        {
            IsComplete = complete || session.Status == SessionStatus.Completed,
            TargetSeconds = session.Contract.EffectiveStudyMinutes * 60,
        };
    }

    private void CompleteSessionLocked(StudySession session, DateTimeOffset now, string reason)
    {
        session.Status = SessionStatus.Completed;
        session.EndedUtc = now;
        session.AbandonPending = false;
        session.CooldownRemainingMs = 0;

        if (session.IsDailyReview)
        {
            _log?.LogInformation("完成额外复习 {SessionId}", session.Id);
            return;
        }

        if (session.IsExtraStudy)
        {
            SetArmedLocked(false, now);
            NotifyLocked(new GuardNotification(
                "加练完成",
                session.StudyWithoutLock ? "本轮新词已通过测试。" : $"本轮 {session.Contract.TargetWords} 个新词已通过测试，已解锁。",
                NotificationLevel.Info,
                DedupKey: "session-completed-" + session.Id));
            return;
        }

        // 今日任务完成 = 今天不再锁：记录完成日并立即解除武装。
        // 自动重新武装只发生在"下一个锁定时段"（EnsureDailyArmLocked 会检查完成日）。
        _store.SetMeta(MetaAutoSessionDay, ScheduleMath.DayKey(now));
        _store.SetMeta(MetaDoneDay, ScheduleMath.DayKey(now));
        _store.SetMeta(MetaCompletedSession, session.Id.ToString("N"));
        SetArmedLocked(false, now);

        NotifyLocked(new GuardNotification(
            "今天的学习目标完成啦",
            $"{session.Contract.Summary()} 已完成，用时 {Core.Study.ProgressCalculator.Describe(session.StudiedSeconds)}。",
            NotificationLevel.Info,
            DedupKey: "session-completed-" + session.Id));
        _log?.LogInformation("会话 {SessionId} 完成：{Reason}", session.Id, reason);
    }

    /// <summary>
    /// 开场超过 12 小时还没结束的会话视为"超龄"：不能再答题，也不能继续占着进行中。
    /// （训练模式最常见：昨天开着没关，今天接着点。）
    /// </summary>
    private static bool IsSessionStale(StudySession session, DateTimeOffset now)
        => session.IsOpen && (now - session.StartedUtc > TimeSpan.FromHours(12)
            || ((session.IsDailyReview || session.StudyWithoutLock) && ScheduleMath.DayKey(session.StartedUtc) != ScheduleMath.DayKey(now)));

    /// <summary>
    /// 结束一个超龄会话。训练会话不记违约（它本来就不锁定），
    /// 强制锁定会话按超时处理并记一次违约，避免靠"挂满 12 小时"绕过契约。
    /// </summary>
    private string CloseStaleSessionLocked(StudySession session, DateTimeOffset now)
    {
        session.EndedUtc = now;
        string message;
        if (session.TrainingMode || session.StudyWithoutLock)
        {
            session.Status = SessionStatus.Abandoned;
            session.LastAbandonReason = session.StudyWithoutLock ? "上一轮学习已结束。" : session.IsDailyReview ? "上一轮额外复习已结束。" : "训练会话超过 12 小时没有结束，已自动结束。";
            message = session.IsDailyReview || session.StudyWithoutLock ? session.LastAbandonReason : "这个会话已经超过 12 小时，已自动结束。点「开始训练」重新开始。";
        }
        else
        {
            session.Status = SessionStatus.TimedOut;
            message = "会话已经超过 12 小时，按超时结束。";
        }

        SaveSessionLocked(session);

        if (!session.TrainingMode && !session.StudyWithoutLock)
        {
            if (session.IsExtraStudy)
            {
                SetArmedLocked(false, now);
            }

            RecordViolationLocked(ViolationKind.SessionTimeout, message, session);
        }

        if (ReferenceEquals(_session, session))
        {
            _session = null;
        }

        _log?.LogInformation("结束超龄会话 {SessionId}：{Message}", session.Id, message);
        return message;
    }

    private void SaveSessionLocked(StudySession session, TestAnswerRecord? testAnswer = null,
        IReadOnlyList<(string Day, int Seconds)>? studyTime = null)
    {
        session.Integrity = _signer.Sign(session.Canonical());
        session.IntegrityValid = true;
        _store.SaveSession(session, testAnswer, studyTime);
    }

    private void LoadSessionIntegrityLocked(StudySession session)
    {
        var valid = _signer.Verify(session.Canonical(), session.Integrity);
        session.IntegrityValid = valid;
        if (valid)
        {
            return;
        }

        var warnedFor = _store.GetMeta(MetaIntegrityWarned);
        var id = session.Id.ToString("N");
        if (!string.Equals(warnedFor, id, StringComparison.Ordinal))
        {
            _store.SetMeta(MetaIntegrityWarned, id);
            RecordViolationLocked(ViolationKind.StateTampered, "会话状态文件的 HMAC 校验失败，可能被手工修改过。", session);
            NotifyLocked(new GuardNotification(
                "会话状态被篡改",
                "服务端读取到的会话状态无法通过签名校验，已记录违约并继续锁定。",
                NotificationLevel.Critical,
                DedupKey: "state-tampered-" + id));
        }
    }

    private StudySession RequireSession(string sessionId)
    {
        var session = _session;
        if (session is null || !SameId(session.Id, sessionId))
        {
            throw new GuardException("session_not_found", "会话不存在，可能已经被结束。");
        }

        return session;
    }

    private DeckRecord GetDeckOrThrowLocked(StudySession session)
        => FindDeckLocked(session.DeckId) ?? throw new GuardException("deck_not_found", "当前词库已被删除。");

    private static bool SameId(Guid id, string? text)
        => !string.IsNullOrWhiteSpace(text)
           && (string.Equals(id.ToString("N"), text, StringComparison.OrdinalIgnoreCase)
               || string.Equals(id.ToString("D"), text, StringComparison.OrdinalIgnoreCase));

    private void ObserveClockLocked(DateTimeOffset wall, long mono)
    {
        var anomaly = _time.Observe(wall, mono);
        _store.SetMetaTime(MetaHighWater, _time.HighWaterUtc);

        if (anomaly is null || !anomaly.IsTamper)
        {
            return;
        }

        var lastWarn = _store.GetMetaTime(MetaLastClockWarn);
        if (lastWarn is not null && wall - lastWarn.Value < TimeSpan.FromMinutes(30))
        {
            return;
        }

        _store.SetMetaTime(MetaLastClockWarn, wall);
        var description = "检测到系统时间异常：" + anomaly.Detail;
        RecordViolationLocked(ViolationKind.ClockTampered, description, _session is { IsOpen: true } s ? s : null);
        NotifyLocked(new GuardNotification(
            "系统时间被修改",
            description + "。倒计时使用单调计时，改系统时间不会缩短锁定。",
            NotificationLevel.Critical,
            DedupKey: "clock-tampered"));
    }

    /// <summary>联网校时。由服务定时调用，也可在界面启动时触发一次。</summary>
    public async Task<string?> SyncNetworkTimeAsync(CancellationToken cancellationToken = default)
    {
        if (_network is null)
        {
            return null;
        }

        var sample = await _network.SampleAsync(cancellationToken).ConfigureAwait(false);
        if (sample is null)
        {
            return null;
        }

        lock (_gate)
        {
            var mono = _clock.MonotonicMs;
            _time.ApplyNetworkSample(sample.UtcNow, mono);
            _store.SetMetaTime(MetaLastNetSync, _clock.UtcNow);
            _store.SetMetaTime(MetaHighWater, _time.HighWaterUtc);

            var offset = _clock.UtcNow - sample.UtcNow;
            if (offset.Duration() > TimeSpan.FromSeconds(Math.Max(60, _options.NetworkTimeToleranceSeconds)))
            {
                var lastWarn = _store.GetMetaTime(MetaLastClockWarn);
                if (lastWarn is null || _clock.UtcNow - lastWarn.Value > TimeSpan.FromMinutes(30))
                {
                    _store.SetMetaTime(MetaLastClockWarn, _clock.UtcNow);
                    RecordViolationLocked(
                        ViolationKind.ClockTampered,
                        $"本机时间与网络校时相差 {offset.TotalMinutes:0.#} 分钟（{NetworkTimeProvider.Describe(sample)}）。",
                        _session is { IsOpen: true } s ? s : null);
                }
            }

            _lastError = null;
            return NetworkTimeProvider.Describe(sample);
        }
    }

    public string? NetworkTimeDescription
    {
        get
        {
            lock (_gate)
            {
                var sample = _time.EstimateNetworkNow(_clock.MonotonicMs);
                return sample is null ? null : $"网络校时：{sample:yyyy-MM-dd HH:mm:ss}Z";
            }
        }
    }

    private void RecordViolationLocked(ViolationKind kind, string description, StudySession? session)
    {
        try
        {
            var now = _clock.UtcNow;
            _store.AddViolation(kind, description, now, session?.Id.ToString("N"));
            if (session is not null)
            {
                session.Violations++;
            }

            _store.SetMetaTime(MetaLastViolationAt, now);
            _log?.LogWarning("记违约 {Kind}：{Description}", ViolationKindText(kind), description);
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "写入违约记录失败");
        }
    }

    private static string ViolationKindText(ViolationKind kind) => ViolationText.Describe(kind);

    private void NotifyLocked(GuardNotification notification)
    {
        if (notification.DedupKey is { } key)
        {
            if (_recentNotifications.TryGetValue(key, out var last) && _clock.UtcNow - last < TimeSpan.FromMinutes(1))
            {
                return;
            }

            _recentNotifications[key] = _clock.UtcNow;
            if (_recentNotifications.Count > 64)
            {
                var cutoff = _clock.UtcNow.AddMinutes(-5);
                foreach (var stale in _recentNotifications.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                {
                    _recentNotifications.Remove(stale);
                }
            }
        }

        var notifier = _notifier;
        _ = Task.Run(async () =>
        {
            try
            {
                await notifier.SendAsync(notification).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.LogWarning(ex, "发送通知失败：{Title}", notification.Title);
            }
        });
    }

    private int ReadIntMetaLocked(string key)
        => int.TryParse(_store.GetMeta(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    public void Dispose()
    {
        // 开发锁定绝不允许跨进程存活：服务正常退出时先撤防，再关库。
        try
        {
            if (_devArmDeadlineMono >= 0)
            {
                DisarmDevLocked("守卫服务正在停止，开发锁定自动解除。", endSession: true);
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "退出时解除开发锁定失败。");
        }

        _store.Dispose();
        _network?.Dispose();
    }
}