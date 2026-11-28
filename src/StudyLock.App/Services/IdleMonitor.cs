using System.Runtime.InteropServices;

namespace StudyLock.App.Services;

/// <summary>读系统空闲时间：引擎据此判断"是否真的在学习"。</summary>
public static class IdleMonitor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    /// <summary>返回整机空闲秒数；读不到时返回 0（宁可不判空闲，也不误暂停）。</summary>
    public static int GetIdleSeconds()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info))
        {
            return 0;
        }

        var idleMs = GetTickCount64() - info.dwTime;
        if (idleMs < 0 || idleMs > int.MaxValue)
        {
            return int.MaxValue;
        }

        return (int)(idleMs / 1000);
    }
}