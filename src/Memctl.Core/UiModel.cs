using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// 面板的预算初值。
///
/// 这是「同源」的落点：这里的每个数字都来自 Budget.Evaluate，
/// 桌面面板只负责把用户改的三个规格重新喂回来，公式一份都不许在窗体重抄。
/// 一旦两处各算一套，面板和 `memctl budget` 就会给出不同结论，那比没有面板更糟。
/// </summary>
public sealed class UiBudget
{
    public int Width, Height, Depth, Layers, Cpu, MaxConcurrentFrames, MaxFrames, PreviewDivisor;
    public double Fps, ReserveFloorGB, TotalGB, ReserveGB, AvailableGB;
    public double BytesPerPixel, FrameMB, CacheRatio, CacheFrames, CacheSeconds;
    public string Verdict = "";

    public static UiBudget From(Config cfg, double totalGB, BudgetRequest req = null)
    {
        req ??= new BudgetRequest();
        BudgetReport r = Budget.Evaluate(cfg, totalGB, req);
        return new UiBudget
        {
            Width = req.Width,
            Height = req.Height,
            Depth = req.Depth,
            Layers = req.Layers,
            Fps = req.Fps,
            Cpu = Environment.ProcessorCount,
            ReserveFloorGB = cfg.ReserveFloorGB,
            MaxConcurrentFrames = cfg.MaxConcurrentFrames,
            TotalGB = r.TotalGB,
            ReserveGB = r.ReserveGB,
            AvailableGB = r.AvailableGB,
            BytesPerPixel = Budget.BytesPerPixel(req.Depth),
            FrameMB = r.FrameMB,
            CacheRatio = r.CacheRatio,
            CacheFrames = r.CacheFrames,
            CacheSeconds = r.CacheSeconds,
            MaxFrames = r.MaxFrames,
            PreviewDivisor = r.PreviewDivisor,
            Verdict = r.Verdict
        };
    }

    /// <summary>连 8 秒预览缓存都放不下。面板把「单帧体积」「可缓存」两行标红。</summary>
    public bool OverBudget => CacheSeconds < 8;

    /// <summary>
    /// 预算区的键值行。文案在这里生成而不是在窗体里拼：
    /// 自检可以直接断言数字与文字的对应关系，不用把窗口拉起来。
    /// </summary>
    public List<(string Label, string Value)> Rows() => new List<(string, string)>
    {
        ("单帧体积", $"{FrameMB:F1} MB"),
        ("可缓存", $"{CacheFrames:F0} 帧 / {CacheSeconds:F0} 秒"),
        ("可用内存", $"{AvailableGB:F1} GB（系统留 {ReserveGB:F1} GB）"),
        ("建议预览", $"1/{PreviewDivisor} 分辨率"),
        ("建议并发", $"{MaxFrames} 路"),
        ("评估", Verdict)
    };

    /// <summary>预算区下面那句结论。超预算时要给出下一步动作，而不是只报一个红字。</summary>
    public string Note => OverBudget
        ? $"这一档连 8 秒预览缓存都放不下。至少把并发压到 {MaxFrames} 路，" +
          $"并考虑改成 1/{Math.Max(PreviewDivisor, 2)} 预览分辨率或降回 8bpc。"
        : $"按 {Layers} 层估算，单帧 {FrameMB:F1} MB，1 秒约需 {FrameMB * Fps:F0} MB。";
}

/// <summary>内存区。物理与提交必须分开显示：提交上限不是工具能改善的东西。</summary>
public sealed class UiMem
{
    public double TotalGB, AvailGB, UsedGB, PhysPct;
    public double CommitUsedGB, CommitLimitGB, CommitPct, CommitFreeGB;

    /// <summary>提交危险线，由 UiState.Build 从 cfg.ProtectCfg 填入；默认 90 保持旧行为。</summary>
    public double CommitCriticalPct = 90;

    /// <summary>提交过危险线时系统随时可能杀进程，两条进度条都要转红。</summary>
    public bool CommitHot => CommitPct >= CommitCriticalPct;

