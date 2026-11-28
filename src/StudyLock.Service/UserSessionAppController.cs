using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using StudyLock.Core.Config;
using StudyLock.Engine.Guard;

namespace StudyLock.Service;

/// <summary>
/// 从 Session 0 的守卫服务拉起用户会话里的学习界面。
/// 关键点：服务以 LocalSystem 运行，用 WTSQueryUserToken 拿到交互用户令牌，
/// DuplicateTokenEx + CreateProcessAsUser 只在用户桌面上创建进程，绝不带上服务的高权限。
/// </summary>
public sealed class UserSessionAppController : IAppLauncher
{
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint MAXIMUM_ALLOWED = 0x02000000;

    private readonly AppPaths _paths;
    private readonly GuardOptions _options;
    private readonly ILogger<UserSessionAppController> _logger;
    private readonly string _processName;

    public UserSessionAppController(AppPaths paths, GuardOptions options, ILogger<UserSessionAppController> logger)
    {
        _paths = paths;
        _options = options;
        _logger = logger;
        _processName = Path.GetFileNameWithoutExtension(options.AppExecutableRelativePath);
        if (string.IsNullOrWhiteSpace(_processName))
        {
            _processName = "StudyLock.App";
        }
    }

    public string AppExecutablePath => ResolveAppPath();

    /// <summary>
    /// 界面是否在运行。除了进程名，还要核对可执行文件路径，
    /// 避免用户随便起一个同名进程骗过看门狗。
    /// </summary>
    public bool IsRunning()
    {
        var expected = AppExecutablePath;
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(_processName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "枚举学习界面进程失败，按未运行处理。");
            return false;
        }

        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    if (process.HasExited)
                    {
                        continue;
                    }

                    string? modulePath = null;
                    try
                    {
                        modulePath = process.MainModule?.FileName;
                    }
                    catch (Exception)
                    {
                        // 跨会话/权限不足时读不到路径：出于安全考虑，不把它当作界面在跑。
                    }

                    if (!string.IsNullOrEmpty(modulePath)
                        && string.Equals(Path.GetFullPath(modulePath), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch (InvalidOperationException)
                {
                    // 进程刚好退出。
                }
            }
        }

        return false;
    }

    public bool TryLaunch(out string? error)
    {
        error = null;
        var exe = AppExecutablePath;
        if (!File.Exists(exe))
        {
            error = $"找不到学习界面可执行文件：{exe}";
            return false;
        }

        if (!VerifyBinary(exe, out error))
        {
            return false;
        }

        var current = Process.GetCurrentProcess();
        if (current.SessionId != 0)
        {
            // 便携/调试模式：服务和界面在同一交互会话，直接启动即可。
            return StartDirect(exe, out error);
        }

        var sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == 0xFFFFFFFF)
        {
            error = "当前没有已登录的交互会话，无法拉起学习界面。";
            return false;
        }

        if (!WTSQueryUserToken(sessionId, out var userToken) || userToken == IntPtr.Zero)
        {
            error = "WTSQueryUserToken 失败：" + new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        var primary = IntPtr.Zero;
        var environment = IntPtr.Zero;
        try
        {
            if (!DuplicateTokenEx(userToken, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonationLevel.SecurityImpersonation, TokenType.TokenPrimary, out primary))
            {
                error = "DuplicateTokenEx 失败：" + new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            if (!CreateEnvironmentBlock(out environment, primary, false))
            {
                error = "CreateEnvironmentBlock 失败：" + new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            var startup = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfo>(),
                Desktop = @"winsta0\default",
            };

            var commandLine = "\"" + exe + "\"";
            var workingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;

            if (!CreateProcessAsUser(
                    primary,
                    exe,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    CREATE_UNICODE_ENVIRONMENT,
                    environment,
                    workingDirectory,
                    ref startup,
                    out var processInfo))
            {
                error = "CreateProcessAsUser 失败：" + new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            CloseHandle(processInfo.Thread);
            CloseHandle(processInfo.Process);
            _logger.LogInformation("已在会话 {Session} 拉起学习界面：{Exe}", sessionId, exe);
            return true;
        }
        finally
        {
            if (environment != IntPtr.Zero)
            {
                DestroyEnvironmentBlock(environment);
            }

            if (primary != IntPtr.Zero)
            {
                CloseHandle(primary);
            }

            CloseHandle(userToken);
        }
    }

    /// <summary>
    /// 拉起前校验哈希。安装脚本会在 exe 旁边生成 StudyLock.App.exe.sha256
    /// （exe + dll 各一行）；没有清单就跳过（便携版），有清单但不符则拒绝拉起并让看门狗记违约。
    /// </summary>
    private static bool VerifyBinary(string exe, out string? error)
        => AppBinaryVerifier.Verify(exe, out error);

    private bool StartDirect(string exe, out string? error)
    {
        error = null;
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
            };

            info.Environment["STUDYLOCK_LAUNCHED_BY"] = "service";
            var process = Process.Start(info);
            if (process is null)
            {
                error = "启动学习界面进程失败。";
                return false;
            }

            _logger.LogInformation("直接拉起学习界面（调试模式）：PID={Pid}", process.Id);
            process.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            error = "启动学习界面进程失败：" + ex.Message;
            return false;
        }
    }

    private string ResolveAppPath()
    {
        var configured = _options.AppExecutableRelativePath;
        if (Path.IsPathRooted(configured))
        {
            return configured;
        }

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, configured),
            Path.Combine(_paths.Root, configured),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", configured)),
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return candidates[0];
    }

    // ------------------------------------------------------------------ Win32

    private enum SecurityImpersonationLevel
    {
        SecurityAnonymous,
        SecurityIdentification,
        SecurityImpersonation,
        SecurityDelegation,
    }

    private enum TokenType
    {
        TokenPrimary = 1,
        TokenImpersonation,
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        IntPtr existingToken,
        uint desiredAccess,
        IntPtr tokenAttributes,
        SecurityImpersonationLevel impersonationLevel,
        TokenType tokenType,
        out IntPtr newToken);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(
        IntPtr token,
        string? applicationName,
        string commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref StartupInfo startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}