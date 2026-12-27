using System.Globalization;
using memctl.Probe;

namespace memctl.Core;

/// <summary>保护模式的三档压力。Normal 之外的两档都会产出带数字的建议。</summary>
public enum PressureLevel
{
    Normal,
    Watch,
    Critical
}

/// <summary>四个资源轴。物理内存和提交内存必须分开看：提交上限不是工具能改善的东西。</summary>
public enum PressureResource
{
    Commit,
    Physical,
    Vram,
    CacheDisk
}

/// <summary>某一轴这一轮的读数。Known = false 表示拿不到，界面要显示"无法判定"而不是 0%。</summary>
public sealed class PressureReading
{
    public PressureResource Resource;
    public PressureLevel Level;
    /// <summary>
    /// 压力百分比。提交 / 物理 / 显存是使用率；缓存盘是"剩余空间被上限+地板吃掉的比例"
    /// （越大越紧张），这样四条轴的方向一致。
    /// </summary>
    public double Pct;
    /// <summary>一句话实测，带数字。</summary>
    public string Actual;
    public bool Known;

    /// <summary>
    /// 缓存盘剩余空间（GB），-1 = 没查到。
    /// 单独存一份是为了让 Evaluate 不用再查一次盘——DriveInfo 查询是有 IO 成本的，
    /// 而面板每秒都会重算一次保护建议。
    /// </summary>
    public double CacheFreeGB = -1;

    /// <summary>磁盘缓存上限（GB），0 = 偏好里没设。</summary>
    public double CacheMaxGB;

    /// <summary>磁盘缓存目录。</summary>
    public string CacheDir;

    public string ResourceText => Resource switch
    {
        PressureResource.Commit => "提交内存",
        PressureResource.Physical => "物理内存",
        PressureResource.Vram => "显存",
        _ => "缓存盘"
    };

    public string LevelText => Level switch
    {
        PressureLevel.Critical => "危险",
        PressureLevel.Watch => "警告",
        _ => "正常"
    };
}

/// <summary>一条保护建议。只提示，不写偏好、不下发任何动作。</summary>
public sealed class ProtectAdvice
{
    public PressureResource Resource;
    public PressureLevel Level;
    /// <summary>例如"提交内存 91%（余 4.1 GB），AE 私有 9.8 GB"。</summary>
    public string Headline;
    /// <summary>按收益排序的具体动作，必须带当次采样的真实数字。</summary>
    public List<string> Steps = new();

    /// <summary>用于去重的签名：同一资源、同一级别、同样的步骤只算一条。</summary>
    public string Signature => Resource + "|" + Level + "|" + string.Join("|", Steps);

    public string Text => "[保护·" + (Level == PressureLevel.Critical ? "危险" : "警告") + "] " +
                          Headline + "。建议：" + string.Join("；", Steps);
}

