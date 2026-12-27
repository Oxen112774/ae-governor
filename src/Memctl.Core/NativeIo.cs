using System.Runtime.InteropServices;

namespace memctl.Core;

/// <summary>
/// Windows 线程级 I/O 优先级 P/Invoke。
///
/// 为什么单独一个文件、不塞进 Native.cs：
/// 进程级优先级（内存、CPU、EcoQoS）在 <see cref="Native"/> 里已经有一套稳定的封装，
/// 而 I/O 优先级是**线程级**的，枚举线程、逐线程设值、逐线程记原值，
/// 生命周期和失败模式都不一样。分开写，回退和自检都能独立验证。
///
/// 底层事实（写错了不会报错，只会静默没效果，所以逐条记下来）：
///   - Windows 没有「进程 I/O 优先级」，只有线程 I/O 优先级。
///     想让一个进程整体让出磁盘带宽，得遍历它的全部线程逐个设。
///   - THREAD_INFORMATION_CLASS.ThreadIoPriority = 22，信息是一句 4 字节的
///     IO_PRIORITY_HINT 枚举；不是结构、不是 DWORD 指针。
///   - VeryLow(0) / Low(1) / Normal(2) 普通权限就能设；
///     High(3) / Critical(4) 受特权限制，普通权限下会失败，必须优雅降级。
///   - 设置前先读原值。撤销时只还原「我们改过的线程」的原值，
///     绝不把用户自己设成 VeryLow 的程序自作主张改回 Normal。
/// </summary>
public static class NativeIo
{
    /// <summary>IO_PRIORITY_HINT。数值就是传给 SetThreadInformation 的整数值。</summary>
    public const int IoVeryLow = 0;
    public const int IoLow = 1;
    public const int IoNormal = 2;
    public const int IoHigh = 3;
    public const int IoCritical = 4;

    /// <summary>THREAD_INFORMATION_CLASS.ThreadIoPriority</summary>
    public const int ThreadIoPriority = 22;

    private const uint TH32CS_SNAPTHREAD = 0x00000004;
    private const uint THREAD_SET_INFORMATION = 0x0020;
    private const uint THREAD_QUERY_INFORMATION = 0x0040;

    /// <summary>THREADENTRY32，28 字节。LONG 用 int 对应，别写成 uint。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct THREADENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ThreadID;
        public uint th32OwnerProcessID;
        public int tpBasePri;
        public int tpDeltaPri;
        public uint dwFlags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Thread32First(IntPtr hSnapshot, ref THREADENTRY32 lpte);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Thread32Next(IntPtr hSnapshot, ref THREADENTRY32 lpte);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(uint dwDesiredAccess, bool bInheritHandle, uint dwThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetThreadInformation(IntPtr hThread, int ThreadInformationClass,
        out int lpThreadInformation, uint dwThreadInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetThreadInformation(IntPtr hThread, int ThreadInformationClass,
        ref int lpThreadInformation, uint dwThreadInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>供自检断言结构体布局没写错。28 字节是 Windows SDK 的定义。</summary>
    public static int ThreadEntrySize => Marshal.SizeOf<THREADENTRY32>();

    /// <summary>校验 hint 是否是合法枚举值。纯函数，Linux 上也能测。</summary>
    public static bool IsValidHint(int hint) => hint >= IoVeryLow && hint <= IoCritical;

    /// <summary>
    /// 列出某个进程当前的全部线程 ID。
    ///
    /// 用 TH32CS_SNAPTHREAD 拍一次全系统线程快照，再按 owner pid 过滤。
    /// 比 OpenProcess + 枚举句柄表轻，而且不需要 PROCESS_QUERY_INFORMATION
    /// 那种较高权限——受保护进程可能打不开句柄，但线程快照照样看得见。
    /// </summary>
    public static List<int> ThreadIdsOf(int pid)
    {
        List<int> ids = new();
        if (!OperatingSystem.IsWindows()) return ids;

        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return ids;

        try
        {
            THREADENTRY32 e = new THREADENTRY32 { dwSize = (uint)Marshal.SizeOf<THREADENTRY32>() };
            if (!Thread32First(snap, ref e)) return ids;
            do
            {
                if (e.th32OwnerProcessID == (uint)pid && e.th32ThreadID > 0)
                    ids.Add((int)e.th32ThreadID);
            } while (Thread32Next(snap, ref e));
        }
        catch { }
        finally { CloseHandle(snap); }
        return ids;
    }

    /// <summary>读一个线程的 I/O 优先级。读不到返回 false。</summary>
    public static bool GetIoPriority(int tid, out int hint)
    {
        hint = IoNormal;
        if (!OperatingSystem.IsWindows()) return false;

        IntPtr h = OpenThread(THREAD_QUERY_INFORMATION, false, (uint)tid);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
        try { return GetThreadInformation(h, ThreadIoPriority, out hint, sizeof(int)); }
        catch { return false; }
        finally { CloseHandle(h); }
    }

    /// <summary>改一个线程的 I/O 优先级。返回是否成功以及失败原因。</summary>
    public static bool SetIoPriority(int tid, int hint, out string error)
    {
        error = "";
        if (!OperatingSystem.IsWindows())
        {
            error = "非 Windows 平台";
            return false;
        }
        if (!IsValidHint(hint))
        {
            error = "非法优先级";
            return false;
        }

        IntPtr h = OpenThread(THREAD_SET_INFORMATION, false, (uint)tid);
        if (h == IntPtr.Zero || h == new IntPtr(-1))
        {
            error = "OpenThread " + Marshal.GetLastWin32Error();
            return false;
        }
        try
        {
            int v = hint;
            if (SetThreadInformation(h, ThreadIoPriority, ref v, sizeof(int))) return true;
            error = "SetThreadInformation " + Marshal.GetLastWin32Error();
            return false;
        }
        catch (Exception ex) { error = ex.GetType().Name; return false; }
        finally { CloseHandle(h); }
    }

    /// <summary>
    /// 把一个进程的所有线程设为指定 I/O 优先级，并带回改之前的值。
    ///
    /// 原值通过 out 交给调用方记账；调用方负责在合适时机还原。
    /// 线程随时可能结束，所以单个线程失败不算整体失败，只累加 changed / failed。
    /// </summary>
    public static bool ApplyToProcess(int pid, int hint,
        out Dictionary<int, int> originals, out int changed, out string error)
    {
        originals = new Dictionary<int, int>();
        changed = 0;
        error = "";

        List<int> tids = ThreadIdsOf(pid);
        if (tids.Count == 0)
        {
            error = "没枚举到线程（进程可能已退出）";
            return false;
        }

        foreach (int tid in tids)
        {
            if (!GetIoPriority(tid, out int old)) continue;
            if (old == hint) continue;

            if (SetIoPriority(tid, hint, out string err))
            {
                originals[tid] = old;
                changed++;
            }
            else error = err;
        }
        return changed > 0;
    }

    /// <summary>把记账里的线程恢复为原值。逐条容错，返回实际恢复的条数。</summary>
    public static int Restore(Dictionary<int, int> originals)
    {
        int done = 0;
        if (originals == null) return 0;
        foreach (KeyValuePair<int, int> kv in originals)
        {
            if (!IsValidHint(kv.Value)) continue;
            if (SetIoPriority(kv.Key, kv.Value, out _)) done++;
        }
        originals.Clear();
        return done;
    }
}
