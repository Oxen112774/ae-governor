using System.Diagnostics;
using System.Text;
using System.Text.Json;
using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// 提交内存水位分档。
/// 不是「到 95% 才抢救」，而是逐层让非关键路径慢下来：
/// 正常 → 预警 → 轻制动 → 强制让路。
/// </summary>
public enum ThrottleTier
{
    Normal = 0,
    Warning = 1,
    Light = 2,
    Heavy = 3
}

/// <summary>分档联动的可调参数。全部落在 memctl.json 里，高级设置可改。</summary>
public sealed class ThrottleSettings
{
    /// <summary>是否启用分档联动。关掉后只保留用户手动设的限额与 EcoQoS。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>轻制动线（提交内存百分比）。到这条线开始给后台降权、限额、降 I/O。</summary>
    public double LightPercent { get; set; } = 80;

    /// <summary>强制让路线。到这条线额外压后台 CPU 优先级并收紧工作集上限。</summary>
    public double HeavyPercent { get; set; } = 90;

    /// <summary>降档回差。必须比对应升档线低这么多才考虑降档，防止临界点反复抖动。</summary>
    public double ExitMarginPercent { get; set; } = 6;

    /// <summary>降档保持时间（秒）。水位回落还要稳住这么久才真正恢复，避免锯齿。</summary>
    public int HoldSeconds { get; set; } = 30;

    /// <summary>轻制动时给后台的工作集上限（MB）。</summary>
    public int LightCapMB { get; set; } = 512;

    /// <summary>强制让路时给后台的工作集上限（MB）。</summary>
    public int HeavyCapMB { get; set; } = 256;

    /// <summary>是否启用线程级磁盘 I/O 优先级调度（轻制动起生效）。</summary>
    public bool IoPriorityEnabled { get; set; } = true;
}

/// <summary>对单个进程在某一档位下应该施加什么。纯值对象，便于自检断言。</summary>
public sealed class ThrottlePlan
{
    public bool EcoQos;
    public int CapMB;
    public bool CpuIdle;
    public bool IoVeryLow;
    public string Reason = "";

    public bool Any => EcoQos || CapMB > 0 || CpuIdle || IoVeryLow;
}

/// <summary>
/// 分档联动的纯决策部分。
///
/// 这一段不读系统状态、不调 Win32、不写文件，所以自检可以直接断言
/// 「升档是否及时、降档是否迟钝、保护名单是否真的豁免」。
/// 执行部分在 <see cref="ThrottleExecutor"/>。
/// </summary>
public static class ThrottlePolicy
{
    private const uint IDLE_PRIORITY_CLASS = 0x00000040;

    public static string Describe(ThrottleTier t) => t switch
    {
        ThrottleTier.Normal => "正常",
        ThrottleTier.Warning => "预警",
        ThrottleTier.Light => "轻制动 · 后台让路",
        ThrottleTier.Heavy => "强制让路 · 后台慢行",
        _ => "未知"
    };

    /// <summary>某档位的升档线。Normal / Warning 没有自动升档线。</summary>
    public static double EnterPercent(ThrottleTier t, ThrottleSettings s) => t switch
    {
        ThrottleTier.Light => s.LightPercent,
        ThrottleTier.Heavy => s.HeavyPercent,
        _ => 0
    };

    /// <summary>
    /// 带滞回的档位转移。
    ///
    /// 升档要快：水位冲上去就立刻施加下一档制动，不耽误。
    /// 降档要慢：必须低于「当前档升档线 - 回差」并且稳住 HoldSeconds 才退一档。
    /// 这两条不对称是故意的——宁可多让后台慢一会儿，也不要在临界点来回抖动，
    /// 抖动本身会制造 I/O 尖峰，比一直慢更糟。
    /// </summary>
    public static ThrottleTier DecideTier(double commitPct, ThrottleSettings s,
        ThrottleTier current, double secondsInTier)
    {
        if (s == null || !s.Enabled) return ThrottleTier.Normal;

        // 升档：从高往低找第一个已经越过的线，一步到位
        if (commitPct >= s.HeavyPercent) return ThrottleTier.Heavy;
        if (commitPct >= s.LightPercent) return ThrottleTier.Light;
        if (commitPct >= s.LightPercent - s.ExitMarginPercent) return ThrottleTier.Warning;

        // 降档：一次只退一档，且必须满足回差 + 保持时间
        if (current == ThrottleTier.Normal) return ThrottleTier.Normal;

        double exitLine = EnterPercent(current, s) - s.ExitMarginPercent;
        if (current == ThrottleTier.Warning)
            exitLine = s.LightPercent - s.ExitMarginPercent * 2;

        if (commitPct < exitLine && secondsInTier >= Math.Max(1, s.HoldSeconds))
            return current - 1;

        return current;
    }

