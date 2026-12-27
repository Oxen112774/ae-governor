using System.Diagnostics;

namespace memctl.Probe;

/// <summary>某一时刻的系统内存快照。两个指标必须分开看：物理可用能救，提交上限不能救。</summary>
public sealed class Snapshot
{
    public ulong TotalPhys;
    public ulong AvailPhys;
    public ulong CommitUsed;
    public ulong CommitLimit;

    public double TotalGB => TotalPhys / 1073741824.0;
    public double AvailGB => AvailPhys / 1073741824.0;
    public double UsedGB => (TotalPhys - AvailPhys) / 1073741824.0;
    public double CommitUsedGB => CommitUsed / 1073741824.0;
    public double CommitLimitGB => CommitLimit / 1073741824.0;
    public double CommitFreeGB => (CommitLimit - CommitUsed) / 1073741824.0;
    public double CommitPct => CommitLimit == 0 ? 0 : CommitUsed * 100.0 / CommitLimit;

    public static Snapshot Sample()
    {
        Snapshot s = new Snapshot();
        if (!OperatingSystem.IsWindows()) return s;
        Native.MEMORYSTATUSEX ms = new Native.MEMORYSTATUSEX();
        ms.dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.MEMORYSTATUSEX>();
        if (Native.GlobalMemoryStatusEx(ref ms))
        {
            s.TotalPhys = ms.ullTotalPhys;
            s.AvailPhys = ms.ullAvailPhys;
        }

        Native.PERFORMANCE_INFORMATION pi = new Native.PERFORMANCE_INFORMATION();
        uint size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.PERFORMANCE_INFORMATION>();
        if (Native.GetPerformanceInfo(ref pi, size))
        {
            ulong page = (ulong)pi.PageSize.ToInt64();
            if (page == 0) page = 4096;
            s.CommitUsed = (ulong)pi.CommitTotal.ToInt64() * page;
            s.CommitLimit = (ulong)pi.CommitLimit.ToInt64() * page;
        }
        return s;
    }
}

public sealed class ProcEntry
{
    public int Pid;
    public string Name;
    public string Exe;
    public long WorkingSet;
    public long PrivateBytes;
    public TimeSpan Cpu;
    public double IdleSeconds;
    public bool IsForeground;
    public bool IsEditor;
    public bool IsProtected;

    public double WorkingSetMB => WorkingSet / 1048576.0;
    public double PrivateMB => PrivateBytes / 1048576.0;
    public double SwappedRatio => WorkingSet <= 0 ? 0 : PrivateBytes / (double)WorkingSet;
}

/// <summary>
/// 进程映像路径缓存。
///
/// 为什么需要它：<c>Process.MainModule</c> 在 Windows 上要 OpenProcess 再读目标进程的
/// 远程内存（PEB 里的 ImagePathName），几百个进程走一遍，光这一项就能吃掉整轮采样的大半时间，
/// 而且大量受保护的系统进程读不到，每次都是一次抛异常的完整失败流程。
///
/// 同一个进程名的映像路径是稳定的（同名进程指向同一个 exe），所以按"进程名"缓存一次就够：
/// 之后每轮采样都只是字典查表。
///
/// 负结果也要缓存：读不到的进程每次都重试，等于每秒重犯几十次同样的错。
///
/// TTL 是为了兜住"软件换了安装位置"的情况——过了有效期重新查一次，代价可以接受。
/// </summary>
public sealed class ExePathCache
{
    private sealed class Entry
    {
        public string Path;      // null 表示查不到
        public DateTime At;
    }

    /// <summary>缓存有效期（秒）。</summary>
    public const int DefaultTtlSeconds = 300;

    private readonly Dictionary<string, Entry> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _ttlSeconds;

    public ExePathCache(int ttlSeconds = DefaultTtlSeconds) => _ttlSeconds = Math.Max(1, ttlSeconds);

    /// <summary>命中次数与未命中次数。自检用它断言"第二轮不再碰磁盘"。</summary>
    public int Hits { get; private set; }
    public int Misses { get; private set; }

    public int Count => _map.Count;

    /// <summary>
    /// 取路径。probe 只在缓存无效时才会被调用——这是这个类存在的全部意义。
    /// </summary>
    public string Resolve(string name, Func<string> probe)
    {
        if (string.IsNullOrEmpty(name)) return null;

        DateTime now = DateTime.UtcNow;
        if (_map.TryGetValue(name, out Entry e) &&
            (now - e.At).TotalSeconds < _ttlSeconds)
        {
            Hits++;
            return e.Path;
        }

        Misses++;
        string path = null;
        try { path = probe?.Invoke(); }
        catch { path = null; }

        _map[name] = new Entry { Path = path, At = now };
        return path;
    }

    /// <summary>
    /// 缓存里有没有这个名字的有效条目。
    /// 不计入命中/未命中统计——统计由 Resolve 与 Store 负责，避免同一次访问记两笔。
    /// </summary>
    public bool Has(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return _map.TryGetValue(name, out Entry e) &&
               (DateTime.UtcNow - e.At).TotalSeconds < _ttlSeconds;
    }

