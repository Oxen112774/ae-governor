using System.Runtime.InteropServices;

namespace memctl.Probe;

/// <summary>一块显卡的显存读数。容量来自 DXGI，用量来自性能计数器，两边按 LUID 对齐。</summary>
public sealed class GpuAdapter
{
    /// <summary>DXGI 描述；DXGI 不可用时用性能计数器的实例名。</summary>
    public string Name;
    public uint VendorId;
    /// <summary>"luid_0x00000000_0x0000DC33_phys_0"。</summary>
    public string Instance;
    /// <summary>去掉 _phys_N 的 LUID 前缀，同一块卡的多个 phys 实例共用它。</summary>
    public string LuidPrefix;

    /// <summary>专用显存总量（字节）。</summary>
    public ulong DedicatedBytes;
    /// <summary>共享系统内存上限（字节）。</summary>
    public ulong SharedBytes;
    /// <summary>专用显存已用（字节）。</summary>
    public ulong DedicatedUsed;
    public ulong SharedUsed;

    public bool CapacityKnown;
    public bool UsageKnown;

    /// <summary>AE 进程在这块卡上占用的专用显存（MB）。</summary>
    public double AeUsedMB;

    public double DedicatedPct => CapacityKnown && DedicatedBytes > 0
        ? Math.Clamp(DedicatedUsed * 100.0 / DedicatedBytes, 0, 100)
        : 0;
    public double UsedGB => DedicatedUsed / 1073741824.0;
    public double TotalGB => DedicatedBytes / 1073741824.0;

    /// <summary>独立显存够大、且容量与用量都拿到了，才有资格算百分比。核显 / 虚拟显卡不算压力。</summary>
    public bool Evaluable => CapacityKnown && UsageKnown && DedicatedBytes >= GpuProbe.MinVramBytes;
}

/// <summary>一轮显存采样。拿不到的项一律标 -1 / false 并写明原因，不用 0 假装读到了。</summary>
public sealed class GpuSample
{
    /// <summary>至少拿到了一项数据（DXGI 容量或性能计数器用量）。</summary>
    public bool Available;
    /// <summary>"DXGI + 性能计数器" / "仅性能计数器" / "仅 DXGI" / "不可用：<原因>"。</summary>
    public string Source = "不可用：尚未采样";
    public List<GpuAdapter> Adapters = new();
    /// <summary>主适配器：AE 有显存占用的那块 → 否则专用显存已用最多的 → 否则第一块 ≥ 1 GB 的。</summary>
    public GpuAdapter Primary;
    /// <summary>AfterFX 全部进程的专用显存合计（MB）。</summary>
    public double AeDedicatedMB;
    public bool AeKnown;
    /// <summary>显存占用前 3（不含 AE）。</summary>
    public List<(string Name, double MB)> TopConsumers = new();
    /// <summary>页文件使用率（%），-1 = 拿不到。</summary>
    public double PageFileUsagePct = -1;
}

/// <summary>
/// 显存与页文件探针。两层各自独立降级：
/// 容量只能来自 DXGI（WMI 的 AdapterRAM 是 uint32 封顶，8 GB 卡只能报 4 GB，不能用于容量判断）；
/// 用量来自 PDH 的 GPU Adapter Memory / GPU Process Memory / Paging File 计数器。
/// 任何一层失败都不抛异常，只把原因写进 Source。
///
/// 全进程一个实例：托盘会在 UI 线程里临时 new Sampler()，若每个采样器各建一次
/// DXGI 工厂和 PDH 查询，界面会卡一下。
/// </summary>
public sealed class GpuProbe
{
    public const ulong MinVramBytes = 1073741824UL;   // 1 GB：低于它的核显 / 虚拟显卡不参与阈值判定

    private const string PathAdapterDedicated = @"\GPU Adapter Memory(*)\Dedicated Usage";
    private const string PathAdapterShared = @"\GPU Adapter Memory(*)\Shared Usage";
    private const string PathProcessDedicated = @"\GPU Process Memory(*)\Dedicated Usage";
    private const string PathPagingFile = @"\Paging File(*)\% Usage";

    private static readonly Lazy<GpuProbe> Lazy = new(() => new GpuProbe());
    public static GpuProbe Shared => Lazy.Value;

    private readonly object _gate = new();