    public bool PhysHot => PhysPct >= 90;

    // 显存（主适配器）。GpuKnown = false 时数值无意义，界面显示"无法判定（原因）"
    public string GpuName = "";
    public double GpuUsedGB, GpuTotalGB, GpuPct;
    public bool GpuKnown, GpuHot;
    public string GpuReason = "";
}

/// <summary>阶段区。Key 只用于取圆点颜色，文字一律走 PhaseNames，保证与终端叫法一致。</summary>
public sealed class UiPhase
{
    public string Key = "idle";
    public string Text = "正在读取…";
    public string Why = "";
    public string Editor;
    public string Intent = "";
}

/// <summary>AE 区。进程数与内存来自采样，版本与配置项来自偏好文件。</summary>
public sealed class UiAe
{
    public bool Found;
    public string Version;
    public int Procs;
    public double WsMB, PrivMB;
    public string Exe, Install;
    public bool PrefsFound, MfrOn;
    public string Mfr = "未设置";
    public string ReserveCpu = "未设置";
    public string CacheDir, CacheMaxGB;
    public double CacheFreeGB = -1;
    /// <summary>AE 全部进程的专用显存合计（MB），-1 = 拿不到。</summary>
    public double GpuMB = -1;
}

/// <summary>一项体检结果。Fatal 置顶，可自动修的项在标题上标出来。</summary>
public sealed class UiGuardItem
{
    public GuardLevel Level;
    public string LevelText = "";
    public string Title = "";
    public string Actual = "";
    public string Advice = "";
    public bool CanFix;

    public string TitleText => CanFix ? Title + "（可自动修复）" : Title;

    /// <summary>建议行。没有建议时返回 null，面板据此不多占一行空白。</summary>
    public string AdviceText => string.IsNullOrWhiteSpace(Advice) ? null : "建议 " + Advice;
}

public sealed class UiGuard
{
    public bool Ready;
    public string Conclusion = "正在体检…";
    public int Fatal, Warn, Info, Ok;
    public string PrefsPath;
    public List<UiGuardItem> Items = new List<UiGuardItem>();

    public string CountsText => $"致命 {Fatal} · 警告 {Warn} · 参考 {Info} · 正常 {Ok}";
}

/// <summary>
/// 一个进程的内存占用。面板上的"内存占用榜"用它。
/// </summary>
public sealed class UiProc
{
    public string Name;
    public double WorkingSetMB;
    public double PrivateMB;
    public int Count;
    /// <summary>是不是剪辑软件（AE / 剪映 / PR 等）。</summary>
    public bool IsEditor;
}

/// <summary>
/// 面板一屏读数。
///
/// 纯数据拼装：不碰网络、不碰控件、不写文件，所以自检可以喂合成样本直接断言。
/// 致命项一律置顶——面板第一眼应该看到会崩的那条，而不是"正常"那几条。
/// </summary>
public sealed class UiState
{
    public string Time = "";
    public string Host = "";
    public UiMem Mem = new UiMem();
    public UiPhase Phase = new UiPhase();
    public UiAe Ae = new UiAe();
    public UiGuard Guard = new UiGuard();
    public UiBudget Budget;
    public List<PressureReading> Pressure = new List<PressureReading>();
    public List<string> Advice = new List<string>();
    public List<string> Notes = new List<string>();

    /// <summary>按常驻内存排的进程榜。</summary>
    public List<UiProc> Procs = new List<UiProc>();

    /// <summary>最近一轮执行过的动作。</summary>
    public List<string> RecentActions = new List<string>();

    public static UiState Build(Config cfg, Sample s, Phase phase, GuardReport guard,
        List<ActionRecord> notices, AEPrefs prefs)
        => Build(cfg, s, phase, guard, notices, prefs, null);

