using System.Diagnostics;
using System.Text.Json;
using memctl.Probe;

namespace memctl.Core;

/// <summary>体检项等级。Fatal 只留给 Adobe 官方确认会导致崩溃的配置，Warn 是"值得处理"。</summary>
public enum GuardLevel
{
    Ok,
    Info,
    Warn,
    Fatal
}

/// <summary>偏好文件里命中关键字的一行。原始节名、键名、值都留着，供人眼核对。</summary>
public sealed class PrefHit
{
    public string File;
    public string Section;
    public string Key;
    public string Value;

    public string Where => $"{Path.GetFileName(File)} · [{Section}] · \"{Key}\" = {Value}";
}

/// <summary>
/// 一项体检结果。Actual 必须是实测到的原始值或"无法判定"，
/// 不允许用默认值假装读到了——猜错了会把人引到错误的方向上。
/// </summary>
public sealed class GuardItem
{
    public GuardLevel Level;
    public string Title;
    public string Actual;
    public string Advice;
    /// <summary>可安全自动修复时的标识；null 表示只能提示。</summary>
    public string FixId;

    public string LevelText => Level switch
    {
        GuardLevel.Fatal => "致命",
        GuardLevel.Warn => "警告",
        GuardLevel.Info => "参考",
        _ => "正常"
    };
}

/// <summary>一次自动修复的结果。Backup 为 null 表示这次没有写文件。</summary>
public sealed class GuardFix
{
    public string Title;
    public bool Ok;
    public string Message;
    public string Backup;
}

public sealed class GuardReport
{
    public string AeVersion;
    public string PrefsPath;
    public string VersionDir;
    public string SupportFiles;
    public double CacheFreeGB = -1;
    public bool AeRunning;
    public readonly List<GuardItem> Items = new();

    public int Count(GuardLevel level)
    {
        int n = 0;
        foreach (GuardItem i in Items)
            if (i.Level == level) n++;
        return n;
    }

    public string Conclusion
    {
        get
        {
            List<GuardLevel> levels = new List<GuardLevel>(Items.Count);
            foreach (GuardItem i in Items) levels.Add(i.Level);
            return Guard.Verdict(levels);
        }
    }
}

public enum ExitVerdict
{
    NoHistory,
    Running,
    Clean,
    Suspect,
    /// <summary>进程确实退出了，但没拿到退出码——证据不足，既不能说正常也不能说崩溃。</summary>
    Uncertain
}

/// <summary>上次观测到的 AE 进程状态与能拿到的退出证据。字段全是可序列化的简单值，方便自检做往返。</summary>
public sealed class GuardState
{
    public int Pid { get; set; }
    public string Phase { get; set; }
    public double PrivateMB { get; set; }
    public double WorkingSetMB { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public bool Graceful { get; set; }
    public DateTime? ProcessStartUtc { get; set; }
    public int? ExitCode { get; set; }
    /// <summary>取得退出码的观测时间，不是系统的精确退出时刻。</summary>
    public DateTime? ExitTimeUtc { get; set; }
    public string ExitEvidence { get; set; }
    /// <summary>同一次会话里更早的 AfterFX 进程是否非零退出；不为最后一个进程的 0 掩盖。</summary>
    public bool SessionHadAbnormalExit { get; set; }
    public bool SessionHadUncertainExit { get; set; }
}

/// <summary>
/// 未响应判定。Windows 自己把窗口标成"not responding"是 5 秒，
/// 托盘的采样周期是 2 秒，所以连续 3 次（约 6 秒）都卡住才认——
/// 只卡一两次的多半是一次重绘或一次同步 IO，报出来就是误报。
/// 同一次卡死只提示一次，恢复响应后重新计数。
/// </summary>
public sealed class HungWatcher
{
    public const int DefaultThreshold = 3;

    private readonly int _threshold;
    private int _count;
    private bool _alerted;

    public HungWatcher(int threshold = DefaultThreshold) => _threshold = Math.Max(1, threshold);

    public int Consecutive => _count;

    /// <summary>喂一次采样，返回本次是否应该弹提示。</summary>
    public bool Feed(bool hung)
    {
        if (!hung)
        {
            _count = 0;
            _alerted = false;
            return false;
        }

        _count++;
        if (_count < _threshold || _alerted) return false;
        _alerted = true;
        return true;
    }
}

/// <summary>
/// 致命体检项的重复提醒。首次一定提示；同一标题持续存在时按冷却再提示。
/// 冷却按标题分别计时，所以实测文本变化（命中行数变了）或另一项被修好，
/// 都不会让还在的那个问题绕过冷却重新弹一遍。项消失后计时作废，再出现立即提示。
/// </summary>
public sealed class GuardAlertTracker
{
    public const double RepeatMinutes = 30;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _lastAlerts = new(StringComparer.OrdinalIgnoreCase);