    // PDH：查询常开，失败后不再重试（每轮重试只会白白拖慢采样）
    private bool _pdhInit;
    private IntPtr _query = IntPtr.Zero;
    private IntPtr _cAdapterDed = IntPtr.Zero;
    private IntPtr _cAdapterShared = IntPtr.Zero;
    private IntPtr _cProcDed = IntPtr.Zero;
    private IntPtr _cPageFile = IntPtr.Zero;
    private string _pdhError;

    // DXGI：只枚举一次；失败 5 分钟后才允许重试
    private bool _dxgiTried;
    private DateTime _dxgiAt = DateTime.MinValue;
    private List<DxgiAdapterInfo> _dxgi;
    private string _dxgiError;

    private GpuProbe() { }

    public GpuSample Sample(List<ProcEntry> procs)
    {
        GpuSample sample = new GpuSample();
        try
        {
            lock (_gate) SampleCore(procs, sample);
        }
        catch (Exception ex)
        {
            sample.Available = false;
            sample.Source = "不可用：" + ex.Message;
        }
        return sample;
    }

    private void SampleCore(List<ProcEntry> procs, GpuSample sample)
    {
        if (!OperatingSystem.IsWindows())
        {
            sample.Source = "不可用：仅支持 Windows";
            return;
        }

        InitPdh();
        List<DxgiAdapterInfo> dxgi = GetDxgi(out string dxgiError);

        bool adapterDedOk = false, adapterSharedOk = false, procDedOk = false, pageFileOk = false;
        List<(string name, double value)> adapterDed = new();
        List<(string name, double value)> adapterShared = new();
        List<(string name, double value)> procDed = new();
        List<(string name, double value)> pageFile = new();

        if (_query != IntPtr.Zero)
        {
            uint st = Native.PdhCollectQueryData(_query);
            // PDH_NO_DATA 只说明这一刻没有实例（比如没有 GPU 计数器），当空处理
            if (st == 0 || st == Native.PDH_NO_DATA)
            {
                if (_cAdapterDed != IntPtr.Zero)
                    adapterDedOk = ReadArray(_cAdapterDed, Native.PDH_FMT_LARGE | Native.PDH_FMT_NOCAP100, adapterDed);
                if (_cAdapterShared != IntPtr.Zero)
                    adapterSharedOk = ReadArray(_cAdapterShared, Native.PDH_FMT_LARGE | Native.PDH_FMT_NOCAP100, adapterShared);
                if (_cProcDed != IntPtr.Zero)
                    procDedOk = ReadArray(_cProcDed, Native.PDH_FMT_LARGE | Native.PDH_FMT_NOCAP100, procDed);
                if (_cPageFile != IntPtr.Zero)
                    pageFileOk = ReadArray(_cPageFile, Native.PDH_FMT_DOUBLE, pageFile);
            }
        }

        // 适配器用量按 LUID 前缀聚合：同一块卡的多个 phys_* 实例视为一块（链式显卡），用量相加
        Dictionary<string, double> dedByLuid = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, double> sharedByLuid = new(StringComparer.OrdinalIgnoreCase);
        if (adapterDedOk)
            foreach (var (name, value) in adapterDed)
            {
                if (!name.StartsWith("luid_", StringComparison.OrdinalIgnoreCase)) continue;
                string key = InstancePrefix(name);
                dedByLuid[key] = dedByLuid.TryGetValue(key, out double cur) ? cur + value : value;
            }
        if (adapterSharedOk)
            foreach (var (name, value) in adapterShared)
            {
                if (!name.StartsWith("luid_", StringComparison.OrdinalIgnoreCase)) continue;
                string key = InstancePrefix(name);
                sharedByLuid[key] = sharedByLuid.TryGetValue(key, out double cur) ? cur + value : value;
            }

        // 进程级显存：pid → 进程名（只认本轮采样里的进程），按 LUID 前缀汇总 AE 占用
        Dictionary<int, string> pidName = new();
        HashSet<int> aePids = new();
        if (procs != null)
        {
            foreach (ProcEntry p in procs)
            {
                if (p == null) continue;
                pidName[p.Pid] = p.Name;
                if (string.Equals(p.Name, "AfterFX", StringComparison.OrdinalIgnoreCase)) aePids.Add(p.Pid);
            }
        }

        Dictionary<string, double> aeByLuidBytes = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, double> procByNameBytes = new(StringComparer.OrdinalIgnoreCase);
        double aeBytes = 0;
        if (procDedOk)
        {
            foreach (var (name, value) in procDed)
            {
                int pid = ParsePid(name);
                if (pid < 0 || value <= 0) continue;

                if (aePids.Contains(pid))
                {
                    aeBytes += value;
                    string key = InstancePrefix(StripPid(name));
                    aeByLuidBytes[key] = aeByLuidBytes.TryGetValue(key, out double cur) ? cur + value : value;
                    continue;
                }

                if (pidName.TryGetValue(pid, out string pname) && !string.IsNullOrEmpty(pname))
                {
                    procByNameBytes[pname] = procByNameBytes.TryGetValue(pname, out double cur) ? cur + value : value;
                }
            }
        }

        sample.AeKnown = procDedOk && aePids.Count > 0;
        sample.AeDedicatedMB = sample.AeKnown ? aeBytes / 1048576.0 : 0;

        Dictionary<string, double> aeByLuidMB = new(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in aeByLuidBytes) aeByLuidMB[kv.Key] = kv.Value / 1048576.0;

        if (sample.AeKnown)
        {
            List<(string Name, double MB)> top = new();
            foreach (var kv in procByNameBytes)
                top.Add((kv.Key, kv.Value / 1048576.0));
            top.Sort((a, b) => b.MB.CompareTo(a.MB));
            for (int i = 0; i < top.Count && i < 3; i++) sample.TopConsumers.Add(top[i]);
        }

        // 合并 DXGI 容量与 PDH 用量
        HashSet<string> matched = new(StringComparer.OrdinalIgnoreCase);
        if (dxgi != null)
        {
            foreach (DxgiAdapterInfo info in dxgi)
            {
                string prefix = LuidPrefix(info.Luid);
                GpuAdapter a = new GpuAdapter
                {
                    Name = string.IsNullOrWhiteSpace(info.Name) ? prefix : info.Name,
                    VendorId = info.VendorId,
                    Instance = LuidInstance(info.Luid, 0),
                    LuidPrefix = prefix,
                    DedicatedBytes = info.DedicatedBytes,
                    SharedBytes = info.SharedBytes,
                    CapacityKnown = true
                };

                if (dedByLuid.TryGetValue(prefix, out double used))
                {
                    a.DedicatedUsed = (ulong)Math.Max(0, used);
                    a.UsageKnown = true;
                    matched.Add(prefix);
                }
                if (sharedByLuid.TryGetValue(prefix, out double sused))
                    a.SharedUsed = (ulong)Math.Max(0, sused);
                if (aeByLuidMB.TryGetValue(prefix, out double aemb))
                    a.AeUsedMB = aemb;

                // 驱动有时会把同一块卡以不同 LUID 枚举两次（其中一份没有 PDH 实例），
                // 没有用量的重复项直接跳过，避免界面上同一块卡出现两行
                if (!a.UsageKnown && sample.Adapters.Exists(x =>
                        x.CapacityKnown &&
                        string.Equals(x.Name, a.Name, StringComparison.OrdinalIgnoreCase) &&
                        x.DedicatedBytes == a.DedicatedBytes))
                    continue;

                sample.Adapters.Add(a);
            }
        }

        // DXGI 枚举不到的实例（虚拟显卡等）照样列出，但容量未知、不参与百分比判定
        foreach (var kv in dedByLuid)
        {
            if (matched.Contains(kv.Key)) continue;
            if (sample.Adapters.Exists(x => string.Equals(x.LuidPrefix, kv.Key, StringComparison.OrdinalIgnoreCase))) continue;
            // DXGI 能枚举时，没对上的实例通常是软件适配器（Microsoft Basic Render Driver 之类）：
            // 专用显存占用为 0 的就不再列出来干扰判断
            if (dxgi != null && kv.Value <= 0) continue;

            GpuAdapter a = new GpuAdapter
            {
                Name = kv.Key,
                Instance = kv.Key + "_phys_0",
                LuidPrefix = kv.Key,
                DedicatedUsed = (ulong)Math.Max(0, kv.Value),
                UsageKnown = true,
                CapacityKnown = false
            };
            if (sharedByLuid.TryGetValue(kv.Key, out double sused)) a.SharedUsed = (ulong)Math.Max(0, sused);
            if (aeByLuidMB.TryGetValue(kv.Key, out double aemb)) a.AeUsedMB = aemb;
            sample.Adapters.Add(a);
        }

        sample.Primary = PickPrimary(sample.Adapters, aeByLuidMB);

        // 页文件使用率：多个页文件时取最高值（保守），_Total 跳过不用
        if (pageFileOk)
        {
            double max = -1;
            foreach (var (name, value) in pageFile)
            {
                if (string.Equals(name, "_Total", StringComparison.OrdinalIgnoreCase)) continue;
                if (double.IsNaN(value) || double.IsInfinity(value)) continue;
                if (value > max) max = value;
            }
            if (max >= 0) sample.PageFileUsagePct = Math.Clamp(max, 0, 100);
        }

        bool dxgiOk = dxgi != null && sample.Adapters.Exists(a => a.CapacityKnown);
        bool usageOk = adapterDedOk || adapterSharedOk;
        bool hasPdhAdapter = dedByLuid.Count > 0;

        if (dxgiOk && usageOk && hasPdhAdapter)
        {
            sample.Available = true;
            sample.Source = "DXGI + 性能计数器";
        }
        else if (!dxgiOk && hasPdhAdapter)
        {
            sample.Available = true;
            sample.Source = "仅性能计数器";
        }
        else if (dxgiOk)
        {
            sample.Available = true;
            sample.Source = "仅 DXGI";
        }
        else
        {
            sample.Available = false;
            List<string> why = new();
            if (!string.IsNullOrEmpty(dxgiError)) why.Add("DXGI：" + dxgiError);
            if (!string.IsNullOrEmpty(_pdhError)) why.Add("PDH：" + _pdhError);
            if (why.Count == 0) why.Add("没有可用的显卡数据源");
            sample.Source = "不可用：" + string.Join("；", why);
        }
    }

