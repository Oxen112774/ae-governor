using memctl.Core;

namespace memctl.Report;

/// <summary>
/// 性能优化的自检。
///
/// 覆盖三块：
/// 1. 限额的决策（该动谁、不该动谁、上限取多少）
/// 2. EcoQoS 的决策
/// 3. 基线的序列化与对比（尤其是"差异太小就不给结论"这条）
///
/// 这些逻辑是整个性能优化里唯一有判断力的部分，
/// 写错了不会崩、只会默默做出错误决策——所以必须全覆盖。
/// </summary>
public static partial class SelfTest
{
    private static void RunPerfTests()
    {
        Console.WriteLine();
        Console.WriteLine("性能优化 · 限额决策");

        // ── 不该动的情形 ──
        PerfPolicy.Decision d;

        d = PerfPolicy.DecideForLimit(true, false, false, 2000, 60, 2000, 500, 512, 20, 180);
        Check("剪辑软件不限额", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForLimit(false, true, false, 2000, 60, 2000, 500, 512, 20, 180);
        Check("受保护进程不碰", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForLimit(false, false, true, 2000, 60, 2000, 500, 512, 20, 180);
        Check("前台程序不限额", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForLimit(false, false, false, 50, 60, 50, 500, 512, 20, 180);
        Check("占用太小的不管", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForLimit(false, false, false, 2000, 5, 2000, 500, 512, 20, 180);
        Check("刚动过的先等等", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForLimit(false, false, false, 2000, 60, 2000, 500, 0, 20, 180);
        Check("上限为 0 表示功能关着", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForLimit(false, false, false, 2000, 60, 2000, 4096, 512, 20, 180);
        Check("内存还够多时不限额（避免提前制造缺页）", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForLimit(false, false, false, 300, 60, 3000, 500, 512, 20, 180);
        Check("提交量远超工作集时不限额（它在用页面文件，限工作集没用）", !d.Apply, d.Reason);

        // ── 该动的情形 ──
        d = PerfPolicy.DecideForLimit(false, false, false, 2000, 60, 2000, 500, 512, 20, 180);
        Check("空闲的大进程会被限额", d.Apply, d.Reason);
        Check("限额值就是配置里的上限", d.CapMB == 512, d.CapMB + " MB");
        Check("限额的理由写清了动了谁", d.Reason.Contains("2000"), d.Reason);

        // 上限比当前占用还大 → 等于没限，不该动
        d = PerfPolicy.DecideForLimit(false, false, false, 300, 60, 300, 500, 512, 20, 180);
        Check("上限大于当前占用等于没限，不动", !d.Apply, d.Reason);

        // 上限被压到 64 MB 以下 → 抬到 64，避免抖到比不限还慢
        d = PerfPolicy.DecideForLimit(false, false, false, 2000, 60, 2000, 500, 16, 20, 180);
        Check("过低的上限被抬到 64 MB 地板（限太狠会抖）", d.Apply && d.CapMB == 64, d.CapMB + " MB");

        Console.WriteLine();
        Console.WriteLine("性能优化 · 效率模式决策");

        d = PerfPolicy.DecideForEcoQos(true, false, false, 2000, 60, 20, 180);
        Check("剪辑软件不降频", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForEcoQos(false, true, false, 2000, 60, 20, 180);
        Check("受保护进程不碰", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForEcoQos(false, false, true, 2000, 60, 20, 180);
        Check("前台程序不降频", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForEcoQos(false, false, false, 50, 60, 20, 180);
        Check("占用太小的不降频", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForEcoQos(false, false, false, 2000, 5, 20, 180);
        Check("刚动过的先等等", !d.Apply, d.Reason);

        d = PerfPolicy.DecideForEcoQos(false, false, false, 2000, 60, 20, 180);
        Check("空闲的大进程会进效率模式", d.Apply, d.Reason);

        Console.WriteLine();
        Console.WriteLine("性能优化 · 基线对比");

        // 差异小于 5% → 不给结论
        Check("差异 2% 不算有效结论",
            !PerfPolicy.Compare.IsMeaningful(100, 102));
        Check("差异 5% 算有效结论",
            PerfPolicy.Compare.IsMeaningful(100, 95));
        Check("变快算改善",
            PerfPolicy.Compare.Diff(100, 80).Improved);
        Check("变慢不算改善",
            !PerfPolicy.Compare.Diff(100, 130).Improved);
        Check("结论里写得出百分比",
            PerfPolicy.Compare.Diff(100, 80).Verdict.Contains("20"),
            PerfPolicy.Compare.Diff(100, 80).Verdict);
        Check("差异太小时结论是「看不出差别」",
            PerfPolicy.Compare.Diff(100, 101).Verdict.Contains("看不出"),
            PerfPolicy.Compare.Diff(100, 101).Verdict);

        // 序列化往返：存下来再读回来，数值必须一模一样
        Bench.Result orig = new Bench.Result
        {
            TotalBytes = 201326592,
            WriteMs = 1234.5678,
            ReadMs = 2345.6789,
            ReadFaults = 12345,
            ReadBytesFromDisk = 201326592,
            MinAvailMB = 3456.7,
            PeakCommitMB = 7890.1,
            Valid = true
        };
        string text = Bench.Serialize(orig);
        bool roundTrip = false;
        try
        {
            string tmp = Path.Combine(Path.GetTempPath(), "memctl-bench-selftest.txt");
            File.WriteAllText(tmp, text);
            Bench.Result back = Bench.Deserialize(tmp);
            try { File.Delete(tmp); } catch { }
            roundTrip = back != null
                && Math.Abs(back.WriteMs - orig.WriteMs) < 0.001
                && Math.Abs(back.ReadMs - orig.ReadMs) < 0.001
                && back.ReadFaults == orig.ReadFaults
                && Math.Abs(back.MinAvailMB - orig.MinAvailMB) < 0.01
                && Math.Abs(back.PeakCommitMB - orig.PeakCommitMB) < 0.01
                && back.TotalBytes == orig.TotalBytes;
        }
        catch { }
        Check("基线存下来再读回来，数值一致", roundTrip);

        // 对比表里该有的行
        string table = Bench.Compare(orig, orig);
        Check("对比表里有读回耗时这一行", table.Contains("读回耗时"), null);
        Check("差异为零时给的是「看不出差别」", table.Contains("看不出差别"), null);

        // 读不到基线时返回 null，而不是半份数据
        Check("读不到基线时返回 null", Bench.Deserialize("/tmp/memctl-no-such-bench-file.txt") == null);

        Console.WriteLine();
        Console.WriteLine("性能优化 · 干扰项体检");

        // 这些检查在非 Windows 上会读不到状态，但必须返回一条"无法判定"，
        // 不能抛异常、也不能给一个编造的状态。
        List<GuardItem> items = null;
        bool noThrow = true;
        try { items = Interference.Run(new Config(), null); }
        catch { noThrow = false; }
        Check("干扰项体检不抛异常", noThrow);
        Check("干扰项体检有产出", items != null && items.Count > 0,
            items == null ? "null" : items.Count + " 项");

        bool allHaveText = items != null &&
            items.All(i => !string.IsNullOrWhiteSpace(i.Title) && !string.IsNullOrWhiteSpace(i.Actual));
        Check("每一项都有标题和实测说明", allHaveText);

        // 读不到状态时必须是"无法判定"，不能编一个状态出来
        bool honest = items != null &&
            items.Where(i => i.Actual.Contains("无法判定")).All(i => i.Level == GuardLevel.Info);
        Check("读不到状态时降级成参考级，不报错", honest);
    }
}
