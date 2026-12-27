using memctl.Core;
using memctl.Probe;

namespace memctl.Report;

/// <summary>
/// 水位分档联动与线程级 I/O 优先级的自检。
///
/// 这一块和前面的性能决策一样，写错了不会崩，只会「默默做错事」：
/// 比如把 AE 自己降了 I/O、比如水位回落后忘了还原、比如在临界点来回抖动。
/// 所以重点断言的是边界、滞回、豁免和还原，而不是"能不能跑通"。
/// </summary>
public static partial class SelfTest
{
    private static void RunThrottleTests()
    {
        Console.WriteLine();
        Console.WriteLine("分档联动与 I/O 优先级");

        ThrottleSettings t = new ThrottleSettings();
        Config cfg = new Config();

        // ── 1) 升档：必须及时，一步到位 ──
        Check("水位 60% → 正常",
            ThrottlePolicy.DecideTier(60, t, ThrottleTier.Normal, 999) == ThrottleTier.Normal);
        Check("水位 75% → 预警（还没到轻制动）",
            ThrottlePolicy.DecideTier(75, t, ThrottleTier.Normal, 999) == ThrottleTier.Warning);
        Check("水位 80% → 轻制动",
            ThrottlePolicy.DecideTier(80, t, ThrottleTier.Normal, 0) == ThrottleTier.Light);
        Check("水位 92% → 直接到强制让路",
            ThrottlePolicy.DecideTier(92, t, ThrottleTier.Normal, 0) == ThrottleTier.Heavy);
        Check("水位 95% 维持强制让路",
            ThrottlePolicy.DecideTier(95, t, ThrottleTier.Light, 0) == ThrottleTier.Heavy);

        // ── 2) 降档：必须迟钝（回差 + 保持时间），一次只退一档 ──
        Check("刚回落到 83% 且不足保持时间 → 仍维持轻制动",
            ThrottlePolicy.DecideTier(83, t, ThrottleTier.Light, 5) == ThrottleTier.Light);
        Check("回落到 75% 且已稳住 30 秒 → 轻制动退到预警",
            ThrottlePolicy.DecideTier(75, t, ThrottleTier.Light, 30) == ThrottleTier.Warning);
        Check("强制让路回落到 85% 且已稳住 → 只退到轻制动，不连跳",
            ThrottlePolicy.DecideTier(85, t, ThrottleTier.Heavy, 30) == ThrottleTier.Light);
        Check("预警要低于 68% 且稳住才回正常",
            ThrottlePolicy.DecideTier(70, t, ThrottleTier.Warning, 99) == ThrottleTier.Warning &&
            ThrottlePolicy.DecideTier(67, t, ThrottleTier.Warning, 30) == ThrottleTier.Normal);
        Check("关掉联动后任意水位都回正常",
            new ThrottleSettings { Enabled = false } is var off &&
            ThrottlePolicy.DecideTier(99, off, ThrottleTier.Heavy, 999) == ThrottleTier.Normal);

        // ── 3) 调度计划：豁免名单是硬底线 ──
        const long MB = 1048576L;
        ProcEntry editor = new ProcEntry { Name = "AfterFX", Pid = 100, IsEditor = true, WorkingSet = 2000 * MB, IdleSeconds = 600 };
        ProcEntry prot = new ProcEntry { Name = "svchost", Pid = 101, IsProtected = true, WorkingSet = 2000 * MB, IdleSeconds = 600 };
        ProcEntry fg = new ProcEntry { Name = "chrome", Pid = 102, IsForeground = true, WorkingSet = 2000 * MB, IdleSeconds = 600 };
        ProcEntry bg = new ProcEntry { Name = "chrome", Pid = 103, WorkingSet = 1400 * MB, IdleSeconds = 600 };
        ProcEntry active = new ProcEntry { Name = "msedge", Pid = 104, WorkingSet = 1400 * MB, IdleSeconds = 3 };

        Check("强制让路下 AE 仍然豁免",
            !ThrottlePolicy.Plan(ThrottleTier.Heavy, cfg, editor, 95, 200).Any);
        Check("强制让路下受保护进程豁免",
            !ThrottlePolicy.Plan(ThrottleTier.Heavy, cfg, prot, 95, 200).Any);
        Check("强制让路下前台程序豁免",
            !ThrottlePolicy.Plan(ThrottleTier.Heavy, cfg, fg, 95, 200).Any);
        Check("强制让路下正在用的后台不动",
            !ThrottlePolicy.Plan(ThrottleTier.Heavy, cfg, active, 95, 200).Any);
        Check("轻制动给闲置后台效率模式 + I/O + 512MB 上限",
            ThrottlePolicy.Plan(ThrottleTier.Light, cfg, bg, 82, 200) is var p1 &&
            p1.EcoQos && p1.IoVeryLow && !p1.CpuIdle && p1.CapMB == 512);
        Check("强制让路额外压 CPU 并收紧到 256MB",
            ThrottlePolicy.Plan(ThrottleTier.Heavy, cfg, bg, 95, 200) is var p2 &&
            p2.EcoQos && p2.IoVeryLow && p2.CpuIdle && p2.CapMB == 256);
        Check("预警档只提示不动手",
            !ThrottlePolicy.Plan(ThrottleTier.Warning, cfg, bg, 75, 200).Any);
        Check("手动上限更严时取更严的值，不放宽用户配置",
            new Config { BackgroundWorkingSetCapMB = 128 } is var strict &&
            ThrottlePolicy.Plan(ThrottleTier.Light, strict, bg, 82, 200).CapMB == 128);
        Check("关闭 I/O 调度时计划不带磁盘降权",
            new Config { Throttle = new ThrottleSettings { IoPriorityEnabled = false } } is var noIo &&
            !ThrottlePolicy.Plan(ThrottleTier.Light, noIo, bg, 82, 200).IoVeryLow);

        // ── 4) 执行器有效值：档位回落必须把用户配置还回来 ──
        ThrottleExecutor exec = new ThrottleExecutor();
        exec.Advance(new Sample { System = new Snapshot { CommitUsed = 92, CommitLimit = 100 } }, cfg, null, true);
        Check("强制让路时有效上限为 256MB 且 EcoQoS 开",
            exec.Current == ThrottleTier.Heavy &&
            exec.Effective(cfg, 92).CapMB == 256 && exec.Effective(cfg, 92).EcoQos);
        exec.UndoAll(null);
        Check("撤销后回到用户默认（无手动上限、EcoQoS 关）",
            exec.Current == ThrottleTier.Normal &&
            exec.Effective(cfg, 92).CapMB == 0 && !exec.Effective(cfg, 92).EcoQos);
        Config manual = new Config
        {
            Throttle = new ThrottleSettings { Enabled = false },
            UseEcoQos = true,
            BackgroundWorkingSetCapMB = 640
        };
        (int manualCap, bool manualEco) = new ThrottleExecutor().Effective(manual, 99);
        Check("关闭联动时有效值完全跟随用户配置",
            manualCap == 640 && manualEco);

        // ── 5) Win32 常量与结构体布局 ──
        Check("THREADENTRY32 为 SDK 定义的 28 字节", NativeIo.ThreadEntrySize == 28,
            "实际 " + NativeIo.ThreadEntrySize);
        Check("IO_PRIORITY_HINT 枚举值连续 0..4",
            NativeIo.IoVeryLow == 0 && NativeIo.IoLow == 1 && NativeIo.IoNormal == 2 &&
            NativeIo.IoHigh == 3 && NativeIo.IoCritical == 4);
        Check("ThreadIoPriority 类号为 22", NativeIo.ThreadIoPriority == 22);
        Check("非法 I/O 优先级被拒绝",
            !NativeIo.IsValidHint(-1) && !NativeIo.IsValidHint(5) &&
            NativeIo.IsValidHint(NativeIo.IoVeryLow) && NativeIo.IsValidHint(NativeIo.IoNormal));
        Check("重档 CPU 优先级是 IDLE_PRIORITY_CLASS",
            ThrottlePolicy.CpuIdleClass == 0x00000040);
        Check("非 Windows 上枚举线程安全返回空列表",
            OperatingSystem.IsWindows() || NativeIo.ThreadIdsOf(Environment.ProcessId).Count == 0);
        Check("非 Windows 上设置线程优先级安全失败并给原因",
            OperatingSystem.IsWindows() || !NativeIo.SetIoPriority(1, NativeIo.IoVeryLow, out string e) && !string.IsNullOrEmpty(e));

        // ── 6) 动作记录标签与设置项注册 ──
        Check("新增动作类型有中文标签",
            new ActionRecord { Kind = ActionKind.IoPriority }.Tag == "磁盘" &&
            new ActionRecord { Kind = ActionKind.Throttle }.Tag == "制动");
        Check("5 个新设置项都已注册",
            Settings.Find("throttle.enable") != null && Settings.Find("throttle.light") != null &&
            Settings.Find("throttle.heavy") != null && Settings.Find("throttle.hold") != null &&
            Settings.Find("io.enable") != null);
        Check("轻制动线不能高于强制让路线",
            Settings.Validate(cfg, Settings.Find("throttle.light"), 95) != null);
        Check("强制让路线不能低于轻制动线",
            Settings.Validate(cfg, Settings.Find("throttle.heavy"), 70) != null);
        Check("合法水位通过设置校验",
            Settings.Validate(cfg, Settings.Find("throttle.light"), 80) == null &&
            Settings.Validate(cfg, Settings.Find("throttle.heavy"), 90) == null);
        ThrottleSettings throttleRef = cfg.Throttle;
        cfg.Throttle.LightPercent = 70;
        cfg.Throttle.Enabled = false;
        Settings.ResetToDefaults(cfg);
        Check("恢复默认会还原新增设置（且不替换 Throttle 对象）",
            ReferenceEquals(throttleRef, cfg.Throttle) &&
            cfg.Throttle.LightPercent == 80 && cfg.Throttle.Enabled);
    }
}
