using System.Diagnostics;
using System.Text;
using System.Text.Json;
using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// 磁盘 I/O 优先级调度器。
///
/// 为什么需要它：
/// 4K 素材卡死有一大半不是内存真没了，而是磁盘队列堵了——AE 在等缓存写盘、
/// 等素材解码，同时后台索引、预读取、杀软扫描也在抢同一条通道。
/// CPU 优先级和内存优先级都管不到磁盘排队，这一块以前是空的。
///
/// 设计原则（和项目其余部分一致）：
///   1. AE 只提不降。AE 线程低于 Normal 时抬回 Normal；不强提 High，
///      因为高 I/O 优先级受特权限制，普通权限下会失败，强求只会刷错误。
///   2. 只动「非保护、非前台、非编辑器、闲置够久、占得够多」的后台进程。
///   3. 改之前逐线程读原值并记账；撤销时按「进程实例」校验后再还原，
///      绝不把用户自己设成 VeryLow 的程序自作主张改回 Normal。
///   4. 记账落盘到工作根，这样命令行 `memctl undo --priority` 也能还原
///      守护进程改过的线程，而不是只有当前进程记得。
/// </summary>
public sealed class IoPriorityScheduler
{
    private sealed class Entry
    {
        public int Pid;
        public string Name = "";
        public DateTime? StartUtc;
        /// <summary>线程 ID → 改之前的 I/O 优先级。</summary>
        public Dictionary<int, int> Originals = new();
    }

    private readonly Dictionary<int, Entry> _applied = new();
    private DateTime _lastScan = DateTime.MinValue;
    private string _statePath;

    /// <summary>扫描间隔。线程会不断生灭，但不能每轮都全系统枚举，代价太大。</summary>
    private const int ScanIntervalSeconds = 30;

    /// <summary>
    /// 每轮调度。返回本轮产生的动作记录（只有真正改到线程时才记）。
    /// </summary>
    public void Run(Sample s, Config cfg, ActionResult r, bool force = false)
    {
        if (cfg == null || s == null) return;

        // 开关关了，或者水位回落到正常档，就把自己加过的降权还回去
        if (!cfg.Throttle.IoPriorityEnabled || IsHighPressure(s, cfg) == false)
        {
            UndoAll(r);
            return;
        }

        if (!force && (DateTime.UtcNow - _lastScan).TotalSeconds < ScanIntervalSeconds) return;
        _lastScan = DateTime.UtcNow;

        PruneDead(s.Procs);

        foreach (ProcEntry p in s.Procs)
        {
            if (p == null || p.Pid <= 4) continue;

            if (p.IsEditor)
            {
                // AE 只保不降：低于 Normal 的抬回 Normal，本来就 Normal 以上的不动它
                if (NativeIo.ApplyToProcess(p.Pid, NativeIo.IoNormal,
                        out Dictionary<int, int> orig, out int changed, out _))
                {
                    // 抬高 AE 属于保护，不计入「干预」列表，但要记原值以便撤销
                    Record(p, orig);
                }
                continue;
            }

            // 只对闲置、占得多的后台进程让出磁盘带宽
            if (p.IsProtected || p.IsForeground) continue;
            if (p.WorkingSetMB < cfg.MinTrimMB) continue;
            if (p.IdleSeconds < cfg.IdleSeconds) continue;

            // 已经在 VeryLow 或更低就不用重复下发
            if (_applied.TryGetValue(p.Pid, out Entry cur) &&
                SameInstance(p, cur) && cur.Originals.Count > 0)
                continue;

            if (!NativeIo.ApplyToProcess(p.Pid, NativeIo.IoVeryLow,
                    out Dictionary<int, int> originals, out int n, out string err))
                continue;

            Record(p, originals);
            r.Actions.Add(new ActionRecord
            {
                Kind = ActionKind.IoPriority,
                Target = p.Name,
                Pid = p.Pid,
                MB = p.WorkingSetMB,
                Reason = $"闲置 {p.IdleSeconds:F0} 秒且占 {p.WorkingSetMB:F0} MB，磁盘排队让给 AE（{n} 个线程降到 VeryLow）"
            });
        }

        SaveState(cfg);
    }

