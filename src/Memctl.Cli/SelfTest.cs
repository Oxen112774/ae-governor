using memctl.Core;
using memctl.Probe;

namespace memctl.Report;

/// <summary>
/// 内置自检。不依赖任何测试框架，`memctl selftest` 即可跑，
/// 这样开源后别人 clone 下来不用装 xunit 也能验证核心逻辑。
/// </summary>
public static class SelfTest
{
    private static int _pass;
    private static int _fail;

    private static void Check(string name, bool ok, string detail = null)
    {
        if (ok)
        {
            _pass++;
            Console.ForegroundColor = ConsoleColor.Green;
            Console.Write("  PASS  ");
        }
        else
        {
            _fail++;
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Write("  FAIL  ");
        }
        Console.ResetColor();
        Console.WriteLine(name + (detail == null ? "" : "   → " + detail));
    }

    private static AeSignals Ae(int count, double cpu, double slope,
        bool fg = false, double uptime = 60) => new AeSignals
        {
            Exists = true,
            ProcessCount = count,
            CpuPercent = cpu,
            PrivateSlopeMBps = slope,
            Foreground = fg,
            UptimeSeconds = uptime,
            PrivateMB = 1000,
            WorkingSetMB = 500
        };

    public static int Run()
    {
        _pass = 0;
        _fail = 0;

        PhaseThresholds t = new PhaseThresholds();
        PhaseMachine m = new PhaseMachine(t);

        Console.WriteLine();
        Console.WriteLine("阶段判定");
        Check("AE 不存在 → 空闲", m.Classify(null) == Phase.Idle);
        Check("AE 未运行 → 空闲", m.Classify(AeSignals.Absent) == Phase.Idle);
        Check("启动 10 秒内 → 启动中",
            m.Classify(Ae(1, 10, 0, uptime: 10)) == Phase.Launching,
            "uptime=10");
        Check("出现两个 AfterFX → 渲染",
            m.Classify(Ae(2, 5, 0)) == Phase.Rendering,
            "并发帧渲染会派生子进程");
        Check("CPU 65% → 渲染",
            m.Classify(Ae(1, 65, 0)) == Phase.Rendering);
        Check("CPU 低但私有提交暴涨 → 渲染",
            m.Classify(Ae(1, 5, 50)) == Phase.Rendering,
            "斜率 50 MB/s");
        Check("前台 + CPU 30% → 预览缓存",
            m.Classify(Ae(1, 30, 0, fg: true)) == Phase.Caching);
        Check("CPU 5% → 编辑", m.Classify(Ae(1, 5, 0)) == Phase.Steady);

        Console.WriteLine();
        Console.WriteLine("策略表不变量");
        foreach (Intent intent in new[] { Intent.Smooth, Intent.Render })
        {
            foreach (Phase p in Enum.GetValues<Phase>())
            {
                PhasePolicy pol = PolicyTable.For(intent, p);
                Check($"{intent}/{p} 不回收剪辑软件", pol.AllowTrimEditor == false);
            }
        }
        Check("渲染阶段必带预检", PolicyTable.For(Intent.Smooth, Phase.Rendering).RunPreflight);
        Check("空闲阶段不做预检", !PolicyTable.For(Intent.Smooth, Phase.Idle).RunPreflight);

        foreach (Phase p in Enum.GetValues<Phase>())
        {
            PhasePolicy pol = PolicyTable.For(Intent.Smooth, p);
            bool ok = pol.BackgroundMemoryPriority < pol.EditorMemoryPriority;
            Check($"{p} 后台优先级低于剪辑软件", ok,
                $"{pol.BackgroundMemoryPriority} < {pol.EditorMemoryPriority}");
        }

        foreach (Phase p in Enum.GetValues<Phase>())
        {
            PhasePolicy pol = PolicyTable.For(Intent.Smooth, p);
            Check($"{p} 有可解释的理由", !string.IsNullOrWhiteSpace(pol.Rationale));
        }

        Console.WriteLine();
        Console.WriteLine("预渲染排序");
        PlanReport rep = new PlanReport
        {
            comps = new List<PlanComp>
            {
                new PlanComp { name = "root", used = 0, weight = 999 },
                new PlanComp { name = "a", used = 2, weight = 50 },
                new PlanComp { name = "b", used = 1, weight = 90 }
            }
        };
        List<PlanComp> ranked = Plan.Rank(rep, 5);
        Check("排除没有被引用的根合成", ranked.Count == 2 && !ranked.Exists(c => c.used == 0));
        Check("按权重从高到低", ranked[0].name == "b" && ranked[1].name == "a");
        Check("全是根合成时不再过滤", Plan.Rank(new PlanReport
        {
            comps = new List<PlanComp> { new PlanComp { name = "x", used = 0, weight = 1 } }
        }, 5).Count == 1);

        Console.WriteLine();
        Console.WriteLine("其它");
        Config cfg = new Config();
        int rec = Preflight.RecommendFrames(cfg);
        Check("推荐并发路数在合理区间", rec >= 2 && rec <= Math.Max(2, cfg.MaxConcurrentFrames),
            $"{Environment.ProcessorCount} 线程 → {rec} 路");
        Check("意图默认是流畅", new Config().Intent == Intent.Smooth);
        Check("保护名单包含系统进程", cfg.IsProtected("csrss", null) && cfg.IsProtected("svchost", null));
        Check("保护名单不含剪辑软件", !cfg.IsProtected("AfterFX", null));

        Console.WriteLine();
        Console.WriteLine($"通过 {_pass}，失败 {_fail}");
        Console.WriteLine();
        return _fail == 0 ? 0 : 1;
    }
}
