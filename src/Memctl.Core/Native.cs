using System.Runtime.InteropServices;

namespace memctl;

/// <summary>低层调用集合：内存状态、工作集回收、内存优先级、磁盘寻道属性。</summary>
public static class Native
{
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint PROCESS_SET_QUOTA = 0x0100;
    public const uint SYNCHRONIZE = 0x00100000;
    public const uint PROCESS_SET_INFORMATION = 0x0200;

    public const int ProcessMemoryPriority = 0;

    public const uint MEMORY_PRIORITY_VERY_LOW = 1;
    public const uint MEMORY_PRIORITY_LOW = 2;
    public const uint MEMORY_PRIORITY_MEDIUM = 3;
    public const uint MEMORY_PRIORITY_NORMAL = 5;

    public const uint BELOW_NORMAL_PRIORITY_CLASS = 0x00004000;
    public const uint NORMAL_PRIORITY_CLASS = 0x00000020;
    public const uint ABOVE_NORMAL_PRIORITY_CLASS = 0x00008000;
    public const uint HIGH_PRIORITY_CLASS = 0x00000080;

    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x2D1400;
    private const uint StorageDeviceSeekPenaltyProperty = 7;
    private const uint PropertyStandardQuery = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public IntPtr CommitTotal;
        public IntPtr CommitLimit;
        public IntPtr CommitPeak;
        public IntPtr PhysicalTotal;
        public IntPtr PhysicalAvailable;
        public IntPtr SystemCache;
        public IntPtr KernelTotal;
        public IntPtr KernelPaged;
        public IntPtr KernelNonpaged;
        public IntPtr PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORY_PRIORITY_INFO
    {
        public uint MemoryPriority;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROPERTY_QUERY
    {
        public uint PropertyId;
        public uint QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_SEEK_PENALTY_DESCRIPTOR
    {
        public uint Version;
        public uint Size;
        [MarshalAs(UnmanagedType.U1)] public bool IncursSeekPenalty;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("psapi.dll", SetLastError = true)]
    public static extern bool GetPerformanceInfo(ref PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

    [DllImport("psapi.dll", SetLastError = true)]
    public static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint milliseconds);

    /// <summary>
    /// 读已持有句柄的进程退出码。句柄必须在进程存活时打开并一直留着：
    /// 进程一旦消失就再也 OpenProcess 不到了，届时补 0 会把崩溃伪装成正常退出。
    /// 仍存活或读取失败都返回 false，绝不返回伪造的 0。
    /// </summary>
    public static bool TryGetExitedProcessCode(IntPtr handle, out int exitCode, out bool stillRunning)
    {
        exitCode = 0;
        stillRunning = false;
        if (handle == IntPtr.Zero) return false;
        uint wait = WaitForSingleObject(handle, 0);
        if (wait == 0x00000102) { stillRunning = true; return false; }
        if (wait != 0 || !GetExitCodeProcess(handle, out uint raw)) return false;
        exitCode = unchecked((int)raw);
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessInformation(IntPtr hProcess, int infoClass, ref MEMORY_PRIORITY_INFO info, int cb);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint GetPriorityClass(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr min, IntPtr max, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa,
        uint disp, uint flags, IntPtr tmpl);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    public static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    public static extern int SetWindowLong(IntPtr hWnd, int index, int newLong);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint code,
        ref STORAGE_PROPERTY_QUERY inBuf, uint inSize,
        out DEVICE_SEEK_PENALTY_DESCRIPTOR outBuf, uint outSize, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll")]
    public static extern bool SetConsoleOutputCP(uint cp);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam,
        string lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr h, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string host, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll,
        ref TOKEN_PRIVILEGES newState, uint len, IntPtr prev, IntPtr retLen);

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public long Luid;
        public uint Attributes;
    }

    /// <summary>取得前台窗口所属进程，用于"正在操作的程序不许动"的判断。</summary>
    public static int ForegroundPid()
    {
        try
        {
            IntPtr h = GetForegroundWindow();
            if (h == IntPtr.Zero) return 0;
            GetWindowThreadProcessId(h, out int pid);
            return pid;
        }
        catch { return 0; }
    }

    /// <summary>
    /// 该窗口是否"未响应"（就是任务管理器里那个 not responding）。
    /// 句柄无效一律当作没卡死，避免拿 0 句柄去问系统得出假阳性。
    /// </summary>
    public static bool IsWindowHung(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return false;
        try { return IsHungAppWindow(hWnd); }
        catch { return false; }
    }

    /// <summary>
    /// 找某进程的主窗口：第一个可见且带标题的顶层窗口。
    /// 不用 Process.MainWindowHandle，是因为它缓存在 Process 对象里，
    /// 进程刚启动或主窗口刚重建时会一直返回 0，托盘每 2 秒采样一次就永远拿不到句柄。
    /// </summary>
    public static IntPtr FindMainWindow(int pid)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindowsProc cb = (h, _) =>
        {
            try
            {
                GetWindowThreadProcessId(h, out int owner);
                if (owner != pid) return true;
                if (!IsWindowVisible(h)) return true;
                if (GetWindowTextLengthW(h) <= 0) return true;
            }
            catch { return true; }
            found = h;
            return false;
        };

        try { EnumWindows(cb, IntPtr.Zero); }
        catch { }
        GC.KeepAlive(cb);
        return found;
    }

