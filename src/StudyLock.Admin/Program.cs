using System.Globalization;
using System.Security.Principal;
using StudyLock.Admin;
using StudyLock.Core.Import;
using StudyLock.Core.Protocol;
using StudyLock.Core.Security;

// ============================================================================
// StudyLock 管理工具（需要管理员权限，manifest 已声明 requireAdministrator）
// 用途：查看状态 / 武装或解除硬锁 / 维护模式 / 发布词库与搭子公钥 /
//       设置学习时间窗 / 审批超时释放 / 生成紧急出口密钥对。
// ============================================================================

var parsed = CommandLine.Parse(args);
if (parsed.IsHelp || parsed.Command.Length == 0)
{
    PrintHelp();
    return parsed.Command.Length == 0 && !parsed.IsHelp ? 2 : 0;
}

if (!IsElevated())
{
    Console.Error.WriteLine("此工具必须以管理员身份运行（右键 → 以管理员身份运行）。");
    return 2;
}

if (string.Equals(parsed.Command, "keygen", StringComparison.OrdinalIgnoreCase))
{
    return RunKeygen(parsed);
}

using var client = new AdminClient();
try
{
    return parsed.Command.ToLowerInvariant() switch
    {
        "ping" => await RunPingAsync(client),
        "status" => await RunStatusAsync(client),
        "stats" => await RunStatsAsync(client),
        "lock" => await RunLockAsync(client, parsed),
        "maintenance" => await RunMaintenanceAsync(client, parsed),
        "release" => await RunReleaseAsync(client, parsed),
        "publish" => await RunPublishAsync(client, parsed),
        "schedule" => await RunScheduleAsync(client, parsed),
        "config" => await RunConfigAsync(client, parsed),
        _ => Unknown(parsed.Command),
    };
}
catch (AdminException ex)
{
    Console.Error.WriteLine($"失败：{ex.Message}{(string.IsNullOrWhiteSpace(ex.Code) ? string.Empty : $"（{ex.Code}）")}");
    return 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine("意外错误：" + ex.Message);
    return 1;
}

static int Unknown(string command)
{
    Console.Error.WriteLine($"未知命令：{command}");
    PrintHelp();
    return 2;
}

static bool IsElevated()
{
    using var identity = WindowsIdentity.GetCurrent();
    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
}

static async Task<int> RunPingAsync(AdminClient client)
{
    var response = await client.SendAsync(Actions.Ping, null);
    Console.WriteLine(response.Ok ? "守卫服务在线。" : $"守卫服务返回错误：{response.Error}");
    return response.Ok ? 0 : 1;
}