    public bool ShouldAlert(IEnumerable<GuardItem> items, DateTime utcNow, double repeatMinutes = RepeatMinutes)
    {
        List<string> current = items == null
            ? new List<string>()
            : items.Where(x => x != null && x.Level == GuardLevel.Fatal && !string.IsNullOrWhiteSpace(x.Title))
                   .Select(x => x.Title)
                   .Distinct(StringComparer.OrdinalIgnoreCase)
                   .ToList();

        lock (_gate)
        {
            foreach (string gone in _lastAlerts.Keys
                         .Where(key => !current.Contains(key, StringComparer.OrdinalIgnoreCase))
                         .ToList())
                _lastAlerts.Remove(gone);

            bool alert = false;
            foreach (string title in current)
            {
                if (_lastAlerts.TryGetValue(title, out DateTime last) &&
                    (utcNow - last).TotalMinutes < Math.Max(0, repeatMinutes)) continue;
                _lastAlerts[title] = utcNow;
                alert = true;
            }
            return alert;
        }
    }
}

/// <summary>
/// AE 崩溃与未响应防护。一次体检只读不写（除了记录"我看到它在运行"），
/// 修复单独走 Fix，且只在 AE 未运行时执行。
///
/// 每一项的依据都写在对应方法的注释里，不自造结论：压缩磁盘缓存与旧版 Intel OpenCL
/// 两条来自 Adobe 官方已知问题页，其余是本地可观测事实（目录、文件、字节数、时间戳）。
/// </summary>
public static class Guard
{
    /// <summary>
    /// 媒体缓存目录的告警阈值。取 20 GB 的理由：本机偏好里 AE 的磁盘缓存上限是 40 GB，
    /// 越过一半说明这个目录已经长期没清过；文件数越多，残留半截写入的索引/数据库文件的
    /// 概率越高，而这类残留正是"导入即崩"最常见的来源。缓存清掉 AE 会自己重建，代价只是重算。
    /// </summary>
    public const long CacheWarnBytes = 20L * 1024 * 1024 * 1024;

    /// <summary>自动保存间隔超过 20 分钟就认为一次崩溃丢掉的工作量已经难以接受。</summary>
    public const int AutoSaveWarnMinutes = 20;

    /// <summary>官方确认会让 AE 启动即崩的旧版 Intel OpenCL 组件版本。</summary>
    public const string BadIntelOpenClVersion = "20.19.15.4531";

    private static readonly JsonSerializerOptions StateOpts = new JsonSerializerOptions { WriteIndented = true };

    // ── 纯函数：自检直接喂参数，不碰磁盘 ─────────────────────────────

    /// <summary>
    /// 26.0 / 26.2 官方确认默认开启压缩磁盘缓存并因此崩溃。
    /// 只认这两个小版本：别的版本没有官方结论，宁可说"不受影响"，也不替 Adobe 下判断。
    /// </summary>
    public static bool IsCompressedCacheRisk(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return false;
        if (!System.Version.TryParse(version.Trim(), out System.Version v)) return false;
        return v.Major == 26 && (v.Minor == 0 || v.Minor == 2);
    }

