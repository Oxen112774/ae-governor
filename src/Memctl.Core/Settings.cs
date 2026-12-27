namespace memctl.Core;

/// <summary>
/// 一个可调参数的描述。高级设置界面用它把"参数 → 控件 → 取值 → 写回"串起来。
///
/// 为什么要有这一层：阈值有 20 多个，每个都有自己的取值范围和互相之间的约束
/// （比如提交警告线必须小于危险线）。这些约束如果散落在窗体代码里，
/// 就没法用自检验证——窗体要拉起来才能测，纯逻辑才测得动。
/// </summary>
public sealed class SettingDef
{
    /// <summary>稳定标识。写进配置文件时用它做键，不随界面文案变化。</summary>
    public string Key;

    /// <summary>界面上的名字。</summary>
    public string Label;

    /// <summary>一句话说明这个参数管什么。</summary>
    public string Hint;

    /// <summary>取值范围。</summary>
    public double Min;
    public double Max;

    /// <summary>小数位数。0 表示整数。</summary>
    public int Decimals;

    /// <summary>单位，会显示在数值后面（% / GB / 秒 / MB）。</summary>
    public string Unit = "";

    /// <summary>从配置里读当前值。</summary>
    public Func<Config, double> Get;

    /// <summary>把值写回配置。调用前一定已经过了范围与一致性校验。</summary>
    public Action<Config, double> Set;

    /// <summary>
    /// 跨参数的一致性校验。返回 null 表示没问题，返回文字表示为什么不能这么设。
    /// 只在"这一项"的规则之外再加约束——单项范围由 Min/Max 管。
    /// </summary>
    public Func<Config, double, string> Validate;
}