static async Task<int> RunStatusAsync(AdminClient client)
{
    var status = await client.CallAsync<AdminStatusDto>(Actions.AdminStatus, null);
    Console.WriteLine($"机器：{status.MachineName}    服务版本：{status.ServiceVersion}    运行中：{(status.ServiceRunning ? "是" : "否")}");
    Console.WriteLine($"数据目录：{status.DataDirectory}");
    Console.WriteLine($"硬锁：{(status.Locked ? "锁定中" : "未锁定")}{(string.IsNullOrWhiteSpace(status.LockReason) ? string.Empty : "（" + status.LockReason + "）")}");
    Console.WriteLine($"硬锁总到期日：{(status.HardLockEndUtc is { } end ? end.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) : "未设置")}");
    Console.WriteLine($"看门狗：{(status.WatchdogRunning ? "运行中" : "未运行")}    界面最后心跳：{Fmt(status.AppLastSeenUtc)}");
    Console.WriteLine($"违约次数：{status.ViolationCount}    完整性：{status.IntegrityStatus ?? "正常"}");
    Console.WriteLine($"紧急公钥：{(status.EmergencyKeyConfigured ? status.EmergencyPublicKeyFingerprint : "未配置（紧急出口不可用）")}");

    if (status.Session is { } session)
    {
        Console.WriteLine();
        Console.WriteLine($"当前会话：{session.Id}");
        Console.WriteLine($"  契约：{session.ContractSummary}");
        Console.WriteLine($"  状态：{session.StatusText}    剩余：{FmtDuration(session.RemainingMs)}");
        Console.WriteLine($"  词库：{session.DeckName}    训练模式：{(session.TrainingMode ? "是" : "否")}");
    }
    else
    {
        Console.WriteLine("当前没有进行中的会话。");
    }

    if (status.Schedule is { } schedule)
    {
        Console.WriteLine();
        Console.WriteLine($"时间窗：{(schedule.Enabled ? $"{schedule.StartTime}–{schedule.EndTime}（{string.Join(",", schedule.Days)}）" : "未启用")}    在窗口内：{(schedule.InWindow ? "是" : "否")}");
    }

    if (status.PendingRelease)
    {
        Console.WriteLine();
        Console.WriteLine($"延迟释放：申请中，还剩约 {FmtDuration(status.PendingReleaseRemainingMs)}。理由：{status.ReleaseReason}");
    }

    if (status.Decks.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("词库：");
        foreach (var deck in status.Decks)
        {
            Console.WriteLine($"  {deck.Name}（{deck.Id}）：{deck.CardCount} 词，已掌握 {deck.MasteredCount}，待复习 {deck.DueCount}");
        }
    }

    if (status.RecentViolations.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("最近违约：");
        foreach (var v in status.RecentViolations)
        {
            Console.WriteLine($"  {v.AtUtc.ToLocalTime():MM-dd HH:mm}  {v.Description}");
        }
    }

    if (!string.IsNullOrWhiteSpace(status.LastError))
    {
        Console.WriteLine();
        Console.WriteLine("服务最近错误：" + status.LastError);
    }

    return 0;
}

static async Task<int> RunStatsAsync(AdminClient client)
{
    var stats = await client.CallAsync<StatsDto>(Actions.Stats, null);
    Console.WriteLine($"会话：{stats.TotalSessions} 次（完成 {stats.CompletedSessions} / 放弃 {stats.AbandonedSessions}）");
    Console.WriteLine($"累计学习：{FmtDuration((long)stats.TotalStudiedSeconds * 1000L)}    平均正确率：{stats.AverageAccuracy:P0}");
    Console.WriteLine($"已掌握单词：{stats.MasteredWords} / {stats.TotalWords}    连续天数：{stats.CurrentStreakDays}");
    Console.WriteLine($"违约：{stats.Violations} 次");
    if (stats.Last7Days.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("最近 7 天：");
        foreach (var day in stats.Last7Days)
        {
            Console.WriteLine($"  {day.Date}  学习 {FmtDuration(day.StudiedSeconds * 1000L)}  答 {day.Answered}  正确 {day.Correct}");
        }
    }

    return 0;
}

static async Task<int> RunLockAsync(AdminClient client, CommandLine parsed)
{
    if (parsed.Positional.Count == 0)
    {
        Console.Error.WriteLine("用法：lock on [--days 30] [--reason 文本] 或 lock off");
        return 2;
    }

    var armed = string.Equals(parsed.Positional[0], "on", StringComparison.OrdinalIgnoreCase);
    var off = string.Equals(parsed.Positional[0], "off", StringComparison.OrdinalIgnoreCase);
    if (!armed && !off)
    {
        Console.Error.WriteLine("lock 的参数只能是 on 或 off。");
        return 2;
    }

    var request = new LockAdminRequest
    {
        Armed = armed,
        Days = parsed.GetInt("--days"),
        Reason = parsed.Get("--reason"),
    };

    var result = await client.CallAsync<SimpleResultDto>(Actions.AdminSetLock, request);
    Console.WriteLine(result.Message);
    return result.Ok ? 0 : 1;
}

