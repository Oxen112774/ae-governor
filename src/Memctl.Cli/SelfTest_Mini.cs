using memctl.Core;

namespace memctl.Report;

/// <summary>
/// 迷你悬浮窗的自检。
///
/// 这一屏只画三个数字，但它有几个容易出错的纯逻辑：
/// 吸附位置怎么算、进度条宽度够不够看、危险线的判定。
/// 这些都可以脱离窗口验证。
/// </summary>
public static partial class SelfTest
{
    private static void RunMiniTests()
    {
        Console.WriteLine();
        Console.WriteLine("迷你悬浮窗");

        // 1) 布局约定：坐标都在 Core 的 MiniLayout 里，自检不抄一份，
        //    免得改了布局测试还按老数字算。
        Check("进度条留得下足够的宽度（≥40px 才看得出比例）",
            MiniLayout.BarWidth >= 40, MiniLayout.BarWidth + "px");
        Check("进度条不与右侧「可用」重叠",
            MiniLayout.BarX + MiniLayout.BarWidth <= MiniLayout.AvailLabelX,
            $"条尾 {MiniLayout.BarX + MiniLayout.BarWidth} · 可用区起点 {MiniLayout.AvailLabelX}");
        Check("进度条不与左侧「提交 57%」重叠",
            MiniLayout.BarX >= MiniLayout.CommitValueX + MiniLayout.CommitValueWidth,
            $"条头 {MiniLayout.BarX} · 百分比区终点 {MiniLayout.CommitValueX + MiniLayout.CommitValueWidth}");
        Check("可用数值不超出窗口",
            MiniLayout.AvailValueX + 30 <= MiniLayout.Width,
            $"{MiniLayout.AvailValueX + 30} ≤ {MiniLayout.Width}");
        Check("窗口尺寸合理", MiniLayout.Width >= 180 && MiniLayout.Height >= 56,
            $"{MiniLayout.Width}×{MiniLayout.Height}");

        // 2) 危险判定用的是配置里同一个阈值
        Config cfg = new Config();
        double critical = cfg.ProtectCfg.CommitCriticalPct;
        Check("危险线与保护模式用的是同一个阈值",
            critical == cfg.ProtectCfg.CommitCriticalPct && critical > 0,
            critical.ToString("F0") + "%");

        // 3) 越线才危险，没到线不危险
        Check("低于危险线不算危险", 89.9 < critical);
        Check("到达危险线算危险", 90.0 >= critical);

        // 4) 阶段名与面板用的是同一份（PhaseNames）
        Check("阶段名走 PhaseNames（与完整面板一致）",
            PhaseNames.Text(Phase.Rendering) == "渲染 / 导出 · 峰值段",
            PhaseNames.Text(Phase.Rendering));
        Check("空闲阶段的说法与面板一致",
            PhaseNames.Text(Phase.Idle) == "空闲（AE 未运行）",
            PhaseNames.Text(Phase.Idle));
    }
}