    /// <summary>
    /// 拼一屏读数。readings 传进来时直接复用，不再自己算一遍保护读数——
    /// 那里面有 DriveInfo 查询，面板每秒刷新一次，重复查盘就是重复的 IO。
    /// </summary>
    public static UiState Build(Config cfg, Sample s, Phase phase, GuardReport guard,
        List<ActionRecord> notices, AEPrefs prefs, List<PressureReading> readings)
    {
        Snapshot sys = s.System;
        PhasePolicy pol = PolicyTable.For(cfg.Intent, phase);
        GpuSample gpu = s.Gpu;
        GpuAdapter primary = gpu?.Primary;
        bool gpuKnown = gpu != null && gpu.Available && primary != null &&
                        primary.CapacityKnown && primary.UsageKnown && primary.DedicatedBytes > 0;
        ProtectThresholds th = cfg.ProtectCfg ?? new ProtectThresholds();

        UiState st = new UiState
        {
            Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Host = Environment.MachineName,
            Mem = new UiMem
            {
                TotalGB = sys.TotalGB,
                AvailGB = sys.AvailGB,
                UsedGB = sys.UsedGB,
                PhysPct = sys.TotalGB <= 0 ? 0 : sys.UsedGB / sys.TotalGB * 100,
                CommitUsedGB = sys.CommitUsedGB,
                CommitLimitGB = sys.CommitLimitGB,
                CommitPct = sys.CommitPct,
                CommitFreeGB = sys.CommitFreeGB,
                CommitCriticalPct = th.CommitCriticalPct,
                GpuName = primary?.Name ?? "",
                GpuUsedGB = gpuKnown ? primary.UsedGB : 0,
                GpuTotalGB = gpuKnown ? primary.TotalGB : 0,
                GpuPct = gpuKnown ? primary.DedicatedPct : 0,
                GpuKnown = gpuKnown,
                GpuHot = gpuKnown && primary.DedicatedPct >= th.VramCriticalPct,
                GpuReason = gpuKnown ? "" : (gpu?.Source ?? "没有显存数据")
            },
            Phase = new UiPhase
            {
                Key = PhaseNames.Key(phase),
                Text = PhaseNames.Text(phase),
                Why = pol.Rationale,
                Editor = s.Ae?.Name,
                Intent = cfg.Intent == Intent.Render ? "尽快渲完" : "流畅地剪"
            },
            Ae = BuildAe(cfg, s, prefs, guard),
            Guard = BuildGuard(guard)
        };

        BudgetRequest breq = new BudgetRequest();
        // 全名限定：本类有个 Budget 字段，直接写 Budget.Evaluate 会被解析成字段
        BudgetReport b = memctl.Core.Budget.Evaluate(cfg, sys.TotalGB, breq);
        st.Budget = UiBudget.From(cfg, sys.TotalGB, breq);
        st.Notes = b.Notes;

        // 保护模式读数与建议（纯函数，不依赖边沿触发；面板每秒重算也只读不写）
        // readings 复用调用方已经算好的结果，避免重复的磁盘查询。
        st.Pressure = readings ?? Protect.Read(cfg, s, prefs);
        List<ProtectAdvice> protect = Protect.Evaluate(cfg, s, prefs, st.Pressure);

        // 建议按收益排序：阻断项 → 保护建议 → 致命/警告体检项 → 预算动作（Budget.Actions 本身就是收益序）
        if (notices != null)
            foreach (ActionRecord n in notices.OrderByDescending(x => x.Blocking))
                st.Advice.Add((n.Blocking ? "[阻断] " : "") + n.Reason);
        foreach (ProtectAdvice a in protect)
            st.Advice.Add(a.Text);
        foreach (UiGuardItem i in st.Guard.Items)
        {
            if (i.Level != GuardLevel.Fatal && i.Level != GuardLevel.Warn) continue;
            if (string.IsNullOrEmpty(i.Advice)) continue;
            st.Advice.Add("[" + i.LevelText + "] " + i.Title + "：" + i.Advice);
        }
        st.Advice.AddRange(b.Actions);

        // 进程内存榜：同名进程合并统计（AE 会开一堆子进程）
        st.Procs = BuildProcs(s);

        return st;
    }