static async Task<int> RunMaintenanceAsync(AdminClient client, CommandLine parsed)
{
    if (parsed.Positional.Count == 0)
    {
        Console.Error.WriteLine("用法：maintenance on [--minutes 30] [--reason 文本] 或 maintenance off");
        return 2;
    }

    var enabled = string.Equals(parsed.Positional[0], "on", StringComparison.OrdinalIgnoreCase);
    var request = new MaintenanceRequest
    {
        Enabled = enabled,
        Minutes = parsed.GetInt("--minutes") ?? 30,
        Reason = parsed.Get("--reason") ?? string.Empty,
    };

    var result = await client.CallAsync<MaintenanceResultDto>(Actions.AdminMaintenance, request);
    Console.WriteLine(result.Message);
    return 0;
}

static async Task<int> RunReleaseAsync(AdminClient client, CommandLine parsed)
{
    var sub = parsed.Positional.Count > 0 ? parsed.Positional[0].ToLowerInvariant() : "info";
    var note = parsed.Get("--note");
    switch (sub)
    {
        case "info":
        {
            var info = await client.CallAsync<ReleaseInfoDto>(Actions.AdminReleaseInfo, null);
            Console.WriteLine($"释放状态：{info.State}    可被否决：{(info.CanBeVetoed ? "是" : "否")}");
            if (info.DeadlineUtc is { } deadline)
            {
                Console.WriteLine($"到期：{deadline.ToLocalTime():yyyy-MM-dd HH:mm}（还剩 {FmtDuration(info.RemainingMs)}）");
            }

            if (!string.IsNullOrWhiteSpace(info.Reason))
            {
                Console.WriteLine("理由：" + info.Reason);
            }

            if (!string.IsNullOrWhiteSpace(info.DecisionNote))
            {
                Console.WriteLine("处理备注：" + info.DecisionNote);
            }

            return 0;
        }

        case "approve":
        {
            var result = await client.CallAsync<SimpleResultDto>(
                Actions.AdminApproveRelease,
                new ReleaseDecisionRequest { Note = note ?? "管理员批准（命令行）。" });
            Console.WriteLine(result.Message);
            return result.Ok ? 0 : 1;
        }

        case "reject":
        {
            var result = await client.CallAsync<SimpleResultDto>(
                Actions.AdminRejectRelease,
                new ReleaseDecisionRequest { Note = note ?? "管理员否决（命令行）。" });
            Console.WriteLine(result.Message);
            return result.Ok ? 0 : 1;
        }

        case "clear":
        {
            var result = await client.CallAsync<SimpleResultDto>(
                Actions.AdminClearRelease,
                new ReleaseDecisionRequest { Note = note ?? "管理员撤销（命令行）。" });
            Console.WriteLine(result.Message);
            return result.Ok ? 0 : 1;
        }

        default:
            Console.Error.WriteLine("release 的子命令：info / approve / reject / clear");
            return 2;
    }
}

