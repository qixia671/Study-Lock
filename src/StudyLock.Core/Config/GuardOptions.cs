using System.Globalization;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;

namespace StudyLock.Core.Config;

/// <summary>每天允许学习的时间窗（本地时间）。</summary>
public sealed class ScheduleOptions
{
    public bool Enabled { get; set; }

    /// <summary>HH:mm。</summary>
    public string StartTime { get; set; } = "20:00";

    /// <summary>HH:mm。</summary>
    public string EndTime { get; set; } = "22:00";

    /// <summary>1=周一 … 7=周日。</summary>
    public List<int> Days { get; set; } = new() { 1, 2, 3, 4, 5, 6, 7 };

    public bool TryParseWindow(out TimeOnly start, out TimeOnly end)
    {
        start = default;
        end = default;
        return TryParseTime(StartTime, out start) && TryParseTime(EndTime, out end);
    }

    public static bool TryParseTime(string? text, out TimeOnly value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return TimeOnly.TryParseExact(text.Trim(), new[] { "H:mm", "HH:mm", "H:m", "HH:m" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    public ScheduleOptions Clone() => new()
    {
        Enabled = Enabled,
        StartTime = StartTime,
        EndTime = EndTime,
        Days = new List<int>(Days),
    };
}

/// <summary>
/// 服务端配置。保存在 guardsettings.json（只有管理员可写），
/// 其中任何一项都不允许界面进程修改——界面只能通过管道提交"开始会话"。
/// </summary>
public sealed class GuardOptions
{
    public const int CurrentSchema = 1;

    public int SchemaVersion { get; set; } = CurrentSchema;

    /// <summary>主循环 tick 间隔。</summary>
    public int TickSeconds { get; set; } = 2;

    /// <summary>界面心跳超时：超过这个时间没有心跳就判定界面被杀/卡死。</summary>
    public int HeartbeatTimeoutSeconds { get; set; } = 20;

    /// <summary>看门狗检查间隔。</summary>
    public int WatchdogPollSeconds { get; set; } = 3;

    /// <summary>连续拉起失败后的最大退避秒数。</summary>
    public int WatchdogMaxBackoffSeconds { get; set; } = 60;

    /// <summary>放弃契约的冷静期（分钟）。</summary>
    public int AbandonCooldownMinutes { get; set; } = 5;

    /// <summary>放弃理由最少字数。</summary>
    public int AbandonReasonMinLength { get; set; } = 15;

    /// <summary>延迟释放的最短/默认/最长天数。</summary>
    public int MinReleaseDays { get; set; } = 7;

    public int DefaultReleaseDays { get; set; } = 7;

    public int MaxReleaseDays { get; set; } = 14;

    /// <summary>监督人/发布者邀请链接的默认有效期（天）。生成时也可以在界面上单独选。</summary>
    public int InviteValidityDays { get; set; } = 7;

    /// <summary>紧急出口是否强制要求搭子的 ECDSA 签名。关掉就只认挑战码+理由（不建议）。</summary>
    public bool RequireSignatureForEmergency { get; set; } = true;

    /// <summary>紧急出口挑战码有效期（分钟）。</summary>
    public int EmergencyChallengeMinutes { get; set; } = 10;

    /// <summary>无操作多少秒后暂停计时。</summary>
    public int IdlePauseSeconds { get; set; } = 30;

    /// <summary>两次答题的最小间隔（毫秒），低于此值的点击不计分——防"乱点刷进度"。</summary>
    public int MinAnswerIntervalMs { get; set; } = 250;

    /// <summary>默认契约的单次最长时限（分钟）。</summary>
    public int DefaultMaxDurationMinutes { get; set; } = 240;

    /// <summary>硬锁模式的总到期日距今天数，作为安全阀。</summary>
    public int HardLockEndDays { get; set; } = 30;

    /// <summary>网络校时间隔（分钟）。</summary>
    public int NetworkTimeSyncMinutes { get; set; } = 15;

    /// <summary>网络校时的可容忍误差（秒），超过则认为本机时钟被改。</summary>
    public int NetworkTimeToleranceSeconds { get; set; } = 120;

    /// <summary>是否在锁定状态下自动拉起学习界面。</summary>
    public bool StartAppOnLock { get; set; } = true;

    /// <summary>是否允许"训练模式"（不锁定、不记违约，用于演示与自动化测试）。</summary>
    public bool AllowTrainingMode { get; set; } = true;

    /// <summary>每日背诵词量：自动开始会话时用它，界面上也可以改。</summary>
    public int DailyWords { get; set; } = 30;

    /// <summary>每次武装的最长持续时间（分钟，0 = 不限）。到点自动解除武装。</summary>
    public int ArmLimitMinutes { get; set; } = 240;

    /// <summary>新试卷使用的题型。</summary>
    public TestQuestionKind TestMode { get; set; } = TestQuestionKind.Meaning;

    public StudyOrder StudyOrder { get; set; }

    /// <summary>今天任务完成后是否在下一个锁定时段自动重新武装。</summary>
    public bool AutoRearmDaily { get; set; } = true;

    /// <summary>绑定搭子（延迟释放通知对象）。</summary>
    public string? BuddyName { get; set; }

    public string? BuddyContact { get; set; }

    /// <summary>群机器人 webhook（企业微信 / 钉钉 / Server 酱 通用 text 格式）。</summary>
    public string? WebhookUrl { get; set; }

    public string? SmtpHost { get; set; }

    public int SmtpPort { get; set; } = 587;

    public bool SmtpUseSsl { get; set; } = true;

    public string? SmtpUser { get; set; }

    /// <summary>SMTP 密码。settings 文件只有管理员可读，但仍建议用独立邮箱的应用专用密码。</summary>
    public string? SmtpPassword { get; set; }

    public string? SmtpFrom { get; set; }

    public string? SmtpTo { get; set; }

    /// <summary>延迟释放等待期内，每天最多提醒一次搭子。</summary>
    public bool DailyBuddyReminder { get; set; } = true;

    /// <summary>默认契约参数。</summary>
    public ContractDefaultsDto Defaults { get; set; } = new();

    public ScheduleOptions Schedule { get; set; } = new();

    /// <summary>界面可执行文件相对服务目录的路径。</summary>
    public string AppExecutableRelativePath { get; set; } = "StudyLock.App.exe";

    /// <summary>服务每次启动时校验界面二进制的发布签名信息，防替换。</summary>
    public bool VerifyAppBinary { get; set; } = true;

    public static GuardOptions LoadOrDefault(AppPaths paths)
    {
        try
        {
            if (File.Exists(paths.SettingsFile))
            {
                var json = File.ReadAllText(paths.SettingsFile);
                var options = JsonDefaults.Deserialize<GuardOptions>(json);
                if (options is not null)
                {
                    options.Normalize();
                    return options;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            // 配置坏了不要紧，用默认值继续；管理员工具里会看到"配置已重置"。
        }

        var fresh = new GuardOptions();
        fresh.Normalize();
        return fresh;
    }

    public void Save(AppPaths paths)
    {
        Normalize();
        var json = System.Text.Json.JsonSerializer.Serialize(this, JsonDefaults.Pretty);
        var tmp = paths.SettingsFile + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, paths.SettingsFile, overwrite: true);
    }

    /// <summary>把越界值钳回合法区间，避免手改配置把服务搞死。</summary>
    public void Normalize()
    {
        SchemaVersion = CurrentSchema;
        TickSeconds = Math.Clamp(TickSeconds, 1, 30);
        HeartbeatTimeoutSeconds = Math.Clamp(HeartbeatTimeoutSeconds, 5, 120);
        WatchdogPollSeconds = Math.Clamp(WatchdogPollSeconds, 1, 60);
        WatchdogMaxBackoffSeconds = Math.Clamp(WatchdogMaxBackoffSeconds, 5, 600);
        AbandonCooldownMinutes = Math.Clamp(AbandonCooldownMinutes, 1, 60);
        AbandonReasonMinLength = Math.Clamp(AbandonReasonMinLength, 5, 200);
        MinReleaseDays = Math.Clamp(MinReleaseDays, 1, 60);
        MaxReleaseDays = Math.Clamp(MaxReleaseDays, MinReleaseDays, 90);
        DefaultReleaseDays = Math.Clamp(DefaultReleaseDays, MinReleaseDays, MaxReleaseDays);
        InviteValidityDays = Math.Clamp(InviteValidityDays, 1, 30);
        EmergencyChallengeMinutes = Math.Clamp(EmergencyChallengeMinutes, 1, 60);
        IdlePauseSeconds = Math.Clamp(IdlePauseSeconds, 10, 300);
        MinAnswerIntervalMs = Math.Clamp(MinAnswerIntervalMs, 50, 3000);
        DefaultMaxDurationMinutes = Math.Clamp(DefaultMaxDurationMinutes, 10, 720);
        HardLockEndDays = Math.Clamp(HardLockEndDays, 1, 365);
        DailyWords = Math.Clamp(DailyWords, 3, 200);
        if (!Enum.IsDefined(TestMode))
        {
            TestMode = TestQuestionKind.Meaning;
        }

        if (!Enum.IsDefined(StudyOrder))
        {
            StudyOrder = StudyOrder.Sequential;
        }

        ArmLimitMinutes = Math.Clamp(ArmLimitMinutes, 0, 1440);
        NetworkTimeSyncMinutes = Math.Clamp(NetworkTimeSyncMinutes, 1, 1440);
        NetworkTimeToleranceSeconds = Math.Clamp(NetworkTimeToleranceSeconds, 30, 3600);

        Defaults ??= new ContractDefaultsDto();
        Defaults.Normalize(DefaultMaxDurationMinutes);

        Schedule ??= new ScheduleOptions();
        Schedule.Days = (Schedule.Days ?? new List<int>())
            .Where(d => d is >= 1 and <= 7)
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        if (Schedule.Days.Count == 0)
        {
            Schedule.Enabled = false;
            Schedule.Days = new List<int> { 1, 2, 3, 4, 5, 6, 7 };
        }

        if (!Schedule.TryParseWindow(out _, out _))
        {
            Schedule.StartTime = "20:00";
            Schedule.EndTime = "22:00";
            Schedule.Enabled = false;
        }

        if (string.IsNullOrWhiteSpace(AppExecutableRelativePath))
        {
            AppExecutableRelativePath = "StudyLock.App.exe";
        }
    }

    /// <summary>把配置里允许的范围翻译成一个默认契约。</summary>
    public ContractSpec BuildDefaultContract(DateTimeOffset now)
    {
        var d = Defaults;
        return new ContractSpec
        {
            Target = d.GoalIsMinutes ? ContractTarget.StudyMinutes : ContractTarget.MasteryWords,
            TargetWords = d.TargetWords,
            MinAccuracy = d.MinAccuracy,
            TargetMinutes = d.TargetMinutes,
            MaxDurationMinutes = Math.Clamp(d.MaxDurationMinutes, 10, 720),
            HardLockEndUtc = now.AddDays(HardLockEndDays),
        };
    }
}

public sealed class ContractDefaultsDto
{
    /// <summary>true = 按有效学习时长；false = 按掌握词数。</summary>
    public bool GoalIsMinutes { get; set; }

    public int TargetWords { get; set; } = 30;

    public double MinAccuracy { get; set; } = 0.8;

    public int TargetMinutes { get; set; } = 45;

    public int MaxDurationMinutes { get; set; } = 240;

    public void Normalize(int defaultMaxDuration)
    {
        TargetWords = Math.Clamp(TargetWords, 3, 500);
        MinAccuracy = Math.Clamp(MinAccuracy, 0.5, 1.0);
        TargetMinutes = Math.Clamp(TargetMinutes, 5, 480);
        MaxDurationMinutes = Math.Clamp(MaxDurationMinutes <= 0 ? defaultMaxDuration : MaxDurationMinutes, 10, 720);
        if (GoalIsMinutes && TargetMinutes > MaxDurationMinutes)
        {
            TargetMinutes = MaxDurationMinutes;
        }
    }
}