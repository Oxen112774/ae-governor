using System.Diagnostics;
using memctl.Probe;

namespace memctl.Core;

public enum ActionKind
{
    Trim,
    MemoryPriority,
    CpuPriority,
    Notice,
    Preflight,
    /// <summary>给后台进程设了工作集上限。</summary>
    WorkingSetCap,
    /// <summary>把后台进程切到了效率模式。</summary>
    EcoQos,
    /// <summary>把闲置后台线程的磁盘 I/O 优先级降到 VeryLow。</summary>
    IoPriority,
    /// <summary>水位分档联动（档位切换或重档压后台 CPU）。</summary>
    Throttle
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
        ActionKind.WorkingSetCap => "限额",
        ActionKind.EcoQos => "效率",
        ActionKind.IoPriority => "磁盘",
        ActionKind.Throttle => "制动",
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
    /// <summary>上次设工作集上限的时刻。限额比优先级更"重"，冷却给得长些。</summary>
    private DateTime _lastCap = DateTime.MinValue;
    /// <summary>上次设效率模式的时刻。</summary>
    private DateTime _lastEco = DateTime.MinValue;
    /// <summary>水位分档状态机。</summary>
    private readonly ThrottleExecutor _throttle = new();
    /// <summary>线程级磁盘 I/O 优先级调度。</summary>
    private readonly IoPriorityScheduler _io = new();