    private void InitPdh()
    {
        if (_pdhInit) return;
        _pdhInit = true;
        try
        {
            uint st = Native.PdhOpenQueryW(null, IntPtr.Zero, out _query);
            if (st != 0 || _query == IntPtr.Zero)
            {
                _pdhError = "PdhOpenQuery 失败 0x" + st.ToString("X8");
                _query = IntPtr.Zero;
                return;
            }

            List<string> fails = new();
            if (!AddCounter(PathAdapterDedicated, out _cAdapterDed)) fails.Add("GPU Adapter Memory");
            AddCounter(PathAdapterShared, out _cAdapterShared);
            AddCounter(PathProcessDedicated, out _cProcDed);
            AddCounter(PathPagingFile, out _cPageFile);

            if (_cAdapterDed == IntPtr.Zero && _cAdapterShared == IntPtr.Zero &&
                _cProcDed == IntPtr.Zero && _cPageFile == IntPtr.Zero)
            {
                _pdhError = "系统没有可用的 GPU / 页文件计数器";
                Native.PdhCloseQuery(_query);
                _query = IntPtr.Zero;
                return;
            }
            if (fails.Count > 0) _pdhError = string.Join("、", fails) + " 计数器不可用";

            // 预热一次：PDH 的速率型计数器要两次采样才有值，结果丢弃
            Native.PdhCollectQueryData(_query);
        }
        catch (Exception ex)
        {
            _pdhError = "PDH 初始化异常：" + ex.Message;
            _query = IntPtr.Zero;
        }
    }

