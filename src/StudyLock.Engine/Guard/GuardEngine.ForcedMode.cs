using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using StudyLock.Core.Config;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;
using StudyLock.Core.Security;
using StudyLock.Engine.Notify;
using StudyLock.Engine.Storage;

namespace StudyLock.Engine.Guard;

/// <summary>
/// v4 强制模式：监督人/发布者公钥登记、邀请链接、任务包导入、今日目标合成、结束日期规则与监督人解锁。
/// 所有公钥与任务包以 JSON 存放在 meta 表里——量很小，但必须在服务端（_gate 内）读写。
/// </summary>
public sealed partial class GuardEngine
{
    private (Guid Id, string Code, DateTimeOffset ExpiresUtc)? _pendingModeClose;

    private const string MetaForcedStarted = "forced.armed_at";
    private const string MetaDeviceId = "device.id";
    private const string MetaForcedKeys = "forced.keys";
    private const string MetaForcedInvites = "forced.invites";
    private const string MetaForcedTasks = "forced.tasks";
    private const string MetaSelfGoalJson = "goal.self.json";
    private const string MetaSelfGoalDay = "goal.self.day";
    private const string MetaUsedUnlockTickets = "forced.unlock.used";
    private const string MetaUsedRevokeNonces = "forced.revoke.used";

    private sealed class StoredInvite
    {
        public Invitation Invite { get; set; } = new();

        public string Code { get; set; } = string.Empty;
    }

    private sealed class StoredTask
    {
        public TaskPackage Package { get; set; } = new();

        public string SignedText { get; set; } = string.Empty;

        public string Signature { get; set; } = string.Empty;

        public DateTimeOffset ImportedUtc { get; set; }
    }

    public string DeviceId
    {
        get
        {
            lock (_gate)
            {
                return DeviceIdLocked();
            }
        }
    }

    private string DeviceIdLocked()
    {
        var existing = _store.GetMeta(MetaDeviceId);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            return existing;
        }

