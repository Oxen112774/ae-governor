using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// 渲染前预检。全部基于可观测事实，不做体积估算之类的猜测——
/// 猜错了反而会误导用户。
/// </summary>
public static class Preflight
{
    /// <summary>推荐并发路数：线程数的四分之一最稳，插件越重越该往下压。</summary>
    public static int RecommendFrames(Config cfg)
    {
        int threads = Environment.ProcessorCount;
        int n = Math.Max(2, threads / 4);
        return Math.Min(n, Math.Max(2, cfg.MaxConcurrentFrames));
    }

    public static List<ActionRecord> Check(Config cfg, Sample sample, AeSignals ae, AEPrefs prefs)
        => Check(cfg, sample, ae, prefs, null);

    /// <summary>
    /// 渲染前预检。guardReport 传进来时复用其中的环境预检结果，
    /// 不再重跑一遍 EnvCheck——那玩意要起 reg.exe、扫插件目录，
    /// 面板里每 30 秒已经跑过一次 Guard.Run 了。
    /// </summary>
    public static List<ActionRecord> Check(Config cfg, Sample sample, AeSignals ae, AEPrefs prefs,
        GuardReport guardReport)
    {
        List<ActionRecord> list = new List<ActionRecord>();
        Snapshot s = sample?.System ?? new Snapshot();

        void Add(string reason, bool blocking = false) =>
            list.Add(new ActionRecord
            {
                Kind = ActionKind.Preflight,
                Target = "",
                Reason = reason,
                Blocking = blocking
            });

        // 1. 并发渲染路数——这是 AE 内存放大的头号来源
        if (prefs != null)
        {
            string on = prefs.Get("Concurrent Frame Rendering", "Enable Concurrent Frame Renders");
            string n = prefs.Get("Concurrent Frame Rendering", "Number of Concurrent Frame Renders");
            bool enabled = on == "01" || on == "1";
            int recommend = RecommendFrames(cfg);

            if (enabled && (n == "-1" || string.IsNullOrEmpty(n)))
                Add($"并发渲染是自动模式，会在 {Environment.ProcessorCount} 线程上开到约 {Math.Max(2, Environment.ProcessorCount - 2)} 路。" +
                    $"建议改成固定 {recommend} 路：memctl ae --mfr={recommend}");
            else if (enabled && int.TryParse(n, out int cur) && cur > recommend * 2)
                Add($"并发渲染设成 {cur} 路，超过建议值 {recommend} 的两倍，插件每路各持帧缓存，内存是按路数叠加的。" +
                    $"建议 memctl ae --mfr={recommend}");
            else if (!enabled)
                Add("并发渲染已关闭，渲染会慢一些，但内存占用最可控。");
        }

        // 2. 提交内存余量
        if (s.CommitFreeGB < cfg.MinCommitHeadroomGB)
            Add($"提交内存只剩 {s.CommitFreeGB:F1} GB（低于 {cfg.MinCommitHeadroomGB:F1} GB 的警戒线）。" +
                "现在开渲有较大概率直接抛内存错误。", blocking: true);

        // 3. 物理可用
        if (s.AvailGB < 1.0)
            Add($"物理内存可用只有 {s.AvailGB:F2} GB。渲染第一帧就可能开始剧烈换页。", blocking: true);

        // 4. 各盘剩余空间
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                double free = d.AvailableFreeSpace / 1073741824.0;
                if (free < cfg.MinDiskFreeGB)
                    Add($"{d.Name} 只剩 {free:F1} GB。如果输出或缓存落在这个盘上，中途写盘失败会直接毁掉整段渲染。",
                        blocking: free < 2);
            }
            catch { }
        }

        // 5. 页文件位置
        string[] pfs = AEPrefs.FindPagefiles();
        foreach (string pf in pfs)
        {
            if (Native.IsSeekPenaltyDevice(pf[0]))
                Add($"页文件在机械盘 {pf} 上。渲染时内存一旦不够，换页就是纯等待。");
        }

        // 6. 环境预检（页文件过小 / 缓存盘 / 版本 / 插件冲突 / 显卡环境）
        //    插件数量检查已挪进 EnvCheck，这里不再重复出一份
        //    guardReport 里有现成的环境预检项就直接用，避免同一轮跑两遍。
        List<GuardItem> envItems = null;
        if (guardReport != null && guardReport.Items != null)
        {
            envItems = guardReport.Items.FindAll(x =>
                x != null && (x.Title == "页文件" || x.Title == "磁盘缓存空间" ||
                              x.Title == "AE 版本" || x.Title == "AE 版本 · 字体阻断" ||
                              x.Title == "插件冲突" || x.Title == "显卡环境"));
        }
        if (envItems == null)
            envItems = EnvCheck.Run(cfg, s, sample?.Gpu, prefs, new GuardReport());

        foreach (GuardItem item in envItems)
        {
            if (item.Level == GuardLevel.Warn)
                Add(item.Title + "：" + item.Actual + (string.IsNullOrEmpty(item.Advice) ? "" : "。" + item.Advice));
            else if (item.Level == GuardLevel.Fatal)
                Add(item.Title + "：" + item.Actual + (string.IsNullOrEmpty(item.Advice) ? "" : "。" + item.Advice), blocking: true);
        }

        if (list.Count == 0) Add("没有发现渲染前需要处理的问题。");
        return list;
    }
}