    /// <summary>
    /// 某个进程在某档位下的调度计划。
    ///
    /// 硬规则：AE（编辑器）、受保护进程、前台窗口正在用的程序，一律返回空计划。
    /// 这条规则不随档位变化——再缺内存也不碰它们，这是项目的底线。
    /// </summary>
    public static ThrottlePlan Plan(ThrottleTier tier, Config cfg, ProcEntry p,
        double commitPct, double availPhysMB)
    {
        ThrottlePlan none = new ThrottlePlan();
        if (cfg == null || p == null || cfg.Throttle == null) return none;
        ThrottleSettings s = cfg.Throttle;
        if (!s.Enabled || tier <= ThrottleTier.Warning) return none;
        if (p.IsEditor || p.IsProtected || p.IsForeground) return none;
        if (p.Pid <= 4) return none;
        if (p.WorkingSetMB < cfg.MinTrimMB) return none;
        if (p.IdleSeconds < cfg.IdleSeconds) return none;

        int cap = tier == ThrottleTier.Heavy ? s.HeavyCapMB : s.LightCapMB;
        // 用户手动设的上限比档位更严时，以更严的那个为准，不替用户放宽
        if (cfg.BackgroundWorkingSetCapMB > 0)
            cap = Math.Min(cap, cfg.BackgroundWorkingSetCapMB);

        return new ThrottlePlan
        {
            EcoQos = true,
            CapMB = cap,
            CpuIdle = tier == ThrottleTier.Heavy,
            IoVeryLow = s.IoPriorityEnabled,
            Reason = $"提交内存 {commitPct:F0}%，{Describe(tier)}：" +
                     (tier == ThrottleTier.Heavy
                         ? "闲置后台压到最低 CPU 优先级并收紧到 " + cap + " MB"
                         : "闲置后台切效率模式并限到 " + cap + " MB")
        };
    }

    /// <summary>重档 CPU 优先级值，供执行器与自检共用。</summary>
    public static uint CpuIdleClass => IDLE_PRIORITY_CLASS;
}

/// <summary>
/// 分档联动的执行器。
///
/// 只负责三件事：
///   1. 维护当前档位与滞回计时；
///   2. 算出本轮「有效」的工作集上限与 EcoQoS 开关，交给 Executor 既有逻辑执行；
///   3. 重档时把闲置后台 CPU 优先级压到 Idle，回落时按进程实例还原原值。
///
/// 不冻结、不杀进程。项目一直坚持这条底线：让程序变慢可以，让程序消失不行。
/// </summary>
public sealed class ThrottleExecutor
{
    private sealed class CpuEntry
    {
        public int Pid;
        public string Name = "";
        public DateTime? StartUtc;
        public uint OriginalClass;
    }

    private ThrottleTier _tier = ThrottleTier.Normal;
    private DateTime _tierSince = DateTime.UtcNow;
    private readonly Dictionary<int, CpuEntry> _cpuIdle = new();

    public ThrottleTier Current => _tier;

