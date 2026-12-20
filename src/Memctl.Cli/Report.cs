using System.Globalization;
using memctl.Core;
using memctl.Probe;

namespace memctl.Report;

public static class Report
{
    private const int W = 74;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string G(double v) => v.ToString("F2", Inv);

    public static void Rule() => Console.WriteLine(new string('─', W));

    public static void Head(string title)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write(title);
        Console.ResetColor();
        Console.WriteLine();
    }

    private static string Bar(double pct, int width)
    {
        int filled = (int)Math.Round(Math.Clamp(pct, 0, 100) / 100.0 * width);
        return new string('█', filled) + new string('░', width - filled);
    }

    /// <summary>按终端显示宽度补空格（中文等全角字符占 2 列），让中文列对齐。</summary>
    private static string PadCells(string text, int cells)
    {
        text ??= "";
        int width = 0;
        foreach (char ch in text) width += ch >= 0x2E80 ? 2 : 1;
        return width >= cells ? text : text + new string(' ', cells - width);
    }

    private static ConsoleColor PctColor(double pct) =>
        pct >= 95 ? ConsoleColor.Red :
        pct >= 88 ? ConsoleColor.Yellow :
        pct >= 75 ? ConsoleColor.DarkYellow : ConsoleColor.Green;

    public static (string text, ConsoleColor color) PhaseText(Phase p) => p switch
    {
        Phase.Idle => (PhaseNames.Text(Phase.Idle), ConsoleColor.DarkGray),
        Phase.Launching => (PhaseNames.Text(Phase.Launching), ConsoleColor.Yellow),
        Phase.Steady => (PhaseNames.Text(Phase.Steady), ConsoleColor.Green),
        Phase.Caching => (PhaseNames.Text(Phase.Caching), ConsoleColor.Cyan),
        Phase.Rendering => (PhaseNames.Text(Phase.Rendering), ConsoleColor.Red),
        _ => (PhaseNames.Text(p), ConsoleColor.Gray)
    };

    public sealed class GroupRow
    {
        public string name;
        public int count;
        public int pid;
        public double ws;
        public double priv;
        public bool editor;
        public bool foreground;
        public double ratio => ws <= 0 ? 0 : priv / ws;
    }

    public static List<GroupRow> Group(List<ProcEntry> procs)
    {
        Dictionary<string, GroupRow> map = new Dictionary<string, GroupRow>(StringComparer.OrdinalIgnoreCase);
        List<GroupRow> order = new List<GroupRow>();
        foreach (ProcEntry p in procs)
        {
            if (!map.TryGetValue(p.Name, out GroupRow r))
            {
                r = new GroupRow { name = p.Name, pid = p.Pid, editor = p.IsEditor };
                map[p.Name] = r;
                order.Add(r);
            }
            r.count++;
            r.ws += p.WorkingSetMB;
            r.priv += p.PrivateMB;
            if (p.IsForeground) r.foreground = true;
            if (p.IsEditor) r.editor = true;
        }
        order.Sort((a, b) => b.ws.CompareTo(a.ws));
        return order;
    }

    public static void Budget(Config cfg, BudgetReport r, BudgetRequest req)
    {
        Console.WriteLine();
        Head("内存预算");
        Rule();
        Console.WriteLine($"  工程规格   {req.Width}×{req.Height} @ {req.Depth}bpc  {req.Fps:F0} fps  {req.Layers} 层");
        Console.WriteLine($"  系统内存   {r.TotalGB:F1} GB   留给系统 {r.ReserveGB:F1} GB   能给 AE {r.AvailableGB:F1} GB");
        Console.WriteLine($"  单帧体积   {r.FrameMB:F1} MB   可缓存约 {r.CacheFrames:F0} 帧 / {r.CacheSeconds:F0} 秒预览");
        Rule();

        Console.Write("  评估结果   ");
        Console.ForegroundColor = r.Verdict switch
        {
            "严重超预算" => ConsoleColor.Red,
            "吃紧" => ConsoleColor.Yellow,
            "可用" => ConsoleColor.Green,
            _ => ConsoleColor.Cyan
        };
        Console.Write(r.Verdict);
        Console.ResetColor();
        Console.WriteLine($"   建议预览 1/{r.PreviewDivisor} 分辨率，并发 {r.MaxFrames} 路");
        Rule();

        Console.WriteLine("  数据");
        foreach (string n in r.Notes) Console.WriteLine("    · " + n);
        Console.WriteLine();
        Console.WriteLine("  做法（按收益排序）");
        int i = 1;
        foreach (string a in r.Actions) Console.WriteLine($"    {i++}. " + a);
        Console.WriteLine();
        Console.WriteLine("  说明：单帧体积是精确计算；可缓存秒数是量级估算，系数见 Budget.cs 注释。");
        Console.WriteLine();
    }

    public static void Plan(Config cfg, PlanReport r)
    {
        Console.WriteLine();
        Head("预渲染清单");
        Rule();
        Console.WriteLine("  工程   " + (r.project ?? "(未知)"));
        Console.WriteLine("  合成   " + (r.comps?.Count ?? 0) + " 个");
        Rule();

        List<PlanComp> ranked = memctl.Core.Plan.Rank(r, 8);
        if (ranked.Count == 0)
        {
            Console.WriteLine("  这份工程里没有可分析的合成。");
            Console.WriteLine();
            return;
        }

        bool nested = ranked.Exists(c => c.used >= 1);
        Console.WriteLine(nested
            ? "  按权重排序（只列被其它合成引用的，根合成整体预渲染没有意义）"
            : "  按权重排序（没有发现嵌套合成，下面全是根合成，仅供参考）");
        Console.WriteLine();

        int i = 1;
        foreach (PlanComp c in ranked)
        {
            Console.ForegroundColor = i <= 3 ? ConsoleColor.Cyan : ConsoleColor.DarkGray;
            Console.Write($"   {i++,2}. {c.name,-24}");
            Console.ResetColor();
            Console.WriteLine($" 权重 {c.weight,7:F1}  |  {c.layers} 层 / {c.effects} 效果 / 重 {c.heavy} / 引用 {c.used}");
        }

        Rule();
        Console.WriteLine("  怎么做");
        Console.WriteLine("    先渲排在前面的 1～2 个，把输出的中间素材替换掉原来的预合成，再看一次预算。");
        Console.WriteLine("    一次只动一个，否则出了问题不知道该归因到谁。");
        Console.WriteLine();
        Console.WriteLine("  权重 = 重效果权重之和 + 效果数 × 0.6 + 图层数 × 0.4，是排序用的相对值，不是内存预测。");
        Console.WriteLine();
    }

    public static void PlanScan(string path, bool compressed, long bytes, List<PlanHit> hits)
    {
        Console.WriteLine();
        Head("工程体检（不打开 AE）");
        Rule();
        Console.WriteLine("  文件   " + path);
        string sizeText = bytes < 1048576
            ? $"{bytes / 1024.0:F0} KB"
            : $"{bytes / 1048576.0:F1} MB";
        Console.WriteLine($"  大小   {sizeText}（解压后）" + (compressed ? "，gzip 压缩" : "，未压缩"));
        Rule();

        if (hits.Count == 0)
        {
            Console.WriteLine("  没有命中任何已知的重负载效果特征。");
            Console.WriteLine("  可能是工程本身很轻，也可能只是素材层——这种情况下预算评估更有参考价值。");
            Console.WriteLine();
            return;
        }

        Console.WriteLine("  命中的重负载特征");
        foreach (PlanHit h in hits)
        {
            Console.ForegroundColor = h.count >= 200 ? ConsoleColor.Yellow : ConsoleColor.DarkGray;
            Console.Write($"   {h.label,-22} {h.count,6} 处");
            Console.ResetColor();
            Console.WriteLine("   " + h.note);
        }
        Rule();
        Console.WriteLine("  注意：这是字符串特征命中次数，含预设与残留定义，不等于实际实例数，也定位不到具体合成。");
        Console.WriteLine("        要看准确的逐合成清单，用 memctl plan --emit 在 AE 里跑一次。");
        Console.WriteLine();
    }

    public static void Status(Config cfg, Outcome o)
    {
        Snapshot s = o.Sample.System;
        List<ProcEntry> procs = o.Sample.Procs;
        AeSignals ae = o.Sample.Ae;

        Console.WriteLine();
        Head("memctl · AE 全过程调度器");
        Console.WriteLine("  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "   " + Environment.MachineName
            + "   意图 " + (cfg.Intent == Intent.Render ? "尽快渲完" : "流畅地剪"));
        Rule();

        double physPct = s.TotalGB <= 0 ? 0 : s.UsedGB / s.TotalGB * 100;
        Console.Write("  物理内存   ");
        Console.ForegroundColor = PctColor(physPct);
        Console.Write(Bar(physPct, 22));
        Console.ResetColor();
        Console.WriteLine($"  {G(s.UsedGB)} / {G(s.TotalGB)} GB   可用 {G(s.AvailGB)} GB");

        Console.Write("  提交内存   ");
        Console.ForegroundColor = PctColor(s.CommitPct);
        Console.Write(Bar(s.CommitPct, 22));
        Console.ResetColor();
        Console.WriteLine($"  {G(s.CommitUsedGB)} / {G(s.CommitLimitGB)} GB   {s.CommitPct:F1}%");

        double pfGB = Math.Max(0, s.CommitLimitGB - s.TotalGB);
        string[] pfs = AEPrefs.FindPagefiles();
        if (pfs.Length == 0)
            Console.WriteLine("  页 文 件   未发现");
        foreach (string pf in pfs)
        {
            bool hdd = Native.IsSeekPenaltyDevice(pf[0]);
            Console.Write($"  页 文 件   {pf,-16} ≈ {G(pfGB)} GB   ");
            Console.ForegroundColor = hdd ? ConsoleColor.Yellow : ConsoleColor.Green;
            Console.WriteLine(hdd ? "机械盘（每次换页 = 一次寻道）" : "固态盘");
            Console.ResetColor();
        }

        GpuSample gpu = o.Sample.Gpu;
        GpuAdapter primary = gpu?.Primary;
        bool gpuKnown = gpu != null && gpu.Available && primary != null &&
                        primary.CapacityKnown && primary.UsageKnown && primary.DedicatedBytes > 0;
        if (gpuKnown)
        {
            Console.Write("  显存       ");
            Console.ForegroundColor = PctColor(primary.DedicatedPct);
            Console.Write(Bar(primary.DedicatedPct, 22));
            Console.ResetColor();
            Console.WriteLine($"  {G(primary.UsedGB)} / {G(primary.TotalGB)} GB   {primary.DedicatedPct:F1}%   {primary.Name}");
            if (gpu.AeKnown)
                Console.WriteLine($"  AE 显存    {gpu.AeDedicatedMB:F0} MB（AfterFX 全部进程专用显存合计）");
        }
        else
        {
            Console.WriteLine("  显存      无法判定（" + (gpu?.Source ?? "没有显存数据") + "）");
        }
        Rule();

        var (ptext, pcolor) = PhaseText(o.Phase);
        Console.Write("  当前阶段   ");
        Console.ForegroundColor = pcolor;
        Console.Write(ptext);
        Console.ResetColor();
        Console.WriteLine($"   ·   {o.Policy.Rationale}");
        Rule();

        if (o.Readings != null && o.Readings.Count > 0)
        {
            Console.WriteLine("  双阈值");
            foreach (PressureReading r in o.Readings)
            {
                Console.ForegroundColor = r.Level switch
                {
                    PressureLevel.Critical => ConsoleColor.Red,
                    PressureLevel.Watch => ConsoleColor.Yellow,
                    _ => ConsoleColor.Green
                };
                Console.Write($"    {PadCells(r.ResourceText, 8)} {PadCells(r.LevelText, 4)}");
                Console.ResetColor();
                Console.WriteLine("  " + r.Actual);
            }
            Rule();
        }

        if (ae.Exists)
        {
            Console.WriteLine("  AE 配置");
            AePanel(cfg, procs, false);
            Rule();
        }

        Console.WriteLine("  常驻内存前 8");
        int i = 0;
        foreach (GroupRow g in Group(procs))
        {
            if (i++ >= 8) break;
            Console.ForegroundColor = g.editor ? ConsoleColor.Cyan : ConsoleColor.DarkGray;
            Console.Write($"   {i,2}. {g.name,-22}");
            Console.ResetColor();
            Console.WriteLine($" 常驻 {g.ws,7:F0} MB   私有 {g.priv,8:F0} MB" + (g.count > 1 ? $"   ({g.count} 个)" : ""));
        }
        Rule();

        List<string> findings = BuildFindings(cfg, s, procs, ae);
        List<string> advice = new List<string>();
        if (o.Advice != null)
            foreach (ProtectAdvice a in o.Advice) advice.Add(a.Text);
        advice.AddRange(BuildAdvice(cfg, s, pfs, ae));

        Console.WriteLine("  判定");
        if (findings.Count == 0) Console.WriteLine("    · 目前没有明显问题");
        foreach (string f in findings) Console.WriteLine("    · " + f);
        Console.WriteLine();
        Console.WriteLine("  建议（按收益排序）");
        int n = 1;
        foreach (string a in advice) Console.WriteLine($"    {n++}. {a}");
        Console.WriteLine();
    }

    private static List<string> BuildFindings(Config cfg, Snapshot s, List<ProcEntry> procs, AeSignals ae)
    {
        List<string> f = new List<string>();
        ProtectThresholds th = cfg.ProtectCfg ?? new ProtectThresholds();

        if (s.CommitPct >= th.CommitCriticalPct)
            f.Add($"提交内存 {s.CommitPct:F1}%，距上限只剩 {G(s.CommitFreeGB)} GB，再涨就可能直接杀掉进程");
        else if (s.CommitPct >= th.CommitWarnPct)
            f.Add($"提交内存 {s.CommitPct:F1}%，已进入需要干预的区间");

        string[] pfs = AEPrefs.FindPagefiles();
        if (pfs.Length > 0 && Native.IsSeekPenaltyDevice(pfs[0][0]))
            f.Add("页文件在机械盘上，内存一紧张就变成持续等待磁盘");

        if (ae.Exists && ae.PrivateMB >= 600 && ae.WorkingSetMB > 0 && ae.PrivateMB / ae.WorkingSetMB >= 4)
            f.Add($"AE 私有提交 {ae.PrivateMB:F0} MB 而常驻仅 {ae.WorkingSetMB:F0} MB，" +
                  "大量页面已被推到页文件——工程/插件规模超出可用内存");

        AEPrefs ap = AEPrefs.Find(cfg);
        if (ap != null && ae.Exists)
        {
            string on = ap.Get("Concurrent Frame Rendering", "Enable Concurrent Frame Renders");
            string n = ap.Get("Concurrent Frame Rendering", "Number of Concurrent Frame Renders");
            if ((on == "01" || on == "1") && (n == "-1" || string.IsNullOrEmpty(n)))
                f.Add($"AE 并发渲染设为自动，{Environment.ProcessorCount} 线程下约开 " +
                      $"{Math.Max(2, Environment.ProcessorCount - 2)} 路，插件每路各自持帧缓存");
        }

        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                if (!d.Name.StartsWith("C", StringComparison.OrdinalIgnoreCase)) continue;
                double free = d.AvailableFreeSpace / 1073741824.0;
                if (free < 5) f.Add($"系统盘 C: 只剩 {free:F1} GB，Windows 自身会开始异常，临时文件也无处可写");
            }
            catch { }
        }

        return f;
    }

    private static List<string> BuildAdvice(Config cfg, Snapshot s, string[] pfs, AeSignals ae)
    {
        List<string> a = new List<string>();
        if (ae.Exists && ae.PrivateMB / Math.Max(1, ae.WorkingSetMB) >= 4)
            a.Add("先把后台闲置程序收一轮，AE 才有物理页可留");
        a.Add("常驻盯守：让后台在内存紧张时被优先淘汰，AE 始终留在物理内存里");
        if (pfs.Length > 0 && Native.IsSeekPenaltyDevice(pfs[0][0]))
            a.Add("页文件换成固定大小，避免边剪边扩造成的停顿");
        if (ae.Exists)
            a.Add("渲染前跑一次预检，把并发路数锁死——这是唯一能在开渲前拦住内存爆炸的时机");
        return a;
    }

    public static void AePanel(Config cfg, List<ProcEntry> procs, bool detailed)
    {
        AEPrefs prefs = AEPrefs.Find(cfg);
        if (prefs == null)
        {
            Console.WriteLine("    未找到 AE 偏好设置");
            return;
        }

        string mfrOn = prefs.Get("Concurrent Frame Rendering", "Enable Concurrent Frame Renders");
        string mfrN = prefs.Get("Concurrent Frame Rendering", "Number of Concurrent Frame Renders");
        string reserve = prefs.Get("Concurrent Frame Rendering", "Reserved CPU Power");
        string cacheOn = prefs.Get("Disk Cache Controls", "Enabled 2");
        string cacheDir = prefs.Get("Disk Cache Controls", "Folder 7");
        string cacheMax = prefs.Get("Disk Cache Controls", "Max Size 3");

        Console.WriteLine($"    AE {prefs.AeVersion}");

        List<ProcEntry> ae = procs.FindAll(p => string.Equals(p.Name, "AfterFX", StringComparison.OrdinalIgnoreCase));
        if (ae.Count > 0)
        {
            double ws = 0, priv = 0;
            foreach (ProcEntry p in ae) { ws += p.WorkingSetMB; priv += p.PrivateMB; }
            Console.WriteLine($"    进程       {ae.Count} 个  常驻 {ws:F0} MB   私有 {priv:F0} MB");
        }

        bool on = mfrOn == "01" || mfrOn == "1";
        string nText = (mfrN == "-1" || string.IsNullOrEmpty(mfrN)) ? "自动（按 CPU 线程开）" : mfrN + " 路";
        string rText = string.IsNullOrEmpty(reserve) ? "未设置" : reserve + "%";
        Console.Write($"    并发渲染   {(on ? "开启" : "关闭")} · 并发数 {nText} · 预留 CPU {rText}");
        if (on && (mfrN == "-1" || string.IsNullOrEmpty(mfrN)))
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.Write($"   ⚠ 约 {Math.Max(2, Environment.ProcessorCount - 2)} 路");
            Console.ResetColor();
        }
        Console.WriteLine();

        if (!string.IsNullOrEmpty(cacheDir))
        {
            string extra = "";
            try
            {
                DriveInfo d = new DriveInfo(Path.GetPathRoot(cacheDir));
                extra = $"盘剩 {d.AvailableFreeSpace / 1073741824.0:F1} GB";
                if (Native.IsSeekPenaltyDevice(cacheDir[0])) extra += " · 机械盘";
            }
            catch { }
            Console.WriteLine($"    磁盘缓存   {(cacheOn == "1" ? "开启" : "关闭")} · 上限 {cacheMax} GB · {extra}");
            Console.WriteLine($"               {cacheDir}");
        }

        GpuSample gpu = GpuProbe.Shared.Sample(procs);
        GpuAdapter gpuPrimary = gpu?.Primary;
        if (gpuPrimary != null && gpuPrimary.Evaluable)
        {
            Console.WriteLine($"    显存       {gpuPrimary.DedicatedPct:F1}% · {gpuPrimary.UsedGB:F1} / {gpuPrimary.TotalGB:F1} GB · {gpuPrimary.Name}" +
                              (gpu.AeKnown ? $" · AE {gpu.AeDedicatedMB:F0} MB" : ""));
        }
        else
        {
            Console.WriteLine("    显存       无法判定（" + (gpu?.Source ?? "没有显存数据") + "）");
        }

        if (detailed)
        {
            int plugs = AEPrefs.CountPlugins(AEPrefs.FindSupportFiles(cfg));
            if (plugs >= 0) Console.WriteLine($"    插件       {plugs} 个 .aex/.plugin");
            Console.WriteLine();
            Console.WriteLine("    AE 的内存分两块：RAM 预览缓存（跟可用内存走，没有硬上限）和磁盘缓存。");
            Console.WriteLine("    插件越重，每一路并发渲染要抓的帧缓存就越大——并发数放开等于按倍数放大占用。");
        }
    }

    public static void Watch(Config cfg, Outcome o, long ticks, TimeSpan uptime, bool verbose, bool plain)
    {
        int width = 74;
        if (!plain)
        {
            try { width = Math.Max(60, Math.Min(Console.WindowWidth - 1, 110)); } catch { }
        }

        Snapshot s = o.Sample.System;
        double physPct = s.TotalGB <= 0 ? 0 : s.UsedGB / s.TotalGB * 100;
        var (ptext, _) = PhaseText(o.Phase);

        List<string> lines = new List<string>();
        lines.Add(new string('─', width));
        lines.Add($" memctl · 运行时   {uptime:hh\\:mm\\:ss}   {ticks} 帧   {DateTime.Now:HH:mm:ss}");
        lines.Add(new string('─', width));
        lines.Add($" 物理  [{Bar(physPct, 20)}] {G(s.UsedGB),5}/{G(s.TotalGB),5} GB   可用 {G(s.AvailGB)} GB");
        lines.Add($" 提交  [{Bar(s.CommitPct, 20)}] {G(s.CommitUsedGB),5}/{G(s.CommitLimitGB),5} GB   {s.CommitPct:F1}%");
        GpuSample wgpu = o.Sample.Gpu;
        GpuAdapter wp = wgpu?.Primary;
        if (wp != null && wp.Evaluable)
            lines.Add($" 显存  [{Bar(wp.DedicatedPct, 20)}] {wp.UsedGB,5:F1}/{wp.TotalGB,5:F1} GB   {wp.DedicatedPct:F1}%   {wp.Name}");
        else
            lines.Add($" 显存  无法判定（{wgpu?.Source ?? "没有显存数据"}）");
        lines.Add(new string('─', width));
        lines.Add($" 阶段  {ptext}");
        lines.Add($" 动作  {o.Policy.Rationale}");
        if (o.Readings != null && o.Readings.Count > 0)
        {
            List<string> parts = new List<string>();
            foreach (PressureReading r in o.Readings)
                parts.Add(r.ResourceText + " " + (r.Known ? r.Pct.ToString("F0") + "% " + r.LevelText : "无法判定"));
            lines.Add(" 压力  " + string.Join(" · ", parts));
        }
        lines.Add(new string('─', width));

        int max = verbose ? 10 : 6;
        int i = 0;
        string primary = o.Sample.Ae?.Name;
        foreach (GroupRow g in Group(o.Sample.Procs))
        {
            if (i++ >= max) break;
            string mark = string.Equals(g.name, primary, StringComparison.OrdinalIgnoreCase) ? "★" : " ";
            lines.Add($" {mark} {g.name,-20} {g.ws,7:F0} MB  私有 {g.priv,8:F0} MB");
        }
        lines.Add(new string('─', width));

        if (o.Result.Any)
        {
            lines.Add(" 本轮干预");
            int j = 0;
            foreach (ActionRecord a in o.Result.Actions)
            {
                if (j++ >= 6) { lines.Add($"   … 另有 {o.Result.Actions.Count - 6} 项"); break; }
                lines.Add($"   [{a.Tag}] {a.Target,-16} {a.MB,6:F0} MB");
            }
        }
        else
        {
            lines.Add(" 本轮干预   无需介入");
        }

        if (o.Notices.Count > 0)
        {
            lines.Add(new string('─', width));
            lines.Add(" 预检");
            int k = 0;
            foreach (ActionRecord a in o.Notices)
            {
                if (k++ >= 3) { lines.Add($"   … 另有 {o.Notices.Count - 3} 条"); break; }
                lines.Add("   " + Clip(a.Reason, width - 4));
            }
        }

        lines.Add(new string('─', width));
        lines.Add(" Ctrl+C 退出      日志 " + cfg.LogPath);

        if (plain)
        {
            foreach (string l in lines) Console.WriteLine(l);
            Console.WriteLine();
            return;
        }

        try { Console.SetCursorPosition(0, 0); }
        catch { try { Console.Clear(); } catch { } }

        int limit = 80;
        try { limit = Console.WindowHeight; } catch { }
        int rows = 0;
        foreach (string l in lines)
        {
            if (rows++ >= limit - 1) break;
            Console.WriteLine(l.Length > width ? l[..width] : l.PadRight(width));
        }
        for (int r = limit - 1 - lines.Count; r > 0; r--) Console.WriteLine(new string(' ', width));
    }

    private static string Clip(string s, int max)
    {
        if (s == null) return "";
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
