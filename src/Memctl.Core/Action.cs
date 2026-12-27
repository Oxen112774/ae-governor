using System.Diagnostics;
using memctl.Probe;

namespace memctl.Core;

public enum ActionKind
{
    Trim,
    MemoryPriority,
    CpuPriority,
    Notice,
    Preflight
}

/// <summary>每次干预都必须能回答"动了谁、动了多少、为什么"。没有理由的动作不允许执行。</summary>
public sealed class ActionRecord
{
    public ActionKind Kind;
    public string Target;
    public int Pid;
    public double MB;
    public string Reason;
    public bool Ok = true;
    /// <summary>预检中的阻断项：不解决就不建议开渲。</summary>
    public bool Blocking;

    public string Tag => Kind switch
    {
        ActionKind.Trim => "回收",
        ActionKind.MemoryPriority => "优先级",
        ActionKind.CpuPriority => "CPU",
        ActionKind.Preflight => "预检",
        _ => "提示"
    };
}

public sealed class ActionResult
{
    public readonly List<ActionRecord> Actions = new();
    public double TrimmedMB;
    public int TrimmedCount;
    public bool Any => Actions.Count > 0;
}

/// <summary>
/// 执行器。只做幂等、可撤销的事：调内存优先级、调 CPU 优先级、回收闲置工作集。
/// 绝不杀进程、绝不挂起进程——那属于"太恶"的一侧。
/// </summary>
public sealed class Executor
{
    private DateTime _lastTrim = DateTime.MinValue;
    private DateTime _lastPriority = DateTime.MinValue;

    /// <summary>
    /// 已经施加过的优先级，用来避免每轮都重复下发、把日志和界面刷满。
    ///
    /// 键必须是"进程实例"而不是"PID"：Windows 会回收并复用 PID，
    /// 只按 PID 记账的话，新进程会继承前任的记录而被判定为"已设置过"，
    /// 于是它的内存优先级从来没被真正改过。
    /// 这里记下进程名与启动时间，两者合起来才能唯一认出一个进程实例。
    /// </summary>
    private readonly Dictionary<int, AppliedRecord> _applied = new();

    private sealed class AppliedRecord
    {
        public uint Mem;
        public uint Cpu;
        public string Name;
        /// <summary>进程启动时刻（UTC）。读不到时为 null，此时退化为只比进程名。</summary>
        public DateTime? StartUtc;
    }

    public void ResetCooldowns()
    {
        _lastTrim = DateTime.MinValue;
        _lastPriority = DateTime.MinValue;
    }

    public ActionResult Run(Sample s, Phase phase, PhasePolicy policy, Config cfg, bool force = false)
    {
        ActionResult r = new ActionResult();

        SweepPriorities(s, policy, cfg, r, force);

        if (policy.TrimBackground)
            TrimIdle(s, policy, cfg, r, force);

        return r;
    }