    /// <summary>本轮应该生效的限额与 EcoQoS。档位回落时自动变回用户自己的配置。</summary>
    public (int CapMB, bool EcoQos) Effective(Config cfg, double commitPct)
    {
        if (cfg == null || cfg.Throttle == null || !cfg.Throttle.Enabled)
            return (cfg?.BackgroundWorkingSetCapMB ?? 0, cfg?.UseEcoQos ?? false);

        if (_tier == ThrottleTier.Light)
            return (Math.Min(cfg.Throttle.LightCapMB,
                cfg.BackgroundWorkingSetCapMB > 0 ? cfg.BackgroundWorkingSetCapMB : int.MaxValue), true);

        if (_tier == ThrottleTier.Heavy)
            return (Math.Min(cfg.Throttle.HeavyCapMB,
                cfg.BackgroundWorkingSetCapMB > 0 ? cfg.BackgroundWorkingSetCapMB : int.MaxValue), true);

        return (cfg.BackgroundWorkingSetCapMB, cfg.UseEcoQos);
    }

    /// <summary>
    /// 推进一帧，返回档位是否变化（变化时 Executor 需要刷新已有记账以重下发新上限）。
    /// </summary>
    public bool Advance(Sample s, Config cfg, ActionResult r, bool force = false)
    {
        double pct = s?.System?.CommitPct ?? 0;
        double sec = (DateTime.UtcNow - _tierSince).TotalSeconds;
        ThrottleTier next = ThrottlePolicy.DecideTier(pct, cfg?.Throttle, _tier, sec);

        bool changed = next != _tier;
        if (changed)
        {
            _tier = next;
            _tierSince = DateTime.UtcNow;
            SaveTier(cfg);
            r?.Actions.Add(new ActionRecord
            {
                Kind = ActionKind.Throttle,
                Target = "提交内存",
                Reason = $"档位 {ThrottlePolicy.Describe(next)}（水位 {pct:F0}%）"
            });
            if (next < ThrottleTier.Heavy) RestoreCpuIdle(r);
        }

        if (next == ThrottleTier.Heavy && OperatingSystem.IsWindows())
        {
            ApplyHeavyCpuIdle(s, cfg, r, force);
            SaveCpuState(cfg);
        }
        return changed;
    }

    private static DateTime? StartUtcOf(int pid)
    {
        try { using Process p = Process.GetProcessById(pid); return p.StartTime.ToUniversalTime(); }
        catch { return null; }
    }

    private void ApplyHeavyCpuIdle(Sample s, Config cfg, ActionResult r, bool force)
    {
        if (!force && (DateTime.UtcNow - _lastCpu).TotalSeconds < 30) return;
        _lastCpu = DateTime.UtcNow;

        HashSet<int> live = new();
        foreach (ProcEntry p in s.Procs) if (p != null && p.Pid > 0) live.Add(p.Pid);

        List<int> dead = _cpuIdle.Keys.Where(pid => !live.Contains(pid) || StartUtcOf(pid) == null).ToList();
        foreach (int pid in dead) _cpuIdle.Remove(pid);

        foreach (ProcEntry p in s.Procs)
        {
            if (p == null || p.Pid <= 4) continue;
            if (p.IsEditor || p.IsProtected || p.IsForeground) continue;
            if (p.WorkingSetMB < cfg.MinTrimMB || p.IdleSeconds < cfg.IdleSeconds) continue;
            if (_cpuIdle.ContainsKey(p.Pid)) continue;

            uint old = Native.GetPriority(p.Pid);
            if (old == 0 || old == ThrottlePolicy.CpuIdleClass) continue;

            if (!Native.SetPriority(p.Pid, ThrottlePolicy.CpuIdleClass, out _)) continue;
            _cpuIdle[p.Pid] = new CpuEntry
            {
                Pid = p.Pid,
                Name = p.Name,
                StartUtc = StartUtcOf(p.Pid),
                OriginalClass = old
            };
            r?.Actions.Add(new ActionRecord
            {
                Kind = ActionKind.Throttle,
                Target = p.Name,
                Pid = p.Pid,
                MB = p.WorkingSetMB,
                Reason = "强制让路：闲置后台 CPU 优先级压到 Idle，水位回落自动还原"
            });
        }
    }

    private DateTime _lastCpu = DateTime.MinValue;
    private string _statePath;

    private static string StatePath(Config cfg) =>
        Path.Combine(cfg.ToolDir, "throttle-originals.json");