    /// <summary>
    /// 用已经取好的路径写进缓存（不经过 probe）。
    /// 调用方在 Dispose 之前拿到了路径，用这个入口登记，
    /// 免得闭包去引用一个已经释放的进程对象。
    /// </summary>
    public string Store(string name, string path)
    {
        if (string.IsNullOrEmpty(name)) return path;
        Misses++;
        _map[name] = new Entry { Path = path, At = DateTime.UtcNow };
        return path;
    }

    /// <summary>丢掉全部缓存。改了路径策略或怀疑拿到过期值时调用。</summary>
    public void Clear() => _map.Clear();
}

/// <summary>从外部能观测到的、关于 AE 的一组信号。这里没有一项是猜的。</summary>
public sealed class AeSignals
{
    public string Name;
    public bool Exists;
    public int ProcessCount;
    public double CpuPercent;
    public double PrivateMB;
    public double WorkingSetMB;
    public bool Foreground;
    public double UptimeSeconds;
    public double PrivateSlopeMBps;

    public static readonly AeSignals Absent = new AeSignals();
}

public sealed class Sample
{
    public Snapshot System;
    public List<ProcEntry> Procs;
    public AeSignals Ae;
    /// <summary>只聚合 AfterFX；Ae 仍表示用于阶段判定的主编辑器，二者不能混用。</summary>
    public AeSignals AfterFX;
    /// <summary>显存与页文件使用率。拿不到时 Available = false 且 Source 写明原因。</summary>
    public GpuSample Gpu = new GpuSample { Available = false, Source = "不可用：尚未采样" };
}

/// <summary>
/// 采样器。跨帧保留 CPU 时间戳，用来判定每个进程是否真的空转，
/// 并计算 AE 的 CPU 占比与私有提交上升斜率——斜率是本工具的领先指标。
/// </summary>
public sealed class Sampler
{
    private sealed class Hist
    {
        public TimeSpan Cpu;
        public DateTime At;
    }

    /// <summary>某个编辑器（同名进程为一组）的聚合量。</summary>
    private sealed class Acc
    {
        public int count;
        public double priv;
        public double ws;
        public double cpu;
        public bool fg;
        public DateTime started = DateTime.MaxValue;
    }

    private sealed class SignalHistory
    {
        public DateTime FirstSeen = DateTime.MinValue;
        public bool Seen;
        public readonly Queue<(DateTime at, double mb)> Slope = new();
    }

    private readonly Dictionary<int, Hist> _prev = new();
    private readonly Dictionary<int, double> _idle = new();
    private readonly SignalHistory _primaryHistory = new();
    private readonly SignalHistory _afterFxHistory = new();
    private DateTime _lastFrame = DateTime.MinValue;

    /// <summary>
    /// 进程映像路径缓存。见 ExePathCache 的说明：MainModule 每轮全量查询太贵。
    /// </summary>
    private readonly ExePathCache _exeCache = new();