    /// <summary>
    /// 是否处于「值得动 I/O 优先级」的压力状态。
    /// 按提交内存百分比判定，与分档联动的轻制动线对齐；
    /// 这样平时不打扰，只在内存吃紧、换页开始抢磁盘时才出手。
    /// </summary>
    private static bool IsHighPressure(Sample s, Config cfg)
    {
        Snapshot sys = s.System;
        if (sys == null || sys.CommitLimit <= 0) return false;
        return sys.CommitPct >= cfg.Throttle.LightPercent;
    }

    private static DateTime? StartUtcOf(int pid)
    {
        try { using Process p = Process.GetProcessById(pid); return p.StartTime.ToUniversalTime(); }
        catch { return null; }
    }

    private static bool SameInstance(ProcEntry p, Entry e) =>
        string.Equals(p.Name, e.Name, StringComparison.OrdinalIgnoreCase) &&
        e.StartUtc.HasValue && StartUtcOf(p.Pid) == e.StartUtc;

    private void Record(ProcEntry p, Dictionary<int, int> originals)
    {
        if (!_applied.TryGetValue(p.Pid, out Entry e))
        {
            e = new Entry { Pid = p.Pid, Name = p.Name, StartUtc = StartUtcOf(p.Pid) };
            _applied[p.Pid] = e;
        }
        foreach (KeyValuePair<int, int> kv in originals)
            e.Originals[kv.Key] = kv.Value;
    }

    /// <summary>清掉已经退出的进程；PID 复用后实例信息对不上，同样清掉，绝不误还原。</summary>
    private void PruneDead(List<ProcEntry> alive)
    {
        HashSet<int> live = new();
        foreach (ProcEntry p in alive) if (p != null && p.Pid > 0) live.Add(p.Pid);

        List<int> dead = new();
        foreach (KeyValuePair<int, Entry> kv in _applied)
        {
            if (!live.Contains(kv.Key) || StartUtcOf(kv.Key) != kv.Value.StartUtc)
                dead.Add(kv.Key);
        }
        foreach (int pid in dead) _applied.Remove(pid);
    }

    /// <summary>撤销本调度器施加过的全部 I/O 降权，按进程实例校验。</summary>
    public void UndoAll(ActionResult r)
    {
        foreach (KeyValuePair<int, Entry> kv in _applied)
        {
            Entry e = kv.Value;
            if (StartUtcOf(kv.Key) != e.StartUtc) continue;
            int done = NativeIo.Restore(e.Originals);
            if (done > 0)
            {
                r?.Actions.Add(new ActionRecord
                {
                    Kind = ActionKind.IoPriority,
                    Target = e.Name,
                    Pid = kv.Key,
                    Reason = $"水位回落，{done} 个线程的磁盘优先级恢复原值"
                });
            }
        }
        _applied.Clear();
        _lastScan = DateTime.MinValue;
        if (!string.IsNullOrEmpty(_statePath))
        {
            try { if (File.Exists(_statePath)) File.Delete(_statePath); } catch { }
        }
    }

    /// <summary>
    /// 从磁盘记账还原（供 `memctl undo --priority` 跨进程使用）。
    /// 只还原实例信息仍匹配的条目，返回还原的线程数。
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

                if (StartUtcOf(pid) != start) continue;
                if (!string.IsNullOrEmpty(name))
                {
                    try
                    {
                        using Process p = Process.GetProcessById(pid);
                        if (!string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    catch { continue; }
                }

                if (el.TryGetProperty("Originals", out JsonElement oe) && oe.ValueKind == JsonValueKind.Object)
                {
                    Dictionary<int, int> map = new();
                    foreach (JsonProperty kv in oe.EnumerateObject())
                        if (int.TryParse(kv.Name, out int tid) && NativeIo.IsValidHint(kv.Value.GetInt32()))
                            map[tid] = kv.Value.GetInt32();
                    done += NativeIo.Restore(map);
                }
            }
            File.Delete(path);
        }
        catch { }
        return done;
    }

    private static string StatePath(Config cfg) =>
        Path.Combine(cfg.ToolDir, "io-originals.json");

    private void SaveState(Config cfg)
    {
        if (cfg == null) return;
        _statePath = StatePath(cfg);
        try
        {
            Directory.CreateDirectory(cfg.ToolDir);
            var snapshot = _applied.Values.Where(e => e.Originals.Count > 0).Select(e => new
            {
                Pid = e.Pid,
                Name = e.Name,
                StartUtc = e.StartUtc,
                Originals = e.Originals
            }).ToList();
            string json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions
            {
                WriteIndented = false
            });
            AtomicFiles.WriteAllText(_statePath, json);
        }
        catch { }
    }
}
