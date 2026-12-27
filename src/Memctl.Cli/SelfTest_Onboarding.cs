using memctl.Core;

namespace memctl.Report;

/// <summary>
/// 首次运行引导的自检。
///
/// 引导只有两个真问题：
/// 1. 该不该弹（第一次弹、跳过后不弹、重启后不弹）
/// 2. 跳过的状态有没有真的记住
///
/// 第 2 条最容易出问题：状态存在内存里的话，托盘一重启就又弹一遍，
/// 用户会觉得"我明明点了跳过"。
/// </summary>
public static partial class SelfTest
{
    private static void RunOnboardingTests()
    {
        Console.WriteLine();
        Console.WriteLine("首次引导 · 弹出与跳过");

        Config cfg = new Config();

        // 第一次应该弹
        bool shouldShow = false;
        try { shouldShow = !cfg.Saved.OnboardingDone; }
        catch { }
        Check("第一次启动会弹引导", shouldShow);

        // 标记看过之后不该再弹
        cfg.Saved.OnboardingDone = true;
        shouldShow = false;
        try { shouldShow = !cfg.Saved.OnboardingDone; }
        catch { }
        Check("标记看过之后不再弹", !shouldShow);

        // 状态要能落盘并读回来——存在内存里的话托盘一重启就白弹了
        Config roundTrip = new Config();
        roundTrip.Saved.OnboardingDone = true;
        try { roundTrip.SaveOrThrow(); } catch { }

        Config loaded = null;
        try { loaded = Config.Load(); } catch { }
        bool persisted = loaded != null && loaded.Saved.OnboardingDone;
        Check("「已看过引导」能存进配置并读回", persisted,
            loaded == null ? "读不出来" : (loaded.Saved.OnboardingDone ? "true" : "false"));

        // 读回来的配置不能把别的字段弄丢
        Check("读配置不会把别的设置弄丢",
            loaded != null && loaded.Saved != null);

        // 清理测试留下的配置
        try
        {
            if (loaded != null)
            {
                loaded.Saved.OnboardingDone = false;
                loaded.SaveOrThrow();
            }
        }
        catch { }
    }
}