/// <summary>
/// 高级设置的取值域与写入。
///
/// 三条规矩：
/// 1) 校验和写盘都在 Core 里，界面只负责画控件。这样自检不用拉窗口就能验证。
/// 2) 写入走 Config.UpdateSavedState 那把跨进程锁，不会和 CLI 的 apply/undo 打架。
/// 3) 任一项不合法就整批拒绝，不做"一半生效一半没生效"——那样用户最难排查。
/// </summary>
public static class Settings
{
    /// <summary>
    /// 全部可调参数。顺序就是界面上的显示顺序：从最该调的到最不该动的。
    /// </summary>
    public static List<SettingDef> All()
    {
        return new List<SettingDef>
        {
            // ── 保护模式：什么时候该出声提醒 ──
            new SettingDef
            {
                Key = "commit.warn",
                Label = "提交内存警告线",
                Hint = "提交内存占用超过这个百分比就提示。提交上限降不下来，只能靠关程序和加页文件。",
                Min = 50, Max = 99, Decimals = 0, Unit = "%",
                Get = c => c.ProtectCfg.CommitWarnPct,
                Set = (c, v) => c.ProtectCfg.CommitWarnPct = v,
                Validate = (c, v) => v >= c.ProtectCfg.CommitCriticalPct
                    ? $"警告线（{v:F0}%）不能高于危险线（{c.ProtectCfg.CommitCriticalPct:F0}%）"
                    : null
            },
            new SettingDef
            {
                Key = "commit.critical",
                Label = "提交内存危险线",
                Hint = "超过就意味着系统随时可能杀进程，界面会转红。",
                Min = 60, Max = 100, Decimals = 0, Unit = "%",
                Get = c => c.ProtectCfg.CommitCriticalPct,
                Set = (c, v) => c.ProtectCfg.CommitCriticalPct = v,
                Validate = (c, v) => v <= c.ProtectCfg.CommitWarnPct
                    ? $"危险线（{v:F0}%）不能低于警告线（{c.ProtectCfg.CommitWarnPct:F0}%）"
                    : null
            },
            new SettingDef
            {
                Key = "vram.warn",
                Label = "显存警告线",
                Hint = "专用显存占用超过这个百分比就提示。核显与虚拟显卡不参与判定。",
                Min = 50, Max = 99, Decimals = 0, Unit = "%",
                Get = c => c.ProtectCfg.VramWarnPct,
                Set = (c, v) => c.ProtectCfg.VramWarnPct = v,
                Validate = (c, v) => v >= c.ProtectCfg.VramCriticalPct
                    ? $"警告线（{v:F0}%）不能高于危险线（{c.ProtectCfg.VramCriticalPct:F0}%）"
                    : null
            },
            new SettingDef
            {
                Key = "vram.critical",
                Label = "显存危险线",
                Hint = "多数工程到这个程度已经跑不稳，再开一路并发渲染容易报显存不足。",
                Min = 60, Max = 100, Decimals = 0, Unit = "%",
                Get = c => c.ProtectCfg.VramCriticalPct,
                Set = (c, v) => c.ProtectCfg.VramCriticalPct = v,
                Validate = (c, v) => v <= c.ProtectCfg.VramWarnPct
                    ? $"危险线（{v:F0}%）不能低于警告线（{c.ProtectCfg.VramWarnPct:F0}%）"
                    : null
            },
            new SettingDef
            {
                Key = "phys.critical",
                Label = "物理内存危险余量",
                Hint = "可用物理内存低于这个值就算危险，渲染会剧烈换页。",
                Min = 0.25, Max = 8, Decimals = 2, Unit = "GB",
                Get = c => c.ProtectCfg.PhysCriticalAvailGB,
                Set = (c, v) => c.ProtectCfg.PhysCriticalAvailGB = v
            },
            new SettingDef
            {
                Key = "protect.repeat",
                Label = "同类提醒重复间隔",
                Hint = "同一级别持续存在时，每隔多久再提醒一次。级别升高会立刻提醒，不受它影响。",
                Min = 1, Max = 120, Decimals = 0, Unit = "分钟",
                Get = c => c.ProtectCfg.RepeatMinutes,
                Set = (c, v) => c.ProtectCfg.RepeatMinutes = v
            },

            // ── 回收策略：什么时候去动别人的内存 ──
            new SettingDef
            {
                Key = "trim.min",
                Label = "回收门槛",
                Hint = "常驻内存低于这个值的进程不动它——收了也没多少，还把它搞慢了。",
                Min = 20, Max = 2000, Decimals = 0, Unit = "MB",
                Get = c => c.MinTrimMB,
                Set = (c, v) => c.MinTrimMB = (int)v
            },
            new SettingDef
            {
                Key = "trim.idle",
                Label = "空闲判定时长",
                Hint = "CPU 静止超过这么多秒才算空闲。调太小会把刚启动的程序误判成空闲。",
                Min = 5, Max = 600, Decimals = 0, Unit = "秒",
                Get = c => c.IdleSeconds,
                Set = (c, v) => c.IdleSeconds = (int)v
            },
            new SettingDef
            {
                Key = "trim.cooldown",
                Label = "两次回收间隔",
                Hint = "两次回收之间的冷却时间，避免来回抖动。",
                Min = 5, Max = 600, Decimals = 0, Unit = "秒",
                Get = c => c.CooldownSeconds,
                Set = (c, v) => c.CooldownSeconds = (int)v
            },
            new SettingDef
            {
                Key = "perf.wscap",
                Label = "后台进程工作集上限",
                Hint = "给闲置的后台程序设的物理内存上限。0 表示不设。" +
                       "与定时回收不同，这个是持续约束：平时不动，" +
                       "系统真缺内存时才裁超限的部分，不会制造磁盘读写尖峰。",
                Min = 0, Max = 8192, Decimals = 0, Unit = "MB",
                Get = c => c.BackgroundWorkingSetCapMB,
                Set = (c, v) => c.BackgroundWorkingSetCapMB = (int)v
            },
            new SettingDef
            {
                Key = "perf.ecoqos",
                Label = "后台程序效率模式",
                Hint = "1 开启，0 关闭。开启后内核把闲置的后台程序挪到能效核上跑，" +
                       "CPU 少给它们算力。剪片子时挂着的一堆软件会安静不少。" +
                       "但如果你觉得某个程序反应变慢，就把它关掉。",
                Min = 0, Max = 1, Decimals = 0, Unit = "",
                Get = c => c.UseEcoQos ? 1 : 0,
                Set = (c, v) => c.UseEcoQos = v >= 0.5
            },
            new SettingDef
            {
                Key = "throttle.enable",
                Label = "水位分档联动",
                Hint = "1 开启，0 关闭。提交内存到 80% 起给闲置后台逐层降权（效率模式、磁盘 I/O、工作集上限），到 90% 再压后台 CPU 优先级；水位回落自动还原。不冻结、不杀进程。",
                Min = 0, Max = 1, Decimals = 0, Unit = "",
                Get = c => c.Throttle.Enabled ? 1 : 0,
                Set = (c, v) => c.Throttle.Enabled = v >= 0.5
            },
            new SettingDef
            {
                Key = "throttle.light",
                Label = "轻制动水位",
                Hint = "提交内存到这个百分比开始给闲置后台让路（效率模式 + 磁盘降权 + 512 MB 上限）。",
                Min = 65, Max = 95, Decimals = 0, Unit = "%",
                Get = c => c.Throttle.LightPercent,
                Set = (c, v) => c.Throttle.LightPercent = v,
                Validate = (c, v) => v >= c.Throttle.HeavyPercent
                    ? $"轻制动线（{v:F0}%）不能高于强制让路线（{c.Throttle.HeavyPercent:F0}%）"
                    : null
            },
            new SettingDef
            {
                Key = "throttle.heavy",
                Label = "强制让路水位",
                Hint = "提交内存到这个百分比，额外把闲置后台 CPU 优先级压到 Idle，并把工作集上限收紧到 256 MB。",
                Min = 70, Max = 99, Decimals = 0, Unit = "%",
                Get = c => c.Throttle.HeavyPercent,
                Set = (c, v) => c.Throttle.HeavyPercent = v,
                Validate = (c, v) => v <= c.Throttle.LightPercent
                    ? $"强制让路线（{v:F0}%）不能低于轻制动线（{c.Throttle.LightPercent:F0}%）"
                    : null
            },
            new SettingDef
            {
                Key = "throttle.hold",
                Label = "降档保持时间",
                Hint = "水位回落后要稳住多少秒才恢复后台权限。回差加保持时间是为了防止临界点反复抖动。",
                Min = 5, Max = 180, Decimals = 0, Unit = "秒",
                Get = c => c.Throttle.HoldSeconds,
                Set = (c, v) => c.Throttle.HoldSeconds = (int)v
            },
            new SettingDef
            {
                Key = "io.enable",
                Label = "磁盘 I/O 优先级调度",
                Hint = "1 开启，0 关闭。轻制动起，把闲置后台的线程 I/O 优先级降到 VeryLow，让 AE 和缓存写入先走；水位回落按原值还原。",
                Min = 0, Max = 1, Decimals = 0, Unit = "",
                Get = c => c.Throttle.IoPriorityEnabled ? 1 : 0,
                Set = (c, v) => c.Throttle.IoPriorityEnabled = v >= 0.5
            },
            new SettingDef
            {
                Key = "perf.bubbles",
                Label = "带按钮的动作气泡",
                Hint = "1 开启，0 关闭。开启后遇到能立刻处理的问题（内存吃紧、" +
                       "后台录制在抢 CPU），会弹一个带按钮的提醒，点一下就改。" +
                       "关掉之后就只剩系统的纯文字通知。",
                Min = 0, Max = 1, Decimals = 0, Unit = "",
                Get = c => c.UseActionBubbles ? 1 : 0,
                Set = (c, v) => c.UseActionBubbles = v >= 0.5
            },
            new SettingDef
            {
                Key = "commit.headroom",
                Label = "提交内存警戒余量",
                Hint = "开渲前剩余提交内存低于这个值就阻断。",
                Min = 0.5, Max = 16, Decimals = 1, Unit = "GB",
                Get = c => c.MinCommitHeadroomGB,
                Set = (c, v) => c.MinCommitHeadroomGB = v
            },
            new SettingDef
            {
                Key = "disk.free",
                Label = "磁盘剩余警戒线",
                Hint = "任一固定盘剩余空间低于这个值就提示。缓存和输出都落盘上，写满会毁掉整段渲染。",
                Min = 1, Max = 200, Decimals = 1, Unit = "GB",
                Get = c => c.MinDiskFreeGB,
                Set = (c, v) => c.MinDiskFreeGB = v
            },

            // ── 预算与并发 ──
            new SettingDef
            {
                Key = "budget.reserve",
                Label = "系统内存地板",
                Hint = "预算评估时留给 Windows 与其它程序的量。实际取值还会再按总量的 18% 兜底。",
                Min = 1, Max = 32, Decimals = 1, Unit = "GB",
                Get = c => c.ReserveFloorGB,
                Set = (c, v) => c.ReserveFloorGB = v
            },
            new SettingDef
            {
                Key = "budget.maxframes",
                Label = "并发渲染上限",
                Hint = "建议并发路数不会超过这个值。AE 的实际路数由 memctl ae --mfr=N 写进偏好。",
                Min = 1, Max = 32, Decimals = 0, Unit = "路",
                Get = c => c.MaxConcurrentFrames,
                Set = (c, v) => c.MaxConcurrentFrames = (int)v
            },
            new SettingDef
            {
                Key = "plugin.warn",
                Label = "插件数量提示线",
                Hint = "插件数量达到这个值就提醒精简。插件不是线性叠加的，每多一路并发就多一份缓冲。",
                Min = 100, Max = 5000, Decimals = 0, Unit = "个",
                Get = c => c.PluginWarnCount,
                Set = (c, v) => c.PluginWarnCount = (int)v
            },

            // ── 阶段判定 ──
            new SettingDef
            {
                Key = "phase.launch",
                Label = "启动期时长",
                Hint = "AE 启动后这么多秒内算「正在启动」。这段时间是插件加载，最吃连续物理页。",
                Min = 5, Max = 120, Decimals = 0, Unit = "秒",
                Get = c => c.Phase.LaunchWindowSeconds,
                Set = (c, v) => c.Phase.LaunchWindowSeconds = v
            },
            new SettingDef
            {
                Key = "phase.render",
                Label = "渲染 CPU 线",
                Hint = "AE 占用整机 CPU 超过这个百分比就判为渲染。24 线程机器上 55% 约等于 13 核满载。",
                Min = 10, Max = 100, Decimals = 0, Unit = "%",
                Get = c => c.Phase.RenderCpuPercent,
                Set = (c, v) => c.Phase.RenderCpuPercent = v
            },
            new SettingDef
            {
                Key = "phase.cache",
                Label = "预览缓存 CPU 线",
                Hint = "AE 在前台且 CPU 超过这个百分比就判为预览缓存。",
                Min = 5, Max = 90, Decimals = 0, Unit = "%",
                Get = c => c.Phase.CacheCpuPercent,
                Set = (c, v) => c.Phase.CacheCpuPercent = v,
                Validate = (c, v) => v >= c.Phase.RenderCpuPercent
                    ? $"缓存线（{v:F0}%）不能高于渲染线（{c.Phase.RenderCpuPercent:F0}%），否则永远判不到缓存阶段"
                    : null
            },
            new SettingDef
            {
                Key = "phase.slope",
                Label = "渲染斜率线",
                Hint = "私有提交上升斜率超过这个值（MB/秒），即便 CPU 不高也判为渲染。",
                Min = 5, Max = 500, Decimals = 0, Unit = "MB/秒",
                Get = c => c.Phase.RenderSlopeMBps,
                Set = (c, v) => c.Phase.RenderSlopeMBps = v
            },

            // ── 黑匣子 ──
            new SettingDef
            {
                Key = "blackbox.interval",
                Label = "黑匣子采样间隔",
                Hint = "每隔多久写一条状态记录。间隔越短时间线越细，文件也越大。",
                Min = 1, Max = 3600, Decimals = 0, Unit = "秒",
                Get = c => c.BlackBox.IntervalSeconds,
                Set = (c, v) => c.BlackBox.IntervalSeconds = (int)v
            },
            new SettingDef
            {
                Key = "blackbox.segment",
                Label = "黑匣子单段上限",
                Hint = "超过这个大小就轮转。始终只保留当前段与上一段。",
                Min = 0.05, Max = 100, Decimals = 2, Unit = "MB",
                Get = c => c.BlackBox.MaxSegmentMB,
                Set = (c, v) => c.BlackBox.MaxSegmentMB = v
            },
            new SettingDef
            {
                Key = "blackbox.incidents",
                Label = "取证包保留数量",
                Hint = "取证包最多留这么多个，超出删最旧的。",
                Min = 1, Max = 100, Decimals = 0, Unit = "个",
                Get = c => c.BlackBox.MaxIncidents,
                Set = (c, v) => c.BlackBox.MaxIncidents = (int)v
            },
            new SettingDef
            {
                Key = "blackbox.aelog",
                Label = "取证包附带 AE 日志",
                Hint = "打开后取证包会带上 AE 日志尾部。日志含工程内容，转发前请自己检查一遍。",
                Min = 0, Max = 1, Decimals = 0, Unit = "",
                Get = c => c.BlackBox.IncludeAeLog ? 1 : 0,
                Set = (c, v) => c.BlackBox.IncludeAeLog = v >= 0.5
            }
        };
    }