    /// <summary>
    /// 按常驻内存排序的进程榜。同名进程合并成一个条目并记份数——
    /// AE 单开就是十几个进程，逐个列出来没有信息量。
    /// </summary>
    private static List<UiProc> BuildProcs(Sample s)
    {
        List<UiProc> list = new List<UiProc>();
        if (s?.Procs == null) return list;

        Dictionary<string, UiProc> byName = new Dictionary<string, UiProc>(StringComparer.OrdinalIgnoreCase);
        foreach (ProcEntry p in s.Procs)
        {
            if (p == null || string.IsNullOrEmpty(p.Name)) continue;
            if (!byName.TryGetValue(p.Name, out UiProc u))
            {
                u = new UiProc { Name = p.Name, IsEditor = p.IsEditor };
                byName[p.Name] = u;
            }
            u.Count++;
            u.WorkingSetMB += p.WorkingSetMB;
            u.PrivateMB += p.PrivateMB;
        }

        foreach (UiProc u in byName.Values) list.Add(u);
        list.Sort((a, b) => b.WorkingSetMB.CompareTo(a.WorkingSetMB));
        if (list.Count > 8) list.RemoveRange(8, list.Count - 8);
        return list;
    }

    private static UiAe BuildAe(Config cfg, Sample s, AEPrefs prefs, GuardReport guard)
    {
        // 进程数/内存从这一轮采样里取，配置项从偏好里取，不额外枚举进程
        int count = 0;
        double ws = 0, priv = 0;
        string exe = null;
        foreach (ProcEntry p in s.Procs ?? new List<ProcEntry>())
        {
            if (!string.Equals(p.Name, "AfterFX", StringComparison.OrdinalIgnoreCase)) continue;
            count++;
            ws += p.WorkingSetMB;
            priv += p.PrivateMB;
            if (exe == null && !string.IsNullOrEmpty(p.Exe)) exe = p.Exe;
        }

        string aeVersion = prefs?.AeVersion ?? guard?.AeVersion;
        string cacheDir = prefs?.Get("Disk Cache Controls", "Folder 7");
        string cacheMax = prefs?.Get("Disk Cache Controls", "Max Size 3");
        string mfrOn = prefs?.Get("Concurrent Frame Rendering", "Enable Concurrent Frame Renders");
        string mfrN = prefs?.Get("Concurrent Frame Rendering", "Number of Concurrent Frame Renders");
        string mfrReserve = prefs?.Get("Concurrent Frame Rendering", "Reserved CPU Power");

        double cacheFree = guard?.CacheFreeGB ?? -1;

        string install = null;
        if (!string.IsNullOrEmpty(exe))
        {
            try
            {
                // exe 在 Support Files 下，安装根是它的上一层
                string sf = Path.GetDirectoryName(exe);
                install = string.IsNullOrEmpty(sf) ? null : Path.GetDirectoryName(sf);
            }
            catch { }
        }
        if (install == null && !string.IsNullOrEmpty(guard?.SupportFiles))
        {
            try { install = Path.GetDirectoryName(guard.SupportFiles); }
            catch { }
        }

        return new UiAe
        {
            Found = count > 0 || !string.IsNullOrEmpty(aeVersion),
            Version = aeVersion,
            Procs = count,
            WsMB = ws,
            PrivMB = priv,
            Exe = exe,
            Install = install,
            PrefsFound = prefs != null,
            MfrOn = mfrOn == "01" || mfrOn == "1",
            Mfr = string.IsNullOrEmpty(mfrN) ? "未设置" : (mfrN == "-1" ? "自动（按线程开）" : mfrN + " 路"),
            ReserveCpu = string.IsNullOrEmpty(mfrReserve) ? "未设置" : mfrReserve + "%",
            CacheDir = cacheDir,
            CacheMaxGB = cacheMax,
            CacheFreeGB = cacheFree,
            GpuMB = s.Gpu != null && s.Gpu.AeKnown ? s.Gpu.AeDedicatedMB : -1
        };
    }

