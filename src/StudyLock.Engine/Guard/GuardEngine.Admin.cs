using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using StudyLock.Core.Config;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;
using StudyLock.Core.Srs;
using StudyLock.Core.Security;
using StudyLock.Engine.Notify;
using StudyLock.Engine.Storage;

namespace StudyLock.Engine.Guard;

public sealed partial class GuardEngine
{
    private const string MetaEmergencyPublicKey = "emergency.public_key";
    private const string MetaAppReadyAt = "app.ready_at";
    private const string MetaLastAppClose = "app.last_close";

    public string? EmergencyPublicKeyFingerprint
    {
        get
        {
            lock (_gate)
            {
                var pem = LoadEmergencyPublicKeyLocked();
                return pem is null ? null : EcdsaKeys.Fingerprint(pem);
            }
        }
    }

    // ------------------------------------------------------------------ 锁定状态

    public bool IsArmedNow(DateTimeOffset now) => _store.GetMeta(MetaArmed) == "1";

    public bool InMaintenanceNow(DateTimeOffset now)
        => _store.GetMetaTime(MetaMaintenanceUntil) is { } until && until > now;

    public DateTimeOffset? HardLockEndLocked() => UsesManualForcedModeLocked() ? null : _store.GetMetaTime(MetaHardLockEnd);

    private bool IsModeEnabledLocked(DateTimeOffset now)
    {
        if (UsesManualForcedModeLocked())
        {
            return _store.GetMeta(MetaAutoArm) != "0";
        }

        var end = HardLockEndLocked();
        return (end is null || now < end)
            && (IsArmedNow(now) || (end is not null && _options.AutoRearmDaily && _store.GetMeta(MetaAutoArm) != "0"));
    }

    private bool IsLockedNowLocked(DateTimeOffset now)
        => _session is { IsOpen: true, TrainingMode: false, StudyWithoutLock: false } session
            && (session.IsExtraStudy || IsArmedNow(now) || (UsesManualForcedModeLocked() && IsModeEnabledLocked(now)));

    private void SetArmedLocked(bool armed, DateTimeOffset now)
    {
        _store.SetMeta(MetaArmed, armed ? "1" : "0");
        if (armed)
        {
            // 每次武装都重新计时：武装时间上限是"这一次锁定"的最长持续时间。
            _store.SetMetaTime(MetaArmStarted, now);
            if (!UsesManualForcedModeLocked() && HardLockEndLocked() is null)
            {
                _store.SetMetaTime(MetaHardLockEnd, now.AddDays(Math.Max(1, _options.HardLockEndDays)));
            }
        }
        else
        {
            _store.SetMetaTime(MetaArmStarted, null);
        }
    }