    /// <summary>文件版本恰好等于已知的坏版本才算命中，版本号后面带别的数字的不算。</summary>
    public static bool IsOldIntelOpenCl(string fileVersion)
    {
        if (string.IsNullOrWhiteSpace(fileVersion)) return false;
        return string.Equals(fileVersion.Trim(), BadIntelOpenClVersion, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCacheOver(long bytes) => bytes > CacheWarnBytes;

    public static bool IsAutoSaveRisky(int minutes) => minutes <= 0 || minutes > AutoSaveWarnMinutes;

    /// <summary>偏好里的布尔值有 01 / 1 / true / "1" 几种写法，统一按开启处理。</summary>
    public static bool IsPrefOn(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string v = raw.Trim().Trim('"');
        return v == "01" || v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析成分钟；解析不了返回 -1，让调用方如实报告"无法判定"而不是当成 0。</summary>
    public static int ParseMinutes(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return -1;
        return int.TryParse(raw.Trim().Trim('"'), out int n) ? n : -1;
    }

    /// <summary>
    /// 崩溃特征行识别。日志里真正的崩溃痕迹是异常名、fault 地址和堆栈帧，
    /// 所以除了关键字还认 "at " / "#0" / "0x" 这类行首特征。
    /// </summary>
    public static bool LooksLikeCrashLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        string s = line.Trim();
        if (s.StartsWith("at ", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.StartsWith("\\tat", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.StartsWith("#0", StringComparison.Ordinal)) return true;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return true;

        string low = s.ToLowerInvariant();
        return low.Contains("crash") || low.Contains("exception") || low.Contains("fault") ||
               low.Contains("assert") || low.Contains("fatal");
    }

    /// <summary>
    /// 0 字节的数据库/索引文件是缓存写坏的典型痕迹：AE 先建文件再写内容，
    /// 中途崩溃或被强杀就会留下空壳，下次导入素材时读到它就崩。
    /// </summary>
    public static bool IsSuspiciousZeroFile(string name, long length)
    {
        if (length != 0 || string.IsNullOrEmpty(name)) return false;
        string n = name.ToLowerInvariant();
        if (n.EndsWith(".db") || n.EndsWith(".sqlite") || n.EndsWith(".dat") || n.EndsWith(".idx")) return true;
        return n.Contains("cache") || n.Contains("index") || n.Contains("database");
    }

    /// <summary>
    /// 在偏好文本里找"键名含关键字"的行，返回原始节名/键名/值。
    /// 纯函数：不读磁盘，自检可以直接喂字符串。
    /// </summary>
    public static List<PrefHit> ScanPrefText(string file, string text, string needle)
    {
        List<PrefHit> hits = new List<PrefHit>();
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(needle)) return hits;

        string section = "";
        foreach (string raw in text.Split('\n'))
        {
            string t = raw.TrimEnd('\r').Trim();
            if (t.Length >= 2 && t[0] == '[' && t[^1] == ']')
            {
                section = t.Trim('[', ']').Trim('"');
                continue;
            }

            int eq = t.IndexOf('=');
            if (eq <= 0) continue;

            string keyPart = t[..eq].Trim();
            if (keyPart.Length < 2 || keyPart[0] != '"' || keyPart[^1] != '"') continue;

            string key = keyPart[1..^1];
            if (key.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0) continue;

            hits.Add(new PrefHit
            {
                File = file,
                Section = section,
                Key = key,
                Value = t[(eq + 1)..].Trim()
            });
        }
        return hits;
    }

    /// <summary>把所有项汇总成一句话。纯函数，自检直接喂等级。</summary>
    public static string Verdict(IEnumerable<GuardLevel> levels)
    {
        int fatal = 0, warn = 0;
        if (levels != null)
        {
            foreach (GuardLevel l in levels)
            {
                if (l == GuardLevel.Fatal) fatal++;
                else if (l == GuardLevel.Warn) warn++;
            }
        }

        if (fatal > 0) return $"发现 {fatal} 项会导致启动崩溃的问题，建议先处理再开工程。";
        if (warn > 0) return $"没有致命项，有 {warn} 项值得处理。";
        return "没有发现已知的崩溃风险。";
    }

    public static string SerializeState(GuardState s) => JsonSerializer.Serialize(s, StateOpts);

    public static GuardState ParseState(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<GuardState>(json, StateOpts); }
        catch { return null; }
    }

    /// <summary>
    /// 判断上次是否正常退出。进程退出码是直接的进程证据：0 判正常，非 0 只判疑似异常
    /// （外部结束进程也会产生非零码）。偏好文件在 AE 运行期间同样会被写入，
    /// 所以时间戳只作报告里的线索；拿不到退出码时返回 Uncertain，不替用户下结论。
    /// </summary>
    public static ExitVerdict ClassifyExit(GuardState last, bool aeRunning, DateTime? prefsWrittenUtc,
        int? exitCode = null)
    {
        if (aeRunning) return ExitVerdict.Running;
        if (last == null || last.Pid <= 0) return ExitVerdict.NoHistory;
        if (last.SessionHadAbnormalExit) return ExitVerdict.Suspect;

        int? evidence = exitCode ?? last.ExitCode;
        if (evidence.HasValue && evidence.Value != 0) return ExitVerdict.Suspect;
        if (last.SessionHadUncertainExit) return ExitVerdict.Uncertain;
        if (evidence.HasValue) return ExitVerdict.Clean;
        if (last.Graceful) return ExitVerdict.Clean;
        return ExitVerdict.Uncertain;
    }

    /// <summary>NTSTATUS 风格的退出码在十进制下看不懂，十六进制才是能拿去搜的那个数。</summary>
    public static string FormatExitCode(int code) => $"{code}（0x{unchecked((uint)code):X8}）";

    // ── 体检 ──────────────────────────────────────────────────────

    public static bool IsAeRunning()
    {
        Process[] ps = Array.Empty<Process>();
        try
        {
            ps = Process.GetProcessesByName("AfterFX");
            return ps.Length > 0;
        }
        catch { return false; }
        finally
        {
            foreach (Process p in ps) p.Dispose();
        }
    }

    public static GuardReport Run(Config cfg) => Run(cfg, null, null);

    /// <summary>
    /// 跑一次体检。sample / gpu 由调用方提供时直接复用，不再重新采一遍。
    ///
    /// 为什么要留这个口子：托盘面板每秒都在采样，体检却每 30 秒单独再采一次
    /// 系统内存与显存——同一轮里做两遍同样的事，PDH 采集与 DXGI 枚举都不是免费的。
    /// 复用调用方已有的读数，两边看到的也是同一时刻的数据。
    /// </summary>
    public static GuardReport Run(Config cfg, Snapshot sample, GpuSample gpu)
    {
        GuardReport rep = new GuardReport();

        AEPrefs prefs = null;
        try { prefs = AEPrefs.Find(cfg); } catch { }

        rep.PrefsPath = prefs?.FilePath;
        rep.VersionDir = prefs != null ? Path.GetDirectoryName(prefs.FilePath) : FindVersionDir(cfg);
        rep.AeVersion = prefs?.AeVersion ?? (rep.VersionDir == null ? null : Path.GetFileName(rep.VersionDir));
        rep.AeRunning = IsAeRunning();

        Safe(rep, "压缩磁盘缓存", () => CheckCompressedCache(rep, prefs));
        Safe(rep, "旧版 Intel OpenCL", () => CheckIntelOpenCl(rep));
        Safe(rep, "崩溃日志", () => CheckLogs(rep));
        Safe(rep, "媒体缓存", () => CheckMediaCache(rep));
        Safe(rep, "上次退出", () => CheckLastExit(cfg, rep));
        Safe(rep, "自动保存", () => CheckAutoSave(rep, prefs));
        Safe(rep, "GPU 硬件加速", () => CheckGpu(rep, prefs));
        Safe(rep, "环境预检", () => rep.Items.AddRange(
            EnvCheck.Run(cfg, sample ?? Snapshot.Sample(), gpu ?? GpuProbe.Shared.Sample(null), prefs, rep)));

        // 干扰项体检：后台录制、预读取、杀软扫描、电源计划。
        // 这些跟 AE 崩溃无关，但跟"机器慢"直接相关。低配机用户往往
        // 先抱怨卡顿，才想起崩溃，所以放在这里一起看。
        Safe(rep, "性能干扰项", () => rep.Items.AddRange(
            Interference.Run(cfg, prefs)));

        return rep;
    }

    /// <summary>单项检查失败只降级成"无法判定"，绝不让整份体检崩掉。</summary>
    private static void Safe(GuardReport rep, string title, Action check)
    {
        int before = rep.Items.Count;
        try
        {
            check();
            if (rep.Items.Count == before) Add(rep, GuardLevel.Info, title, "无法判定（这项检查没有产生结果）", null);
        }
        catch (Exception ex)
        {
            if (rep.Items.Count != before) rep.Items.RemoveRange(before, rep.Items.Count - before);
            Add(rep, GuardLevel.Info, title, "无法判定：" + ex.Message,
                "读取失败不影响其它检查，可在 AE 里手动确认这一项。");
        }
    }

    private static void Add(GuardReport rep, GuardLevel level, string title,
        string actual, string advice, string fixId = null)
    {
        rep.Items.Add(new GuardItem
        {
            Level = level,
            Title = title,
            Actual = actual,
            Advice = advice,
            FixId = fixId
        });
    }

    /// <summary>
    /// 偏好文件里找不到主文件时，仍然按版本号子目录去做目录类检查。
    /// 根目录从 Config 解析（用户覆盖优先），不在这里重复探测。
    /// </summary>
    private static string FindVersionDir(Config cfg)
    {
        try
        {
            List<string> dirs = AEPrefs.VersionDirs(cfg);
            return dirs.Count > 0 ? dirs[0] : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 压缩磁盘缓存。这个键的位置随版本和语言变过：本机 26.0 中文版在主偏好里只有
    /// ["Disk Cache Controls"] 的 Enabled/Folder/Max Size，真正的 "Compressed" 落在
    /// 同目录的「设置-indep-general.txt」里；MC Prefs 是另一份 XML 跟它无关。
    /// 所以这里不假设键名和位置，按文件搜含 Compress 的键，把原始键名一并报出来。
    /// </summary>
    private static void CheckCompressedCache(GuardReport rep, AEPrefs prefs)
    {
        if (prefs == null && rep.VersionDir == null)
        {
            Add(rep, GuardLevel.Info, "压缩磁盘缓存", "没有找到 AE 偏好目录，无法判定", null);
            return;
        }

        List<PrefHit> hits = FindPrefHits(rep.VersionDir, "compress");

        if (!IsCompressedCacheRisk(rep.AeVersion))
        {
            Add(rep, GuardLevel.Info, "压缩磁盘缓存",
                $"AE {rep.AeVersion} 不在官方已知受影响范围（26.0 / 26.2）",
                "无需处理。若遇到无规律崩溃，再按官方已知问题页逐项核对。");
            return;
        }

        if (hits.Count == 0)
        {
            Add(rep, GuardLevel.Warn, "压缩磁盘缓存",
                $"AE {rep.AeVersion} 属于受影响版本，但偏好文件里没有找到含 Compress 的配置项（已查主偏好、各 -indep 分项与 MC Prefs）",
                "未找到该配置项，请在 AE 内手动确认：偏好设置 → 磁盘 → 磁盘缓存，取消勾选 Enable Compressed Frames (Lossless)。工具不猜键名去改。");
            return;
        }

        PrefHit hit = PickCompressHit(hits);
        string extra = hits.Count > 1 ? $"（共 {hits.Count} 处含 Compress 的键，此处按磁盘缓存节优先）" : "";

        if (IsPrefOn(hit.Value))
            Add(rep, GuardLevel.Fatal, "压缩磁盘缓存",
                hit.Where + " — 已开启" + extra,
                "Adobe 官方确认：26.0/26.2 默认开启压缩磁盘缓存，与部分工程或硬件不兼容会直接崩溃。关掉它，或 memctl guard --fix 自动改（改前备份）。",
                "compress");
        else
            Add(rep, GuardLevel.Ok, "压缩磁盘缓存",
                hit.Where + " — 已关闭" + extra,
                "保持关闭。");
    }

    /// <summary>优先挑"磁盘缓存"那一节里的键，避免误改到导出设置里的压缩选项。</summary>
    private static PrefHit PickCompressHit(List<PrefHit> hits)
    {
        foreach (PrefHit h in hits)
            if (h.Section.IndexOf("Disk Cache", StringComparison.OrdinalIgnoreCase) >= 0) return h;
        return hits[0];
    }

    /// <summary>
    /// 在偏好目录里按"行"搜关键字。只扫看起来像偏好文本的文件：
    /// 顶层 *.txt 与名字里带 MC Prefs 的那份（它没有扩展名）。超过 4 MB 的跳过，
    /// 因为那多半是导出预设之类的巨型数据，搜它只会带来假命中。
    /// </summary>
    public static List<PrefHit> FindPrefHits(string versionDir, string needle)
    {
        List<PrefHit> list = new List<PrefHit>();
        foreach (string f in PrefFiles(versionDir))
        {
            try { list.AddRange(ScanPrefText(f, File.ReadAllText(f), needle)); }
            catch { }
        }
        return list;
    }

    /// <summary>候选偏好文件：顶层 *.txt 加上没有扩展名的 MC Prefs，超过 4 MB 的排除。</summary>
    private static List<string> PrefFiles(string versionDir)
    {
        List<string> list = new List<string>();
        if (string.IsNullOrEmpty(versionDir) || !Directory.Exists(versionDir)) return list;

        string[] files;
        try { files = Directory.GetFiles(versionDir); }
        catch { return list; }

        foreach (string f in files)
        {
            string name = Path.GetFileName(f);
            bool prefLike = name.Contains("MC Prefs", StringComparison.OrdinalIgnoreCase) ||
                            Path.GetExtension(name).Equals(".txt", StringComparison.OrdinalIgnoreCase);
            if (!prefLike) continue;

            try
            {
                if (new FileInfo(f).Length > 4L * 1024 * 1024) continue;
            }
            catch { continue; }
            list.Add(f);
        }
        return list;
    }

    /// <summary>
    /// 按节名+键名找持有这个键的偏好文件，返回已加载的实例，找不到返回 null。
    /// 为什么要逐份找：26.0 中文版把 [Auto Save] 整节放在「设置-indep-general.txt」里，
    /// 主偏好文件里根本没有这一节，只查主文件会得出"自动保存不存在"这种错误结论。
    /// </summary>
    public static AEPrefs FindPrefHolder(GuardReport rep, AEPrefs main, string section, string key)
    {
        if (main != null)
        {
            try
            {
                if (main.Get(section, key) != null) return main;
            }
            catch { }
        }

        foreach (string f in PrefFiles(rep.VersionDir))
        {
            if (main != null && string.Equals(f, main.FilePath, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                AEPrefs p = new AEPrefs { FilePath = f, AeVersion = rep.AeVersion };
                p.Load();
                if (p.Get(section, key) != null) return p;
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// 旧版 Intel OpenCL。官方已知问题：系统里注册了 igdrcl64.dll 版本 20.19.15.4531
    /// 时 AE 会在启动阶段崩溃。只查系统目录两条路径，不去扫 DriverStore（那要递归几万个目录，
    /// 而驱动正常工作时装到系统目录的就是同一份文件）。
    /// </summary>
    private static void CheckIntelOpenCl(GuardReport rep)
    {
        string[] candidates =
        {
            Path.Combine(Environment.SystemDirectory, "igdrcl64.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "igdrcl64.dll")
        };

        List<string> found = new List<string>();
        string bad = null;
        foreach (string path in candidates)
        {
            try
            {
                if (!File.Exists(path)) continue;
                string ver = null;
                try { ver = FileVersionInfo.GetVersionInfo(path).FileVersion; } catch { }
                found.Add(path + "  版本 " + (ver ?? "读不到"));
                if (IsOldIntelOpenCl(ver)) bad = path + "  版本 " + ver;
            }
            catch { }
        }

        if (bad != null)
        {
            Add(rep, GuardLevel.Fatal, "旧版 Intel OpenCL",
                "命中已知问题版本：" + bad,
                "Adobe 官方确认：旧版 Intel 图形驱动注册的 igdrcl64.dll 20.19.15.4531 会让 AE 在启动阶段崩溃。更新或重装 Intel 显卡驱动即可；工具不改系统文件。");
            return;
        }

        if (found.Count > 0)
        {
            Add(rep, GuardLevel.Info, "旧版 Intel OpenCL",
                string.Join("；", found),
                "版本不等于已知问题版本，不处理。");
            return;
        }

        Add(rep, GuardLevel.Ok, "旧版 Intel OpenCL",
            "系统目录里没有 igdrcl64.dll（System32 / SysWOW64）",
            "不会因为这一项在启动时崩溃。");
    }

    /// <summary>
    /// 崩溃日志。AE 默认不写日志，所以"目录为空"本身是一个可报告的状态，不是错误：
    /// 要查崩溃就得先在「帮助 → 启用日志记录」里打开，打开后才会出现一个空的日志文件。
    /// </summary>
    private static void CheckLogs(GuardReport rep)
    {
        if (rep.VersionDir == null)
        {
            Add(rep, GuardLevel.Info, "崩溃日志", "没有找到 AE 版本目录，无法定位日志", null);
            return;
        }

        string dir = Path.Combine(rep.VersionDir, "logs");
        if (!Directory.Exists(dir))
        {
            Add(rep, GuardLevel.Info, "崩溃日志",
                dir + " 不存在",
                "崩溃后没有日志可查。在 AE 里「帮助 → 启用日志记录」，之后再崩就有 After Effects Log.txt。");
            return;
        }

        FileInfo[] files;
        try
        {
            files = SafeFileEnumerator.Files(dir, allowReparseRoot: true).Select(f => new FileInfo(f)).ToArray();
        }
        catch
        {
            Add(rep, GuardLevel.Info, "崩溃日志", dir + " 读取失败", "可手动打开该目录确认。");
            return;
        }

        if (files.Length == 0)
        {
            Add(rep, GuardLevel.Info, "崩溃日志",
                dir + " 存在但为空 —— 说明日志记录没有开启（AE 默认不写日志）",
                "需要查崩溃就在 AE 里「帮助 → 启用日志记录」；开启后会生成一个空的 After Effects Log.txt，崩溃后才有内容。");
            return;
        }

        Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));

        List<string> recent = new List<string>();
        for (int i = 0; i < files.Length && i < 3; i++)
            recent.Add($"{files[i].Name}（{files[i].LastWriteTime:yyyy-MM-dd HH:mm}，{SizeText(files[i].Length)}）");

        List<string> crashLines = new List<string>();
        try
        {
            string text = ReadTail(files[0].FullName, 262144);
            foreach (string line in text.Split('\n'))
            {
                if (!LooksLikeCrashLine(line)) continue;
                crashLines.Add(Clip(line.Trim(), 70));
                if (crashLines.Count >= 3) break;
            }
        }
        catch { }

        if (crashLines.Count > 0)
            Add(rep, GuardLevel.Warn, "崩溃日志",
                $"最近 {recent.Count} 个日志：{string.Join("；", recent)}。最新日志里命中 {crashLines.Count} 行崩溃特征：{string.Join(" | ", crashLines)}",
                "把最新那份日志留着，与「上次退出」的阶段和内存数字对照，能缩到具体是导入、预览还是渲染时崩的。");
        else
            Add(rep, GuardLevel.Info, "崩溃日志",
                $"最近 {recent.Count} 个日志：{string.Join("；", recent)}。最新日志里没有命中崩溃特征行",
                "日志已开启但当前没有崩溃痕迹。");
    }

    /// <summary>媒体缓存：看总量和明显的损坏痕迹（0 字节的数据库/索引文件）。</summary>
    private static void CheckMediaCache(GuardReport rep)
    {
        if (rep.VersionDir == null)
        {
            Add(rep, GuardLevel.Info, "媒体缓存", "没有找到 AE 版本目录，无法定位缓存", null);
            return;
        }

        string dir = Path.Combine(rep.VersionDir, "Cache");
        if (!Directory.Exists(dir))
        {
            Add(rep, GuardLevel.Info, "媒体缓存", dir + " 尚未生成", "AE 还没落过磁盘预览缓存，无需处理。");
            return;
        }

        long bytes = 0;
        int files = 0;
        List<string> zero = new List<string>();
        try
        {
            foreach (string f in Enumerate(dir))
            {
                long len;
                try { len = new FileInfo(f).Length; }
                catch { continue; }

                bytes += len;
                files++;
                if (zero.Count < 3 && IsSuspiciousZeroFile(Path.GetFileName(f), len))
                    zero.Add(Path.GetFileName(f));
            }
        }
        catch { }

        string actual = $"{dir} · {SizeText(bytes)} · {files} 个文件";
        if (zero.Count > 0)
            actual += " · 发现 0 字节的数据库/索引文件：" + string.Join("、", zero);

        if (zero.Count > 0)
        {
            Add(rep, GuardLevel.Warn, "媒体缓存", actual,
                "0 字节的缓存数据库是写坏了的典型痕迹，导入素材时可能直接崩。关掉 AE，删掉这些空文件（AE 会重建）。");
            return;
        }

        if (IsCacheOver(bytes))
        {
            Add(rep, GuardLevel.Warn, "媒体缓存", actual + $"（超过 {CacheWarnBytes / 1073741824} GB 阈值）",
                "缓存长期没清过。关掉 AE 后清空这个目录，代价只是下一次预览要重算。");
            return;
        }

        Add(rep, GuardLevel.Ok, "媒体缓存", actual, "总量正常，没有发现损坏痕迹。");
    }

    /// <summary>
    /// 上次是否异常退出。状态文件放在工具目录（Config.GuardStatePath），
    /// 由托盘每次采样刷新；写失败一律吞掉——诊断信息丢了可以接受，影响主流程不行。
    /// </summary>
    private static void CheckLastExit(Config cfg, GuardReport rep)
    {
        GuardState st = ReadState(cfg);
        DateTime? prefsWrite = UtcLastWrite(rep.PrefsPath);
        ExitVerdict verdict = ClassifyExit(st, rep.AeRunning, prefsWrite, st?.ExitCode);

        if (verdict == ExitVerdict.Running)
        {
            int pid = FirstPid("AfterFX");
            string mem = "";
            if (pid > 0)
            {
                try
                {
                    using Process p = Process.GetProcessById(pid);
                    double privMB = p.PrivateMemorySize64 / 1048576.0;
                    mem = $" · 私有 {privMB:F0} MB";
                    RecordRunning(cfg, pid, "未知", privMB, p.WorkingSet64 / 1048576.0);
                }
                catch { }
            }
            Add(rep, GuardLevel.Info, "上次退出",
                $"AE 正在运行（PID {pid}{mem}），本次已记录为观测中",
                "保持 watch / daemon / 托盘运行，退出时才能通过已持有的进程句柄读到退出码；单次 guard 只能记下状态，留不住句柄到下次运行。");
            return;
        }

        if (verdict == ExitVerdict.NoHistory)
        {
            Add(rep, GuardLevel.Info, "上次退出",
                "没有历史记录（状态文件 " + cfg.GuardStatePath + " 不存在或为空）",
                "在 AE 运行期间启动 watch / daemon / 托盘才能建立观测并持有进程句柄；单次 guard 拿不到之后的退出码。");
            return;
        }

        string state = st == null
            ? "（状态文件读不出内容）"
            : $"PID {st.Pid} · 阶段 {st.Phase ?? "未知"} · 私有 {st.PrivateMB:F0} MB · 常驻 {st.WorkingSetMB:F0} MB · 最后观察 {st.LastSeenUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";

        if (verdict == ExitVerdict.Clean)
        {
            string evidence = st?.ExitCode.HasValue == true
                ? "进程退出码 " + FormatExitCode(st.ExitCode.Value)
                : "已有明确正常收尾标记";
            Add(rep, GuardLevel.Ok, "上次退出", state + " · " + evidence + "，判为正常收尾", "无需处理。");
            return;
        }

        if (verdict == ExitVerdict.Uncertain)
        {
            string pref = prefsWrite.HasValue
                ? "偏好最后写入 " + prefsWrite.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                : "偏好写入时间不可用";
            Add(rep, GuardLevel.Info, "上次退出",
                state + " · 没有可用的进程退出码；" + pref + "，证据不足",
                "无法判定上次是正常退出还是异常退出。偏好时间戳在 AE 运行期间也会变，不能当结论；请让 watch / daemon / 托盘在 AE 运行期间常驻，或对照 Windows 事件查看器里的 Application Error / Windows Error Reporting。");
            return;
        }

        string exit = st?.ExitCode.HasValue == true ? " · 进程退出码 " + FormatExitCode(st.ExitCode.Value) : "";
        if (st?.SessionHadAbnormalExit == true)
        {
            Add(rep, GuardLevel.Warn, "上次退出", state + exit + " · 同一次会话里更早的 AfterFX 进程非零退出",
                "整次会话仍判为疑似异常，不因最后一个进程退出码为 0 而改写成正常。结合更早那份取证包、事件查看器与崩溃日志排查。");
            return;
        }

        Add(rep, GuardLevel.Warn, "上次退出", state + exit + " · 非零进程退出码",
            "上次疑似异常退出；非零退出码也可能来自外部结束进程，需结合事件查看器与崩溃日志确认。先处理上面的致命项，再对照崩溃前的时间点。");
    }

    private static void CheckAutoSave(GuardReport rep, AEPrefs prefs)
    {
        AEPrefs holder = FindPrefHolder(rep, prefs, "Auto Save", "Auto Save Interval")
                         ?? FindPrefHolder(rep, prefs, "Auto Save", "Enable Auto Save3");

        if (holder == null)
        {
            Add(rep, GuardLevel.Warn, "自动保存",
                "偏好文件里没有找到 [Auto Save] 节（已查主偏好与各 -indep 分项）",
                "在 AE 里：偏好设置 → 自动保存，确认已开启并把间隔设到 10 分钟左右。工具不猜键名去改。");
            return;
        }

        string where = "[" + Path.GetFileName(holder.FilePath) + "] ";
        string enabled = holder.Get("Auto Save", "Enable Auto Save3") ?? holder.Get("Auto Save", "Enable Auto Save RQ2");
        string interval = holder.Get("Auto Save", "Auto Save Interval");

        if (enabled == null && interval == null)
        {
            Add(rep, GuardLevel.Warn, "自动保存",
                where + "找到了 [Auto Save] 节，但里面没有间隔与开关键",
                "在 AE 里：偏好设置 → 自动保存，确认已开启并把间隔设到 10 分钟左右。");
            return;
        }

        int minutes = ParseMinutes(interval);

        if (enabled != null && !IsPrefOn(enabled))
        {
            Add(rep, GuardLevel.Warn, "自动保存",
                where + $"Enable Auto Save3 = {enabled} — 已关闭",
                "崩溃时会丢掉上一次手动保存之后的全部工作。建议开启并把间隔设为 10 分钟，或 memctl guard --fix。",
                "autosave");
            return;
        }

        if (minutes < 0)
        {
            Add(rep, GuardLevel.Warn, "自动保存",
                where + "自动保存已开启，但间隔读不出来（原始值 " + (interval ?? "缺失") + "）",
                "在 AE 里确认间隔；建议 10 分钟。");
            return;
        }

        if (IsAutoSaveRisky(minutes))
        {
            Add(rep, GuardLevel.Warn, "自动保存",
                where + $"间隔 {minutes} 分钟（超过 {AutoSaveWarnMinutes} 分钟）",
                $"崩溃时最多丢 {minutes} 分钟的工作。建议改成 10 分钟，或 memctl guard --fix。",
                "autosave");
            return;
        }

        Add(rep, GuardLevel.Ok, "自动保存", where + $"已开启，间隔 {minutes} 分钟", "保持。");
    }

    /// <summary>
    /// GPU / 硬件加速只作参考输出。关掉它会明显变慢，是否值得换稳定性是用户的权衡，
    /// 工具不在这里给"关掉"的建议——那不是能替用户决定的事。
    /// </summary>
    private static void CheckGpu(GuardReport rep, AEPrefs prefs)
    {
        if (prefs == null)
        {
            Add(rep, GuardLevel.Info, "GPU 硬件加速", "没有找到主偏好文件，无法判定", null);
            return;
        }

        List<string> parts = new List<string>();
        foreach (string depth in new[] { "8bpc", "16bpc", "32bpc" })
        {
            string v = prefs.Get("Hardware Accelerated Viewers v2 (" + depth + ")", "Enable Always");
            if (v != null) parts.Add($"{depth} {(IsPrefOn(v) ? "开" : "关")}");
        }

        string guid = prefs.Get("XML Project Format", "Mercury GPU Accelerator GUID");
        if (!string.IsNullOrEmpty(guid)) parts.Add("渲染器 GUID " + guid);

        if (parts.Count == 0)
        {
            Add(rep, GuardLevel.Info, "GPU 硬件加速", "偏好里没有硬件加速相关键，无法判定",
                "在 AE 里：偏好设置 → 预览，可以自己确认。");
            return;
        }

        Add(rep, GuardLevel.Info, "GPU 硬件加速", "预览硬件加速 " + string.Join(" · ", parts),
            "仅作参考，不建议擅自关闭：硬件加速对预览速度影响很大，稳定性与速度的取舍由你决定。");
    }

    // ── 自动修复 ──────────────────────────────────────────────────

    /// <summary>
    /// 只修可安全回退的两项：压缩磁盘缓存、自动保存间隔。
    /// AE 运行时一律不写——它退出时会把偏好整份回写，改了也会被覆盖。
    /// </summary>
    public static List<GuardFix> Fix(Config cfg, GuardReport rep)
    {
        List<GuardFix> list = new List<GuardFix>();

        List<GuardItem> targets = rep.Items.FindAll(i => i.FixId != null);
        if (targets.Count == 0)
        {
            list.Add(new GuardFix { Ok = true, Title = "无需修复", Message = "没有可安全自动修复的项。" });
            return list;
        }

        if (IsAeRunning())
        {
            list.Add(new GuardFix
            {
                Ok = false,
                Title = "跳过全部",
                Message = "AE 正在运行。它退出时会把偏好设置整份写回，现在的改动会被覆盖，所以不写。请先完全退出 After Effects。"
            });
            return list;
        }

        foreach (GuardItem it in targets)
        {
            try
            {
                if (it.FixId == "compress") FixCompress(rep, list);
                else if (it.FixId == "autosave") FixAutoSave(cfg, rep, list);
            }
            catch (Exception ex)
            {
                list.Add(new GuardFix { Ok = false, Title = it.Title, Message = "修复失败：" + ex.Message });
            }
        }
        return list;
    }

    private static void FixCompress(GuardReport rep, List<GuardFix> list)
    {
        List<PrefHit> hits = FindPrefHits(rep.VersionDir, "compress");
        if (hits.Count == 0)
        {
            list.Add(new GuardFix
            {
                Ok = false,
                Title = "压缩磁盘缓存",
                Message = "偏好里找不到含 Compress 的键，无法自动修复。请手动关闭：偏好设置 → 磁盘 → 磁盘缓存 → 取消 Enable Compressed Frames (Lossless)。"
            });
            return;
        }

        PrefHit hit = PickCompressHit(hits);

        AEPrefs file = new AEPrefs { FilePath = hit.File, AeVersion = rep.AeVersion };
        file.Load();
        string before = file.Get(hit.Section, hit.Key);

        if (!file.Set(hit.Section, hit.Key, "00"))
        {
            list.Add(new GuardFix
            {
                Ok = true,
                Title = "压缩磁盘缓存",
                Message = $"{Path.GetFileName(hit.File)} 的 [{hit.Section}] \"{hit.Key}\" 已经是 00，无需改动。"
            });
            return;
        }

        string bak = file.Commit();
        list.Add(new GuardFix
        {
            Ok = true,
            Title = "压缩磁盘缓存",
            Message = $"{Path.GetFileName(hit.File)} · [{hit.Section}] \"{hit.Key}\" 从 {before} 改成 00",
            Backup = bak
        });
    }

    private static void FixAutoSave(Config cfg, GuardReport rep, List<GuardFix> list)
    {
        AEPrefs main = null;
        try { main = AEPrefs.Find(cfg); } catch { }

        AEPrefs prefs = FindPrefHolder(rep, main, "Auto Save", "Auto Save Interval")
                        ?? FindPrefHolder(rep, main, "Auto Save", "Enable Auto Save3");
        if (prefs == null)
        {
            list.Add(new GuardFix { Ok = false, Title = "自动保存", Message = "偏好里找不到 [Auto Save] 节，无法自动修复。" });
            return;
        }

        // 值要跟着原文件的写法走：这个文件里字符串是带引号的，写裸数字会让 AE 读成别的类型
        bool changed = prefs.Set("Auto Save", "Auto Save Interval", "\"10\"");

        string enabled = prefs.Get("Auto Save", "Enable Auto Save3");
        if (enabled != null && !IsPrefOn(enabled))
            changed |= prefs.Set("Auto Save", "Enable Auto Save3", "\"1\"");

        if (!changed)
        {
            list.Add(new GuardFix
            {
                Ok = true,
                Title = "自动保存",
                Message = "自动保存已经是开启且 10 分钟，无需改动。"
            });
            return;
        }

        string bak = prefs.Commit();
        list.Add(new GuardFix
        {
            Ok = true,
            Title = "自动保存",
            Message = $"{Path.GetFileName(prefs.FilePath)} · [Auto Save] 间隔设为 10 分钟" +
                      (enabled != null && !IsPrefOn(enabled) ? "，并重新开启自动保存" : ""),
            Backup = bak
        });
    }

    // ── 状态文件 ──────────────────────────────────────────────────

    public static GuardState ReadState(Config cfg)
    {
        try
        {
            if (!File.Exists(cfg.GuardStatePath)) return null;
            return ParseState(File.ReadAllText(cfg.GuardStatePath));
        }
        catch { return null; }
    }

    /// <summary>
    /// 记下"这一刻我看到的 AE"。托盘每轮采样都会调一次，所以写失败的代价只是丢了
    /// 一次诊断基线——这就是这里把异常全部吞掉的原因。
    /// </summary>
    public static bool RecordRunning(Config cfg, int pid, string phase, double privateMB, double workingSetMB,
        DateTime? processStartUtc = null)
    {
        GuardState s = new GuardState
        {
            Pid = pid,
            Phase = phase,
            PrivateMB = privateMB,
            WorkingSetMB = workingSetMB,
            LastSeenUtc = DateTime.UtcNow,
            Graceful = false,
            ProcessStartUtc = processStartUtc
        };
        return RecordExit(cfg, s);
    }

    /// <summary>把观测到的进程状态（含退出证据）落盘。任何失败都只返回 false，不影响采样主流程。</summary>
    public static bool RecordExit(Config cfg, GuardState state)
    {
        if (state == null || cfg == null) return false;
        try
        {
            if (!string.IsNullOrEmpty(cfg.ToolDir)) Directory.CreateDirectory(cfg.ToolDir);
            AtomicFiles.WriteAllText(cfg.GuardStatePath, SerializeState(state));
            return true;
        }
        catch { return false; }
    }

    // ── 小工具 ────────────────────────────────────────────────────

    private static int FirstPid(string name)
    {
        Process[] ps = Array.Empty<Process>();
        try
        {
            ps = Process.GetProcessesByName(name);
            return ps.Length > 0 ? ps[0].Id : 0;
        }
        catch { return 0; }
        finally
        {
            foreach (Process p in ps) p.Dispose();
        }
    }

    private static DateTime? UtcLastWrite(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            return File.GetLastWriteTimeUtc(path);
        }
        catch { return null; }
    }

    private static IEnumerable<string> Enumerate(string dir) =>
        SafeFileEnumerator.Files(dir, allowReparseRoot: true);

    /// <summary>只读日志尾部：崩溃信息总在最后，读整个几 MB 的日志没有意义。</summary>
    private static string ReadTail(string path, int maxBytes)
    {
        using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long start = Math.Max(0, fs.Length - maxBytes);
        fs.Seek(start, SeekOrigin.Begin);

        byte[] buf = new byte[fs.Length - start];
        int read = 0;
        while (read < buf.Length)
        {
            int n = fs.Read(buf, read, buf.Length - read);
            if (n <= 0) break;
            read += n;
        }
        return System.Text.Encoding.UTF8.GetString(buf, 0, read);
    }

    private static string SizeText(long bytes)
    {
        if (bytes >= 1073741824) return (bytes / 1073741824.0).ToString("F2") + " GB";
        if (bytes >= 1048576) return (bytes / 1048576.0).ToString("F1") + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("F0") + " KB";
        return bytes + " B";
    }

    private static string Clip(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