static async Task<int> RunPublishAsync(AdminClient client, CommandLine parsed)
{
    if (parsed.Positional.Count == 0)
    {
        Console.Error.WriteLine("用法：publish <词库文件.txt|csv|json> [--name 词库名] [--key 搭子公钥.pem] [--replace]");
        return 2;
    }

    var file = Path.GetFullPath(parsed.Positional[0]);
    if (!File.Exists(file))
    {
        Console.Error.WriteLine("找不到文件：" + file);
        return 2;
    }

    var cardsJson = VocabImporter.ReadFileText(file);
    var name = parsed.Get("--name") ?? Path.GetFileNameWithoutExtension(file);
    var keyPath = parsed.Get("--key");
    var publicKey = string.Empty;
    if (!string.IsNullOrWhiteSpace(keyPath))
    {
        var full = Path.GetFullPath(keyPath);
        if (!File.Exists(full))
        {
            Console.Error.WriteLine("找不到公钥文件：" + full);
            return 2;
        }

        publicKey = await File.ReadAllTextAsync(full);
        if (!EcdsaKeys.LooksLikePublicKey(publicKey))
        {
            Console.Error.WriteLine("指定的文件不是 ECDSA 公钥 PEM（应以 BEGIN PUBLIC KEY 开头）。");
            return 2;
        }

        Console.WriteLine($"将同时登记紧急出口公钥，指纹：{EcdsaKeys.Fingerprint(publicKey)}");
    }

    var request = new PublishRequest
    {
        DeckName = name,
        FileName = Path.GetFileName(file),
        CardsJson = cardsJson,
        ReleasePublicKeyPem = publicKey,
        ReplaceExisting = parsed.Has("--replace"),
        Notes = parsed.Get("--notes"),
    };

    var result = await client.CallAsync<PublishResultDto>(Actions.AdminPublish, request);
    Console.WriteLine(result.Message);
    if (result.Ok)
    {
        Console.WriteLine($"词库 id：{result.DeckId}    卡片：{result.CardCount}    跳过：{result.Skipped}");
        if (!string.IsNullOrWhiteSpace(result.KeyFingerprint))
        {
            Console.WriteLine("紧急出口公钥指纹：" + result.KeyFingerprint);
        }
    }

    return result.Ok ? 0 : 1;
}

static async Task<int> RunScheduleAsync(AdminClient client, CommandLine parsed)
{
    var sub = parsed.Positional.Count > 0 ? parsed.Positional[0].ToLowerInvariant() : "show";
    if (sub == "show")
    {
        var schedule = await client.CallAsync<ScheduleDto>(Actions.Schedule, null);
        Console.WriteLine($"启用：{(schedule.Enabled ? "是" : "否")}    窗口：{schedule.StartTime}–{schedule.EndTime}");
        Console.WriteLine($"星期：{string.Join(",", schedule.Days)}    当前在窗口内：{(schedule.InWindow ? "是" : "否")}");
        if (schedule.NextWindowUtc is { } next)
        {
            Console.WriteLine($"下一个窗口：{next.ToLocalTime():yyyy-MM-dd HH:mm}（约 {schedule.MinutesUntilNextWindow} 分钟后）");
        }

        return 0;
    }

    if (sub != "set")
    {
        Console.Error.WriteLine("schedule 的子命令：show / set");
        return 2;
    }

    var days = new List<int>();
    var daysText = parsed.Get("--days") ?? "1,2,3,4,5,6,7";
    foreach (var part in daysText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var day) || day is < 1 or > 7)
        {
            Console.Error.WriteLine($"星期取值必须是 1~7：{part}（1=周一）");
            return 2;
        }

        if (!days.Contains(day))
        {
            days.Add(day);
        }
    }

    var request = new SetScheduleRequest
    {
        Enabled = !parsed.Has("--disable"),
        StartTime = parsed.Get("--start") ?? "20:00",
        EndTime = parsed.Get("--end") ?? "22:00",
        Days = days,
    };

    var result = await client.CallAsync<ScheduleDto>(Actions.AdminSetSchedule, request);
    Console.WriteLine(result.Enabled
        ? $"时间窗已设置：{result.StartTime}–{result.EndTime}，星期 {string.Join(",", result.Days)}。"
        : "时间窗已禁用（武装状态下将全天锁定）。");
    return 0;
}

static async Task<int> RunConfigAsync(AdminClient client, CommandLine parsed)
{
    if (parsed.Positional.Count == 0)
    {
        Console.Error.WriteLine("用法：config <设置文件.json>（可先用 samples\\guardsettings.sample.json 改一份）");
        return 2;
    }

    var file = Path.GetFullPath(parsed.Positional[0]);
    if (!File.Exists(file))
    {
        Console.Error.WriteLine("找不到设置文件：" + file);
        return 2;
    }

    var json = File.ReadAllText(file);
    var result = await client.CallAsync<SimpleResultDto>(Actions.AdminSetConfig, new SetConfigRequest { OptionsJson = json });
    Console.WriteLine(result.Message);
    return result.Ok ? 0 : 1;
}