    /// <summary>没有会话时，按时间窗自动建立今天的锁定会话。</summary>
    private void EnsureAutoSessionLocked(DateTimeOffset now)
    {
        if (_session is { IsOpen: true } || !_options.StartAppOnLock || UsesManualForcedModeLocked())
        {
            return;
        }

        if (!IsArmedNow(now) || InMaintenanceNow(now))
        {
            return;
        }

        if (HardLockEndLocked() is { } end && now >= end)
        {
            SetArmedLocked(false, now);
            return;
        }

        if (!ScheduleMath.InWindow(_options, now))
        {
            return;
        }

        var today = ScheduleMath.DayKey(now);
        if (string.Equals(_store.GetMeta(MetaAutoSessionDay), today, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var session = CreateSessionLocked(DefaultSessionRequest(), training: false, now);
            _store.SetMetaTime(MetaArmStarted, now);
            _store.SetMeta(MetaAutoSessionDay, today);
            _session = session;
            SaveSessionLocked(session);
            TryStartAppLocked(session, now);
            _log?.LogInformation("进入学习时间窗，自动开始会话 {SessionId}", session.Id);
            NotifyLocked(new GuardNotification(
                "学习时间到了",
                $"今天的契约：{session.Contract.Summary()}。界面已锁定，完成目标后自动解锁。",
                NotificationLevel.Info,
                DedupKey: "auto-session-" + today));
        }
        catch (GuardException ex)
        {
            _lastError = ex.Message;
            _log?.LogWarning("自动开始会话失败：{Message}", ex.Message);
            _store.SetMeta(MetaAutoSessionDay, today);
        }
    }

    private StartSessionRequest DefaultSessionRequest()
    {
        var defaults = _options.Defaults;
        return new StartSessionRequest
        {
            Goal = defaults.GoalIsMinutes ? ContractTarget.StudyMinutes : ContractTarget.MasteryWords,
            TargetWords = _options.DailyWords > 0 ? _options.DailyWords : defaults.TargetWords,
            MinAccuracy = defaults.MinAccuracy,
            TargetMinutes = defaults.TargetMinutes,
            MaxDurationMinutes = defaults.MaxDurationMinutes,
        };
    }

    // ------------------------------------------------------------------ 启动视图

    public BootstrapDto Bootstrap()
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            EnforceHardEndLocked(now);
            EnsureAutoSessionLocked(now);

            var session = _session is { IsOpen: true } s ? s : null;
            SessionViewDto? view = null;
            if (session is not null)
            {
                view = BuildViewLocked(session, now);
            }

            var locked = IsLockedNowLocked(now);
            var releaseInfo = session is null ? null : BuildReleaseInfoLocked(session, now);
            var armStarted = session is { IsExtraStudy: true } ? session.StartedUtc : _store.GetMetaTime(MetaArmStarted);
            var armRemainingMs = locked && armStarted is not null && _options.ArmLimitMinutes > 0
                ? Math.Max(0, (long)TimeSpan.FromMinutes(_options.ArmLimitMinutes).TotalMilliseconds
                              - (long)(now - armStarted.Value).TotalMilliseconds)
                : 0;
            var todayCompleted = string.Equals(_store.GetMeta(MetaDoneDay), ScheduleMath.DayKey(now), StringComparison.Ordinal);

            string? plannedError = null;
            var plannedContract = session?.Contract;
            var plannedDeckName = session?.DeckName;
            var wordCounts = DailyWordCountsDto.From(session?.WordPlan);
            if (plannedContract is null && !todayCompleted)
            {
                var (contract, deck) = TryBuildPlannedContractLocked(now, out plannedError);
                plannedContract = contract;
                plannedDeckName = deck?.Name;
                if (contract?.Target == ContractTarget.MasteryWords && deck is not null)
                {
                    wordCounts = DailyWordCountsDto.From(BuildDailyWordPlanLocked(deck, contract.TargetWords, now));
                }
            }

            DeckRecord? extraDeck = null;
            var extraWordLimit = 0;
            string? extraUnavailableReason = null;
            if (session is null && todayCompleted)
            {
                extraUnavailableReason = ExtraStudyBlockedReasonLocked(now);
                if (extraUnavailableReason is null)
                {
                    extraDeck = TryBuildPlannedContractLocked(now, out extraUnavailableReason).Deck;
                    if (extraDeck is not null)
                    {
                        extraWordLimit = UnseenWordIdsLocked(extraDeck).Take(MaxExtraWords).Count();
                        if (extraWordLimit == 0)
                        {
                            extraUnavailableReason = $"「{extraDeck.Name}」的新词已学完，可以在「词库」换一个词库。";
                        }
                    }
                }
            }

            return new BootstrapDto
            {
                ProtocolVersion = ProtocolVersion.Current,
                ServiceReachable = true,
                HasActiveSession = session is not null,
                Locked = locked,
                LockReason = locked ? BuildLockReasonLocked(session!, now) : null,
                Session = session is null ? null : ToDtoLocked(session),
                Progress = view?.Progress,
                Card = view?.Card,
                Decks = BuildDeckInfosLocked(now),
                Schedule = ScheduleMath.ToDto(_options, now),
                ServerUtc = now,
                LastError = _lastError,
                TrainingMode = session?.TrainingMode ?? false,
                WaitingForRelease = session?.ReleaseState == ReleaseState.Waiting,
                ReleaseMessage = releaseInfo?.Reason,
                PendingReleaseRemainingMs = releaseInfo?.RemainingMs ?? 0,
                DailyWords = _options.DailyWords,
                Armed = IsArmedNow(now),
                PlannedContract = plannedContract,
                PlannedDeckName = plannedDeckName,
                TestMode = _options.TestMode,
                StudyOrder = _options.StudyOrder,
                PlannedContractError = plannedError,
                ArmLimitMinutes = _options.ArmLimitMinutes,
                ArmRemainingMs = armRemainingMs,
                TodayCompleted = todayCompleted,
                CanReviewToday = todayCompleted && FindTodayReviewLocked(now) is not null,
                ForcedModeEnabled = IsModeEnabledLocked(now),
                InMaintenance = InMaintenanceNow(now),
                ExtraWordLimit = extraWordLimit,
                ExtraDeckName = extraDeck?.Name,
                ExtraStudyUnavailableReason = extraUnavailableReason,
                WordCounts = wordCounts,
                AutoRearmDaily = _options.AutoRearmDaily,
            };
        }
    }

    private string BuildLockReasonLocked(StudySession session, DateTimeOffset now)
    {
        if (session.ReleaseState == ReleaseState.Waiting && session.ReleaseDeadlineUtc is { } deadline)
        {
            return $"延迟释放申请等待中，最早 {deadline.ToLocalTime():yyyy-MM-dd HH:mm} 生效。";
        }

        return session.IsExtraStudy
            ? $"本轮加练还没完成：{session.Contract.ShortLabel()}。"
            : $"今天的契约还没完成：{session.Contract.ShortLabel()}。";
    }

    private ReleaseInfoDto BuildReleaseInfoLocked(StudySession session, DateTimeOffset now) => new()
    {
        State = session.ReleaseState,
        DeadlineUtc = session.ReleaseDeadlineUtc,
        RemainingMs = session.ReleaseDeadlineUtc is { } d ? Math.Max(0, (long)(d - now).TotalMilliseconds) : 0,
        Reason = session.ReleaseReason,
        BuddyName = _options.BuddyName,
        BuddyContact = _options.BuddyContact,
        CanBeVetoed = session.ReleaseState == ReleaseState.Waiting,
        DecisionNote = session.ReleaseDecisionNote,
    };

    public ReleaseInfoDto ReleaseInfo()
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = _session ?? _store.GetOpenSession();
            if (session is null)
            {
                return new ReleaseInfoDto { State = ReleaseState.None, BuddyName = _options.BuddyName, BuddyContact = _options.BuddyContact };
            }

            return BuildReleaseInfoLocked(session, now);
        }
    }

    // ------------------------------------------------------------------ 放弃契约

    public AbandonStateDto StartAbandon()
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = CurrentOrThrowLocked();
            if (session.AbandonPending)
            {
                return AbandonStateLocked(session, now);
            }

            session.AbandonPending = true;
            session.AbandonStartedUtc = now;
            session.CooldownRemainingMs = Math.Max(1, _options.AbandonCooldownMinutes) * 60_000L;
            SaveSessionLocked(session);
            _log?.LogInformation("会话 {SessionId} 进入放弃冷静期", session.Id);
            return AbandonStateLocked(session, now);
        }
    }

    public AbandonStateDto CancelAbandon()
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = CurrentOrThrowLocked();
            session.AbandonPending = false;
            session.AbandonStartedUtc = null;
            session.CooldownRemainingMs = 0;
            SaveSessionLocked(session);
            return AbandonStateLocked(session, now);
        }
    }

    public AbandonStateDto AbandonState()
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = CurrentOrThrowLocked();
            if (session.AbandonPending)
            {
                session.CooldownRemainingMs = Math.Max(0, session.CooldownRemainingMs);
            }

            return AbandonStateLocked(session, now);
        }
    }

    private AbandonStateDto AbandonStateLocked(StudySession session, DateTimeOffset now)
    {
        if (!session.AbandonPending)
        {
            return new AbandonStateDto
            {
                Pending = false,
                CooldownRemainingMs = 0,
                CanConfirm = false,
                Message = $"主动放弃会记一次违约。需要先等待 {_options.AbandonCooldownMinutes} 分钟冷静期。",
            };
        }

        var canConfirm = session.CooldownRemainingMs <= 0;
        return new AbandonStateDto
        {
            Pending = true,
            CooldownRemainingMs = session.CooldownRemainingMs,
            CanConfirm = canConfirm,
            Message = canConfirm
                ? $"冷静期已结束。请手打至少 {_options.AbandonReasonMinLength} 个字的理由，提交后本次锁定解除并记一次违约。"
                : $"冷静期还剩 {ProgressText(session.CooldownRemainingMs)}。现在离开不算放弃，锁定仍然有效。",
        };
    }

    public SimpleResultDto ConfirmAbandon(AbandonRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = CurrentOrThrowLocked();
            if (!session.AbandonPending)
            {
                throw new GuardException("abandon_not_started", "还没有进入放弃冷静期。");
            }

            if (session.CooldownRemainingMs > 0)
            {
                throw new GuardException("cooldown_active", $"冷静期还没结束，还剩 {ProgressText(session.CooldownRemainingMs)}。");
            }

            var reason = (request.Reason ?? string.Empty).Trim();
            if (reason.Length < Math.Max(3, _options.AbandonReasonMinLength))
            {
                throw new GuardException("reason_too_short", $"放弃理由至少需要 {_options.AbandonReasonMinLength} 个字，请认真写。");
            }

            if (session.LastAbandonReason is not null && string.Equals(session.LastAbandonReason, reason, StringComparison.Ordinal))
            {
                throw new GuardException("reason_reused", "不能重复使用上一次的放弃理由。");
            }

            session.Status = SessionStatus.Abandoned;
            session.EndedUtc = now;
            session.AbandonPending = false;
            session.CooldownRemainingMs = 0;
            session.LastAbandonReason = reason;
            RecordViolationLocked(ViolationKind.SessionAbandoned, "主动放弃契约，理由：" + reason, session);
            _store.SetMeta(MetaAutoSessionDay, ScheduleMath.DayKey(now));
            SaveSessionLocked(session);
            NotifyLocked(new GuardNotification(
                "有人放弃了一次契约",
                $"放弃理由：{reason}。本次锁定解除，硬锁模式仍然有效。",
                NotificationLevel.Warning,
                DedupKey: "abandon-" + session.Id));
            return new SimpleResultDto { Ok = true, Message = "已记录放弃与违约。本次锁定解除，但硬锁模式仍然有效。" };
        }
    }

    private StudySession CurrentOrThrowLocked()
    {
        var session = _session;
        if (session is null || !session.IsOpen)
        {
            throw new GuardException("no_active_session", "当前没有进行中的会话。");
        }

        return session;
    }

    // ------------------------------------------------------------------ 监督人签名（只用于“想提前结束”）

    /// <summary>生成一次性挑战码；调用方必须已经持有 _gate。</summary>
    private (string SessionId, string ChallengeCode, DateTimeOffset ExpiresUtc) IssueChallengeLocked()
    {
        var now = _clock.UtcNow;
        var session = CurrentOrThrowLocked();
        var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(10);
        session.ChallengeNonce = nonce;
        session.ChallengeIssuedUtc = now;
        session.ChallengeExpiresUtc = now.AddMinutes(Math.Max(1, _options.EmergencyChallengeMinutes));
        session.ChallengeUsed = false;
        SaveSessionLocked(session);

        var code = ChallengeCodec.Create(session.Id, nonce, now);
        return (session.Id.ToString("N"), ChallengeCodec.FormatForReading(code), session.ChallengeExpiresUtc.Value);
    }

    /// <summary>校验监督人签名并结束会话；调用方必须已经持有 _gate。</summary>
    private int VerifySignatureAndReleaseLocked(string challengeCode, string signature, string reason)
    {
        var now = _clock.UtcNow;
        var session = CurrentOrThrowLocked();

        if (session.ChallengeUsed)
        {
            throw new GuardException("challenge_used", "这个挑战码已经用过了，请重新获取。");
        }

        if (session.ChallengeExpiresUtc is not { } expires || now > expires)
        {
            throw new GuardException("challenge_expired", "挑战码已过期，请重新获取。");
        }

        if (!ChallengeCodec.TryParse(challengeCode, out var parts))
        {
            throw new GuardException("challenge_invalid", "挑战码格式不正确。");
        }

        if (!string.Equals(parts.SessionShort, ChallengeCodec.SessionShort(session.Id), StringComparison.OrdinalIgnoreCase))
        {
            throw new GuardException("challenge_mismatch", "挑战码不属于当前会话。");
        }

        var expected = session.ChallengeNonce is null ? null : Base32.Encode(session.ChallengeNonce);
        if (expected is null || !string.Equals(Base32.Normalize(parts.NonceBase32), Base32.Normalize(expected), StringComparison.Ordinal))
        {
            throw new GuardException("challenge_mismatch", "挑战码与当前会话不匹配。");
        }

        if (session.ChallengeIssuedUtc is { } issued && parts.IssuedUnix != issued.ToUnixTimeSeconds())
        {
            throw new GuardException("challenge_mismatch", "挑战码签发时间不匹配。");
        }

        VerifyCloseSignatureLocked(challengeCode, signature);
        return FinishSignedCloseLocked(session, reason, now);
    }

    private void VerifyCloseSignatureLocked(string challengeCode, string signature)
    {
        // 支持登记的监督人公钥和旧版搭子公钥。
        var supervisors = LoadKeysLocked().Where(k => k.Role == KeyRole.Supervisor).ToList();
        var legacyKey = LoadEmergencyPublicKeyLocked();
        if (_options.RequireSignatureForEmergency)
        {
            if (supervisors.Count == 0 && legacyKey is null)
            {
                throw new GuardException(
                    "no_buddy_key",
                    "还没有登记监督人公钥，无法解锁。请先在「强制模式」页生成邀请链接，让监督人完成确认。");
            }

            var payload = ChallengeCodec.Normalize(challengeCode);
            var verified = supervisors.Any(k => EcdsaKeys.VerifyPayload(k.PublicKeyPem, payload, signature)) ||
                           (legacyKey is not null && EcdsaKeys.VerifyPayload(legacyKey, payload, signature));
            if (!verified)
            {
                throw new GuardException(
                    "signature_invalid",
                    "签名校验失败。请确认是监督人用对应私钥对挑战码签名的结果（发布者的签名不能解锁）。");
            }
        }

    }

    private int FinishSignedCloseLocked(StudySession? session, string reason, DateTimeOffset now)
    {
        DisableForcedModeLocked(now);
        if (session is not null)
        {
            session.ChallengeUsed = true;
            session.Status = SessionStatus.EmergencyReleased;
            session.EndedUtc = now;
            session.AbandonPending = false;
            session.CooldownRemainingMs = 0;
        }

        RecordViolationLocked(
            ViolationKind.EmergencyExitUsed,
            "由监督人签名关闭强制模式" + (string.IsNullOrWhiteSpace(reason) ? "。" : "，理由：" + reason.Trim()),
            session);
        if (session is not null)
        {
            SaveSessionLocked(session);
        }

        NotifyLocked(new GuardNotification(
            "监督人签名关闭强制模式",
            "强制模式已关闭，已停止自动重新锁定。",
            NotificationLevel.Critical,
            DedupKey: session is null ? null : "close-" + session.Id));

        return _store.CountViolations();
    }

    private string? LoadEmergencyPublicKeyLocked()
    {
        var fromMeta = _store.GetMeta(MetaEmergencyPublicKey);
        if (!string.IsNullOrWhiteSpace(fromMeta))
        {
            return EcdsaKeys.Normalize(fromMeta);
        }

        try
        {
            if (File.Exists(_paths.BuddyPublicKeyFile))
            {
                var pem = File.ReadAllText(_paths.BuddyPublicKeyFile);
                return EcdsaKeys.LooksLikePublicKey(pem) ? EcdsaKeys.Normalize(pem) : null;
            }
        }
        catch (IOException ex)
        {
            _log?.LogWarning(ex, "读取搭子公钥失败");
        }

        return null;
    }

    // ------------------------------------------------------------------ 延迟释放

    public ReleaseInfoDto RequestRelease(ReleaseRequestDto request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = CurrentOrThrowLocked();
            if (session.ReleaseState == ReleaseState.Waiting)
            {
                return BuildReleaseInfoLocked(session, now);
            }

            if (session.TrainingMode)
            {
                throw new GuardException("training_mode", "训练模式不需要释放申请。");
            }

            var days = Math.Clamp(
                request.Days ?? Math.Max(_options.MinReleaseDays, _options.DefaultReleaseDays),
                Math.Max(1, _options.MinReleaseDays),
                Math.Max(_options.MinReleaseDays, _options.MaxReleaseDays));

            session.ReleaseState = ReleaseState.Waiting;
            session.ReleaseRequestedUtc = now;
            session.ReleaseDeadlineUtc = now.AddDays(days);
            session.ReleaseReason = string.IsNullOrWhiteSpace(request.Reason) ? "（未填写理由）" : request.Reason.Trim();
            session.ReleaseDecisionNote = null;
            _store.SetMeta(MetaReleaseReminderDay, string.Empty);
            SaveSessionLocked(session);

            NotifyLocked(new GuardNotification(
                "收到延迟释放申请",
                $"{Environment.UserName} 申请解除学习锁定：{session.ReleaseReason}\n" +
                $"等待期 {days} 天，到 {session.ReleaseDeadlineUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm} 自动释放；" +
                "期间管理员可以在管理工具里否决。",
                NotificationLevel.Warning,
                DedupKey: "release-request-" + session.Id));

            return BuildReleaseInfoLocked(session, now);
        }
    }

    public SimpleResultDto ApproveRelease(ReleaseDecisionRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = _session ?? _store.GetOpenSession();
            if (session is null || session.ReleaseState != ReleaseState.Waiting)
            {
                throw new GuardException("no_release_request", "当前没有待审批的释放申请。");
            }

            session.ReleaseState = ReleaseState.Approved;
            session.ReleaseDecisionNote = request.Note ?? "管理员批准。";
            session.Status = SessionStatus.AutoReleased;
            session.EndedUtc = now;
            SetArmedLocked(false, now);
            SaveSessionLocked(session);
            NotifyLocked(new GuardNotification(
                "释放申请已通过",
                "管理员批准了延迟释放申请，锁定模式已解除。",
                NotificationLevel.Warning,
                DedupKey: "release-approved-" + session.Id));
            return new SimpleResultDto { Ok = true, Message = "已批准释放，锁定模式解除。" };
        }
    }

    public SimpleResultDto RejectRelease(ReleaseDecisionRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = _session ?? _store.GetOpenSession();
            if (session is null || session.ReleaseState != ReleaseState.Waiting)
            {
                throw new GuardException("no_release_request", "当前没有待审批的释放申请。");
            }

            session.ReleaseState = ReleaseState.Rejected;
            session.ReleaseDeadlineUtc = null;
            session.ReleaseDecisionNote = request.Note ?? "管理员否决。";
            SaveSessionLocked(session);
            NotifyLocked(new GuardNotification(
                "释放申请被否决",
                "管理员否决了延迟释放申请，锁定继续。",
                NotificationLevel.Warning,
                DedupKey: "release-rejected-" + session.Id));
            return new SimpleResultDto { Ok = true, Message = "已否决释放申请，锁定继续。" };
        }
    }

    /// <summary>重新武装硬锁模式（管理员操作）。</summary>
    public SimpleResultDto ClearRelease(ReleaseDecisionRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = _session ?? _store.GetOpenSession();
            if (session is not null && session.ReleaseState is ReleaseState.Waiting or ReleaseState.Approved)
            {
                session.ReleaseState = ReleaseState.None;
                session.ReleaseDeadlineUtc = null;
                session.ReleaseDecisionNote = request.Note ?? "管理员重新启用硬锁。";
                if (!session.IsOpen)
                {
                    session.Status = SessionStatus.Completed;
                }

                SaveSessionLocked(session);
            }

            SetArmedLocked(true, now);
            _store.SetMeta(MetaAutoSessionDay, string.Empty);
            return new SimpleResultDto { Ok = true, Message = "硬锁模式已重新启用。" };
        }
    }

    // ------------------------------------------------------------------ 统计与词库

    public StatsDto Stats()
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var deck = (_session is { IsOpen: true } active ? FindDeckLocked(active.DeckId) : null)
                ?? TryBuildPlannedContractLocked(now, out _).Deck ?? SelectedDeckLocked();
            var today = DateOnly.FromDateTime(now.ToLocalTime().DateTime);
            var todayKey = ScheduleMath.DayKey(now);
            var weekStart = today.AddDays(-6).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local);
            var todayEnd = today.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local);
            var daily = _store.ReadDeckDailyProgress(deck.Id)
                .Where(day => string.CompareOrdinal(day.Date, todayKey) <= 0)
                .ToDictionary(day => day.Date, StringComparer.Ordinal);
            var lastWeek = Enumerable.Range(-6, 7)
                .Select(offset => today.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                .Select(day => daily.GetValueOrDefault(day) ?? new DayStatDto { Date = day })
                .ToList();
            var monthStart = today.AddDays(-29).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var recentActivity = daily.Values.Where(day => string.CompareOrdinal(day.Date, monthStart) >= 0).ToList();
            var answered = recentActivity.Sum(day => (long)day.Answered);
            var correct = recentActivity.Sum(day => (long)day.Correct);
            var sessions = _store.CountDeckSessions(deck.Id);
            var words = deck.Cards.ToDictionary(card => card.Id, StringComparer.OrdinalIgnoreCase);
            var states = _store.GetCardStates(deck.Id).Values.Where(state => words.ContainsKey(state.CardId)).ToList();

            var testCounts = _store.TestReviewCounts(weekStart, now)
                .Where(row => row.DeckId == deck.Id && words.ContainsKey(row.CardId))
                .ToList();
            var frequentlyMissed = testCounts.Where(row => row.Misses > 0)
                .Select(row => new ReviewWordDto { Word = words[row.CardId].Word, DeckName = deck.Name, Misses = row.Misses })
                .OrderByDescending(word => word.Misses)
                .ThenBy(word => word.Word, StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToList();

            var due = states.Where(state => state.DueUtc is { } at && at < todayEnd)
                .OrderBy(state => state.DueUtc)
                .ThenBy(state => words[state.CardId].Word, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new StatsDto
            {
                DeckName = deck.Name,
                Answered = answered,
                TotalSessions = sessions.Total,
                CompletedSessions = sessions.Completed,
                AbandonedSessions = sessions.Abandoned,
                Violations = _store.CountViolations(),
                TotalStudiedSeconds = recentActivity.Sum(day => day.StudiedSeconds),
                AverageAccuracy = answered > 0 ? (double)correct / answered : 0,
                MasteredWords = states.Count(EbbinghausScheduler.IsMastered),
                TotalWords = deck.Cards.Count,
                FrequentlyMissed = frequentlyMissed,
                DueTodayCount = due.Count,
                DueToday = due.Take(8).Select(state => new ReviewWordDto
                {
                    Word = words[state.CardId].Word, DeckName = deck.Name, DueUtc = state.DueUtc,
                }).ToList(),
                RetestAnswered = testCounts.Sum(row => row.Retests),
                RetestCorrect = testCounts.Sum(row => row.RetestCorrect),
                CurrentStreakDays = ComputeStreak(daily, today),
                Last7Days = lastWeek,
                RecentViolations = _store.ListViolations(50).Select(ToViolationDto).ToList(),
            };
        }
    }

    private static int ComputeStreak(IReadOnlyDictionary<string, DayStatDto> daily, DateOnly today)
    {
        bool StudiedOn(DateOnly date)
        {
            var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return daily.TryGetValue(key, out var day) && (day.StudiedWords > 0 || day.StudiedSeconds > 0);
        }

        var streak = 0;
        var cursor = StudiedOn(today) ? today : today.AddDays(-1);
        while (StudiedOn(cursor))
        {
            streak++;
            cursor = cursor.AddDays(-1);
        }

        return streak;
    }

    public List<DeckInfoDto> Decks()
    {
        lock (_gate)
        {
            return BuildDeckInfosLocked(_clock.UtcNow);
        }
    }

    public SimpleResultDto SelectDeck(DeckSelectionRequest request)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(request.DeckId) || FindDeckLocked(request.DeckId) is not { } deck)
            {
                throw new GuardException("deck_not_found", "找不到选中的词库，请刷新后重试。");
            }

            if (deck.Cards.Count < 3)
            {
                throw new GuardException("deck_too_small", "词库至少需要 3 张有效卡片。");
            }

            var message = $"已选择「{deck.Name}」。";
            if (_session is { IsOpen: true })
            {
                message += "当前会话继续使用原词库，新的选择从下次会话起生效。";
            }

            var taskDeck = BuildGoalLocked(_clock.UtcNow, includeFloorFallback: false).DeckId;
            if (!string.IsNullOrWhiteSpace(taskDeck) && taskDeck != deck.Id)
            {
                message += "签名任务指定了词库，该任务会话将使用任务词库。";
            }

            _store.SetMeta(MetaSelectedDeck, deck.Id);
            return new SimpleResultDto { Ok = true, Message = message };
        }
    }

    public SimpleResultDto DeleteDeck(DeckDeleteRequest request)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(request.DeckId))
            {
                throw new GuardException("deck_not_found", "请选择要删除的词库。");
            }

            var deck = FindDeckLocked(request.DeckId);
            if (deck is null)
            {
                return new SimpleResultDto { Ok = true, Message = "词库已移除。" };
            }

            if (deck.IsBuiltIn)
            {
                throw new GuardException("deck_protected", $"「{deck.Name}」是内置词库，不能删除。");
            }

            if (_session is { IsOpen: true } session && session.DeckId == deck.Id)
            {
                throw new GuardException("deck_in_use", "正在学习这个词库，请结束当前会话后再删除。");
            }

            var now = _clock.UtcNow;
            if (LoadTasksLocked().Any(task => task.Package.DeckId == deck.Id && task.Package.ValidTo >= now))
            {
                throw new GuardException("deck_in_task", "这个词库关联了尚未到期的签名任务，暂时不能删除。");
            }

            var wasSelected = SelectedDeckLocked().Id == deck.Id;
            if (!_store.DeleteDeck(deck.Id))
            {
                throw new GuardException("deck_delete_conflict", "该词库状态已变化，请刷新后重试。");
            }

            var message = $"已删除「{deck.Name}」。";
            if (wasSelected)
            {
                message += $"已切换到「{SelectedDeckLocked().Name}」。";
            }

            return new SimpleResultDto { Ok = true, Message = message };
        }
    }

    private List<DeckInfoDto> BuildDeckInfosLocked(DateTimeOffset now)
    {
        var selectedId = SelectedDeckLocked().Id;
        var result = new List<DeckInfoDto>();
        foreach (var deck in ListAvailableDecksLocked())
        {
            var counts = _store.DeckCounts(deck.Id, now);
            result.Add(new DeckInfoDto
            {
                Id = deck.Id,
                Name = deck.Name,
                CardCount = deck.Cards.Count,
                ImportedUtc = deck.ImportedUtc,
                IsBuiltIn = deck.IsBuiltIn,
                IsSelected = deck.Id == selectedId,
                DueCount = counts.Due,
                MasteredCount = counts.Mastered,
            });
        }

        return result.OrderByDescending(d => BuiltInDeck.HasCatalogId(d.Id))
            .ThenByDescending(d => d.IsBuiltIn)
            .ThenBy(d => d.CardCount)
            .ThenBy(d => d.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static ViolationDto ToViolationDto(ViolationRecord record) => new()
    {
        Id = record.Id,
        Kind = ViolationText.Describe(record.Kind),
        Description = record.Description,
        AtUtc = record.AtUtc,
        SessionId = record.SessionId,
    };

    public ScheduleDto Schedule()
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var dto = ScheduleMath.ToDto(_options, now);
            var armed = IsModeEnabledLocked(now);
            // 训练会话不冻结时间窗：它只是练习，没有契约效力。
            // 否则只要开过一次训练、会话还挂着，设置页就会整体只读。
            var hasLockedSession = _session is { IsOpen: true, TrainingMode: false };
            dto.Armed = armed;
            dto.Editable = !armed && !hasLockedSession;
            dto.LockedReason = dto.Editable
                ? null
                : armed
                    ? "契约已生效：每天锁定时段只能由管理员修改（StudyLock.Admin.exe schedule set）。"
                    : "有强制锁定的学习会话正在进行：结束后才能修改时间窗。";
            return dto;
        }
    }

    // ------------------------------------------------------------------ 管理工具

    public AdminStatusDto Status()
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = _session ?? _store.GetOpenSession();
            SessionViewDto? view = null;
            if (session is { IsOpen: true })
            {
                view = BuildViewLocked(session, now);
            }

            var pem = LoadEmergencyPublicKeyLocked();
            return new AdminStatusDto
            {
                MachineName = Environment.MachineName,
                ServiceVersion = typeof(GuardEngine).Assembly.GetName().Version?.ToString() ?? "1.0.0",
                ServiceRunning = _started,
                DataDirectory = _paths.Root,
                Locked = IsLockedNowLocked(now),
                LockReason = session is { IsOpen: true } ? BuildLockReasonLocked(session, now) : null,
                Session = session is null ? null : ToDtoLocked(session),
                Progress = view?.Progress,
                Schedule = ScheduleMath.ToDto(_options, now),
                ViolationCount = _store.CountViolations(),
                RecentViolations = _store.ListViolations(20).Select(ToViolationDto).ToList(),
                HardLockEndUtc = HardLockEndLocked(),
                PendingRelease = session?.ReleaseState == ReleaseState.Waiting,
                PendingReleaseRemainingMs = session?.ReleaseDeadlineUtc is { } deadline
                    ? Math.Max(0, (long)(deadline - now).TotalMilliseconds)
                    : 0,
                ReleaseReason = session?.ReleaseReason,
                EmergencyPublicKeyFingerprint = pem is null ? null : EcdsaKeys.Fingerprint(pem),
                EmergencyKeyConfigured = pem is not null,
                LastError = _lastError,
                ServerUtc = now,
                IntegrityStatus = session is null ? null : (session.IntegrityValid ? "ok" : "invalid"),
                Decks = BuildDeckInfosLocked(now),
                WatchdogRunning = _options.StartAppOnLock,
                AppLastSeenUtc = _appLastSeen,
            };
        }
    }

    public SimpleResultDto SetLockArmed(LockAdminRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            _pendingModeClose = null;
            _store.SetMetaTime(MetaForcedStarted, null);
            if (!request.Armed)
            {
                SetArmedLocked(false, now);
                _store.SetMetaTime(MetaHardLockEnd, null);
                _store.SetMeta(MetaAutoSessionDay, string.Empty);
                _store.SetMeta(MetaAutoArm, "0");

                if (_session is { IsOpen: true } session)
                {
                    session.Status = SessionStatus.MaintenanceCleared;
                    session.EndedUtc = now;
                    session.AbandonPending = false;
                    session.CooldownRemainingMs = 0;
                    SaveSessionLocked(session);
                }

                return new SimpleResultDto
                {
                    Ok = true,
                    Message = "硬锁模式已解除：不再自动锁定；原有的总到期日已清除。",
                };
            }

            SetArmedLocked(true, now);
            var days = Math.Clamp(request.Days ?? _options.HardLockEndDays, 1, 365);
            var end = now.AddDays(days);
            _store.SetMetaTime(MetaHardLockEnd, end);
            _store.SetMeta(MetaAutoSessionDay, string.Empty);
            _store.SetMeta(MetaAutoArm, "1");
            _store.SetMeta(MetaDoneDay, string.Empty);

            var message = $"硬锁模式已启用，总到期日 {end.ToLocalTime():yyyy-MM-dd}（{days} 天）。";
            if (!string.IsNullOrWhiteSpace(request.Reason))
            {
                message += "理由：" + request.Reason.Trim();
            }

            NotifyLocked(new GuardNotification("硬锁模式已启用", message, NotificationLevel.Warning, DedupKey: "arm-lock"));
            return new SimpleResultDto { Ok = true, Message = message };
        }
    }

    public MaintenanceResultDto SetMaintenance(MaintenanceRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            if (!request.Enabled)
            {
                _store.SetMetaTime(MetaMaintenanceUntil, null);
                if (!UsesManualForcedModeLocked())
                {
                    SetArmedLocked(true, now);
                }
                return new MaintenanceResultDto { Enabled = false, Message = "维护模式已关闭。" };
            }

            var minutes = Math.Clamp(request.Minutes, 1, 1440);
            var until = now.AddMinutes(minutes);
            _store.SetMetaTime(MetaMaintenanceUntil, until);

            if (_session is { IsOpen: true } session)
            {
                session.Status = SessionStatus.MaintenanceCleared;
                session.EndedUtc = now;
                session.AbandonPending = false;
                session.CooldownRemainingMs = 0;
                SaveSessionLocked(session);
            }

            var message = $"维护模式已开启，锁定暂停到 {until.ToLocalTime():yyyy-MM-dd HH:mm}。";
            if (!string.IsNullOrWhiteSpace(request.Reason))
            {
                message += "理由：" + request.Reason.Trim();
            }

            NotifyLocked(new GuardNotification(
                "维护模式已开启",
                message,
                NotificationLevel.Warning,
                DedupKey: "maintenance-on"));
            return new MaintenanceResultDto { Enabled = true, UntilUtc = until, Message = message };
        }
    }

    public PublishResultDto Publish(PublishRequest request)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(request.CardsJson))
            {
                return new PublishResultDto { Ok = false, Message = "发布包内容为空。" };
            }

            var import = Core.Import.VocabImporter.ImportText(request.CardsJson, request.FileName ?? request.DeckName);
            if (import.HasErrors || import.Cards.Count == 0)
            {
                var issue = import.Issues.FirstOrDefault(i => i.IsError);
                return new PublishResultDto { Ok = false, Message = "词库校验失败：" + (issue?.ToString() ?? import.Summary()), Skipped = import.Duplicates };
            }

            var name = string.IsNullOrWhiteSpace(request.DeckName) ? "导入词库" : request.DeckName.Trim();
            var id = Slug(name);
            if (BuiltInDeck.HasCatalogId(id))
            {
                return new PublishResultDto { Ok = false, Message = $"「{name}」使用了内置词库的标识，请换个名称。" };
            }

            var existing = _store.GetDeck(id);
            if (existing is not null && !request.ReplaceExisting)
            {
                return new PublishResultDto { Ok = false, Message = $"词库 {name} 已存在。需要覆盖请加 --replace。", DeckId = id };
            }

            var deck = new DeckRecord
            {
                Id = id,
                Name = name,
                Cards = import.Cards,
                ImportedUtc = _clock.UtcNow,
                IsBuiltIn = existing?.IsBuiltIn ?? false,
            };
            _store.UpsertDeck(deck);

            string? fingerprint = null;
            if (!string.IsNullOrWhiteSpace(request.ReleasePublicKeyPem))
            {
                var normalized = EcdsaKeys.Normalize(request.ReleasePublicKeyPem);
                if (!EcdsaKeys.LooksLikePublicKey(normalized))
                {
                    return new PublishResultDto { Ok = false, Message = "搭子公钥格式不正确（需要 PEM 编码的 P-256 公钥）。", DeckId = id, CardCount = import.Cards.Count };
                }

                _store.SetMeta(MetaEmergencyPublicKey, normalized);
                try
                {
                    File.WriteAllText(_paths.BuddyPublicKeyFile, normalized);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.LogWarning(ex, "写入搭子公钥文件失败，已保存到数据库");
                }

                fingerprint = EcdsaKeys.Fingerprint(normalized);
            }

            return new PublishResultDto
            {
                Ok = true,
                DeckId = id,
                CardCount = import.Cards.Count,
                Skipped = import.Duplicates,
                Message = $"已导入词库「{name}」，共 {import.Cards.Count} 张卡片。",
                KeyFingerprint = fingerprint,
            };
        }
    }

    /// <summary>
    /// 学习者自己导入词库（界面上的"导入词表"）。不需要管理员，但也不会写逃生公钥。
    /// </summary>
    public DeckInfoDto ImportDeck(DeckImportRequest request)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(request.CardsJson))
            {
                throw new GuardException("empty_deck", "词表内容为空。");
            }

            var import = Core.Import.VocabImporter.ImportText(request.CardsJson, request.FileName ?? request.DeckName);
            if (import.Issues.FirstOrDefault(i => i.IsError) is { } firstError)
            {
                throw new GuardException(import.Cards.Count == 0 ? "empty_deck" : "bad_deck", firstError.ToString());
            }

            if (import.Cards.Count == 0)
            {
                throw new GuardException("empty_deck", "没有解析到任何单词：" + import.Summary());
            }

            var name = string.IsNullOrWhiteSpace(request.DeckName) ? "我的词表" : request.DeckName.Trim();
            var id = Slug(name);
            if (BuiltInDeck.HasCatalogId(id))
            {
                throw new GuardException("deck_exists", $"「{name}」使用了内置词库的标识，请换个名称。");
            }

            var existing = _store.GetDeck(id);
            if (existing is not null && !request.ReplaceExisting && !existing.IsBuiltIn)
            {
                // 同名就覆盖学习者的自建词库；内置词库绝不覆盖。
                request.ReplaceExisting = true;
            }

            if (existing is { IsBuiltIn: true } && !request.ReplaceExisting)
            {
                throw new GuardException("deck_exists", $"「{name}」是内置词库，换个名字再导入。");
            }

            var deck = new DeckRecord
            {
                Id = id,
                Name = name,
                Cards = import.Cards,
                ImportedUtc = _clock.UtcNow,
                IsBuiltIn = existing?.IsBuiltIn ?? false,
            };
            _store.UpsertDeck(deck);
            _log?.LogInformation("导入词库 {Name}（{Count} 张）", name, import.Cards.Count);

            var now = _clock.UtcNow;
            var counts = _store.DeckCounts(id, now);
            return new DeckInfoDto
            {
                Id = id,
                Name = name,
                CardCount = import.Cards.Count,
                ImportedUtc = deck.ImportedUtc,
                IsBuiltIn = deck.IsBuiltIn,
                DueCount = counts.Due,
                MasteredCount = counts.Mastered,
            };
        }
    }

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant()
            .Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-')
            .ToArray();
        var slug = new string(chars).Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }

        return string.IsNullOrWhiteSpace(slug) ? "deck-" + Guid.NewGuid().ToString("N")[..8] : slug[..Math.Min(48, slug.Length)];
    }

    public SimpleResultDto SetSchedule(SetScheduleRequest request)
    {
        lock (_gate)
        {
            var message = ApplyScheduleLocked(request);
            return new SimpleResultDto { Ok = true, Message = message };
        }
    }

    /// <summary>
    /// 学生本人在界面上设置每日锁定时段。契约武装后禁止，避免自己给自己开后门；
    /// 训练/未武装状态下允许，等于先把自己的作息计划写进去。
    /// </summary>
    public ScheduleDto SetScheduleByUser(SetScheduleRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var blockedBySession = _session is { IsOpen: true, TrainingMode: false };
            if (IsModeEnabledLocked(now) || blockedBySession)
            {
                throw new GuardException("schedule_locked", "契约已经生效，每天锁定时段只能由管理员修改。");
            }

            ApplyScheduleLocked(request);
            return Schedule();
        }
    }

    /// <summary>
    /// 每日背诵词量 + 每次武装的时间上限。词量在武装期间只能往上调（防止"把自己改轻松"），
    /// 武装时间上限随时可改，因为它只影响"这次锁定最长持续多久"。
    /// </summary>
    public LearningSettingsDto SetLearningSettings(LearningSettingsDto request)
    {
        lock (_gate)
        {
            if (request.DailyWords < 3 || request.DailyWords > 200)
            {
                throw new GuardException("bad_daily_words", "每日背诵词量应在 3 ~ 200 之间。");
            }

            if (request.ArmLimitMinutes < 0 || request.ArmLimitMinutes > 1440)
            {
                throw new GuardException("bad_arm_limit", "每次武装的时间上限应在 0 ~ 1440 分钟之间（0 表示不限）。");
            }

            if (request.TestMode is { } mode && !Enum.IsDefined(mode))
            {
                throw new GuardException("bad_test_mode", "请选择词义模式或拼写模式。");
            }

            if (request.StudyOrder is { } order && !Enum.IsDefined(order))
            {
                throw new GuardException("bad_study_order", "请选择顺序模式或乱序模式。");
            }

            var now = _clock.UtcNow;
            var floorWords = ReadIntMetaLocked(MetaFloorWords);
            var words = request.DailyWords;
            var clamped = false;

            // 已经武装时不允许关掉"每天自动重新武装"：那等于给自己留一个明天的后门。
            if (!UsesManualForcedModeLocked() && IsModeEnabledLocked(now) && _options.AutoRearmDaily && !request.AutoRearmDaily)
            {
                throw new GuardException("auto_rearm_locked", "强制模式已经开启，不能关闭“每天自动重新武装”。");
            }

            // 已经武装时不允许把每日词量调低：否则"加量"只靠改设置就能绕过。
            if (IsModeEnabledLocked(now) && floorWords > 0 && words < floorWords)
            {
                words = floorWords;
                clamped = true;
            }

            _options.DailyWords = words;
            _options.ArmLimitMinutes = request.ArmLimitMinutes;
            _options.AutoRearmDaily = request.AutoRearmDaily;
            _options.TestMode = request.TestMode ?? _options.TestMode;
            _options.StudyOrder = request.StudyOrder ?? _options.StudyOrder;
            _options.Normalize();
            _options.Save(_paths);

            _store.SetMeta(MetaFloorWords, words.ToString(CultureInfo.InvariantCulture));

            // 上限变化后立刻重新计时，避免"刚调小上限却还要等老计时走完"。
            if (IsArmedNow(now) && _options.ArmLimitMinutes > 0)
            {
                var started = _store.GetMetaTime(MetaArmStarted) ?? now;
                var cap = now - TimeSpan.FromMinutes(_options.ArmLimitMinutes);
                if (started < cap)
                {
                    _store.SetMetaTime(MetaArmStarted, cap);
                }
            }

            var limitText = _options.ArmLimitMinutes <= 0
                ? "不限"
                : _options.ArmLimitMinutes >= 60
                    ? $"{_options.ArmLimitMinutes / 60} 小时{(_options.ArmLimitMinutes % 60 > 0 ? $" {_options.ArmLimitMinutes % 60} 分" : string.Empty)}"
                    : $"{_options.ArmLimitMinutes} 分钟";

            return new LearningSettingsDto
            {
                DailyWords = _options.DailyWords,
                ArmLimitMinutes = _options.ArmLimitMinutes,
                AutoRearmDaily = _options.AutoRearmDaily,
                TestMode = _options.TestMode,
                StudyOrder = _options.StudyOrder,
                Message = clamped
                    ? $"强制模式已经开启，每日词量只能往上调：已保留 {_options.DailyWords} 个/天，每次武装上限 {limitText}。"
                    : $"已保存：每天 {_options.DailyWords} 个词，每次武装上限 {limitText}。",
            };
        }
    }

    private string ApplyScheduleLocked(SetScheduleRequest request)
    {
        var sched = ValidateSchedule(request);
        _options.Schedule = sched;
        _options.Normalize();
        _options.Save(_paths);
        ResetAutoSessionDayLocked();
        return $"学习时间窗已设置为 {(sched.Enabled ? $"{sched.StartTime}–{sched.EndTime}（{sched.Days.Count} 天）" : "全天锁定")}。";
    }

    private static ScheduleOptions ValidateSchedule(SetScheduleRequest request)
    {
        var sched = new ScheduleOptions
        {
            Enabled = request.Enabled,
            StartTime = request.StartTime,
            EndTime = request.EndTime,
            Days = request.Days.Count > 0 ? request.Days.Distinct().Where(d => d is >= 1 and <= 7).ToList() : new List<int> { 1, 2, 3, 4, 5, 6, 7 },
        };

        if (sched.Enabled && !ScheduleOptions.TryParseTime(sched.StartTime, out _))
        {
            throw new GuardException("bad_schedule", "开始时间格式应为 HH:mm。");
        }

        if (sched.Enabled && !ScheduleOptions.TryParseTime(sched.EndTime, out _))
        {
            throw new GuardException("bad_schedule", "结束时间格式应为 HH:mm。");
        }

        if (sched.Enabled && sched.TryParseWindow(out var start, out var end) && start == end)
        {
            throw new GuardException("bad_schedule", "开始时间和结束时间不能相同；如果你想要全天锁定，请关闭\"只在指定时段锁定\"。");
        }

        return sched;
    }

    public SimpleResultDto SetConfig(SetConfigRequest request)
    {
        lock (_gate)
        {
            GuardOptions? options;
            try
            {
                options = JsonSerializer.Deserialize<GuardOptions>(request.OptionsJson, JsonDefaults.Options);
            }
            catch (JsonException ex)
            {
                throw new GuardException("bad_config", "配置 JSON 解析失败：" + ex.Message);
            }

            if (options is null)
            {
                throw new GuardException("bad_config", "配置内容为空。");
            }

            options.Normalize();
            options.Save(_paths);
            _options = options;
            _notifier = CompositeNotifier.FromOptions(options, _paths, (channel, ex) => _log?.LogWarning(ex, "通知渠道 {Channel} 发送失败", channel));
            return new SimpleResultDto { Ok = true, Message = "配置已更新。" };
        }
    }

    // ------------------------------------------------------------------ 界面存活上报

    public void MarkAppReady(AppReadyDto ready)
    {
        lock (_gate)
        {
            _appLastSeen = _clock.UtcNow;
            _missingSince = null;
            _missingReported = false;
            _store.SetMetaTime(MetaAppReadyAt, _clock.UtcNow);
            _log?.LogInformation("学习界面已就绪，PID={Pid}", ready.ProcessId);
            if (_session is { IsOpen: true } session)
            {
                session.AppLaunchAttempts = 0;
                SaveSessionLocked(session);
            }
        }
    }

    public void MarkAppClosing(string? reason)
    {
        lock (_gate)
        {
            _store.SetMetaTime(MetaLastAppClose, _clock.UtcNow);
            _log?.LogInformation("学习界面请求退出：{Reason}", reason ?? "（未说明）");
        }
    }

    /// <summary>
    /// 训练模式专用：直接结束会话，不走冷静期、不记违约。
    /// 强制锁定会话不能调用这个（必须走放弃流程），否则等于留了后门。
    /// </summary>
    public SimpleResultDto EndTrainingSession(string? reason = null)
    {
        lock (_gate)
        {
            if (_session is not { IsOpen: true } session)
            {
                throw new GuardException("no_session", "当前没有进行中的学习会话。");
            }

            if (!session.TrainingMode)
            {
                throw new GuardException("not_training", "强制锁定的会话不能直接结束，请使用放弃流程。");
            }

            session.Status = SessionStatus.Abandoned;
            session.EndedUtc = _clock.UtcNow;
            session.LastAbandonReason = string.IsNullOrWhiteSpace(reason) ? "训练模式手动结束" : reason.Trim();
            SaveSessionLocked(session);
            _log?.LogInformation("训练会话 {SessionId} 已结束。", session.Id);
            return new SimpleResultDto { Ok = true, Message = "训练已结束。" };
        }
    }

    private static string ProgressText(long ms)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }
}