    /// <summary>按 Key 找参数。找不到返回 null。</summary>
    public static SettingDef Find(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        foreach (SettingDef d in All())
            if (string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase)) return d;
        return null;
    }

    /// <summary>
    /// 单项校验：范围 + 跨参数一致性。
    /// 返回 null 表示通过，否则返回拒绝理由。
    /// </summary>
    public static string Validate(Config cfg, SettingDef def, double value)
    {
        if (cfg == null) return "配置还没加载";
        if (def == null) return "参数不存在";
        if (double.IsNaN(value) || double.IsInfinity(value)) return "数值无效";
        if (value < def.Min || value > def.Max)
            return $"取值需要在 {def.Min.ToString("0.##")} ~ {def.Max.ToString("0.##")} 之间";

        // 一致性校验要在"目标值已经写进去"的前提下做，
        // 否则比较到的还是旧值。这里先写后验，失败再还原。
        double old = def.Get(cfg);
        def.Set(cfg, value);
        string problem = def.Validate?.Invoke(cfg, value);
        def.Set(cfg, old);
        return problem;
    }

    /// <summary>
    /// 批量写入。任一项不合法就整批拒绝，一个都不改。
    ///
    /// 返回 null 表示成功，否则是拒绝理由。
    /// 写盘用 Config.UpdateSavedState——它持跨进程锁，且会保留磁盘上的最新回退状态，
    /// 不会把 CLI 刚写入的 undo 快照抹掉。
    /// </summary>
    public static string Apply(Config cfg, Dictionary<string, double> values)
    {
        if (cfg == null) return "配置还没加载";
        if (values == null || values.Count == 0) return null;

        // 第一轮：只校验，不改
        foreach (var kv in values)
        {
            SettingDef def = Find(kv.Key);
            if (def == null) return $"不认识的参数：{kv.Key}";
            string problem = Validate(cfg, def, kv.Value);
            if (problem != null) return $"{def.Label}：{problem}";
        }

        // 第二轮：一起写。校验已经全过了，这里不会失败。
        foreach (var kv in values)
        {
            SettingDef def = Find(kv.Key);
            def.Set(cfg, kv.Value);
        }

        try
        {
            // SaveOrThrowLocked 而不是 Save：写盘失败必须让用户知道，
            // 否则界面上显示的值和磁盘上的值对不上，而用户以为自己改上了。
            cfg.SaveOrThrowLocked();
        }
        catch (Exception ex)
        {
            return "写盘失败：" + ex.Message;
        }
        return null;
    }

    /// <summary>
    /// 把参数恢复成出厂默认值。范围外的旧值也一并纠正。
    ///
    /// 注意是逐项改属性，不是替换 cfg.Phase / cfg.ProtectCfg / cfg.BlackBox 这三个对象——
    /// PhaseMachine 在构造时持有的是 cfg.Phase 的引用，替换对象会让它继续读旧阈值，
    /// 界面上显示"恢复默认"了但判定行为没变。
    /// </summary>
    public static void ResetToDefaults(Config cfg)
    {
        if (cfg == null) return;
        Config d = new Config();

        CopyInto(cfg.ProtectCfg, d.ProtectCfg);
        CopyInto(cfg.Phase, d.Phase);
        CopyInto(cfg.BlackBox, d.BlackBox);
        CopyInto(cfg.Throttle, d.Throttle);

        cfg.BackgroundWorkingSetCapMB = d.BackgroundWorkingSetCapMB;
        cfg.UseEcoQos = d.UseEcoQos;
        cfg.UseActionBubbles = d.UseActionBubbles;
        cfg.MinTrimMB = d.MinTrimMB;
        cfg.IdleSeconds = d.IdleSeconds;
        cfg.CooldownSeconds = d.CooldownSeconds;
        cfg.MinCommitHeadroomGB = d.MinCommitHeadroomGB;
        cfg.MinDiskFreeGB = d.MinDiskFreeGB;
        cfg.ReserveFloorGB = d.ReserveFloorGB;
        cfg.MaxConcurrentFrames = d.MaxConcurrentFrames;
        cfg.PluginWarnCount = d.PluginWarnCount;
    }

    /// <summary>把源对象的每个属性值抄到目标对象上。保留目标对象本身。</summary>
    private static void CopyInto(ProtectThresholds dst, ProtectThresholds src)
    {
        dst.CommitWarnPct = src.CommitWarnPct;
        dst.CommitCriticalPct = src.CommitCriticalPct;
        dst.VramWarnPct = src.VramWarnPct;
        dst.VramCriticalPct = src.VramCriticalPct;
        dst.PhysWarnPct = src.PhysWarnPct;
        dst.PhysCriticalAvailGB = src.PhysCriticalAvailGB;
        dst.HysteresisPct = src.HysteresisPct;
        dst.RepeatMinutes = src.RepeatMinutes;
        dst.MinVramGB = src.MinVramGB;
    }

    private static void CopyInto(PhaseThresholds dst, PhaseThresholds src)
    {
        dst.LaunchWindowSeconds = src.LaunchWindowSeconds;
        dst.RenderCpuPercent = src.RenderCpuPercent;
        dst.CacheCpuPercent = src.CacheCpuPercent;
        dst.RenderSlopeMBps = src.RenderSlopeMBps;
    }

    private static void CopyInto(ThrottleSettings dst, ThrottleSettings src)
    {
        dst.Enabled = src.Enabled;
        dst.LightPercent = src.LightPercent;
        dst.HeavyPercent = src.HeavyPercent;
        dst.ExitMarginPercent = src.ExitMarginPercent;
        dst.HoldSeconds = src.HoldSeconds;
        dst.LightCapMB = src.LightCapMB;
        dst.HeavyCapMB = src.HeavyCapMB;
        dst.IoPriorityEnabled = src.IoPriorityEnabled;
    }

    private static void CopyInto(BlackBoxSettings dst, BlackBoxSettings src)
    {
        dst.Enabled = src.Enabled;
        dst.IntervalSeconds = src.IntervalSeconds;
        dst.MaxSegmentMB = src.MaxSegmentMB;
        dst.TailEntries = src.TailEntries;
        dst.MaxIncidents = src.MaxIncidents;
        dst.IncludeAeLog = src.IncludeAeLog;
    }
}
