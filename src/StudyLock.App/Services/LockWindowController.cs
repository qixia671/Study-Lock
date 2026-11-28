using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace StudyLock.App.Services;

/// <summary>
/// 锁定态窗口控制：全屏无边框、置顶、从任务栏隐藏，并周期性抢回焦点。
/// 这里的每一件事都只是"提高放弃成本"，不是不可绕过的安全边界。
/// </summary>
public sealed class LockWindowController : IDisposable
{
    private readonly Window _window;
    private readonly DispatcherTimer _guardTimer;
    private KeyboardLock? _keyboard;
    private bool _locked;

    public LockWindowController(Window window)
    {
        _window = window;
        _guardTimer = new DispatcherTimer(DispatcherPriority.Send)
        {
            Interval = TimeSpan.FromSeconds(1.5),
        };
        _guardTimer.Tick += (_, _) => Reassert();
    }

    public bool IsLocked => _locked;

    public void Apply(bool locked)
    {
        if (locked == _locked)
        {
            return;
        }

        _locked = locked;
        if (locked)
        {
            EnterLock();
        }
        else
        {
            LeaveLock();
        }
    }

    private void EnterLock()
    {
        _window.WindowStyle = WindowStyle.None;
        _window.ResizeMode = ResizeMode.NoResize;
        _window.ShowInTaskbar = false;
        _window.Topmost = true;
        _window.WindowState = WindowState.Maximized;
        _window.WindowStartupLocation = WindowStartupLocation.Manual;

        _keyboard ??= new KeyboardLock();
        _keyboard.Enabled = true;
        _guardTimer.Start();
        Reassert();
    }

    private void LeaveLock()
    {
        _guardTimer.Stop();
        if (_keyboard is not null)
        {
            _keyboard.Enabled = false;
        }

        _window.Topmost = false;
        _window.ShowInTaskbar = true;
        _window.WindowStyle = WindowStyle.SingleBorderWindow;
        _window.ResizeMode = ResizeMode.CanResize;
        _window.WindowState = WindowState.Normal;
    }

    private void Reassert()
    {
        if (!_locked)
        {
            return;
        }

        var handle = new WindowInteropHelper(_window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        // 本进程还有别的窗口处于激活状态（放弃 / 紧急出口对话框）时，完全不打扰它：
        // 既不抢前台、也不重设 Topmost，免得把用户正在输入的输入框顶到后面去。
        if (HasAnotherActiveWindow())
        {
            return;
        }

        // 只把"别的程序"抢回前台。如果前台窗口本来就属于本进程
        // （比如用户正在"放弃契约 / 紧急出口"对话框里打字），
        // 就不能再调 SetForegroundWindow —— 否则每 1.5 秒把光标从输入框里拽走，
        // 表现就是"打两个字就断了，得再点一下才能继续"。
        var foreground = GetForegroundWindow();
        if (foreground != handle && !BelongsToThisProcess(foreground))
        {
            SetForegroundWindow(handle);
        }

        SetWindowPos(handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        _window.Topmost = true;
        if (_window.WindowState != WindowState.Maximized)
        {
            _window.WindowState = WindowState.Maximized;
        }
    }

    private bool HasAnotherActiveWindow()
    {
        var app = Application.Current;
        if (app is null)
        {
            return false;
        }

        foreach (Window window in app.Windows)
        {
            if (!ReferenceEquals(window, _window) && window.IsVisible && window.IsActive)
            {
                return true;
            }
        }

        return false;
    }

    private static bool BelongsToThisProcess(IntPtr window)
    {
        if (window == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(window, out var processId);
        return processId == Environment.ProcessId;
    }

    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    public void Dispose()
    {
        _guardTimer.Stop();
        _keyboard?.Dispose();
    }
}