/// <summary>
/// 保护/建议模式。与 Preflight（开渲前拦）分工：这里管运行中持续提示，
/// 纯函数，只读入参数，不写偏好、不结束进程。
/// </summary>
public static class Protect
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static PressureLevel Classify(double pct, double warn, double critical)
    {
        if (pct >= critical) return PressureLevel.Critical;
        if (pct >= warn) return PressureLevel.Watch;
        return PressureLevel.Normal;
    }

    /// <summary>四个轴的读数。纯函数：只读入参，不碰磁盘、不写配置。</summary>
    public static List<PressureReading> Read(Config cfg, Sample s, AEPrefs prefs)
    {
        List<PressureReading> list = new List<PressureReading>();
        if (s?.System == null) return list;

        ProtectThresholds th = cfg.ProtectCfg ?? new ProtectThresholds();
        Snapshot sys = s.System;

        // 1) 提交内存
        double commitPct = sys.CommitPct;
        list.Add(new PressureReading
        {
            Resource = PressureResource.Commit,
            Level = Classify(commitPct, th.CommitWarnPct, th.CommitCriticalPct),
            Pct = commitPct,
            Known = true,
            Actual = $"提交内存 {commitPct.ToString("F1", Inv)}%（{sys.CommitUsedGB.ToString("F1", Inv)} / {sys.CommitLimitGB.ToString("F1", Inv)} GB，余 {sys.CommitFreeGB.ToString("F2", Inv)} GB）"
        });

        // 2) 物理内存：危险线看可用绝对量，警告线看已用占比
        double physPct = sys.TotalGB <= 0 ? 0 : sys.UsedGB / sys.TotalGB * 100;
        PressureLevel physLevel = sys.AvailGB < th.PhysCriticalAvailGB
            ? PressureLevel.Critical
            : (physPct >= th.PhysWarnPct ? PressureLevel.Watch : PressureLevel.Normal);
        list.Add(new PressureReading
        {
            Resource = PressureResource.Physical,
            Level = physLevel,
            Pct = physPct,
            Known = true,
            Actual = $"可用物理内存 {sys.AvailGB.ToString("F2", Inv)} GB（已用 {physPct.ToString("F1", Inv)}%）"
        });

        // 3) 显存：只认可评估的独立显卡，核显 / 虚拟显卡不算压力
        double minBytes = Math.Max(0, th.MinVramGB) * 1073741824.0;
        GpuSample gpu = s.Gpu;
        GpuAdapter primary = gpu?.Primary;
        if (primary == null || !primary.Evaluable || primary.DedicatedBytes < minBytes)
        {
            primary = null;
            if (gpu?.Adapters != null)
                primary = gpu.Adapters.Find(a => a != null && a.Evaluable && a.DedicatedBytes >= minBytes);
        }

        if (primary != null)
        {
            double pct = primary.DedicatedPct;
            list.Add(new PressureReading
            {
                Resource = PressureResource.Vram,
                Level = Classify(pct, th.VramWarnPct, th.VramCriticalPct),
                Pct = pct,
                Known = true,
                Actual = $"显存 {pct.ToString("F1", Inv)}%（{primary.UsedGB.ToString("F1", Inv)} / {primary.TotalGB.ToString("F1", Inv)} GB，{primary.Name}）"
            });
        }
        else
        {
            string why = gpu == null || !gpu.Available
                ? (gpu?.Source ?? "没有显存数据")
                : "没有可评估的独立显卡（容量不足 1 GB 或用量读不到）";
            list.Add(new PressureReading
            {
                Resource = PressureResource.Vram,
                Level = PressureLevel.Normal,
                Pct = 0,
                Known = false,
                Actual = "无法判定：" + why
            });
        }

        // 4) 缓存盘：对照 AE 的磁盘缓存上限与预留地板
        string cacheDir = prefs?.Get("Disk Cache Controls", "Folder 7");
        string cacheMaxRaw = prefs?.Get("Disk Cache Controls", "Max Size 3");
        if (string.IsNullOrWhiteSpace(cacheDir))
        {
            list.Add(new PressureReading
            {
                Resource = PressureResource.CacheDisk,
                Level = PressureLevel.Normal,
                Pct = 0,
                Known = false,
                Actual = "无法判定：偏好里没有磁盘缓存目录"
            });
        }
        else
        {
            double freeGB = -1;
            try
            {
                string root = Path.GetPathRoot(cacheDir);
                if (!string.IsNullOrEmpty(root))
                    freeGB = new DriveInfo(root).AvailableFreeSpace / 1073741824.0;
            }
            catch { }

            if (freeGB < 0)
            {
                list.Add(new PressureReading
                {
                    Resource = PressureResource.CacheDisk,
                    Level = PressureLevel.Normal,
                    Pct = 0,
                    Known = false,
                    Actual = "无法判定：读不到缓存盘剩余空间（" + cacheDir + "）"
                });
            }
            else
            {
                double maxGB = ParseGB(cacheMaxRaw);
                double floor = Math.Max(0, cfg.MinDiskFreeGB);
                PressureLevel level;
                if (freeGB < 2) level = PressureLevel.Critical;
                else if (freeGB < floor || (maxGB > 0 && freeGB < maxGB + floor)) level = PressureLevel.Watch;
                else level = PressureLevel.Normal;

                double denom = maxGB + floor;
                double pressure = denom > 0 ? Math.Clamp((1 - freeGB / denom) * 100, 0, 100) : 0;

                list.Add(new PressureReading
                {
                    Resource = PressureResource.CacheDisk,
                    Level = level,
                    Pct = pressure,
                    Known = true,
                    Actual = $"缓存盘剩 {freeGB.ToString("F1", Inv)} GB（缓存上限 {(maxGB > 0 ? maxGB.ToString("F0", Inv) : cacheMaxRaw ?? "未设置")} GB，{cacheDir}）",
                    // 这三个值带着走，Evaluate 生成建议时直接用，不必再查一次盘
                    CacheFreeGB = freeGB,
                    CacheMaxGB = maxGB,
                    CacheDir = cacheDir
                });
            }
        }

        return list;
    }

    /// <summary>由读数生成建议。只读入参，不产生任何副作用。</summary>
    public static List<ProtectAdvice> Evaluate(Config cfg, Sample s, AEPrefs prefs,
        List<PressureReading> readings)
    {
        List<ProtectAdvice> list = new List<ProtectAdvice>();
        if (readings == null || s?.System == null) return list;

        ProtectThresholds th = cfg.ProtectCfg ?? new ProtectThresholds();
        Snapshot sys = s.System;
        AeSignals ae = s.AfterFX;
        bool aeRunning = ae != null && ae.Exists;
        int recommend = Preflight.RecommendFrames(cfg);
        int urgent = Math.Max(2, Math.Min(recommend, 2));
        string others = TopPrivate(s);

        foreach (PressureReading r in readings)
        {
            if (!r.Known || r.Level == PressureLevel.Normal) continue;

            // AE 没在跑时没有保护对象；唯一例外是提交 · 危险——那是整机风险
            if (!aeRunning && !(r.Resource == PressureResource.Commit && r.Level == PressureLevel.Critical))
                continue;

            ProtectAdvice a = new ProtectAdvice { Resource = r.Resource, Level = r.Level };
            bool critical = r.Level == PressureLevel.Critical;

            switch (r.Resource)
            {
                case PressureResource.Commit:
                {
                    double pct = sys.CommitPct;
                    double aePrivGB = (ae?.PrivateMB ?? 0) / 1024.0;
                    string aePart = aeRunning ? $"AE 私有 {aePrivGB.ToString("F1", Inv)} GB" : "AE 未运行";
                    if (critical)
                    {
                        a.Headline = $"提交内存 {pct.ToString("F0", Inv)}%（余 {sys.CommitFreeGB.ToString("F2", Inv)} GB），{aePart}，系统随时可能终止进程";
                        a.Steps.Add("先保存工程（Ctrl+S），再决定是否继续渲染");
                    }
                    else
                    {
                        a.Headline = $"提交内存 {pct.ToString("F0", Inv)}%（余 {sys.CommitFreeGB.ToString("F2", Inv)} GB），{aePart}";
                    }

                    int m = critical ? urgent : recommend;
                    a.Steps.Add($"并发渲染：{CurrentMfr(prefs)} → 建议固定 {m} 路，下次开渲前执行 memctl ae --mfr={m}（需 AE 退出后执行）");
                    if (critical && sys.CommitFreeGB < cfg.MinCommitHeadroomGB)
                        a.Steps.Add("提交余量已低于警戒线，可用 memctl apply --pagefile 把页文件设为固定大小（重启后生效）");
                    a.Steps.Add("在 AE 里执行 编辑 → 清理 → 所有内存");
                    a.Steps.Add("缩短工作区或降低预览分辨率");
                    if (others != null) a.Steps.Add("关闭其它占内存的程序：" + others);
                    break;
                }

                case PressureResource.Vram:
                {
                    GpuSample gpu = s.Gpu;
                    GpuAdapter primary = gpu?.Primary;
                    if (primary == null || !primary.Evaluable || primary.DedicatedBytes < Math.Max(0, th.MinVramGB) * 1073741824.0)
                    {
                        if (gpu?.Adapters != null)
                            primary = gpu.Adapters.Find(x => x != null && x.Evaluable && x.DedicatedBytes >= Math.Max(0, th.MinVramGB) * 1073741824.0);
                    }
                    if (primary == null) break;

                    string aePart = gpu.AeKnown
                        ? $"AE 占用 {gpu.AeDedicatedMB.ToString("F1", Inv)} MB"
                        : "AE 占用未知";
                    a.Headline = $"显存 {primary.DedicatedPct.ToString("F0", Inv)}%（{primary.UsedGB.ToString("F1", Inv)} / {primary.TotalGB.ToString("F1", Inv)} GB，{primary.Name}），{aePart}" +
                                 (critical ? "，继续渲染有较大概率报显存不足" : "");

                    int m = critical ? urgent : recommend;
                    a.Steps.Add($"并发渲染降到 {m} 路（每一路渲染进程各占一份显存）");
                    a.Steps.Add("预览降到 1/2 或 1/4 分辨率");
                    if (gpu.TopConsumers != null && gpu.TopConsumers.Count > 0)
                    {
                        List<string> names = new List<string>();
                        foreach (var t in gpu.TopConsumers)
                            names.Add($"{t.Name} {(t.MB / 1024.0).ToString("F1", Inv)}G");
                        a.Steps.Add("关闭其它占显存的程序：" + string.Join("、", names));
                    }
                    a.Steps.Add("降低 3D / 粒子 / 模糊类效果的显存占用设置");
                    break;
                }

                case PressureResource.Physical:
                {
                    a.Headline = critical
                        ? $"可用物理内存 {sys.AvailGB.ToString("F2", Inv)} GB，低于 {th.PhysCriticalAvailGB.ToString("F1", Inv)} GB，渲染会剧烈换页"
                        : $"可用物理内存 {sys.AvailGB.ToString("F2", Inv)} GB（已用 {r.Pct.ToString("F0", Inv)}%）";
                    a.Steps.Add("托盘「立即回收一轮」或执行 memctl trim");
                    if (others != null) a.Steps.Add("关闭其它占内存的程序：" + others);
                    a.Steps.Add("降低预览分辨率，减少 AE 同时持有的帧缓存");
                    break;
                }

                case PressureResource.CacheDisk:
                {
                    // 复用读数里已经查好的剩余空间与缓存上限，不再重复访问磁盘。
                    // 读数缺失时退回偏好里读，但盘余量取不到就如实说拿不到。
                    string cacheDir = r.CacheDir ?? prefs?.Get("Disk Cache Controls", "Folder 7") ?? "";
                    double maxGB = r.CacheMaxGB > 0
                        ? r.CacheMaxGB
                        : ParseGB(prefs?.Get("Disk Cache Controls", "Max Size 3"));
                    double freeGB = r.CacheFreeGB;

                    if (freeGB < 0)
                    {
                        try
                        {
                            string root = Path.GetPathRoot(cacheDir);
                            if (!string.IsNullOrEmpty(root))
                                freeGB = new DriveInfo(root).AvailableFreeSpace / 1073741824.0;
                        }
                        catch { }
                    }

                    if (freeGB < 0)
                    {
                        a.Headline = "磁盘缓存所在盘的剩余空间读不到（" + cacheDir + "）";
                        a.Steps.Add("在 AE 里调低磁盘缓存上限（偏好设置 → 媒体和磁盘缓存）");
                        break;
                    }

                    a.Headline = $"磁盘缓存所在盘只剩 {freeGB.ToString("F1", Inv)} GB，缓存上限 {(maxGB > 0 ? maxGB.ToString("F0", Inv) : "未设置")} GB";
                    a.Steps.Add("在 AE 里调低磁盘缓存上限（偏好设置 → 媒体和磁盘缓存）");
                    a.Steps.Add("执行 memctl cache 查看占用（清理需加 --clean --yes）");
                    break;
                }
            }

            if (!string.IsNullOrEmpty(a.Headline)) list.Add(a);
        }
        return list;
    }

    private static string CurrentMfr(AEPrefs prefs)
    {
        if (prefs == null) return "未读到偏好";
        bool on = Guard.IsPrefOn(prefs.Get("Concurrent Frame Rendering", "Enable Concurrent Frame Renders"));
        string n = prefs.Get("Concurrent Frame Rendering", "Number of Concurrent Frame Renders");
        if (!on) return "当前已关闭";
        if (string.IsNullOrEmpty(n) || n == "-1")
            return $"当前自动（约 {Math.Max(2, Environment.ProcessorCount - 2)} 路）";
        return $"当前 {n} 路";
    }

    private static string TopPrivate(Sample s)
    {
        if (s?.Procs == null) return null;
        Dictionary<string, double> byName = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (ProcEntry p in s.Procs)
        {
            if (p == null) continue;
            if (string.Equals(p.Name, "AfterFX", StringComparison.OrdinalIgnoreCase)) continue;
            if (p.PrivateBytes <= 0) continue;
            byName[p.Name] = byName.TryGetValue(p.Name, out double cur) ? cur + p.PrivateBytes : p.PrivateBytes;
        }
        List<(string name, double bytes)> top = new();
        foreach (var kv in byName) top.Add((kv.Key, kv.Value));
        top.Sort((a, b) => b.bytes.CompareTo(a.bytes));
        if (top.Count == 0) return null;
        List<string> parts = new List<string>();
        for (int i = 0; i < top.Count && i < 3; i++)
            parts.Add($"{top[i].name} {(top[i].bytes / 1073741824.0).ToString("F1", Inv)}G");
        return string.Join("、", parts);
    }

    private static double ParseGB(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        string t = raw.Trim().Trim('"');
        return double.TryParse(t, NumberStyles.Float, Inv, out double v) && v > 0 ? v : 0;
    }
}

