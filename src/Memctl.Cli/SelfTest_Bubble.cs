using memctl.Core;

namespace memctl.Report;

/// <summary>
/// 动作气泡的自检。
///
/// 气泡是最容易变成骚扰的功能，所以这几条规则必须锁死：
/// 冷却期内不重复弹、拒绝过的不再弹、拒绝不会因为冷却过期而失效。
///
/// 另外还要验两条硬门槛：斜率不够高不弹、提交内存不紧张不弹——
/// 宁可漏报也不能误报，一条假警报会让用户对后面所有真警报都失去信任。
/// </summary>
public static partial class SelfTest
{
    private static void RunBubbleTests()
    {
        Console.WriteLine();
        Console.WriteLine("动作气泡 · 触发与冷却");

        BubbleTracker tracker = new BubbleTracker();
        DateTime t0 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

        // ── 门槛：两个条件都满足才提示 ──
        Actions.Suggestion s = BubblePolicy.Decide(
            new Config(), null, 60, 85, 8, 4, false, t0, tracker);
        Check("斜率高且提交紧张 → 弹", s != null);

        s = BubblePolicy.Decide(
            new Config(), null, 10, 85, 8, 4, false, t0, tracker);
        Check("斜率不够高 → 不弹", s == null);

        s = BubblePolicy.Decide(
            new Config(), null, 60, 50, 8, 4, false, t0, tracker);
        Check("提交内存不紧张 → 不弹", s == null);

        s = BubblePolicy.Decide(
            new Config(), null, 60, 85, 8, 4, false, t0, tracker);
        Check("冷却期内不重复弹", s == null);

        s = BubblePolicy.Decide(
            new Config(), null, 60, 85, 8, 4, false, t0.AddMinutes(31), tracker);
        Check("冷却期过后可以再弹", s != null);

        // ── 拒绝 ──
        tracker = new BubbleTracker();
        s = BubblePolicy.Decide(new Config(), null, 60, 85, 8, 4, false, t0, tracker);
        Check("首次会弹", s != null);

        tracker.Reject("mem.pressure");
        s = BubblePolicy.Decide(new Config(), null, 60, 85, 8, 4, false, t0.AddHours(3), tracker);
        Check("拒绝之后即使冷却过期也不再弹", s == null);
        Check("拒绝状态可查询", tracker.IsRejected("mem.pressure"));

        // 拒绝一条不影响另一条
        tracker = new BubbleTracker();
        tracker.Reject("mem.pressure");
        s = BubblePolicy.Decide(new Config(), null, 60, 85, 8, 4, true, t0, tracker);
        Check("拒绝一条不影响其它建议（干扰项仍可弹）", s != null);

        // ── 关闭 ≠ 拒绝 ──
        tracker = new BubbleTracker();
        tracker.Dismiss("mem.pressure");
        s = BubblePolicy.Decide(new Config(), null, 60, 85, 8, 4, false, t0, tracker);
        Check("Dismiss 只是这次不说，不是永久拒绝", s != null);

        Console.WriteLine();
        Console.WriteLine("动作气泡 · 建议内容");

        // 建议必须带可执行动作，且每个动作都能说清点了会发生什么
        Config cfg = new Config();
        Actions.Suggestion mem = Actions.MemoryPressure(cfg, null, 60, 85, 8, 4);
        Check("内存压力建议有动作", mem.Actions.Count > 0);
        Check("每个动作都有按钮文案",
            mem.Actions.All(a => !string.IsNullOrWhiteSpace(a.Label)));
        Check("每个动作都有详细说明",
            mem.Actions.All(a => !string.IsNullOrWhiteSpace(a.Detail)));
        Check("有「以后别提醒」的出口",
            mem.Actions.Any(a => a.IsReject));

        // 按钮文案必须说清"点了会发生什么"——
        // 「确定」「是」这种没信息量的字眼不合格。
        bool informative = mem.Actions
            .Where(a => !a.IsReject)
            .All(a => a.Label.Length > 4 && (a.Label.Contains("→") || a.Label.Contains("降") ||
                                            a.Label.Contains("切") || a.Label.Contains("关") ||
                                            a.Label.Contains("停") || a.Label.Contains("打开")));
        Check("按钮文案说清了点了会发生什么", informative,
            string.Join(" / ", mem.Actions.Select(a => a.Label)));

        // 不可用的动作要给出原因，而不是默默消失
        Actions.Action blocked = new Actions.Action
        {
            Label = "改 AE 偏好",
            Unavailable = () => "AE 正在运行，改了会被覆盖。"
        };
        Check("做不了的动作能说出原因",
            blocked.BlockReason() != null && blocked.BlockReason().Contains("覆盖"));

        Actions.Action available = new Actions.Action { Label = "能做的事" };
        Check("能做的动作没有阻碍原因", available.BlockReason() == null);

        // 检查器抛异常时不该把整个气泡搞崩
        Actions.Action throwing = new Actions.Action
        {
            Label = "会抛异常的动作",
            Unavailable = () => throw new InvalidOperationException("炸了")
        };
        Check("阻碍检查抛异常时被兜住", throwing.BlockReason() != null);

        Console.WriteLine();
        Console.WriteLine("动作气泡 · 按钮排布");

        // 气泡是自绘窗体，非 Windows 上跑不起来，
        // 所以排布算法必须能脱离窗口验证。
        List<int> widths = new List<int> { 120, 180, 90, 200 };
        List<BubbleLayout.Placed> laid = BubbleLayout.Arrange(
            widths, contentWidth: 360, leftPad: 16, topY: 100,
            buttonHeight: 30, rowGap: 8, buttonGap: 8);

        Check("按钮都摆下了", laid.Count == widths.Count);
        Check("第一个按钮在左边距上", laid[0].X == 16, laid[0].X + "");
        Check("第一个按钮在起始行上", laid[0].Y == 100, laid[0].Y + "");

        // 不许有任何按钮溢出右边界
        bool noOverflow = laid.All(p => p.X + p.Width <= 16 + 360);
        Check("没有按钮溢出右边界", noOverflow,
            string.Join(" ", laid.Select(p => p.X + "+" + p.Width)));

        // 不许有按钮重叠
        bool noOverlap = true;
        for (int i = 0; i < laid.Count; i++)
            for (int j = i + 1; j < laid.Count; j++)
            {
                if (laid[i].X + laid[i].Width <= laid[j].X) continue;
                if (laid[j].X + laid[j].Width <= laid[i].X) continue;
                if (laid[i].Y + laid[i].Height <= laid[j].Y) continue;
                if (laid[j].Y + laid[j].Height <= laid[i].Y) continue;
                noOverlap = false;
            }
        Check("按钮之间不重叠", noOverlap);

        // 换行时新行从左边距开始
        bool wrapped = laid.Any(p => p.Y > 100);
        Check("放不下时换行了", wrapped);

        // 每一行的第一个按钮都要在左边距——右边才不参差。
        // 注意不是"所有换行后的按钮都在左边距"：一行里可以放好几个，
        // 只有第一个贴左边。
        bool eachRowStartsAtLeft = true;
        foreach (var row in laid.GroupBy(p => p.Y))
        {
            int minX = row.Min(p => p.X);
            if (minX != 16) { eachRowStartsAtLeft = false; break; }
        }
        Check("每一行的第一个按钮都贴左边（右边不参差）", eachRowStartsAtLeft,
            string.Join(" / ", laid.Select(p => p.Y + ":" + p.X)));

        // 宽度超过整行的按钮要被压到整行宽
        List<BubbleLayout.Placed> wide = BubbleLayout.Arrange(
            new List<int> { 500 }, 360, 16, 100, 30, 8, 8);
        Check("超宽按钮被压到整行宽度，不会溢出", wide.Count == 1 && wide[0].Width == 360,
            wide.Count > 0 ? wide[0].Width + "" : "none");

        // 总高度要把最后一行的按钮高度算进去
        int h = BubbleLayout.TotalHeight(laid, 100, 30, 16);
        int lastBottom = laid[laid.Count - 1].Y + laid[laid.Count - 1].Height;
        Check("总高度覆盖了最后一行按钮", h >= lastBottom + 16, h + " vs " + lastBottom);

        // 空按钮列表不该崩
        Check("没有按钮时也能算高度",
            BubbleLayout.TotalHeight(BubbleLayout.Arrange(new List<int>(), 360, 16, 100, 30, 8, 8),
                100, 30, 16) == 116);
    }
}