        var id = Guid.NewGuid().ToString("N").ToUpperInvariant();
        _store.SetMeta(MetaDeviceId, id);
        return id;
    }

    // ------------------------------------------------------------------ 公钥登记

    public List<RegisteredKey> RegisteredKeys()
    {
        lock (_gate)
        {
            return LoadKeysLocked();
        }
    }

    public bool HasSupervisor()
    {
        lock (_gate)
        {
            return LoadKeysLocked().Any(k => k.Role == KeyRole.Supervisor);
        }
    }

    private List<RegisteredKey> LoadKeysLocked()
    {
        var json = _store.GetMeta(MetaForcedKeys);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<RegisteredKey>();
        }

        try
        {
            return JsonDefaults.Deserialize<List<RegisteredKey>>(json) ?? new List<RegisteredKey>();
        }
        catch (JsonException ex)
        {
            _log?.LogWarning(ex, "公钥登记表损坏，按空表处理");
            return new List<RegisteredKey>();
        }
    }

    private void SaveKeysLocked(List<RegisteredKey> keys) => _store.SetMeta(MetaForcedKeys, JsonDefaults.Serialize(keys));

    private List<StoredInvite> LoadInvitesLocked()
    {
        var json = _store.GetMeta(MetaForcedInvites);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<StoredInvite>();
        }

        try
        {
            return JsonDefaults.Deserialize<List<StoredInvite>>(json) ?? new List<StoredInvite>();
        }
        catch (JsonException)
        {
            return new List<StoredInvite>();
        }
    }

    private void SaveInvitesLocked(List<StoredInvite> invites) =>
        _store.SetMeta(MetaForcedInvites, JsonDefaults.Serialize(invites));

    private List<StoredTask> LoadTasksLocked()
    {
        var json = _store.GetMeta(MetaForcedTasks);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<StoredTask>();
        }

        try
        {
            return JsonDefaults.Deserialize<List<StoredTask>>(json) ?? new List<StoredTask>();
        }
        catch (JsonException ex)
        {
            _log?.LogWarning(ex, "任务包列表损坏，按空表处理");
            return new List<StoredTask>();
        }
    }

    private void SaveTasksLocked(List<StoredTask> tasks) =>
        _store.SetMeta(MetaForcedTasks, JsonDefaults.Serialize(tasks));

    /// <summary>生成邀请（默认 7 天，界面可选 1~30 天）。网页用它生成密钥对，再把确认码粘回来。</summary>
    public InviteDto CreateInvitation(InviteRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var invites = LoadInvitesLocked();
            invites.RemoveAll(i => i.Invite.ExpiresUtc <= now.AddHours(-1));

            var days = request.ValidityDays > 0
                ? Math.Clamp(request.ValidityDays, 1, 30)
                : Math.Clamp(_options.InviteValidityDays, 1, 30);

            var invite = new Invitation
            {
                InviteId = Guid.NewGuid().ToString("N")[..16].ToUpperInvariant(),
                Device = DeviceIdLocked(),
                Role = request.Role,
                Name = (request.Name ?? string.Empty).Trim(),
                Nonce = Base32.Encode(RandomNumberGenerator.GetBytes(10)),
                CreatedUtc = now,
                ExpiresUtc = now.AddDays(days),
            };

            var code = InvitationCodec.Create(invite);
            invites.Add(new StoredInvite { Invite = invite, Code = code });
            SaveInvitesLocked(invites);

            var roleText = KeyRoleText.Describe(invite.Role);
            return new InviteDto
            {
                Ok = true,
                Code = code,
                Link = InvitationCodec.ToLink(code),
                ExpiresUtc = invite.ExpiresUtc,
                Role = invite.Role,
                RoleText = roleText,
                Instructions =
                    $"把这条邀请链接发给{roleText}，让对方在用浏览器打开 web/invite.html 后生成密钥，再把页面给出的确认码粘回这里。" +
                    $"邀请 {days} 天内有效（到 {invite.ExpiresUtc.ToLocalTime():yyyy-MM-dd HH:mm} 为止）；{roleText}的私钥只留在对方手里，服务只保存公钥。",
            };
        }
    }

    /// <summary>登记网页回传的确认码：验签通过才算"监督人/发布者本人"。</summary>
    public RegisterInviteResultDto RegisterInvitation(RegisterInviteRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            if (!ConfirmationCodec.TryParse(Core.Security.ProtocolLink.Normalize(request.Code), out var confirmation, out var signedText, out var signature, out var error) ||
                confirmation is null || signedText is null || signature is null)
            {
                throw new GuardException("invalid_confirmation", error ?? "确认码格式不正确。");
            }

            var invites = LoadInvitesLocked();
            var stored = invites.FirstOrDefault(i => string.Equals(i.Invite.InviteId, confirmation.InviteId, StringComparison.OrdinalIgnoreCase));
            if (stored is null)
            {
                throw new GuardException("invite_not_found", "找不到这条邀请：可能已经用过、过期，或者不是本机生成的。请重新生成邀请链接。");
            }

            if (stored.Invite.ExpiresUtc <= now)
            {
                throw new GuardException("invite_expired", "邀请已过期，请重新生成邀请链接。");
            }

            if (!string.Equals(stored.Invite.Device, DeviceIdLocked(), StringComparison.OrdinalIgnoreCase))
            {
                throw new GuardException("device_mismatch", "这条邀请不是发给本机的。");
            }

            if (!string.Equals(stored.Invite.Nonce, confirmation.Nonce, StringComparison.Ordinal))
            {
                throw new GuardException("invite_mismatch", "确认码和邀请对不上（可能被换过）。请让监督人重新打开邀请链接生成。");
            }

            if (stored.Invite.Role != confirmation.Role)
            {
                throw new GuardException("invite_role_mismatch", "确认码里的角色与邀请不一致。");
            }

            if (!EcdsaKeys.VerifyPayload(confirmation.PublicKeyPem, signedText, signature))
            {
                throw new GuardException("signature_invalid", "确认码签名校验失败：请确认它是在监督人网页里、用对应的私钥生成的。");
            }

            var keys = LoadKeysLocked();
            var fingerprint = EcdsaKeys.Fingerprint(confirmation.PublicKeyPem);
            var existing = keys.FirstOrDefault(k => string.Equals(k.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                invites.Remove(stored);
                SaveInvitesLocked(invites);
                return new RegisterInviteResultDto
                {
                    Ok = true,
                    Message = $"这把公钥已经登记过了：{existing.DisplayName}（{existing.RoleText}）。",
                    Fingerprint = fingerprint,
                    RoleText = existing.RoleText,
                    Name = existing.Name,
                };
            }

            var firstSupervisor = confirmation.Role == KeyRole.Supervisor && !keys.Any(k => k.Role == KeyRole.Supervisor);
            var name = string.IsNullOrWhiteSpace(confirmation.Name) ? stored.Invite.Name : confirmation.Name.Trim();
            keys.Add(new RegisteredKey
            {
                Fingerprint = fingerprint,
                PublicKeyPem = EcdsaKeys.Normalize(confirmation.PublicKeyPem),
                Role = confirmation.Role,
                Name = name,
                RegisteredUtc = now,
            });
            SaveKeysLocked(keys);
            if (firstSupervisor)
            {
                EnableManualForcedModeLocked(now);
            }

            invites.Remove(stored);
            SaveInvitesLocked(invites);
            ResetAutoSessionDayLocked();

            NotifyLocked(new GuardNotification(
                confirmation.Role == KeyRole.Supervisor ? "监督人公钥已登记" : "发布者公钥已登记",
                $"已登记 {KeyRoleText.Describe(confirmation.Role)}「{(string.IsNullOrWhiteSpace(name) ? fingerprint : name)}」，指纹 {fingerprint}。",
                NotificationLevel.Info,
                DedupKey: "key-registered-" + fingerprint));

            return new RegisterInviteResultDto
            {
                Ok = true,
                Message = firstSupervisor ? "已登记监督人。开始下一轮学习或加练时会锁定。" : $"已登记{KeyRoleText.Describe(confirmation.Role)}：{(string.IsNullOrWhiteSpace(name) ? fingerprint : name)}（指纹 {fingerprint}）。",
                Fingerprint = fingerprint,
                RoleText = KeyRoleText.Describe(confirmation.Role),
                Name = name,
            };
        }
    }

    public ForcedModeStatusDto ForcedStatus()
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var keys = LoadKeysLocked();
            var invites = LoadInvitesLocked().Where(i => i.Invite.ExpiresUtc > now).ToList();
            var tasks = ActiveTasksLocked(now);
            var goal = CurrentGoalDescriptionLocked(now);
            var armed = IsArmedNow(now);
            var enabled = IsModeEnabledLocked(now);
            var end = HardLockEndLocked();
            var schedule = UsesManualForcedModeLocked() ? null : Schedule();
            var supervisors = keys.Count(k => k.Role == KeyRole.Supervisor);

            return new ForcedModeStatusDto
            {
                Armed = armed,
                ModeEnabled = enabled,
                EndDateUtc = end,
                HasSupervisor = supervisors > 0,
                SupervisorCount = supervisors,
                Keys = keys.Select(k => new RegisteredKeyDto
                {
                    Fingerprint = k.Fingerprint,
                    Name = k.Name,
                    RoleText = k.RoleText,
                    RegisteredUtc = k.RegisteredUtc,
                    DisplayName = k.DisplayName,
                }).ToList(),
                PendingInvites = invites.Select(i => new PendingInviteDto
                {
                    InviteId = i.Invite.InviteId,
                    RoleText = KeyRoleText.Describe(i.Invite.Role),
                    Name = i.Invite.Name,
                    ExpiresUtc = i.Invite.ExpiresUtc,
                    Code = i.Code,
                }).ToList(),
                Tasks = tasks.Select(t => new ActiveTaskDto
                {
                    Issuer = t.Package.Issuer,
                    IssuerName = keys.FirstOrDefault(k => k.Fingerprint == t.Package.Issuer)?.Name ?? string.Empty,
                    Version = t.Package.Version,
                    ValidFrom = t.Package.ValidFrom,
                    ValidTo = t.Package.ValidTo,
                    GoalDescription = t.Package.ToGoal().Describe(),
                    ImportedUtc = t.ImportedUtc,
                    HardEndUtc = t.Package.HardEndUtc,
                }).ToList(),
                Schedule = schedule,
                Summary = BuildForcedSummaryLocked(enabled, supervisors, tasks.Count, goal),
                LockedReason = enabled
                    ? "开始每日学习或加练时会立即锁定。提前关闭强制模式需要监督人签名。"
                    : supervisors == 0
                        ? "还没有监督人：先复制邀请链接给对方，拿到确认码再回来。"
                        : "强制模式已关闭。可在这里重新开启。",
                ServiceAvailable = true,
                DeviceId = DeviceIdLocked(),
                ServerUtc = now,
                InMaintenance = InMaintenanceNow(now),
            };
        }
    }

    private string BuildForcedSummaryLocked(bool armed, int supervisors, int taskCount, string goal)
    {
        if (!armed)
        {
            return supervisors == 0
                ? "未开启（还没有登记监督人）"
                : $"未开启（已登记 {supervisors} 位监督人）";
        }

        return $"已开启。今日目标 {goal}，生效任务 {taskCount} 个。";
    }

    // ------------------------------------------------------------------ 任务包

    public TaskImportResultDto ImportTask(TaskImportRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            if (!TaskCodec.TryParse(Core.Security.ProtocolLink.Normalize(request.Code), out var envelope, out var parseError) || envelope is null)
            {
                throw new GuardException("invalid_task_code", parseError ?? "任务码格式不正确。");
            }

            var package = envelope.Package;
            var keys = LoadKeysLocked();
            var issuer = keys.FirstOrDefault(k => string.Equals(k.Fingerprint, package.Issuer, StringComparison.OrdinalIgnoreCase));
            if (issuer is null)
            {
                throw new GuardException("unknown_issuer", "这个任务码的签发者没有登记在这台机器上，无法验证签名。");
            }

            if (!TaskCodec.Verify(envelope, issuer.PublicKeyPem))
            {
                throw new GuardException("signature_invalid", "任务码签名校验失败：可能被改过，或者不是这位发布者签的。");
            }

            if (!string.Equals(package.Audience, "local", StringComparison.OrdinalIgnoreCase))
            {
                throw new GuardException("bad_audience", "这个任务包不是给本机的。");
            }

            if (!string.Equals(package.Device, DeviceIdLocked(), StringComparison.OrdinalIgnoreCase))
            {
                throw new GuardException("device_mismatch", "这个任务包是发给别的设备的，本机用不了。");
            }

            if (now.AddMinutes(5) < package.ValidFrom)
            {
                throw new GuardException("task_not_yet_valid", $"任务包要到 {package.ValidFrom.ToLocalTime():yyyy-MM-dd HH:mm} 才生效。");
            }

            if (now > package.ValidTo)
            {
                throw new GuardException("task_expired", "任务包已经过期。");
            }

            var tasks = LoadTasksLocked();
            var latest = tasks
                .Where(t => string.Equals(t.Package.Issuer, issuer.Fingerprint, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Package.Version)
                .DefaultIfEmpty(0)
                .Max();
            if (package.Version <= latest)
            {
                throw new GuardException(
                    "task_replay",
                    $"这个任务包是版本 {package.Version}，本机已经收过版本 {latest}；旧码不能覆盖新码。");
            }

            DateTimeOffset? shortened = null;
            if (package.HardEndUtc is { } hardEnd)
            {
                if (issuer.Role != KeyRole.Supervisor)
                {
                    throw new GuardException("not_supervisor", "只有监督人可以提前结束强制模式。发布者的任务包不能改结束日期。");
                }

                if (!UsesManualForcedModeLocked() && hardEnd <= now)
                {
                    throw new GuardException("bad_end_date", "任务包里的结束日期已经过去了。");
                }

                var current = HardLockEndLocked();
                if (current is { } existingEnd && hardEnd > existingEnd)
                {
                    throw new GuardException("end_date_cannot_extend", "监督人签名只能把结束日期提前，不能延后。");
                }

                shortened = UsesManualForcedModeLocked() ? null : hardEnd;
            }

            tasks.Add(new StoredTask
            {
                Package = package,
                SignedText = envelope.SignedText,
                Signature = envelope.Signature,
                ImportedUtc = now,
            });
            SaveTasksLocked(tasks);

            if (shortened is { } newEnd)
            {
                _store.SetMetaTime(MetaHardLockEnd, newEnd);
                _log?.LogInformation("监督人签名把强制模式结束日期提前到 {End}", newEnd);
            }

            ResetAutoSessionDayLocked();
            NotifyLocked(new GuardNotification(
                "收到新的任务包",
                $"{issuer.DisplayName}（{issuer.RoleText}）发布了版本 {package.Version} 的任务：{package.ToGoal().Describe()}，有效期至 {package.ValidTo.ToLocalTime():yyyy-MM-dd HH:mm}。",
                NotificationLevel.Info,
                DedupKey: "task-" + issuer.Fingerprint + "-" + package.Version));

            var effective = CurrentGoalDescriptionLocked(now);
            var timing = _session is { IsOpen: true, TrainingMode: false } ? "（进行中的会话继续使用开始时的契约）" : string.Empty;
            return new TaskImportResultDto
            {
                Ok = true,
                Message = $"任务包已生效：{package.ToGoal().Describe()}。" +
                          (shortened is { } end ? $" 结束日期提前到 {end.ToLocalTime():yyyy-MM-dd HH:mm}。" : string.Empty) +
                          $" 今日目标：{effective}{timing}。",
                Issuer = issuer.Fingerprint,
                IssuerName = issuer.Name,
                Version = package.Version,
                GoalDescription = package.ToGoal().Describe(),
                ValidTo = package.ValidTo,
                HardEndUtc = shortened,
            };
        }
    }

    private List<StoredTask> ActiveTasksLocked(DateTimeOffset now) =>
        LoadTasksLocked()
            .Where(t => t.Package.ValidFrom <= now && t.Package.ValidTo >= now)
            .OrderBy(t => t.Package.ValidTo)
            .ToList();

    // ------------------------------------------------------------------ 今日目标

    public GoalDto GoalToday()
    {
        lock (_gate)
        {
            return BuildGoalLocked(_clock.UtcNow);
        }
    }

    public GoalDto SetSelfGoal(SelfGoalRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var words = Math.Clamp(request.Words, 0, 500);
            var minutes = Math.Clamp(request.Minutes, 0, 600);
            var accuracy = Math.Clamp(request.Accuracy, 0, 1);

            var current = BuildGoalLocked(now);
            var armed = IsModeEnabledLocked(now);
            if (armed && (words < current.Words || minutes < current.Minutes || accuracy + 1e-9 < current.Accuracy))
            {
                throw new GuardException(
                    "goal_reduced",
                    $"强制模式已经开启，目标只能加不能减。现在的最低要求是：{current.Description}。");
            }

            var floorWords = ReadIntMetaLocked(MetaFloorWords);
            var floorMinutes = ReadIntMetaLocked(MetaFloorMinutes);
            if (armed && (words < floorWords || minutes < floorMinutes))
            {
                throw new GuardException("goal_reduced", "强制模式已经开启，目标只能加不能减。");
            }

            _store.SetMeta(MetaSelfGoalDay, ScheduleMath.DayKey(now));
            _store.SetMeta(MetaSelfGoalJson, JsonDefaults.Serialize(new GoalSpec
            {
                Words = words,
                Accuracy = accuracy,
                Minutes = minutes,
            }));
            ResetAutoSessionDayLocked();
            return BuildGoalLocked(now);
        }
    }

    private GoalSpec? LoadSelfGoalLocked(DateTimeOffset now)
    {
        if (!string.Equals(_store.GetMeta(MetaSelfGoalDay), ScheduleMath.DayKey(now), StringComparison.Ordinal))
        {
            return null;
        }

        var json = _store.GetMeta(MetaSelfGoalJson);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonDefaults.Deserialize<GoalSpec>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private (ContractSpec Contract, DeckRecord Deck) BuildPlannedContractLocked(DateTimeOffset now)
    {
        var goal = BuildGoalLocked(now, includeFloorFallback: false);
        var deck = ResolveDeckLocked(goal.DeckId, null);
        var contract = BuildContractLocked(DefaultSessionRequest(), false, now, goal, deck, includeEndDate: false);
        return (contract, deck);
    }

    private (ContractSpec? Contract, DeckRecord? Deck) TryBuildPlannedContractLocked(DateTimeOffset now, out string? error)
    {
        try
        {
            error = null;
            return BuildPlannedContractLocked(now);
        }
        catch (GuardException ex)
        {
            error = ex.Message;
            return (null, null);
        }
    }

    private string CurrentGoalDescriptionLocked(DateTimeOffset now)
    {
        if (_session is { IsOpen: true, TrainingMode: false } active)
        {
            return DescribeDailyGoal(active.Contract, active.WordPlan);
        }

        var (contract, deck) = TryBuildPlannedContractLocked(now, out var error);
        if (contract is null)
        {
            return error ?? "未设置";
        }

        var plan = contract.Target == ContractTarget.MasteryWords && deck is not null
            ? BuildDailyWordPlanLocked(deck, contract.TargetWords, now)
            : null;
        return DescribeDailyGoal(contract, plan);
    }

    private static string DescribeDailyGoal(ContractSpec contract, DailyWordPlan? plan)
    {
        if (DailyWordCountsDto.From(plan) is not { } counts)
        {
            return GoalMath.FromContract(contract).Describe();
        }

        if (counts.Total == 0)
        {
            return "今天没有新词或到期复习词";
        }

        var summary = GoalMath.FromContract(contract with { TargetWords = counts.Total }).Describe();
        return $"{summary}（新词 {counts.NewWords}、到期复习 {counts.ReviewWords}）";
    }

    private GoalDto BuildGoalLocked(DateTimeOffset now, bool includeFloorFallback = true)
    {
        var self = LoadSelfGoalLocked(now);
        var tasks = ActiveTasksLocked(now);
        var keys = LoadKeysLocked();
        var merged = GoalMath.Merge(
            new GoalSpec?[] { self }
                .Concat(tasks.Select(t => (GoalSpec?)t.Package.ToGoal()))
                .ToArray());

        var sources = new List<string>();

        // 既没有自设目标、也没有生效任务包时，会话实际执行的是"目标下限"（floor）：
        // CreateSessionLocked 用 max(request, floor) 算最终目标。把 floor 显示出来，
        // 才不会出现「强制模式」页写"今日目标 未设置"、「今日」页却在背 30 词。
        // 只用 floor，不套默认值：默认值比用户这次请求的目标大，会让显示的目标
        // 大过实际执行的契约（也会把测试里 4 词的小词库顶到 30 词）。
        if (includeFloorFallback && merged.IsEmpty)
        {
            var floorWords = ReadIntMetaLocked(MetaFloorWords);
            var floorMinutes = ReadIntMetaLocked(MetaFloorMinutes);
            if (floorWords > 0 || floorMinutes > 0)
            {
                merged = new GoalSpec
                {
                    Words = floorWords,
                    Minutes = floorWords > 0 ? 0 : floorMinutes,
                    Accuracy = _options.Defaults.MinAccuracy,
                };
                sources.Add("上次的目标");
            }
        }

        if (self is { IsEmpty: false })
        {
            sources.Add("本人自设");
        }

        foreach (var task in tasks)
        {
            var name = keys.FirstOrDefault(k => k.Fingerprint == task.Package.Issuer)?.Name;
            sources.Add(string.IsNullOrWhiteSpace(name) ? $"任务包 {task.Package.Issuer[..Math.Min(8, task.Package.Issuer.Length)]}" : $"任务包 · {name}");
        }

        var raised = tasks.Count > 0 && (merged.Words > (self?.Words ?? 0) ||
                                         merged.Minutes > (self?.Minutes ?? 0) ||
                                         merged.Accuracy > (self?.Accuracy ?? 0));

        return new GoalDto
        {
            Words = merged.Words,
            Accuracy = merged.Accuracy,
            Minutes = merged.Minutes,
            DeckId = merged.DeckId,
            Description = merged.Describe(),
            Sources = sources,
            RaisedByTask = raised,
        };
    }

    // ------------------------------------------------------------------ 强制模式开关

    private bool UsesManualForcedModeLocked() => !string.IsNullOrEmpty(_store.GetMeta(MetaForcedStarted));

    private void EnableManualForcedModeLocked(DateTimeOffset now)
    {
        _pendingModeClose = null;
        _store.SetMetaTime(MetaForcedStarted, now);
        _store.SetMeta(MetaAutoArm, "1");
        _store.SetMetaTime(MetaHardLockEnd, null);
        if (_session is not { IsOpen: true })
        {
            SetArmedLocked(false, now);
        }
    }

    private void RequireSupervisorLocked()
    {
        if (!LoadKeysLocked().Any(k => k.Role == KeyRole.Supervisor))
        {
            throw new GuardException("no_supervisor", "请先登记至少一位监督人。");
        }
    }

    public ForcedModePreviewDto PreviewForcedMode(ForcedModeEnableRequest request)
    {
        lock (_gate)
        {
            RequireSupervisorLocked();
            var (contract, _) = BuildPlannedContractLocked(_clock.UtcNow);
            return new ForcedModePreviewDto { MaxLockMinutes = SessionLockLimitMinutes(contract) };
        }
    }

    private int SessionLockLimitMinutes(ContractSpec contract) => _options.ArmLimitMinutes > 0
        ? Math.Min(_options.ArmLimitMinutes, contract.MaxDurationMinutes)
        : contract.MaxDurationMinutes;

    public ForcedModeStatusDto EnableForcedMode(ForcedModeEnableRequest request)
    {
        lock (_gate)
        {
            RequireSupervisorLocked();
            if (!UsesManualForcedModeLocked() || !IsModeEnabledLocked(_clock.UtcNow))
            {
                EnableManualForcedModeLocked(_clock.UtcNow);
            }

            return ForcedStatus();
        }
    }

    public ForcedModeStatusDto ExtendEndDate(EndDateRequest request)
        => throw new GuardException("schedule_removed", "强制模式在开始学习时锁定，已取消结束日期。");

    private void ResetAutoSessionDayLocked() => _store.SetMeta(MetaAutoSessionDay, string.Empty);

    private void DisableForcedModeLocked(DateTimeOffset now)
    {
        _pendingModeClose = null;
        _store.SetMeta(MetaAutoArm, "0");
        SetArmedLocked(false, now);
        ResetAutoSessionDayLocked();
    }

    private bool PauseForMissingSupervisorLocked(DateTimeOffset now)
    {
        var wasArmed = IsModeEnabledLocked(now);
        DisableForcedModeLocked(now);
        return ReleaseOpenLockedSession(now, "没有已登记的监督人，自动解除锁定。") || wasArmed;
    }

    private void RestoreSupervisorRequirementLocked(DateTimeOffset now)
    {
        var autoArm = _store.GetMeta(MetaAutoArm);
        if (autoArm is null && !UsesManualForcedModeLocked() && LoadKeysLocked().Any(k => k.Role == KeyRole.Supervisor))
        {
            EnableManualForcedModeLocked(now);
        }

        if (!UsesManualForcedModeLocked())
        {
            return;
        }

        if (autoArm != "0" && !LoadKeysLocked().Any(k => k.Role == KeyRole.Supervisor))
        {
            PauseForMissingSupervisorLocked(now);
        }
        else if (_session is not { IsOpen: true })
        {
            SetArmedLocked(false, now);
        }
    }

    // ------------------------------------------------------------------ 监督人解锁

    public CloseChallengeDto CreateCloseChallenge()
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            (string SessionId, string ChallengeCode, DateTimeOffset ExpiresUtc) challenge;
            if (_session is { IsOpen: true })
            {
                _pendingModeClose = null;
                challenge = IssueChallengeLocked();
            }
            else
            {
                if (!IsModeEnabledLocked(now))
                {
                    throw new GuardException("no_active_session", "强制模式当前未开启。");
                }

                var id = Guid.NewGuid();
                var code = ChallengeCodec.Create(id, RandomNumberGenerator.GetBytes(10), now);
                var expires = now.AddMinutes(Math.Max(1, _options.EmergencyChallengeMinutes));
                _pendingModeClose = (id, code, expires);
                challenge = (id.ToString("N"), ChallengeCodec.FormatForReading(code), expires);
            }
            var supervisors = LoadKeysLocked().Where(k => k.Role == KeyRole.Supervisor).ToList();
            return new CloseChallengeDto
            {
                SessionId = challenge.SessionId,
                ChallengeCode = challenge.ChallengeCode,
                ExpiresUtc = challenge.ExpiresUtc,
                Instructions =
                    "把挑战码复制给监督人（或用微信/邮件发过去），让监督人打开 web/unlock.html 粘贴、用私钥签名，" +
                    "把页面生成的应答码整段粘回这里。提前结束会记一次违约；发布者的签名不能解锁。",
                SupervisorHint = supervisors.Count == 0
                    ? "还没有登记监督人公钥，无法解锁。"
                    : $"已登记 {supervisors.Count} 位监督人：" +
                      string.Join("、", supervisors.Select(s => string.IsNullOrWhiteSpace(s.Name) ? s.Fingerprint : s.Name)),
            };
        }
    }

    public CloseResultDto SubmitCloseResponse(CloseSubmitRequest request)
    {
        string challengeCode;
        string signature;
        if (UnlockResponseCodec.TryParse(Core.Security.ProtocolLink.Normalize(request.ResponseCode), out var parsedChallenge, out var parsedSignature) &&
            parsedChallenge is not null && parsedSignature is not null)
        {
            challengeCode = parsedChallenge;
            signature = parsedSignature;
        }
        else
        {
            throw new GuardException("invalid_response", "应答码格式不对：应当以 SLU1. 开头，整段从解锁页面复制。");
        }

        lock (_gate)
        {
            var now = _clock.UtcNow;
            var reason = request.Reason ?? string.Empty;
            int total;
            if (_pendingModeClose is { } pending && SameId(pending.Id, request.SessionId))
            {
                if (!IsModeEnabledLocked(now) || now > pending.ExpiresUtc)
                {
                    throw new GuardException("challenge_expired", "挑战码已过期，请重新获取。");
                }

                if (!string.Equals(ChallengeCodec.Normalize(challengeCode), ChallengeCodec.Normalize(pending.Code), StringComparison.Ordinal))
                {
                    throw new GuardException("challenge_mismatch", "应答码与当前挑战码不匹配。");
                }

                VerifyCloseSignatureLocked(challengeCode, signature);
                total = FinishSignedCloseLocked(_session is { IsOpen: true, TrainingMode: false } open ? open : null, reason, now);
            }
            else
            {
                total = VerifySignatureAndReleaseLocked(challengeCode, signature, reason);
            }
            return new CloseResultDto
            {
                Released = true,
                Message = "已由监督人签名关闭强制模式，并停止自动重新锁定。本次操作记了一次违约。",
                ViolationCount = total,
            };
        }
    }

    /// <summary>
    /// 用一张监督人提前签好的一次性解锁码解锁（SLK1...）。
    /// 之所以需要它：被锁在电脑前的人没法"把挑战码发出去"——
    /// 但监督人可以在方便的时候先签好一批，本人拿到任意一张就能解开。
    /// </summary>
    public UnlockTicketResultDto UnlockWithTicket(UnlockTicketRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var code = Core.Security.ProtocolLink.Normalize(request.Code);
            if (!UnlockTicketCodec.TryParse(code, out var ticket, out var signedText, out var signature, out var error) ||
                ticket is null)
            {
                throw new GuardException("unlock_code_invalid", error ?? "解锁码格式不对：应当以 SLK1. 开头。");
            }

            var supervisors = LoadKeysLocked().Where(k => k.Role == KeyRole.Supervisor).ToList();
            if (supervisors.Count == 0)
            {
                throw new GuardException(
                    "no_supervisor",
                    "还没有登记监督人公钥，无法解锁。请先在「强制模式」页让监督人完成确认。");
            }

            var issuer = string.IsNullOrWhiteSpace(ticket.Issuer)
                ? null
                : supervisors.FirstOrDefault(k => string.Equals(k.Fingerprint, ticket.Issuer, StringComparison.OrdinalIgnoreCase));
            var candidates = issuer is not null ? new List<RegisteredKey> { issuer } : supervisors;
            if (!candidates.Any(k => UnlockTicketCodec.Verify(signedText, signature, k.PublicKeyPem)))
            {
                throw new GuardException(
                    "signature_invalid",
                    "解锁码签名校验失败：这张码不是已登记的监督人签发的（发布者签发的解锁码不能用）。");
            }

            if (!string.Equals(ticket.Device, DeviceIdLocked(), StringComparison.OrdinalIgnoreCase))
            {
                throw new GuardException("device_mismatch", "这张解锁码是发给别的设备的，本机不能用。");
            }

            if (ticket.ValidUntilUtc is { } until && now > until)
            {
                throw new GuardException("unlock_code_expired", "这张解锁码已经过期了。");
            }

            var used = LoadUsedUnlockTicketsLocked();
            if (used.Contains(ticket.Sequence))
            {
                throw new GuardException("unlock_code_used", "这张解锁码已经用过了，解锁码只能用一次。");
            }

            used.Add(ticket.Sequence);
            _store.SetMeta(MetaUsedUnlockTickets, JsonDefaults.Serialize(used.OrderBy(x => x).ToList()));

            var session = _session is { IsOpen: true } open ? open : null;
            if (session is not null)
            {
                session.Status = SessionStatus.EmergencyReleased;
                session.EndedUtc = now;
                session.AbandonPending = false;
                session.CooldownRemainingMs = 0;
                RecordViolationLocked(
                    ViolationKind.EmergencyExitUsed,
                    $"使用一次性解锁码 #{ticket.Sequence} 解锁" +
                    (string.IsNullOrWhiteSpace(ticket.Note) ? "。" : "，备注：" + ticket.Note.Trim()),
                    session);
                SaveSessionLocked(session);
            }
            else
            {
                RecordViolationLocked(
                    ViolationKind.EmergencyExitUsed,
                    $"使用一次性解锁码 #{ticket.Sequence} 解除了强制模式（当时没有进行中的会话）。",
                    null);
            }

            DisableForcedModeLocked(now);
            NotifyLocked(new GuardNotification(
                "一次性解锁码被使用",
                $"第 {ticket.Sequence} 号解锁码已使用，强制模式已关闭。本次解锁记了一次违约。",
                NotificationLevel.Critical,
                DedupKey: "unlock-ticket-" + ticket.Sequence));

            return new UnlockTicketResultDto
            {
                Released = true,
                Message = $"已用第 {ticket.Sequence} 号解锁码解开。本次解锁记了一次违约，这张码不能再用。",
                ViolationCount = _store.CountViolations(),
                Sequence = ticket.Sequence,
            };
        }
    }

    /// <summary>
    /// 用被解除者本人签发的解除码（SLD1）解除一位监督人或发布人。
    /// 解除码绑定设备、一次性、可设有效期；签名必须能对上被解除者已登记的公钥。
    /// 最后一位监督人退出时，解除本轮锁定并暂停自动武装。
    /// </summary>
    public RevokeKeyResultDto RevokeKey(RevokeKeyRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var code = Core.Security.ProtocolLink.Normalize(request.Code);
            if (!KeyRevokeCodec.TryParse(code, out var ticket, out var signedText, out var signature, out var error) ||
                ticket is null)
            {
                throw new GuardException("revoke_code_invalid", error ?? "解除码格式不对：应当以 SLD1. 开头。");
            }

            var keys = LoadKeysLocked();
            if (keys.Count == 0)
            {
                throw new GuardException("no_keys", "本机还没有登记任何监督人或发布人。");
            }

            if (!string.Equals(ticket.Device, DeviceIdLocked(), StringComparison.OrdinalIgnoreCase))
            {
                throw new GuardException("device_mismatch", "这张解除码是发给别的设备的，本机不能用。");
            }

            if (ticket.ValidUntilUtc is { } until && now > until)
            {
                throw new GuardException("revoke_code_expired", "这张解除码已经过期了。");
            }

            var nonce = ticket.Nonce.Trim();
            var used = LoadUsedRevokeNoncesLocked();
            if (used.Contains(nonce))
            {
                throw new GuardException("revoke_code_used", "这张解除码已经用过了，解除码只能用一次。");
            }
            var candidates = string.IsNullOrWhiteSpace(ticket.Issuer)
                ? keys.Where(k => k.Role == ticket.Role).ToList()
                : keys.Where(k => string.Equals(k.Fingerprint, ticket.Issuer, StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count == 0)
            {
                throw new GuardException("not_registered", "这张解除码的签发者没有在本机登记。");
            }

            var target = candidates.FirstOrDefault(k => KeyRevokeCodec.Verify(signedText, signature, k.PublicKeyPem));
            if (target is null)
            {
                throw new GuardException("signature_invalid", "解除码签名校验失败：必须由被解除的人本人用私钥签发。");
            }

            if (target.Role != ticket.Role)
            {
                throw new GuardException("role_mismatch", "解除码里写的身份和签发者不一致。");
            }

            keys.Remove(target);
            SaveKeysLocked(keys);

            var remaining = keys.Count(k => k.Role == target.Role);
            var noSupervisor = target.Role == KeyRole.Supervisor && remaining == 0;
            var disarmed = noSupervisor && PauseForMissingSupervisorLocked(now);
            used.Add(nonce);
            _store.SetMeta(
                MetaUsedRevokeNonces,
                JsonDefaults.Serialize(used.OrderBy(x => x, StringComparer.Ordinal).TakeLast(200).ToList()));

            var who = string.IsNullOrWhiteSpace(target.Name) ? target.Fingerprint : target.Name;
            var roleText = KeyRoleText.Describe(ticket.Role);
            NotifyLocked(new GuardNotification(
                $"已解除一位{roleText}",
                $"{who} 已从本机登记中移除。" + (noSupervisor ? "强制模式已自动关闭，重新登记监督人后可再次开启。" : $"同身份还剩 {remaining} 位。"),
                noSupervisor ? NotificationLevel.Critical : NotificationLevel.Warning,
                DedupKey: "revoke-" + target.Fingerprint));

            return new RevokeKeyResultDto
            {
                Role = roleText,
                Name = who,
                RemainingSameRole = remaining,
                NoKeysLeft = keys.Count == 0,
                Disarmed = disarmed,
                Message = noSupervisor
                    ? $"已解除{who}（{roleText}）。强制模式已自动关闭，重新登记监督人后可再次开启。"
                    : $"已解除{who}（{roleText}）。同身份还剩 {remaining} 位。",
            };
        }
    }

    private List<string> LoadUsedRevokeNoncesLocked()
    {
        var json = _store.GetMeta(MetaUsedRevokeNonces);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<string>();
        }

        try
        {
            return JsonDefaults.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    private List<int> LoadUsedUnlockTicketsLocked()
    {
        var json = _store.GetMeta(MetaUsedUnlockTickets);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<int>();
        }

        try
        {
            return JsonDefaults.Deserialize<List<int>>(json) ?? new List<int>();
        }
        catch (JsonException)
        {
            return new List<int>();
        }
    }
}