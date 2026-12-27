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

    /// <summary>
    /// PROCESS_INFORMATION_CLASS.ProcessPowerThrottling。
    ///
    /// 值必须写死 4，不能靠枚举顺序推算：这个枚举在 SDK 里是顺序递增的
    /// （ProcessMemoryPriority=0 起），但各家文章里流传着 92、0x5C 等说法，
    /// 那是把别的结构的常量记混了。写错的话 SetProcessInformation 会
    /// 返回 ERROR_INVALID_PARAMETER(87)，而 87 很容易被误读成"权限不够"。
    /// </summary>
    public const int ProcessPowerThrottling = 4;

    /// <summary>PROCESS_POWER_THROTTLING_CURRENT_VERSION。结构体第一个字段。</summary>
    public const uint POWER_THROTTLING_CURRENT_VERSION = 1;

    /// <summary>执行速度节流。开启后内核把进程挪到能效核上跑，并降低其频率。</summary>
    public const uint POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    /// <summary>忽略计时器分辨率请求。省电，但会让依赖高精度定时器的程序变钝。</summary>
    public const uint POWER_THROTTLING_IGNORE_TIMER_RESOLUTION = 0x2;

    /// <summary>
    /// 强制执行工作集上限。
    ///
    /// 没有这个标志时，设上限只是"建议"：内存充足时进程照样能突破上限。
    /// 有了它，内核才会真的把超出部分裁掉——而这正是"限额"与"清扫"的区别。
    /// </summary>
    public const uint QUOTA_LIMITS_HARDWS_MAX_ENABLE = 0x00000004;

    /// <summary>不强制保留下限。配合上面的标志使用，表示下限只是参考值。</summary>
    public const uint QUOTA_LIMITS_HARDWS_MIN_DISABLE = 0x00000002;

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

    /// <summary>
    /// SetProcessInformation 的通用入口（按字节传结构）。
    ///
    /// 单独声明一份是因为上面那个重载的参数类型写死了 MEMORY_PRIORITY_INFO，
    /// 而 PowerThrottling 用的是另一个结构体。两个 EntryPoint 指向同一个
    /// native 函数，签名不同所以可以共存。
    /// </summary>
    [DllImport("kernel32.dll", EntryPoint = "SetProcessInformation", SetLastError = true)]
    public static extern bool SetProcessInformationRaw(IntPtr hProcess, int infoClass, IntPtr info, int cb);

    /// <summary>GetProcessInformation 的通用入口。用来读回进程当前的节流状态。</summary>
    [DllImport("kernel32.dll", EntryPoint = "GetProcessInformation", SetLastError = true)]
    public static extern bool GetProcessInformationRaw(IntPtr hProcess, int infoClass, IntPtr info, int cb);

    /// <summary>
    /// 读进程当前的工作集上下限。
    ///
    /// 改之前必须先读：SetProcessWorkingSetSizeEx 会覆盖原来的上下限，
    /// 覆盖之后就再也读不回来了——没有这一条就没法做可靠的回退。
    /// </summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetProcessWorkingSetSizeEx(IntPtr hProcess, out UIntPtr min, out UIntPtr max);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint GetPriorityClass(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr min, IntPtr max, uint flags);

    /// <summary>页面大小。Windows 绝大多数环境是 4KB，但按 API 取而不是写死。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern void GetSystemInfo(out SYSTEM_INFO info);

    /// <summary>
    /// 进程内存计数器。缺页数在 PerformanceInfo 之外，只能从这里拿。
    /// 性能基线要靠它判断"这一轮读盘是不是真的走了磁盘"。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_MEMORY_COUNTERS
    {
        public uint cb;
        public uint PageFaultCount;
        public uint PeakWorkingSetSize;
        public uint WorkingSetSize;
        public uint PeakPagedPoolUsage;
        public uint PagedPoolUsage;
        public uint PeakNonpagedPoolUsage;
        public uint NonpagedPoolUsage;
        public uint PagefileUsage;
        public uint PeakPagefileUsage;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    public static extern bool GetProcessMemoryInfo(IntPtr hProcess, ref PROCESS_MEMORY_COUNTERS counters, uint cb);

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_INFO
    {
        public ushort wProcessorArchitecture;
        public ushort wReserved;
        public uint dwPageSize;
        public IntPtr lpMinimumApplicationAddress;
        public IntPtr lpMaximumApplicationAddress;
        public UIntPtr dwActiveProcessorMask;
        public uint dwNumberOfProcessors;
        public uint dwProcessorType;
        public uint dwAllocationGranularity;
        public ushort wProcessorLevel;
        public ushort wProcessorRevision;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa,
        uint disp, uint flags, IntPtr tmpl);

    /// <summary>
    /// 读文件。配 FILE_FLAG_NO_BUFFERING 打开的句柄用，
    /// 让内核绕过页缓存直接读设备——这是性能基线能测到真实磁盘性能的关键。
    /// </summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(IntPtr hFile, byte[] buffer, uint toRead,
        out uint read, IntPtr overlapped);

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

    /// <summary>
    /// 给进程的工作集设上限，并强制内核执行。
    ///
    /// 与 EmptyWorkingSet 的区别是这个项目的核心取舍，值得写清楚：
    ///
    /// **清扫（EmptyWorkingSet）** 是脉冲式的——一次性把工作集里所有页赶走。
    /// 代价是这些页里只要有干净页还在内存里就得留着，有脏页就得写回磁盘。
    /// 更糟的是被清扫的进程下次要用这些数据会全部变成缺页，从磁盘重读。
    /// 对一个"暂时不用但马上要用"的程序，这是净损失：省下的物理内存，
    /// 换来的是它稍后一次完整的磁盘重读。
    ///
    /// **限额（SetProcessWorkingSetSizeEx + HARDWS_MAX_ENABLE）** 是持续的——
    /// 平时一个字节都不动，等系统真的需要内存了，内核才从超限的进程里
    /// 挑页裁掉，而且优先裁那些内存优先级低的。这正是低配机需要的语义：
    /// 让出空间，但别制造 I/O 尖峰。
    ///
    /// 返回 false 时 error 里有 Win32 错误码。注意 87(ERROR_INVALID_PARAMETER)
    /// 通常意味着 min/max 的组合不合法，而不是权限不足——两者要分清。
    /// </summary>
    public static bool SetWorkingSetCap(int pid, long maxBytes, out string error)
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
            uint page = PageSize();
            // 上限至少要 13 页（Windows 的硬性要求），否则直接失败。
            long max = Math.Max(maxBytes, page * 13L);
            long sysMax = SystemMaxWorkingSetBytes();
            if (max > sysMax) max = sysMax;

            IntPtr pMin = IntPtr.Zero;
            IntPtr pMax = (IntPtr)max;
            uint flags = QUOTA_LIMITS_HARDWS_MAX_ENABLE | QUOTA_LIMITS_HARDWS_MIN_DISABLE;

            if (SetProcessWorkingSetSizeEx(h, pMin, pMax, flags)) return true;
            error = "SetProcessWorkingSetSizeEx " + Marshal.GetLastWin32Error();
            return false;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>
    /// 读进程当前的工作集上下限。回退时靠它还原。
    /// 读不到时 min/max 都置 0 并返回 false。
    /// </summary>
    public static bool GetWorkingSetCap(int pid, out long minBytes, out long maxBytes)
    {
        minBytes = 0;
        maxBytes = 0;
        IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            UIntPtr mn, mx;
            if (!GetProcessWorkingSetSizeEx(h, out mn, out mx)) return false;
            minBytes = (long)mn.ToUInt64();
            maxBytes = (long)mx.ToUInt64();
            return true;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>
    /// 取消工作集上限：把上限还原成"当前实际工作集大小"。
    ///
    /// 还原方式是把 max 设成当前工作集——这是微软文档描述的"回到默认托管"
    /// 做法：进程后续的增长不再受我们设的上限约束，同时也不至于立刻
    /// 把进程压到最小。
    /// </summary>
    public static bool ClearWorkingSetCap(int pid, out string error)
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
            UIntPtr mn, mx;
            if (!GetProcessWorkingSetSizeEx(h, out mn, out mx))
            {
                error = "GetProcessWorkingSetSizeEx " + Marshal.GetLastWin32Error();
                return false;
            }
            IntPtr pMin = IntPtr.Zero;
            IntPtr pMax = (IntPtr)mx.ToUInt64();
            uint flags = QUOTA_LIMITS_HARDWS_MAX_ENABLE | QUOTA_LIMITS_HARDWS_MIN_DISABLE;
            if (SetProcessWorkingSetSizeEx(h, pMin, pMax, flags)) return true;
            error = "SetProcessWorkingSetSizeEx " + Marshal.GetLastWin32Error();
            return false;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>系统允许的最大工作集（可用页数 - 512 页）。读不到时返回一个保守值。</summary>
    public static long SystemMaxWorkingSetBytes()
    {
        try
        {
            MEMORYSTATUSEX st = new MEMORYSTATUSEX();
            st.dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>();
            if (!GlobalMemoryStatusEx(ref st)) return (long)Environment.WorkingSet * 4096L;
            uint page = PageSize();
            // Windows 的硬性上限是"可用页数 - 512 页"，留 512 页给内核自己用。
            long availPages = (long)(st.ullAvailPhys / page) - 512;
            if (availPages <= 0) return (long)page * 13;
            return availPages * page;
        }
        catch { return (long)Environment.WorkingSet * 4096L; }
    }

    /// <summary>页面大小。取不到时按 4KB 算。</summary>
    public static uint PageSize()
    {
        try
        {
            SYSTEM_INFO info;
            // GetSystemInfo 没有返回值，调用成功即有效；靠 dwPageSize 是否为 0 判断。
            GetSystemInfo(out info);
            if (info.dwPageSize > 0) return info.dwPageSize;
        }
        catch { }
        return 4096;
    }

    /// <summary>
    /// 设置进程的 EcoQoS（效率模式）。
    ///
    /// 开启后内核会把该进程挪到能效核上跑、并降低它的频率——这是 Win11
    /// 任务管理器「效率模式」背后的东西。对"后台跑着但用不着很快"的程序
    /// （浏览器、聊天软件），这比单纯调低 CPU 优先级更有效：优先级只影响
    /// 调度顺序，而 EcoQoS 真的会让 CPU 少给它算力。
    ///
    /// **撤销时 ControlMask 和 StateMask 必须同时清零**。只清 StateMask
    /// 的话，ControlMask 还留着 EXECUTION_SPEED，意思就变成了"显式禁止
    /// 对这个进程节流"——比没开过效率模式还费电。这是个很容易踩的坑。
    ///
    /// Win10 1709 起只有"执行速度节流"，Win11 22000 起才是完整的 EcoQoS。
    /// 调用失败时 error 里有 Win32 错误码。
    /// </summary>
    public static bool SetEcoQos(int pid, bool enable, out string error)
    {
        error = null;
        IntPtr h = OpenProcess(PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero)
        {
            error = "OpenProcess " + Marshal.GetLastWin32Error();
            return false;
        }
        try
        {
            IntPtr block = Marshal.AllocHGlobal(12);   // Version + ControlMask + StateMask，各 4 字节
            try
            {
                Marshal.WriteInt32(block, 0, unchecked((int)POWER_THROTTLING_CURRENT_VERSION));
                // ControlMask 选出"要控制哪个机制"，StateMask 声明"它开还是关"。
                // 关闭时两个都置 0，等于交还系统托管。
                Marshal.WriteInt32(block, 4, enable ? unchecked((int)POWER_THROTTLING_EXECUTION_SPEED) : 0);
                Marshal.WriteInt32(block, 8, enable ? unchecked((int)POWER_THROTTLING_EXECUTION_SPEED) : 0);

                if (SetProcessInformationRaw(h, ProcessPowerThrottling, block, 12)) return true;
                error = "SetProcessInformation(PowerThrottling) " + Marshal.GetLastWin32Error();
                return false;
            }
            finally { Marshal.FreeHGlobal(block); }
        }
        finally { CloseHandle(h); }
    }

    /// <summary>
    /// 读进程的 EcoQoS 状态。用来判断"它本来是不是效率模式"——
    /// 不是的话，撤销时才该动它。
    /// </summary>
    public static bool GetEcoQos(int pid, out bool throttled)
    {
        throttled = false;
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            IntPtr block = Marshal.AllocHGlobal(12);
            try
            {
                if (!GetProcessInformationRaw(h, ProcessPowerThrottling, block, 12)) return false;
                uint stateMask = unchecked((uint)Marshal.ReadInt32(block, 8));
                throttled = (stateMask & POWER_THROTTLING_EXECUTION_SPEED) != 0;
                return true;
            }
            finally { Marshal.FreeHGlobal(block); }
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
