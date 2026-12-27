using memctl.Core;
using memctl.Probe;

namespace memctl.Report;

/// <summary>
/// 高级设置的自检。
///
/// 这一屏把 20 多个阈值暴露给用户点，所以校验必须严密：
/// 范围外的值不能写进去，互相矛盾的一对（比如警告线高于危险线）不能写进去，
/// 一批改动里有一项非法时不能"一半生效一半没生效"。
///
/// 这些逻辑放在 Core 里就是为了此刻——不用拉起窗口就能全部验完。
/// </summary>
public static partial class SelfTest
{
    private static void RunSettingsTests()
    {
        Console.WriteLine();
        Console.WriteLine("高级设置");

        // 1) 每个参数都有定义，且 Key 唯一
        List<SettingDef> defs = Settings.All();
        Check("参数数量不为空", defs.Count >= 15, defs.Count + " 项");

        HashSet<string> keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool dup = false;
        foreach (SettingDef d in defs) if (!keys.Add(d.Key)) dup = true;
        Check("参数 Key 不重复", !dup);

        bool allSane = true;
        foreach (SettingDef d in defs)
        {
            if (string.IsNullOrWhiteSpace(d.Key)) allSane = false;
            if (string.IsNullOrWhiteSpace(d.Label)) allSane = false;
            if (string.IsNullOrWhiteSpace(d.Hint)) allSane = false;
            if (d.Min >= d.Max) allSane = false;
            if (d.Get == null || d.Set == null) allSane = false;
        }
        Check("每个参数都有 Key / 名称 / 说明 / 合法范围 / 读写实现", allSane);

        // 2) 默认值都在自己的范围内
        memctl.Config cfg = new memctl.Config();
        bool defaultsOk = true;
        foreach (SettingDef d in defs)
        {
            double v = d.Get(cfg);
            if (v < d.Min || v > d.Max) defaultsOk = false;
        }
        Check("出厂默认值都落在各自的取值范围内", defaultsOk);

        // 3) 范围校验
        SettingDef commitWarn = Settings.Find("commit.warn");
        Check("超范围的提交警告线被拒绝",
            Settings.Validate(cfg, commitWarn, 200) != null,
            Settings.Validate(cfg, commitWarn, 200) ?? "竟然通过了");
        Check("负数被拒绝", Settings.Validate(cfg, commitWarn, -1) != null);
        Check("NaN 被拒绝", Settings.Validate(cfg, commitWarn, double.NaN) != null);
        Check("范围内的提交警告线被接受",
            Settings.Validate(cfg, commitWarn, 75) == null);

        // 4) 一致性校验：警告线不能高于危险线
        SettingDef commitCrit = Settings.Find("commit.critical");
        cfg.ProtectCfg.CommitWarnPct = 82;
        cfg.ProtectCfg.CommitCriticalPct = 90;
        Check("提交警告线高于危险线时被拒绝",
            Settings.Validate(cfg, commitWarn, 95) != null,
            Settings.Validate(cfg, commitWarn, 95) ?? "竟然通过了");
        Check("把危险线调到警告线以上是被允许的",
            Settings.Validate(cfg, commitCrit, 95) == null,
            Settings.Validate(cfg, commitCrit, 95) ?? "竟然被拒了");
        Check("把危险线调到警告线以下也被拒绝（危险线会先于警告线触发）",
            Settings.Validate(cfg, commitCrit, 75) != null,
            Settings.Validate(cfg, commitCrit, 75) ?? "竟然通过了");

        // 5) 显存那一对同理
        SettingDef vramWarn = Settings.Find("vram.warn");
        SettingDef vramCrit = Settings.Find("vram.critical");
        Check("显存警告线高于危险线时被拒绝",
            Settings.Validate(cfg, vramWarn, 99) != null &&
            Settings.Validate(cfg, vramCrit, 80) != null);

        // 6) 缓存线不能高于渲染线，否则永远判不到缓存阶段
        SettingDef cacheLine = Settings.Find("phase.cache");
        Check("预览缓存线高于渲染线时被拒绝",
            Settings.Validate(cfg, cacheLine, 99) != null,
            Settings.Validate(cfg, cacheLine, 99) ?? "竟然通过了");

        // 7) 校验不应留下副作用：失败之后原值还在
        double before = cfg.ProtectCfg.CommitWarnPct;
        Settings.Validate(cfg, commitWarn, 95);
        Check("校验失败不会改动配置",
            cfg.ProtectCfg.CommitWarnPct == before,
            $"之前 {before} · 之后 {cfg.ProtectCfg.CommitWarnPct}");

        // 8) 批量写入：一项非法就整批拒绝
        string tmpRoot = NewSelftestRoot();
        try
        {
            memctl.Config target = new memctl.Config { Root = tmpRoot };
            double original = target.ProtectCfg.CommitWarnPct;

            Dictionary<string, double> mixed = new Dictionary<string, double>
            {
                { "commit.warn", 70 },
                { "commit.critical", 200 }      // 越界
            };
            string err = Settings.Apply(target, mixed);
            Check("批量写入里有非法项时整批拒绝", err != null, err ?? "竟然通过了");
            Check("整批拒绝时一个参数都没改",
                target.ProtectCfg.CommitWarnPct == original,
                $"警告线 {target.ProtectCfg.CommitWarnPct}");

            // 9) 全部合法时才写入，并落盘
            Dictionary<string, double> good = new Dictionary<string, double>
            {
                { "commit.warn", 70 },
                { "commit.critical", 88 },
                { "trim.idle", 30 }
            };
            string err2 = Settings.Apply(target, good);
            Check("全部合法时写入成功", err2 == null, err2 ?? "成功");
            Check("写入后配置对象的值确实变了",
                target.ProtectCfg.CommitWarnPct == 70 &&
                target.ProtectCfg.CommitCriticalPct == 88 &&
                target.IdleSeconds == 30);

            // 10) 落盘后能读回来
            string cfgPath = Path.Combine(tmpRoot, "tool", "memctl.json");
            bool onDisk = File.Exists(cfgPath);
            if (onDisk)
            {
                memctl.Config reread = memctl.Config.Parse(File.ReadAllText(cfgPath));
                Check("保存后的值能从磁盘读回来",
                    reread != null && reread.ProtectCfg.CommitWarnPct == 70 &&
                    reread.IdleSeconds == 30,
                    reread == null ? "配置文件解析失败"
                        : $"警告线 {reread.ProtectCfg.CommitWarnPct} · 空闲 {reread.IdleSeconds}");
            }
            else
            {
                Check("保存后的值能从磁盘读回来", false, "配置文件没生成：" + cfgPath);
            }

            // 11) 恢复默认：不替换对象（PhaseMachine 持有的是引用，替换会断链）
            PhaseThresholds phaseRef = target.Phase;
            Settings.ResetToDefaults(target);
            Check("恢复默认后 PhaseThresholds 还是同一个对象",
                ReferenceEquals(phaseRef, target.Phase));
            Check("恢复默认后阈值回到出厂值",
                target.ProtectCfg.CommitWarnPct == 82 &&
                target.Phase.RenderCpuPercent == 55 &&
                target.BlackBox.IntervalSeconds == 5,
                $"警告线 {target.ProtectCfg.CommitWarnPct} · 渲染线 {target.Phase.RenderCpuPercent}");
        }
        finally { TryDelete(tmpRoot); }

        // 12) 保护追踪器重置后，处于警告区也会重新提示
        Config trackCfg = new Config();
        trackCfg.ProtectCfg.CommitWarnPct = 80;
        trackCfg.ProtectCfg.CommitCriticalPct = 90;
        ProtectTracker tracker = new ProtectTracker(trackCfg);

        Sample hot = new Sample
        {
            System = new Snapshot
            {
                TotalPhys = 16UL * 1024 * 1024 * 1024,
                AvailPhys = 4UL * 1024 * 1024 * 1024,
                CommitUsed = 14UL * 1024 * 1024 * 1024,
                CommitLimit = 16UL * 1024 * 1024 * 1024
            },
            AfterFX = new AeSignals { Exists = true, PrivateMB = 1000 }
        };

        List<PressureReading> readings = Protect.Read(trackCfg, hot, null);
        List<ProtectAdvice> advices = Protect.Evaluate(trackCfg, hot, null, readings);
        int first = tracker.Feed(advices, readings, DateTime.UtcNow).Count;
        int repeat = tracker.Feed(advices, readings, DateTime.UtcNow).Count;

        tracker.Reset();
        int afterReset = tracker.Feed(advices, readings, DateTime.UtcNow).Count;

        Check("保护建议首次越线产出一次", first == 1, "产出 " + first + " 条");
        Check("同一档位不重复产出", repeat == 0, "产出 " + repeat + " 条");
        Check("阈值改动后重置追踪器会重新提示一次", afterReset == 1, "产出 " + afterReset + " 条");
    }
}