    /// <summary>
    /// 判断"现在这个 PID 上的进程"是不是当初施加优先级时的那个进程实例。
    ///
    /// 先比进程名：名字不同肯定不是同一个进程，代价为零。
    /// 名字相同再比启动时间——同名程序重启后 PID 可能被复用，
    /// 这时启动时间对不上，就说明这是个新实例，之前的记录对它无效。
    /// </summary>
    private bool IsSameInstance(int pid, string name, DateTime? startUtc)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            if (!string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)) return false;
            if (!startUtc.HasValue) return true;   // 启动时间读不到时只能认到名字这一层

            try
            {
                DateTime now = p.StartTime.ToUniversalTime();
                // 相差 2 秒以内视为同一次启动：不同源的时间戳精度不同，
                // 差一个零头不该当成两个进程。
                return Math.Abs((now - startUtc.Value).TotalSeconds) < 2;
            }
            catch { return true; }
        }
        catch { return false; }
    }

    /// <summary>启动时刻。读不到就返回 null（部分进程受保护，StartTime 会抛）。</summary>
    private static DateTime? StartUtcOf(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return p.StartTime.ToUniversalTime();
        }
        catch { return null; }
    }

    /// <summary>
    /// 清掉本轮采样里已经不存在的进程记录。
    /// 不清的话字典会随着系统里进程的生灭无限增长（托盘常驻几个月就是几万个条目）。
    /// </summary>
    private void PruneApplied(List<ProcEntry> alive)
    {
        if (_applied.Count == 0) return;
        HashSet<int> live = new HashSet<int>();
        foreach (ProcEntry p in alive)
            if (p != null && p.Pid > 0) live.Add(p.Pid);

        List<int> dead = new List<int>();
        foreach (int pid in _applied.Keys)
            if (!live.Contains(pid)) dead.Add(pid);
        foreach (int pid in dead) _applied.Remove(pid);
    }

    private void SweepPriorities(Sample s, PhasePolicy policy, Config cfg, ActionResult r, bool force)
    {
        if (!force && (DateTime.UtcNow - _lastPriority).TotalSeconds < 10) return;
        _lastPriority = DateTime.UtcNow;

        PruneApplied(s.Procs);

        foreach (ProcEntry p in s.Procs)
        {
            if (p.Pid <= 4) continue;

            if (p.IsEditor)
            {
                if (_applied.TryGetValue(p.Pid, out var cur) &&
                    cur.Mem == policy.EditorMemoryPriority && cur.Cpu == policy.EditorCpuPriority &&
                    IsSameInstance(p.Pid, p.Name, cur.StartUtc))
                    continue;

                bool mem = Native.SetMemoryPriority(p.Pid, policy.EditorMemoryPriority, out _);
                bool cpu = Native.SetPriority(p.Pid, policy.EditorCpuPriority, out _);
                if (mem || cpu)
                {
                    _applied[p.Pid] = new AppliedRecord
                    {
                        Mem = policy.EditorMemoryPriority,
                        Cpu = policy.EditorCpuPriority,
                        Name = p.Name,
                        StartUtc = StartUtcOf(p.Pid)
                    };
                    r.Actions.Add(new ActionRecord
                    {
                        Kind = ActionKind.MemoryPriority,
                        Target = p.Name,
                        Pid = p.Pid,
                        Reason = "剪辑软件保住在内存里的位置：" + policy.Rationale
                    });
                }
                continue;
            }

            if (p.IsProtected || p.IsForeground) continue;
            if (p.WorkingSetMB < 100) continue;
            if (p.IdleSeconds < cfg.IdleSeconds) continue;

            if (_applied.TryGetValue(p.Pid, out var done) &&
                done.Mem == policy.BackgroundMemoryPriority &&
                IsSameInstance(p.Pid, p.Name, done.StartUtc))
                continue;

            if (Native.SetMemoryPriority(p.Pid, policy.BackgroundMemoryPriority, out _))
            {
                _applied[p.Pid] = new AppliedRecord
                {
                    Mem = policy.BackgroundMemoryPriority,
                    Cpu = 0,
                    Name = p.Name,
                    StartUtc = StartUtcOf(p.Pid)
                };
                r.Actions.Add(new ActionRecord
                {
                    Kind = ActionKind.MemoryPriority,
                    Target = p.Name,
                    Pid = p.Pid,
                    MB = p.WorkingSetMB,
                    Reason = "空闲且占得多，内存紧张时优先淘汰它"
                });
            }
        }
    }

    private void TrimIdle(Sample s, PhasePolicy policy, Config cfg, ActionResult r, bool force)
    {
        if (!force && (DateTime.UtcNow - _lastTrim).TotalSeconds < cfg.CooldownSeconds) return;

        List<ProcEntry> picked = new List<ProcEntry>();
        foreach (ProcEntry p in s.Procs)
        {
            if (p.Pid <= 4 || p.IsProtected || p.IsForeground) continue;
            if (p.WorkingSetMB < cfg.MinTrimMB) continue;

            if (p.IsEditor)
            {
                if (!policy.AllowTrimEditor) continue;
                // 剪辑软件门槛更高：渲染时 CPU 不停，本来不会命中，这里再兜一层
                if (p.IdleSeconds < Math.Max(60, cfg.IdleSeconds * 3)) continue;
            }
            if (p.IdleSeconds < cfg.IdleSeconds) continue;

            picked.Add(p);
        }

        if (picked.Count == 0) return;
        picked.Sort((a, b) => b.WorkingSet.CompareTo(a.WorkingSet));

        int budget = Math.Max(1, policy.TrimBudget);
        _lastTrim = DateTime.UtcNow;

        foreach (ProcEntry p in picked)
        {
            if (budget-- <= 0) break;
            if (!Native.TrimWorkingSet(p.Pid, out _)) continue;
            r.Actions.Add(new ActionRecord
            {
                Kind = ActionKind.Trim,
                Target = p.Name,
                Pid = p.Pid,
                MB = p.WorkingSetMB,
                Reason = "CPU 已静止 " + (int)p.IdleSeconds + " 秒，回收它的物理页给 AE 用"
            });
            r.TrimmedMB += p.WorkingSetMB;
            r.TrimmedCount++;
        }
    }

    /// <summary>手动一次性回收，忽略阈值与冷却。供 trim 命令使用。</summary>
    public ActionResult TrimAll(Sample s, Config cfg, bool includeEditor)
    {
        ActionResult r = new ActionResult();
        List<ProcEntry> list = s.Procs.FindAll(p =>
            p.Pid > 4 && !p.IsProtected && !p.IsForeground && p.WorkingSetMB >= 20 &&
            (includeEditor || !p.IsEditor));
        list.Sort((a, b) => b.WorkingSet.CompareTo(a.WorkingSet));

        foreach (ProcEntry p in list)
        {
            if (!Native.TrimWorkingSet(p.Pid, out _)) continue;
            r.Actions.Add(new ActionRecord
            {
                Kind = ActionKind.Trim,
                Target = p.Name,
                Pid = p.Pid,
                MB = p.WorkingSetMB,
                Reason = "手动回收"
            });
            r.TrimmedMB += p.WorkingSetMB;
            r.TrimmedCount++;
        }
        return r;
    }
}