    private bool AddCounter(string path, out IntPtr counter)
    {
        counter = IntPtr.Zero;
        try
        {
            uint st = Native.PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out counter);
            if (st == 0 && counter != IntPtr.Zero) return true;
            counter = IntPtr.Zero;
            return false;
        }
        catch
        {
            counter = IntPtr.Zero;
            return false;
        }
    }

    private List<DxgiAdapterInfo> GetDxgi(out string error)
    {
        error = null;
        if (IntPtr.Size != 8)
        {
            error = "32 位进程跳过 DXGI（结构体对齐与原生不一致）";
            return null;
        }

        DateTime now = DateTime.UtcNow;
        if (_dxgiTried && (now - _dxgiAt).TotalSeconds < 300)
        {
            error = _dxgiError;
            return _dxgi;
        }

        _dxgiTried = true;
        _dxgiAt = now;
        _dxgi = Dxgi.Enumerate(out _dxgiError);
        error = _dxgiError;
        return _dxgi;
    }

    /// <summary>读一个通配计数器实例数组。任何失败都返回 false，不抛异常。</summary>
    private static bool ReadArray(IntPtr counter, uint format, List<(string name, double value)> values)
    {
        values.Clear();
        try
        {
            uint itemCount = 0, bufferSize = 0;
            uint st = Native.PdhGetFormattedCounterArrayW(counter, format, ref bufferSize, ref itemCount, IntPtr.Zero);
            if (st != Native.PDH_MORE_DATA && st != 0) return false;
            if (bufferSize == 0 || itemCount == 0) return true;

            IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                st = Native.PdhGetFormattedCounterArrayW(counter, format, ref bufferSize, ref itemCount, buffer);
                if (st != 0) return false;

                int itemSize = Marshal.SizeOf<Native.PDH_FMT_COUNTERVALUE_ITEM>();
                for (uint i = 0; i < itemCount; i++)
                {
                    Native.PDH_FMT_COUNTERVALUE_ITEM item =
                        Marshal.PtrToStructure<Native.PDH_FMT_COUNTERVALUE_ITEM>(buffer + (int)(i * itemSize));
                    if (item.FmtValue.CStatus != Native.PDH_CSTATUS_VALID_DATA &&
                        item.FmtValue.CStatus != Native.PDH_CSTATUS_NEW_DATA)
                        continue;

                    string name = item.szName == IntPtr.Zero ? "" : Marshal.PtrToStringUni(item.szName) ?? "";
                    double value = (format & Native.PDH_FMT_LARGE) != 0
                        ? item.FmtValue.largeValue
                        : item.FmtValue.doubleValue;
                    values.Add((name, value));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ── 纯函数：自检直接喂参数 ────────────────────────────────────

    /// <summary>LUID → PDH 实例名。高位在前、低位在后，各 8 位十六进制。</summary>
    public static string LuidInstance(long luid, int phys = 0)
    {
        uint low = (uint)(luid & 0xFFFFFFFFL);
        uint high = (uint)((luid >> 32) & 0xFFFFFFFFL);
        return $"luid_0x{high:X8}_0x{low:X8}_phys_{phys}";
    }

    public static string LuidPrefix(long luid)
    {
        uint low = (uint)(luid & 0xFFFFFFFFL);
        uint high = (uint)((luid >> 32) & 0xFFFFFFFFL);
        return $"luid_0x{high:X8}_0x{low:X8}";
    }

    /// <summary>"pid_1076_luid_…" → 1076；不是进程实例返回 -1。</summary>
    public static int ParsePid(string instance)
    {
        if (string.IsNullOrEmpty(instance)) return -1;
        if (!instance.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) return -1;
        int end = instance.IndexOf('_', 4);
        if (end < 0) end = instance.Length;
        if (end <= 4) return -1;
        return int.TryParse(instance.AsSpan(4, end - 4), out int pid) && pid > 0 ? pid : -1;
    }

    /// <summary>去掉末尾的 _phys_N，得到同一块卡共用的 LUID 前缀。</summary>
    public static string InstancePrefix(string instance)
    {
        if (string.IsNullOrEmpty(instance)) return "";
        int at = instance.IndexOf("_phys_", StringComparison.OrdinalIgnoreCase);
        return at > 0 ? instance[..at] : instance;
    }

    private static string StripPid(string instance)
    {
        if (string.IsNullOrEmpty(instance)) return "";
        if (!instance.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) return instance;
        int end = instance.IndexOf('_', 4);
        return end > 0 && end + 1 < instance.Length ? instance[(end + 1)..] : instance;
    }

    /// <summary>
    /// 选主适配器：AE 有显存占用的那块 → 否则专用显存已用最多的那块 →
    /// 否则第一块专用显存 ≥ 1 GB 的 → 都没有则 null。
    /// </summary>
    public static GpuAdapter PickPrimary(List<GpuAdapter> adapters, Dictionary<string, double> aeByLuid)
    {
        if (adapters == null || adapters.Count == 0) return null;

        if (aeByLuid != null)
        {
            GpuAdapter best = null;
            double bestMb = 0;
            foreach (GpuAdapter a in adapters)
            {
                if (a == null || string.IsNullOrEmpty(a.LuidPrefix)) continue;
                if (!aeByLuid.TryGetValue(a.LuidPrefix, out double mb) || mb <= 0) continue;
                if (best == null || mb > bestMb) { best = a; bestMb = mb; }
            }
            if (best != null) return best;
        }

        GpuAdapter used = null;
        foreach (GpuAdapter a in adapters)
        {
            // 核显 / 容量未知的卡不参与"已用最多"的竞争，否则 128 MB 核显会压过没读到用量的独显
            if (a == null || !a.Evaluable) continue;
            if (used == null || a.DedicatedUsed > used.DedicatedUsed) used = a;
        }
        if (used != null && used.DedicatedUsed > 0) return used;

        foreach (GpuAdapter a in adapters)
            if (a != null && a.DedicatedBytes >= MinVramBytes) return a;

        return null;
    }
}