    private static UiGuard BuildGuard(GuardReport guard)
    {
        UiGuard g = new UiGuard
        {
            Ready = guard != null,
            Conclusion = guard?.Conclusion ?? "正在体检…",
            Fatal = guard?.Count(GuardLevel.Fatal) ?? 0,
            Warn = guard?.Count(GuardLevel.Warn) ?? 0,
            Info = guard?.Count(GuardLevel.Info) ?? 0,
            Ok = guard?.Count(GuardLevel.Ok) ?? 0,
            PrefsPath = guard?.PrefsPath
        };

        // 致命项置顶：面板第一眼应该看到会崩的那条
        IEnumerable<GuardItem> ordered = (guard?.Items ?? new List<GuardItem>())
            .OrderByDescending(i => (int)i.Level);

        foreach (GuardItem i in ordered)
        {
            g.Items.Add(new UiGuardItem
            {
                Level = i.Level,
                LevelText = i.LevelText,
                Title = i.Title,
                Actual = i.Actual,
                Advice = i.Advice,
                CanFix = i.FixId != null
            });
        }
        return g;
    }
}

/// <summary>
/// 面板窗口的尺寸约定。
///
/// 常量与夹取逻辑放进 Core 而不是窗体，是为了让自检不开窗口也能验证
/// 「最小尺寸」和「别比屏幕还大」这两条规则——这两条以前在小屏上真出过问题。
/// </summary>
public static class PanelLayout
{
    public const int DefaultWidth = 720;
    public const int DefaultHeight = 860;
    public const int MinWidth = 560;
    public const int MinHeight = 520;

    /// <summary>
    /// 把期望尺寸夹进 [最小尺寸, 屏幕可用区域]。
    /// 屏幕比最小尺寸还小时以最小尺寸为准——宁可让窗口超出一点，也不要缩到内容挤成一团。
    /// </summary>
    public static (int Width, int Height) ClampSize(int width, int height, int maxWidth, int maxHeight)
    {
        int w = Math.Max(MinWidth, Math.Min(width, Math.Max(MinWidth, maxWidth)));
        int h = Math.Max(MinHeight, Math.Min(height, Math.Max(MinHeight, maxHeight)));
        return (w, h);
    }
}

/// <summary>
/// 迷你悬浮窗的布局约定。
///
/// 和 PanelLayout 一个道理：把坐标约定提到 Core，自检才能不开窗口就验证
/// 「各块不重叠」「进度条留得下宽度」。这些值如果只写在窗体里，
/// 改布局时自检不会跟着变，等于没有覆盖。
/// </summary>
public static class MiniLayout
{
    public const int Width = 210;
    public const int Height = 64;

    /// <summary>内边距。</summary>
    public const int Pad = 12;

    /// <summary>阶段圆点的直径。</summary>
    public const int DotSize = 8;

    /// <summary>进度条左端（x）。</summary>
    public const int BarX = Pad + 30 + 46;

    /// <summary>进度条宽度。留不够就看不出比例了。</summary>
    public const int BarWidth = Width - BarX - Pad - 52;

    /// <summary>进度条高度。</summary>
    public const int BarHeight = 5;

    /// <summary>进度条顶边（y）。</summary>
    public const int BarY = 36;

    /// <summary>「可用」标签左端（x）。</summary>
    public const int AvailLabelX = Width - Pad - 52;

    /// <summary>「可用」数值左端（x）。</summary>
    public const int AvailValueX = Width - Pad - 30;

    /// <summary>提交标签左端（x）。</summary>
    public const int CommitLabelX = Pad;

    /// <summary>百分比左端（x）。</summary>
    public const int CommitValueX = Pad + 30;

    /// <summary>百分比区域宽度。</summary>
    public const int CommitValueWidth = 44;

    /// <summary>圆角半径。</summary>
    public const int CornerRadius = 10;

    /// <summary>贴边时离屏幕边缘的距离。</summary>
    public const int EdgeMargin = 6;

    /// <summary>默认位置离屏幕边缘的距离。</summary>
    public const int DefaultMargin = 12;
}
