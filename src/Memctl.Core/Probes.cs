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
                try { if (p.MainModule != null) e.Exe = p.MainModule.FileName; } catch { }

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