    private static string TierPath(Config cfg) =>
        Path.Combine(cfg.ToolDir, "throttle-tier.json");

    private void SaveTier(Config cfg)
    {
        if (cfg == null) return;
        try
        {
            Directory.CreateDirectory(cfg.ToolDir);
            AtomicFiles.WriteAllText(TierPath(cfg),
                JsonSerializer.Serialize(new { Tier = _tier.ToString(), At = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") }));
        }
        catch { }
    }

    /// <summary>读取常驻进程上次写入的档位，供命令行只读展示。</summary>
    public static string ReadLastTier(Config cfg)
    {
        if (cfg == null) return "未知";
        try
        {
            string path = TierPath(cfg);
            if (!File.Exists(path)) return "尚未运行";
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            string tier = doc.RootElement.GetProperty("Tier").GetString();
            string at = doc.RootElement.TryGetProperty("At", out JsonElement ae) ? ae.GetString() : "";
            return $"{tier}（{at}）";
        }
        catch { return "未知"; }
    }

    private void SaveCpuState(Config cfg)
    {
        if (cfg == null) return;
        _statePath = StatePath(cfg);
        try
        {
            Directory.CreateDirectory(cfg.ToolDir);
            var list = _cpuIdle.Values.Select(e => new
            {
                Pid = e.Pid,
                Name = e.Name,
                StartUtc = e.StartUtc,
                OriginalClass = e.OriginalClass
            }).ToList();
            AtomicFiles.WriteAllText(_statePath,
                JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = false }));
        }
        catch { }
    }

    /// <summary>只还原我们压过的进程，且进程实例必须对得上。</summary>
    private void RestoreCpuIdle(ActionResult r)
    {
        foreach (KeyValuePair<int, CpuEntry> kv in _cpuIdle)
        {
            if (StartUtcOf(kv.Key) != kv.Value.StartUtc) continue;
            if (Native.SetPriority(kv.Key, kv.Value.OriginalClass, out _))
            {
                r?.Actions.Add(new ActionRecord
                {
                    Kind = ActionKind.Throttle,
                    Target = kv.Value.Name,
                    Pid = kv.Key,
                    Reason = "水位回落，CPU 优先级恢复原值"
                });
            }
        }
        _cpuIdle.Clear();
        if (!string.IsNullOrEmpty(_statePath))
        {
            try { if (File.Exists(_statePath)) File.Delete(_statePath); } catch { }
        }
    }

    /// <summary>
    /// 跨进程还原重档压过的 CPU 优先级（供 `memctl undo --priority` 使用）。
    /// 和 I/O 优先级一样：只还原进程实例仍匹配的条目。
    /// </summary>
    public static int RestoreFromDisk(Config cfg)
    {
        if (cfg == null) return 0;
        string path = StatePath(cfg);
        if (!File.Exists(path)) return 0;

        int done = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return 0;
            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                int pid = el.GetProperty("Pid").GetInt32();
                string name = el.TryGetProperty("Name", out JsonElement ne) ? ne.GetString() : "";
                DateTime? start = el.TryGetProperty("StartUtc", out JsonElement se) &&
                    DateTime.TryParse(se.GetString(), out DateTime dt) ? dt : null;
                uint original = el.TryGetProperty("OriginalClass", out JsonElement oe) ? oe.GetUInt32() : 0;

                if (original == 0 || StartUtcOf(pid) != start) continue;
                if (!string.IsNullOrEmpty(name))
                {
                    try
                    {
                        using Process p = Process.GetProcessById(pid);
                        if (!string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    catch { continue; }
                }
                if (Native.SetPriority(pid, original, out _)) done++;
            }
            File.Delete(path);
        }
        catch { }
        return done;
    }

    /// <summary>全部撤销，供 `memctl undo --priority` 与退出清理使用。</summary>
    public void UndoAll(ActionResult r)
    {
        RestoreCpuIdle(r);
        _tier = ThrottleTier.Normal;
        _tierSince = DateTime.UtcNow;
        _lastCpu = DateTime.MinValue;
    }
}
