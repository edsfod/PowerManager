using System.Runtime.InteropServices;

namespace PowerManager.Platform.Win32;

/// <summary>
/// 外接活动显示器枚举（QueryDisplayConfig）与键鼠空闲时长（GetLastInputInfo）。
/// 内置屏 outputTechnology 白名单依据 docs/reference/windows-standby-and-toast.md §一。
/// </summary>
public static class DisplayAndInputInterop
{
    private const uint QDC_ONLY_ACTIVE_PATHS = 2;
    private const int WtsCurrentSession = -1;
    private const int WtsSessionInfoEx = 25;
    private const int WtsSessionStateLock = 0;

    /// <summary>
    /// 查询当前交互会话是否处于锁屏状态（用于 Agent 启动时初始化锁屏标记，避免锁屏重启时醒来通知提前弹出）。
    /// 经 Windows 11 x64 实测验证：WTSINFOEXW.Level 位于偏移 0，WTSINFOEX_LEVEL1_W.SessionFlags 位于偏移 16（8 字节对齐）。
    /// </summary>
    public static bool IsSessionLocked()
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, WtsCurrentSession, WtsSessionInfoEx, out IntPtr buffer, out int bytesReturned))
        {
            return false;
        }

        try
        {
            if (buffer == IntPtr.Zero || bytesReturned < 20)
            {
                return false;
            }

            int level = Marshal.ReadInt32(buffer, 0);
            int sessionFlags = Marshal.ReadInt32(buffer, 16);
            return level == 1 && sessionFlags == WtsSessionStateLock;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                WTSFreeMemory(buffer);
            }
        }
    }

    // INTERNAL (0x80000000), LVDS (6), DISPLAYPORT_EMBEDDED (11), UDI_EMBEDDED (13)
    private static readonly HashSet<uint> InternalOutputTechnologies = [0x80000000u, 6u, 11u, 13u];

    public static bool IsInternalTechnology(uint outputTechnology) =>
        InternalOutputTechnologies.Contains(outputTechnology);

    public static bool HasExternalActiveDisplay()
    {
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0)
        {
            return false;
        }

        if (pathCount == 0)
        {
            return false;
        }

        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new byte[64 * Math.Max(1u, modeCount)];

        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
        {
            return false;
        }

        for (int i = 0; i < pathCount; i++)
        {
            if (!IsInternalTechnology(paths[i].TargetOutputTechnology))
            {
                return true;
            }
        }

        return false;
    }

    public static TimeSpan GetUserIdleDuration()
    {
        var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref lii))
        {
            return TimeSpan.Zero;
        }

        uint elapsedMs = unchecked(GetTickCount() - lii.dwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    // DISPLAYCONFIG_PATH_INFO 总大小 72 字节；targetInfo.outputTechnology 位于偏移 36
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        [FieldOffset(36)]
        public uint TargetOutputTechnology;

        [FieldOffset(68)]
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(
        uint flags,
        out uint numPathArrayElements,
        out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] byte[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(
        IntPtr hServer,
        int sessionId,
        int wtsInfoClass,
        out IntPtr ppBuffer,
        out int pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);
}
