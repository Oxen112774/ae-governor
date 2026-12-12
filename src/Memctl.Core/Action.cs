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

    /// <summary>记录已经施加过的优先级，避免每轮都重复下发、把日志和界面刷满。</summary>
    private readonly Dictionary<int, (uint mem, uint cpu)> _applied = new();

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

    private void SweepPriorities(Sample s, PhasePolicy policy, Config cfg, ActionResult r, bool force)
    {
        if (!force && (DateTime.UtcNow - _lastPriority).TotalSeconds < 10) return;
        _lastPriority = DateTime.UtcNow;

        foreach (ProcEntry p in s.Procs)
        {
            if (p.Pid <= 4) continue;

            if (p.IsEditor)
            {
                if (_applied.TryGetValue(p.Pid, out var cur) &&
                    cur.mem == policy.EditorMemoryPriority && cur.cpu == policy.EditorCpuPriority)
                    continue;

                bool mem = Native.SetMemoryPriority(p.Pid, policy.EditorMemoryPriority, out _);
                bool cpu = Native.SetPriority(p.Pid, policy.EditorCpuPriority, out _);
                if (mem || cpu)
                {
                    _applied[p.Pid] = (policy.EditorMemoryPriority, policy.EditorCpuPriority);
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
                done.mem == policy.BackgroundMemoryPriority)
                continue;

            if (Native.SetMemoryPriority(p.Pid, policy.BackgroundMemoryPriority, out _))
            {
                _applied[p.Pid] = (policy.BackgroundMemoryPriority, 0);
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