static int RunKeygen(CommandLine parsed)
{
    var output = parsed.Get("--out") ?? Directory.GetCurrentDirectory();
    Directory.CreateDirectory(output);

    var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
    var privatePath = Path.Combine(output, EcdsaKeys.PrivateKeyFileName);
    var publicPath = Path.Combine(output, EcdsaKeys.PublicKeyFileName);
    File.WriteAllText(privatePath, privatePem);
    File.WriteAllText(publicPath, publicPem);

    Console.WriteLine("已生成紧急出口密钥对（P-256）：");
    Console.WriteLine("  私钥（只交给搭子，绝不放到本机）：" + privatePath);
    Console.WriteLine("  公钥（用 publish --key 登记给守卫服务）：" + publicPath);
    Console.WriteLine("  公钥指纹：" + EcdsaKeys.Fingerprint(publicPem));
    return 0;
}

static string Fmt(DateTimeOffset? value)
    => value is { } v ? v.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture) : "—";

static string FmtDuration(long milliseconds)
{
    var seconds = Math.Max(0, milliseconds) / 1000;
    var ts = TimeSpan.FromSeconds(seconds);
    if (ts.TotalHours >= 1)
    {
        return $"{(int)ts.TotalHours} 小时 {ts.Minutes} 分";
    }

    return ts.TotalMinutes >= 1 ? $"{(int)ts.TotalMinutes} 分 {ts.Seconds} 秒" : $"{ts.Seconds} 秒";
}

static void PrintHelp()
{
    Console.WriteLine("""
StudyLock 管理工具（需要管理员权限）

  status                                  查看锁定状态、当前会话、时间窗、违约记录
  stats                                   查看学习统计
  lock on [--days N] [--reason 文本]      武装硬锁模式并设置总到期日
  lock off                                解除硬锁模式（不再自动锁定）
  maintenance on [--minutes N] [--reason] 临时维护模式（暂停锁定）
  maintenance off                         结束维护模式并重新武装
  release info                            查看延迟释放申请状态
  release approve [--note 文本]           批准释放（立即解锁）
  release reject [--note 文本]            否决释放申请
  release clear                           撤销申请，不改变锁定
  publish <文件> [--name 名称] [--key 公钥.pem] [--replace]
                                          发布词库（TXT/CSV/JSON），可同时登记搭子公钥
  schedule show                           查看学习时间窗
  schedule set --start 20:00 --end 22:00 --days 1,2,3,4,5 [--disable]
  config <设置文件.json>                  整套替换守卫配置（改完立即生效并落盘）
  keygen [--out 目录]                     生成紧急出口密钥对（私钥给搭子保管）
  ping                                    测试服务是否在线
""");
}

internal sealed class CommandLine
{
    public string Command { get; private set; } = string.Empty;

    public List<string> Positional { get; } = [];

    public bool IsHelp { get; private init; }

    private Dictionary<string, string> Options { get; } = new(StringComparer.OrdinalIgnoreCase);

    private HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string name) => Options.TryGetValue(name, out var value) ? value : null;

    public int? GetInt(string name)
        => Options.TryGetValue(name, out var value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    public bool Has(string name) => Flags.Contains(name);

    public static CommandLine Parse(string[] args)
    {
        var result = new CommandLine();
        var positionalOnly = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!positionalOnly && arg == "--")
            {
                positionalOnly = true;
                continue;
            }

            if (arg is "--help" or "-h" or "/?")
            {
                return new CommandLine { IsHelp = true };
            }

            if (!positionalOnly && arg.StartsWith("--", StringComparison.Ordinal))
            {
                var name = arg;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    result.Options[name] = args[++i];
                }
                else
                {
                    result.Flags.Add(name);
                }

                continue;
            }

            if (result.Command.Length == 0 && !result.IsHelp)
            {
                result.Command = arg;
                continue;
            }

            result.Positional.Add(arg);
        }

        return result;
    }
}