    /// <summary>当前制动档位，供 status / throttle 命令查询。</summary>
    public ThrottleTier CurrentTier => _throttle.Current;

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
        /// <summary>已经设过的工作集上限（字节）。0 表示没设过。</summary>
        public long WsCap;
        /// <summary>是不是我们把它切到效率模式了。只有我们动过的才在撤销时动它。</summary>
        public bool EcoQos;
    }

    public void ResetCooldowns()
    {
        _lastTrim = DateTime.MinValue;
        _lastPriority = DateTime.MinValue;
        _lastCap = DateTime.MinValue;
        _lastEco = DateTime.MinValue;
    }

    public ActionResult Run(Sample s, Phase phase, PhasePolicy policy, Config cfg, bool force = false)
    {
        ActionResult r = new ActionResult();

        // 先推进水位分档：它决定本轮「有效」的工作集上限与 EcoQoS 开关。
        // 档位回落时有效值变回用户自己的配置，下面两处会负责把加过的限制解开。
        double pct = s?.System?.CommitPct ?? 0;
        _throttle.Advance(s, cfg, r, force);
        (int capMB, bool eco) = _throttle.Effective(cfg, pct);

        SweepPriorities(s, policy, cfg, r, force);

        if (policy.TrimBackground)
            TrimIdle(s, policy, cfg, r, force);

        // 限额和效率模式是"性能优化"的两条主线：
        // 限额让后台进程在系统缺内存时能温和地让出空间，
        // 效率模式让它们本来就少占算力。两者都是持续的、可撤销的。
        ApplyCaps(s, cfg, r, force, capMB);
        ApplyEcoQos(s, cfg, r, force, eco);

        // 磁盘 I/O 优先级只在轻制动及以上生效，水位回落自动还原原值
        _io.Run(s, cfg, r, force);

        return r;
    }

    /// <summary>
    /// 给后台进程设工作集上限。
    ///
    /// 与周期性清扫的分工：
    /// - 清扫是"现在就把它腾干净"，代价是它稍后要重读一遍磁盘；
    /// - 限额是"你最多只能占这么多"，平时不动，缺内存时才裁。
    ///
    /// 低配机上后者明显更划算——因为低配机的瓶颈往往就是磁盘 I/O，
    /// 而清扫制造的正是 I/O 尖峰。
    /// </summary>
    private void ApplyCaps(Sample s, Config cfg, ActionResult r, bool force, int capMB)
    {
        if (capMB <= 0)
        {
            // 档位回落或用户把限额关了：只解我们自己设过的上限，
            // 而且必须核对进程实例，防止 PID 复用误伤新进程。
            foreach (KeyValuePair<int, AppliedRecord> kv in _applied.ToList())
            {
                if (kv.Value.WsCap <= 0) continue;
                if (StartUtcOf(kv.Key) != kv.Value.StartUtc) continue;
                if (Native.ClearWorkingSetCap(kv.Key, out _))
                {
                    kv.Value.WsCap = 0;
                    r.Actions.Add(new ActionRecord
                    {
                        Kind = ActionKind.WorkingSetCap,
                        Target = kv.Value.Name,
                        Pid = kv.Key,
                        Reason = "水位回落，工作集上限已解除"
                    });
                }
            }
            return;
        }
        if (!force && (DateTime.UtcNow - _lastCap).TotalSeconds < 30) return;
        _lastCap = DateTime.UtcNow;

        double availMB = s.System != null ? s.System.AvailGB * 1024.0 : 0;

        foreach (ProcEntry p in s.Procs)
        {
            if (p.Pid <= 4) continue;

            PerfPolicy.Decision d = PerfPolicy.DecideForLimit(
                p.IsEditor, p.IsProtected, p.IsForeground,
                p.WorkingSetMB, p.IdleSeconds, p.PrivateMB, availMB,
                capMB, cfg.IdleSeconds, cfg.MinTrimMB);

            if (!d.Apply) continue;

            // 已经设过同样的上限就别重复下发。
            if (_applied.TryGetValue(p.Pid, out var cur) && cur.WsCap == d.CapBytes &&
                IsSameInstance(p.Pid, p.Name, cur.StartUtc))
                continue;

            if (!Native.SetWorkingSetCap(p.Pid, d.CapBytes, out string err))
            {
                // 设不上就记一笔，但不刷屏——权限不足在低权限下是常态。
                r.Actions.Add(new ActionRecord
                {
                    Kind = ActionKind.WorkingSetCap,
                    Target = p.Name,
                    Pid = p.Pid,
                    MB = p.WorkingSetMB,
                    Ok = false,
                    Reason = "限额失败：" + err
                });
                continue;
            }

            if (!_applied.TryGetValue(p.Pid, out cur)) cur = new AppliedRecord();
            cur.WsCap = d.CapBytes;
            cur.Name = p.Name;
            cur.StartUtc = StartUtcOf(p.Pid);
            _applied[p.Pid] = cur;

            r.Actions.Add(new ActionRecord
            {
                Kind = ActionKind.WorkingSetCap,
                Target = p.Name,
                Pid = p.Pid,
                MB = p.WorkingSetMB,
                Reason = d.Reason
            });
        }
    }

    /// <summary>
    /// 给后台程序开效率模式（EcoQoS）。
    ///
    /// 与降 CPU 优先级的区别：优先级只改调度顺序，EcoQoS 真的让 CPU
    /// 少给它算力（挪到能效核、降频）。对"挂着但用不着快"的程序更管用。
    ///
    /// 关键：**只对我们自己开过的进程做撤销**。用户本来就在效率模式里
    /// 的程序（比如他自己用任务管理器设的），我们不能替他改回去。
    /// </summary>
    private void ApplyEcoQos(Sample s, Config cfg, ActionResult r, bool force, bool eco)
    {
        if (!eco)
        {
            // 档位回落时关闭我们开过的效率模式；用户自己开的不动
            foreach (KeyValuePair<int, AppliedRecord> kv in _applied.ToList())
            {
                if (!kv.Value.EcoQos) continue;
                if (StartUtcOf(kv.Key) != kv.Value.StartUtc) continue;
                if (Native.SetEcoQos(kv.Key, false, out _))
                {
                    kv.Value.EcoQos = false;
                    r.Actions.Add(new ActionRecord
                    {
                        Kind = ActionKind.EcoQos,
                        Target = kv.Value.Name,
                        Pid = kv.Key,
                        Reason = "水位回落，效率模式已关闭"
                    });
                }
            }
            return;
        }
        if (!force && (DateTime.UtcNow - _lastEco).TotalSeconds < 60) return;
        _lastEco = DateTime.UtcNow;

        foreach (ProcEntry p in s.Procs)
        {
            if (p.Pid <= 4) continue;

            PerfPolicy.Decision d = PerfPolicy.DecideForEcoQos(
                p.IsEditor, p.IsProtected, p.IsForeground,
                p.WorkingSetMB, p.IdleSeconds, cfg.IdleSeconds, cfg.MinTrimMB);

            if (!d.Apply) continue;

            if (_applied.TryGetValue(p.Pid, out var cur) && cur.EcoQos &&
                IsSameInstance(p.Pid, p.Name, cur.StartUtc))
                continue;

            // 先问一句它本来是不是效率模式。是的话我们就不该插手。
            if (Native.GetEcoQos(p.Pid, out bool already) && already) continue;

            if (!Native.SetEcoQos(p.Pid, true, out string err))
            {
                r.Actions.Add(new ActionRecord
                {
                    Kind = ActionKind.EcoQos,
                    Target = p.Name,
                    Pid = p.Pid,
                    Ok = false,
                    Reason = "效率模式设置失败：" + err
                });
                continue;
            }

            if (!_applied.TryGetValue(p.Pid, out cur)) cur = new AppliedRecord();
            cur.EcoQos = true;
            cur.Name = p.Name;
            cur.StartUtc = StartUtcOf(p.Pid);
            _applied[p.Pid] = cur;

            r.Actions.Add(new ActionRecord
            {
                Kind = ActionKind.EcoQos,
                Target = p.Name,
                Pid = p.Pid,
                MB = p.WorkingSetMB,
                Reason = d.Reason
            });
        }
    }

    /// <summary>
    /// 撤销我们施加过的所有干预。
    ///
    /// 只动"我们动过"的：优先级、限额、效率模式都记在 _applied 里，
    /// 进程已经不在了（PID 复用风险）或者本来就是那个状态，就不动。
    /// </summary>
    public ActionResult UndoAll(Config cfg)
    {
        ActionResult r = new ActionResult();
        foreach (KeyValuePair<int, AppliedRecord> kv in _applied)
        {
            int pid = kv.Key;
            AppliedRecord rec = kv.Value;

            try
            {
                if (rec.Mem != 0)
                {
                    if (Native.SetMemoryPriority(pid, Native.MEMORY_PRIORITY_NORMAL, out _))
                        r.Actions.Add(new ActionRecord
                        {
                            Kind = ActionKind.MemoryPriority,
                            Target = rec.Name,
                            Pid = pid,
                            Reason = "内存优先级还原为正常"
                        });
                }
                if (rec.Cpu != 0)
                    Native.SetPriority(pid, Native.NORMAL_PRIORITY_CLASS, out _);

                if (rec.WsCap > 0 && Native.ClearWorkingSetCap(pid, out string capErr))
                    r.Actions.Add(new ActionRecord
                    {
                        Kind = ActionKind.WorkingSetCap,
                        Target = rec.Name,
                        Pid = pid,
                        Reason = "工作集上限已解除"
                    });

                if (rec.EcoQos && Native.SetEcoQos(pid, false, out _))
                    r.Actions.Add(new ActionRecord
                    {
                        Kind = ActionKind.EcoQos,
                        Target = rec.Name,
                        Pid = pid,
                        Reason = "效率模式已关闭（ControlMask 与 StateMask 都已归零，交还系统托管）"
                    });
            }
            catch { }
        }
        _applied.Clear();
        _throttle.UndoAll(r);
        _io.UndoAll(r);
        _lastTrim = DateTime.MinValue;
        _lastPriority = DateTime.MinValue;
        _lastCap = DateTime.MinValue;
        _lastEco = DateTime.MinValue;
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