    public Sample Collect(Config cfg)
    {
        int fg = Native.ForegroundPid();
        DateTime now = DateTime.UtcNow;
        Stopwatch sw = Stopwatch.StartNew();

        List<ProcEntry> procs = new List<ProcEntry>(256);
        Dictionary<string, Acc> editors = new Dictionary<string, Acc>(StringComparer.OrdinalIgnoreCase);

        foreach (Process p in Process.GetProcesses())
        {
            try
            {
                ProcEntry e = new ProcEntry { Pid = p.Id, Name = p.ProcessName };
                try { e.WorkingSet = p.WorkingSet64; } catch { }
                try { e.PrivateBytes = p.PrivateMemorySize64; } catch { }
                try { e.Cpu = p.TotalProcessorTime; } catch { }

                // 映像路径按进程名缓存，只有 AE 例外：
                // 面板要显示 AE 的真实安装目录，AE 换了位置必须立刻反映出来。
                //
                // 缓存未命中时必须在 Dispose 之前把路径取出来，
                // 之后再登记进缓存——不能在闭包里引用 Process 对象。
                if (string.Equals(e.Name, "AfterFX", StringComparison.OrdinalIgnoreCase))
                {
                    try { if (p.MainModule != null) e.Exe = p.MainModule.FileName; } catch { }
                }
                else if (_exeCache.Has(e.Name))
                {
                    e.Exe = _exeCache.Resolve(e.Name, null);
                }
                else
                {
                    string real = null;
                    try { real = p.MainModule?.FileName; } catch { }
                    e.Exe = _exeCache.Store(e.Name, real);
                }

                double elapsed = 0;
                double cpuDelta = 0;
                if (_prev.TryGetValue(e.Pid, out Hist prev))
                {
                    elapsed = Math.Max(0.001, (now - prev.At).TotalSeconds);
                    cpuDelta = (e.Cpu - prev.Cpu).TotalSeconds;
                    if (cpuDelta < 0) cpuDelta = 0;
                }

                double idle = _idle.TryGetValue(e.Pid, out double pi) ? pi : 0;
                e.IdleSeconds = (elapsed > 0 && cpuDelta < 0.0002) ? idle + elapsed : 0;
                _idle[e.Pid] = e.IdleSeconds;
                _prev[e.Pid] = new Hist { Cpu = e.Cpu, At = now };

                e.IsForeground = e.Pid == fg;
                e.IsEditor = cfg.IsEditor(e.Name, e.Exe);
                e.IsProtected = cfg.IsProtected(e.Name, e.Exe);

                if (e.IsEditor)
                {
                    if (!editors.TryGetValue(e.Name, out Acc acc))
                    {
                        acc = new Acc();
                        editors[e.Name] = acc;
                    }
                    acc.count++;
                    acc.priv += e.PrivateMB;
                    acc.ws += e.WorkingSetMB;
                    acc.cpu += cpuDelta;
                    if (e.IsForeground) acc.fg = true;
                    // 用真实进程启动时间，而不是"本工具第一次看到它的时间"，
                    // 否则中途接管一个已经开了很久的 AE 会被误判成刚启动
                    try
                    {
                        DateTime st = p.StartTime.ToUniversalTime();
                        if (st < acc.started) acc.started = st;
                    }
                    catch { }
                }

                procs.Add(e);
            }
            catch { }
            finally { p.Dispose(); }
        }

        double frame = _lastFrame == DateTime.MinValue
            ? Math.Max(0.05, sw.Elapsed.TotalSeconds)
            : Math.Max(0.05, (now - _lastFrame).TotalSeconds);
        _lastFrame = now;

        // 同一台机器可能同时装着 AE 和剪映。按"私有提交最大的那组"认定当前主编辑器，
        // 否则剪映的十来个辅助进程会把 AE 的判据彻底搅乱。
        Acc primary = null;
        string primaryName = null;
        foreach (var kv in editors)
        {
            if (primary == null || kv.Value.priv > primary.priv)
            {
                primary = kv.Value;
                primaryName = kv.Key;
            }
        }

        AeSignals ae = BuildSignal(primaryName, primary, now, frame, _primaryHistory);
        editors.TryGetValue("AfterFX", out Acc afterFx);
        AeSignals actualAe = BuildSignal("AfterFX", afterFx, now, frame, _afterFxHistory);

        if (_prev.Count > procs.Count * 2 + 64) Prune(procs);

        procs.Sort((a, b) => b.WorkingSet.CompareTo(a.WorkingSet));

        // 显存取数失败绝不能拖垮整轮采样：拿不到就降级成"无法判定"
        GpuSample gpu;
        try
        {
            gpu = GpuProbe.Shared.Sample(procs);
        }
        catch (Exception ex)
        {
            gpu = new GpuSample { Available = false, Source = "不可用：" + ex.Message };
        }

        return new Sample { System = Snapshot.Sample(), Procs = procs, Ae = ae, AfterFX = actualAe, Gpu = gpu };
    }

    private static AeSignals BuildSignal(string name, Acc acc, DateTime now, double frame, SignalHistory history)
    {
        AeSignals signal = new AeSignals { Name = name };
        if (acc == null)
        {
            history.Seen = false;
            history.Slope.Clear();
            return signal;
        }

        signal.Exists = true;
        signal.ProcessCount = acc.count;
        signal.PrivateMB = acc.priv;
        signal.WorkingSetMB = acc.ws;
        signal.Foreground = acc.fg;
        signal.CpuPercent = acc.cpu / frame / Math.Max(1, Environment.ProcessorCount) * 100.0;

        if (!history.Seen) { history.FirstSeen = now; history.Seen = true; }
        DateTime anchor = acc.started == DateTime.MaxValue ? history.FirstSeen : acc.started;
        signal.UptimeSeconds = Math.Max(0, (now - anchor).TotalSeconds);

        history.Slope.Enqueue((now, signal.PrivateMB));
        while (history.Slope.Count > 0 && (now - history.Slope.Peek().at).TotalSeconds > 30)
            history.Slope.Dequeue();
        if (history.Slope.Count >= 2)
        {
            var first = history.Slope.Peek();
            double dt = Math.Max(1, (now - first.at).TotalSeconds);
            signal.PrivateSlopeMBps = (signal.PrivateMB - first.mb) / dt;
        }
        return signal;
    }

    private void Prune(List<ProcEntry> alive)
    {
        HashSet<int> set = new HashSet<int>(alive.ConvertAll(x => x.Pid));
        foreach (int k in new List<int>(_prev.Keys))
            if (!set.Contains(k)) _prev.Remove(k);
        foreach (int k in new List<int>(_idle.Keys))
            if (!set.Contains(k)) _idle.Remove(k);
    }
}