    /// <summary>回收指定进程的工作集，把它的物理页交还给可用列表/待机列表。</summary>
    public static bool TrimWorkingSet(int pid, out string error)
    {
        error = null;
        IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_SET_QUOTA, false, pid);
        if (h == IntPtr.Zero)
        {
            error = "OpenProcess " + Marshal.GetLastWin32Error();
            return false;
        }
        try
        {
            if (EmptyWorkingSet(h)) return true;
            error = "EmptyWorkingSet " + Marshal.GetLastWin32Error();
            return false;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>设置进程内存优先级。这是内存管理器挑选淘汰页时的首要依据。</summary>
    public static bool SetMemoryPriority(int pid, uint priority, out string error)
    {
        error = null;
        IntPtr h = OpenProcess(PROCESS_SET_INFORMATION, false, pid);
        if (h == IntPtr.Zero)
        {
            error = "OpenProcess " + Marshal.GetLastWin32Error();
            return false;
        }
        try
        {
            MEMORY_PRIORITY_INFO info = new MEMORY_PRIORITY_INFO { MemoryPriority = priority };
            if (SetProcessInformation(h, ProcessMemoryPriority, ref info, Marshal.SizeOf<MEMORY_PRIORITY_INFO>()))
                return true;
            error = "SetProcessInformation " + Marshal.GetLastWin32Error();
            return false;
        }
        finally { CloseHandle(h); }
    }

    public static bool SetPriority(int pid, uint cls, out string error)
    {
        error = null;
        IntPtr h = OpenProcess(PROCESS_SET_INFORMATION, false, pid);
        if (h == IntPtr.Zero)
        {
            error = "OpenProcess " + Marshal.GetLastWin32Error();
            return false;
        }
        try
        {
            if (SetPriorityClass(h, cls)) return true;
            error = "SetPriorityClass " + Marshal.GetLastWin32Error();
            return false;
        }
        finally { CloseHandle(h); }
    }

    public static uint GetPriority(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return 0;
        try { return GetPriorityClass(h); }
        finally { CloseHandle(h); }
    }

    /// <summary>询问卷所在设备的寻道惩罚。返回 true 表示机械盘。</summary>
    public static bool IsSeekPenaltyDevice(char driveLetter)
    {
        string path = @"\\.\" + char.ToUpperInvariant(driveLetter) + ":";
        IntPtr h = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
        try
        {
            STORAGE_PROPERTY_QUERY q = new STORAGE_PROPERTY_QUERY
            {
                PropertyId = StorageDeviceSeekPenaltyProperty,
                QueryType = PropertyStandardQuery
            };
            DEVICE_SEEK_PENALTY_DESCRIPTOR d;
            uint ret;
            if (DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, ref q,
                    (uint)Marshal.SizeOf<STORAGE_PROPERTY_QUERY>(), out d,
                    (uint)Marshal.SizeOf<DEVICE_SEEK_PENALTY_DESCRIPTOR>(), out ret, IntPtr.Zero))
                return d.IncursSeekPenalty;
            return false;
        }
        catch { return false; }
        finally { CloseHandle(h); }
    }

    /// <summary>尝试拿到监视器句柄权限（SeDebug / SeIncreaseQuota），拿不到也不致命。</summary>
    public static void EnablePrivileges()
    {
        if (!OperatingSystem.IsWindows()) return;
        IntPtr token;
        if (!OpenProcessToken(new IntPtr(-1), 0x0020 | 0x0008, out token)) return;
        try
        {
            foreach (string name in new[] { "SeDebugPrivilege", "SeIncreaseQuotaPrivilege" })
            {
                long luid;
                if (!LookupPrivilegeValueW(null, name, out luid)) continue;
                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = 0x00000002
                };
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
        }
        finally { CloseHandle(token); }
    }

    // ── PDH：GPU 显存与页文件使用率 ──────────────────────────────
    // 用 P/Invoke 而不是 System.Diagnostics.PerformanceCounter：后者要额外的 NuGet 包，本项目不加依赖。
    // 计数器名必须用 PdhAddEnglishCounterW 加英文名，中文系统上才认得。

    public const uint PDH_FMT_DOUBLE = 0x00000200;
    /// <summary>字节数会超过 Int32 上限（4 GB 显存就已越界），必须用 64 位。</summary>
    public const uint PDH_FMT_LARGE = 0x00000400;
    public const uint PDH_FMT_NOCAP100 = 0x00008000;
    public const uint PDH_MORE_DATA = 0x800007D2;
    public const uint PDH_NO_DATA = 0x800007D5;
    public const uint PDH_CSTATUS_VALID_DATA = 0x00000000;
    public const uint PDH_CSTATUS_NEW_DATA = 0x00000001;

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    public struct PDH_FMT_COUNTERVALUE
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public long largeValue;
        [FieldOffset(8)] public double doubleValue;
    }

    /// <summary>x64 下 24 字节：szName 在 0，CStatus 在 8，数值在 16。用 Sequential 让封送器按指针对齐。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern uint PdhOpenQueryW(string dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    public static extern uint PdhCollectQueryData(IntPtr query);

    /// <summary>
    /// 两次调用：buffer 传 IntPtr.Zero 得到所需字节数（返回 PDH_MORE_DATA），
    /// 分配后再调一次。buffer 由调用方用 Marshal.AllocHGlobal 分配，用 Marshal.FreeHGlobal 释放。
    /// </summary>
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format,
        ref uint bufferSize, ref uint itemCount, IntPtr buffer);

    [DllImport("pdh.dll")]
    public static extern uint PdhCloseQuery(IntPtr query);
}
