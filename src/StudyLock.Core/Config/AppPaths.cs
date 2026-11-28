using System.Security.Principal;

namespace StudyLock.Core.Config;

/// <summary>
/// 进程用到的所有路径。生产环境在 %ProgramData%\StudyLock（只有 SYSTEM 和管理员能写），
/// 开发/免安装环境退到 %LOCALAPPDATA%\StudyLock，避免普通用户运行时直接报错。
/// </summary>
public sealed class AppPaths
{
    public const string DataDirectoryOverrideVariable = "STUDYLOCK_DATA";

    public const string PortableMarkerFile = "study-lock.portable";

    private AppPaths(string root)
    {
        Root = root;
    }

    /// <summary>数据根目录。</summary>
    public string Root { get; }

    public string DatabaseFile => Path.Combine(Root, "guard.db");

    public string SettingsFile => Path.Combine(Root, "guardsettings.json");

    public string HmacKeyFile => Path.Combine(Root, "guard.key");

    public string BuddyPublicKeyFile => Path.Combine(Root, "buddy-public.pem");

    public string DecksDirectory => Path.Combine(Root, "decks");

    public string PublishedDirectory => Path.Combine(Root, "published");

    public string LogsDirectory => Path.Combine(Root, "logs");

    public string ReleasesDirectory => Path.Combine(Root, "releases");

    public string LockMarkerFile => Path.Combine(Root, "lock.marker");

    /// <summary>管理员工具写入的训练/维护标记，服务据此暂停强制拉起。</summary>
    public string MaintenanceFile => Path.Combine(Root, "maintenance.json");

    public static AppPaths Resolve(string? overrideRoot = null)
    {
        var root = overrideRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Environment.GetEnvironmentVariable(DataDirectoryOverrideVariable);
        }

        if (string.IsNullOrWhiteSpace(root))
        {
            root = DefaultRoot();
        }

        root = Path.GetFullPath(root!);
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        return paths;
    }

    private static string DefaultRoot()
    {
        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(baseDir) && File.Exists(Path.Combine(baseDir, PortableMarkerFile)))
        {
            return Path.Combine(baseDir, "data");
        }

        if (IsServiceOrAdminContext())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "StudyLock");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StudyLock");
    }

    /// <summary>SYSTEM / 服务 / 已提升权限的进程才用 ProgramData。</summary>
    public static bool IsServiceOrAdminContext()
    {
        try
        {
            if (!Environment.UserInteractive)
            {
                return true;
            }

            using var identity = WindowsIdentity.GetCurrent();
            var name = identity.Name ?? string.Empty;
            if (name.EndsWith(@"\SYSTEM", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(@"\LOCAL SERVICE", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(@"\NETWORK SERVICE", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (OperatingSystem.IsWindows())
            {
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.SecurityException)
        {
            // 拿不到身份信息时当作普通用户，宁可退到 LOCALAPPDATA 也不去碰 ProgramData。
        }

        return false;
    }

    /// <summary>当前进程是否以管理员身份运行。</summary>
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(DecksDirectory);
        Directory.CreateDirectory(PublishedDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(ReleasesDirectory);
    }
}