using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Serilog;
using StudyLock.Core.Config;
using StudyLock.Core.Protocol;
using StudyLock.Core.Time;
using StudyLock.Engine.Guard;
using StudyLock.Engine.Net;
using StudyLock.Engine.Notify;
using StudyLock.Engine.Security;
using StudyLock.Engine.Storage;
using StudyLock.Service;

var console = args.Any(a => a is "--console" or "-c" or "/console");
var dataRoot = GetOption(args, "--data") ?? GetOption(args, "--root");
var devArmRequested = args.Any(a => a is "--dev-arm");
if (args.Any(a => a is "--help" or "-h" or "/?"))
{
    Console.WriteLine("""
        StudyLock 守卫服务
          StudyLock.Service.exe                作为 Windows 服务运行（需要管理员安装）
          StudyLock.Service.exe --console      前台运行，便于调试
          --data <目录>                        覆盖数据目录（默认 %ProgramData%\StudyLock）
          --dev-arm                            [仅 Debug 构建] 临时武装锁定，默认 5 分钟后自动解除
          --dev-arm-minutes <1-30>             配合 --dev-arm，调整自动解除时间
        """);
    return 0;
}

if (devArmRequested)
{
#if !DEBUG
    Console.Error.WriteLine("此构建不支持 --dev-arm：它只在 Debug 构建里编译存在。");
    Console.Error.WriteLine("Release 版本请走正式路径：安装服务 + 管理员 StudyLock.Admin.exe lock on。");
    return 2;
#endif
}

var paths = AppPaths.Resolve(dataRoot);
paths.EnsureCreated();

#if DEBUG
var devArmMinutes = 0;
if (devArmRequested)
{
    var devArmError = ValidateDevArm(console, dataRoot, paths);
    if (devArmError is not null)
    {
        Console.Error.WriteLine(devArmError);
        return 2;
    }

    devArmMinutes = ParseDevArmMinutes(args);
}
#endif

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(paths.LogsDirectory, "service-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        shared: true)
    .CreateLogger();

using var mutex = new Mutex(initiallyOwned: true, @"Global\StudyLock.Guard.Service", out var isFirstInstance);
if (!isFirstInstance)
{
    Log.Warning("已经有一个 StudyLock 守卫服务在运行，本次启动忽略。");
    Log.CloseAndFlush();
    return 2;
}

try
{
    Log.Information("StudyLock 守卫服务启动：mode={Mode} data={Root} session={Session} user={User}",
        console ? "console" : "service", paths.Root, System.Diagnostics.Process.GetCurrentProcess().SessionId, Environment.UserName);

    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = args,
        ContentRootPath = AppContext.BaseDirectory,
    });

    builder.Logging.ClearProviders();
    builder.Services.AddSerilog(Log.Logger, dispose: false);
    builder.Services.AddWindowsService(o => o.ServiceName = ProtocolVersion.ServiceName);

    builder.Services.AddSingleton(paths);
    builder.Services.AddSingleton(GuardOptions.LoadOrDefault(paths));
    builder.Services.AddSingleton(sp =>
    {
        var store = new SqliteStore(paths);
        store.Initialize();
        return store;
    });
    builder.Services.AddSingleton<ISecretStore>(_ => new DpapiHmacKeyStore(paths));

    builder.Services.AddSingleton(sp => new UserSessionAppController(
        paths,
        sp.GetRequiredService<GuardOptions>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<UserSessionAppController>()));

    builder.Services.AddSingleton(sp =>
    {
        var options = sp.GetRequiredService<GuardOptions>();
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger<GuardEngine>();
        var notifier = CompositeNotifier.FromOptions(
            options,
            paths,
            (channel, ex) => logger.LogWarning(ex, "通知渠道 {Channel} 发送失败", channel));

        var engine = new GuardEngine(
            paths,
            options,
            sp.GetRequiredService<SqliteStore>(),
            sp.GetRequiredService<ISecretStore>(),
            new SystemClock(),
            logger,
            sp.GetRequiredService<UserSessionAppController>(),
            notifier,
            new NetworkTimeProvider());

        engine.Start();
#if DEBUG
        if (devArmRequested)
        {
            var message = engine.DevArm(devArmMinutes);
            Log.Warning("==================== 开发锁定 ====================");
            Log.Warning("{Message}", message);
            Log.Warning("这不是正式锁定：到期会自动解除；Ctrl+C 停止本窗口也会解除。");
            Console.WriteLine();
            Console.WriteLine("!! {0}", message);
            Console.WriteLine("!! 逃生：Ctrl+C 停止本控制台；或任务管理器结束 StudyLock.Service 进程。");
            Console.WriteLine();
        }
#endif
        return engine;
    });
    builder.Services.AddSingleton<IAppLauncher>(sp => sp.GetRequiredService<UserSessionAppController>());

    builder.Services.AddHostedService<GuardWorker>();
    builder.Services.AddHostedService<PipeServer>();

    var host = builder.Build();
    await host.RunAsync();
    Log.Information("StudyLock 守卫服务已停止。");
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "StudyLock 守卫服务异常退出。");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

static string? GetOption(string[] args, string name)
{
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
        {
            return args[i + 1];
        }
    }

    return null;
}

#if DEBUG
static int ParseDevArmMinutes(string[] args)
{
    var raw = GetOption(args, "--dev-arm-minutes");
    return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
        ? Math.Clamp(minutes, 1, 30)
        : 5;
}

static string? ValidateDevArm(bool console, string? dataRoot, AppPaths paths)
{
    if (!console)
    {
        return "--dev-arm 只能与 --console 一起使用（装成服务时不允许启用）。";
    }

    if (string.IsNullOrWhiteSpace(dataRoot))
    {
        return "--dev-arm 必须配合独立的 --data <目录> 使用，拒绝使用安装版的默认数据目录。";
    }

    if (WindowsServiceHelpers.IsWindowsService())
    {
        return "--dev-arm 不能在 Windows 服务宿主里使用。";
    }

    if (!Environment.UserInteractive)
    {
        return "--dev-arm 需要交互式会话。";
    }

    var root = Path.GetFullPath(paths.Root).TrimEnd(Path.DirectorySeparatorChar);
    var programData = Path.GetFullPath(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StudyLock")).TrimEnd(Path.DirectorySeparatorChar);
    if (string.Equals(root, programData, StringComparison.OrdinalIgnoreCase))
    {
        return "--dev-arm 拒绝使用 " + programData + "：请用 --data 指定开发目录（例如 .\\dev-data）。";
    }

    var programFiles = Path.GetFullPath(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)).TrimEnd(Path.DirectorySeparatorChar);
    if (root.StartsWith(programFiles + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    {
        return "--dev-arm 拒绝在 Program Files 下运行。";
    }

    return null;
}
#endif