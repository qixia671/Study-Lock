using System.Diagnostics;
using System.Runtime.InteropServices;

namespace StudyLock.App.Services;

/// <summary>
/// 锁定态下的键盘闸门：吞掉 Win、Alt+Tab、Alt+Esc、Alt+F4、Ctrl+Esc、Ctrl+Shift+Esc、Alt+Space。
/// 这是"挡住手滑"的防線，不是安全边界——Ctrl+Alt+Del 与任务管理器取代方案见文档。
/// </summary>
public sealed class KeyboardLock : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;

    private const int VK_TAB = 0x09;
    private const int VK_ESCAPE = 0x1B;
    private const int VK_SPACE = 0x20;
    private const int VK_F4 = 0x73;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_F11 = 0x7A;
    private const int VK_D = 0x44;
    private const int VK_E = 0x45;
    private const int VK_R = 0x52;
    private const int VK_M = 0x4D;

    private readonly LowLevelKeyboardProc _proc;
    private IntPtr _hook;
    private bool _enabled;

    public KeyboardLock()
    {
        _proc = HookCallback;
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value)
            {
                return;
            }

            if (value)
            {
                _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
                _enabled = _hook != IntPtr.Zero;
                if (!_enabled)
                {
                    Debug.WriteLine("KeyboardLock: 安装低级键盘钩子失败。");
                }
            }
            else
            {
                if (_hook != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_hook);
                    _hook = IntPtr.Zero;
                }

                _enabled = false;
            }
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _enabled && (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN))
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (ShouldBlock((int)info.vkCode))
            {
                return (IntPtr)1;
            }
        }

        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static bool ShouldBlock(int vk)
    {
        var ctrl = IsDown(VK_CONTROL) || IsDown(VK_LCONTROL) || IsDown(VK_RCONTROL);
        var alt = IsDown(VK_MENU) || IsDown(VK_LMENU) || IsDown(VK_RMENU);
        var shift = IsDown(VK_SHIFT) || IsDown(VK_LSHIFT) || IsDown(VK_RSHIFT);

        // 单键 Windows 徽标
        if (vk is VK_LWIN or VK_RWIN)
        {
            return true;
        }

        // Win+字母/数字 全部吞掉（Win 键本身被吞后一般也到不了这里，双保险）
        if (IsDown(VK_LWIN) || IsDown(VK_RWIN))
        {
            return true;
        }

        if (alt && vk is VK_TAB or VK_ESCAPE or VK_F4 or VK_SPACE)
        {
            return true;
        }

        if (ctrl && vk == VK_ESCAPE)
        {
            return true;
        }

        if (ctrl && shift && vk == VK_ESCAPE)
        {
            return true;
        }

        // Ctrl+Shift+Esc 的另一种按法（先按 Shift）
        if (shift && ctrl && vk == VK_ESCAPE)
        {
            return true;
        }

        // F11 / Alt+F11 全屏切换，避免把窗口切出全屏
        if (vk == VK_F11)
        {
            return true;
        }

        return false;
    }

    private const int VK_CONTROL = 0x11;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_MENU = 0x12;
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;
    private const int VK_SHIFT = 0x10;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_RSHIFT = 0xA1;

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    public void Dispose()
    {
        Enabled = false;
    }
}