/// <summary>
/// 边沿触发 + 冷却 + 回差。级别升高立即产出；同级每 RepeatMinutes 重复一次；
/// 回落到"警告线 − HysteresisPct"以下才复位，避免在阈值附近来回弹气泡。
/// </summary>
public sealed class ProtectTracker
{
    private sealed class State
    {
        public PressureLevel Level;
        public DateTime LastEmit = DateTime.MinValue;
        public string Sig;
    }

    private readonly Config _cfg;
    private readonly Dictionary<PressureResource, State> _states = new();

    public ProtectTracker(Config cfg)
    {
        _cfg = cfg;
    }

    public List<ProtectAdvice> Feed(List<ProtectAdvice> current, List<PressureReading> readings, DateTime now)
    {
        List<ProtectAdvice> result = new List<ProtectAdvice>();
        ProtectThresholds th = _cfg.ProtectCfg ?? new ProtectThresholds();

        foreach (PressureResource res in new[]
                 {
                     PressureResource.Commit, PressureResource.Physical,
                     PressureResource.Vram, PressureResource.CacheDisk
                 })
        {
            if (!_states.TryGetValue(res, out State st))
            {
                st = new State();
                _states[res] = st;
            }

            ProtectAdvice adv = current?.Find(a => a.Resource == res);
            PressureReading reading = readings?.Find(r => r.Resource == res);

            PressureLevel cur = adv?.Level ?? PressureLevel.Normal;
            if (cur == PressureLevel.Normal)
            {
                if (st.Level == PressureLevel.Normal) continue;

                // 回差：还在"警告线 − HysteresisPct"之上就不复位
                bool reset = true;
                double? warnLine = WarnLine(res, th);
                if (warnLine.HasValue && reading != null && reading.Known)
                {
                    double resetBelow = warnLine.Value - Math.Max(0, th.HysteresisPct);
                    if (reading.Pct >= resetBelow) reset = false;
                }
                if (reset)
                {
                    st.Level = PressureLevel.Normal;
                    st.Sig = null;
                }
                continue;
            }

            if (adv == null) continue;

            if (cur > st.Level)
            {
                Emit(result, st, adv, now);
            }
            else if (cur == st.Level)
            {
                double repeat = Math.Max(0, th.RepeatMinutes);
                if ((now - st.LastEmit).TotalMinutes >= repeat)
                    Emit(result, st, adv, now);
                else
                    st.Sig = adv.Signature;
            }
            else
            {
                // 级别下降：不提示，但要记住当前档位，下一次再升高时能重新触发
                st.Level = cur;
                st.Sig = adv.Signature;
            }
        }
        return result;
    }

    /// <summary>
    /// 忘掉所有档位记录。阈值改了之后调用。
    ///
    /// 不重置的话：用户把提交警告线从 82% 调到 70%，当前占用 75% 本该立刻提示，
    /// 但追踪器还记着"没越线"，要等越过旧阈值才会重新开口。
    /// 阈值刚改过时的判断本来就该重来一次。
    /// </summary>
    public void Reset()
    {
        _states.Clear();
    }

    private static void Emit(List<ProtectAdvice> result, State st, ProtectAdvice adv, DateTime now)
    {
        result.Add(adv);
        st.Level = adv.Level;
        st.LastEmit = now;
        st.Sig = adv.Signature;
    }

    private static double? WarnLine(PressureResource res, ProtectThresholds th) => res switch
    {
        PressureResource.Commit => th.CommitWarnPct,
        PressureResource.Vram => th.VramWarnPct,
        PressureResource.Physical => th.PhysWarnPct,
        _ => null
    };
}
