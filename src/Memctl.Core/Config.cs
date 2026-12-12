using System.Text.Json;
using System.Text.Json.Serialization;
using memctl.Core;

namespace memctl;

public sealed class SavedState
{
    public string TempOriginal { get; set; }
    public string TmpOriginal { get; set; }
    public bool TempApplied { get; set; }
    public bool PagefileApplied { get; set; }
    public bool PriorityApplied { get; set; }
    public bool AutostartApplied { get; set; }
    public string PagefileOriginal { get; set; }
}

/// <summary>
/// 一条路径的解析结果。除了路径本身，还要带"这个值是哪来的、为什么不可用"，
/// 否则用户看到的只是一个猜出来的目录，出了问题无从判断。
/// </summary>
public sealed class PathChoice
{
    public string Path;

    /// <summary>「默认探测」或「用户指定」，打印配置来源用。</summary>
    public string Source;

    /// <summary>非空表示这条路径不可用及原因。调用方据此跳过或回退，不许静默吞掉。</summary>
    public string Warning;

    public bool Usable => string.IsNullOrEmpty(Warning);
}

public sealed class Config
{
    /// <summary>工作根目录。缓存、临时文件、日志都在这里。</summary>
    public string Root { get; set; } = @"E:\var";

    /// <summary>对外只暴露意图，不暴露阈值。</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Intent Intent { get; set; } = Intent.Smooth;

    /// <summary>被当成"剪辑软件"的进程名（不含 .exe）。</summary>
    public string[] Editors { get; set; } =
    {
        "AfterFX", "JianyingPro", "Photoshop", "Premiere Pro", "Adobe Premiere Pro",
        "Resolve", "vegas", "vegascine", "EDIUS", "CapCut", "HitFilm", "Affinity"
    };

    private static readonly string[] DefaultAeRoots = { @"D:\AE", @"C:\Program Files\Adobe" };

    /// <summary>
    /// AE 安装根目录，用来找 Support Files 与插件目录。
    /// 特殊版本/绿色版常装在 D:\AE、E:\软件 这类地方，所以这一项必须可追加而不是写死。
    /// </summary>
    public string[] AeRoots { get; set; } = DefaultAeRoots.ToArray();

    /// <summary>
    /// 偏好目录覆盖（指向「After Effects」那一层，即各版本号目录的父目录）。
    /// 为空走默认探测；绿色版会把偏好目录重定向，只能靠这一项纠正。
    /// </summary>
    public string PrefsDir { get; set; }

    /// <summary>任何情况下都不碰的进程。</summary>
    public string[] Protect { get; set; } =
    {
        "System", "Idle", "Registry", "Memory Compression", "smss", "csrss", "wininit",
        "winlogon", "services", "lsass", "svchost", "dwm", "explorer", "fontdrvhost",
        "sihost", "ctfmon", "ShellExperienceHost", "StartMenuExperienceHost", "TextInputHost",
        "SearchHost", "SearchIndexer", "MemCompression", "MsMpEng", "NisSrv", "audiodg",
        "SecurityHealthService", "SecurityHealthSystray", "Taskmgr", "memctl", "conhost",
        "WUDFHost", "spoolsv", "dllhost", "RuntimeBroker", "LockApp", "backgroundTaskHost",
        "ApplicationFrameHost", "UserOOBEBroker", "powershell", "pwsh", "cmd", "OpenConsole",
        "WindowsTerminal", "LogonUI", "WmiPrvSE"
    };

    /// <summary>阶段判定阈值。</summary>
    public PhaseThresholds Phase { get; set; } = new PhaseThresholds();

    /// <summary>工作集低于该值不碰，收了也没意义。</summary>
    public int MinTrimMB { get; set; } = 180;

    /// <summary>CPU 静止超过该秒数才算空闲。</summary>
    public int IdleSeconds { get; set; } = 20;

    /// <summary>两次回收之间的冷却秒数，避免抖动。</summary>
    public int CooldownSeconds { get; set; } = 25;

    public int IntervalMs { get; set; } = 1000;

    /// <summary>是否把后台进程内存优先级压到策略指定档位。</summary>
    public bool DowngradeBackgroundPriority { get; set; } = true;

    /// <summary>渲染前预检：提交内存余量警戒线（GB）。</summary>
    public double MinCommitHeadroomGB { get; set; } = 2.0;

    /// <summary>渲染前预检：磁盘剩余警戒线（GB）。</summary>
    public double MinDiskFreeGB { get; set; } = 5.0;

    /// <summary>插件数量超过该值就在预检里提示内存放大风险。</summary>
    public int PluginWarnCount { get; set; } = 800;

    /// <summary>限流命令写入的并发渲染路数上限。</summary>
    public int MaxConcurrentFrames { get; set; } = 6;

    /// <summary>预算评估时给系统和其他程序留的内存地板（GB）。</summary>
    public double ReserveFloorGB { get; set; } = 4.0;

    public SavedState Saved { get; set; } = new SavedState();

    [JsonIgnore] public string ToolDir => Path.Combine(Root, "tool");
    [JsonIgnore] public string TempDir => Path.Combine(Root, "tmp");
    [JsonIgnore] public string CacheDir => Path.Combine(Root, "cache");
    [JsonIgnore] public string ConfigPath => Path.Combine(ToolDir, "memctl.json");
    [JsonIgnore] public string LogPath => Path.Combine(ToolDir, "memctl.log");

    /// <summary>
    /// 上次观测到的 AE 进程状态。放在工具目录而不是日志目录：日志会被截断，
    /// 而这份状态是"上次是否异常退出"的唯一依据，不能跟着日志一起被删。
    /// </summary>
    [JsonIgnore] public string GuardStatePath => Path.Combine(ToolDir, "guard-state.json");

    private static readonly JsonSerializerOptions Opts = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public bool IsEditor(string name, string exe)
    {
        foreach (string e in Editors)
            if (string.Equals(name, e, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(exe))
        {
            string baseName = Path.GetFileNameWithoutExtension(exe);
            foreach (string e in Editors)
                if (string.Equals(baseName, e, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public bool IsProtected(string name, string exe)
    {
        foreach (string p in Protect)
            if (string.Equals(name, p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // ── 路径解析：所有命令都从这里取值，不许各自拼 -- ──────────────────

    /// <summary>默认偏好根：%APPDATA%\Adobe\After Effects，其下是 26.0 这类版本号目录。</summary>
    public static string DefaultPrefsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Adobe", "After Effects");

    /// <summary>
    /// 解析偏好根目录。用户覆盖优先；覆盖不可用时回退默认探测并带上原因——
    /// 绿色版装到别处、用户手抄错路径都是常态，静默回退会让人以为覆盖生效了。
    /// </summary>
    public PathChoice ResolvePrefsRoot()
    {
        if (!string.IsNullOrWhiteSpace(PrefsDir))
        {
            string p = PrefsDir.Trim().TrimEnd('\\', '/');
            string warn = CheckDir(p);
            if (warn == null) return new PathChoice { Path = p, Source = "用户指定" };
            return new PathChoice
            {
                Path = DefaultPrefsRoot,
                Source = "默认探测（用户指定的 " + p + " 不可用）",
                Warning = "偏好目录覆盖不可用：" + warn + "，已回退默认探测"
            };
        }

        string def = DefaultPrefsRoot;
        string defWarn = CheckDir(def);
        return new PathChoice
        {
            Path = def,
            Source = "默认探测",
            Warning = defWarn == null ? null : "默认偏好目录不可用：" + defWarn
        };
    }

    /// <summary>解析安装根目录列表：去重、标注来源，不存在的也留着（附告警）方便排错。</summary>
    public List<PathChoice> ResolveAeRoots()
    {
        List<PathChoice> list = new List<PathChoice>();
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in AeRoots ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string p = raw.Trim().TrimEnd('\\', '/');
            if (!seen.Add(p)) continue;

            bool isDefault = false;
            foreach (string d in DefaultAeRoots)
                if (string.Equals(d.TrimEnd('\\'), p, StringComparison.OrdinalIgnoreCase)) { isDefault = true; break; }

            list.Add(new PathChoice
            {
                Path = p,
                Source = isDefault ? "默认探测" : "用户指定",
                Warning = CheckDir(p)
            });
        }

        // 配置里一条都没有时不能什么都不查，否则等于把默认值弄丢了
        if (list.Count == 0)
        {
            foreach (string d in DefaultAeRoots)
                list.Add(new PathChoice { Path = d, Source = "默认探测", Warning = CheckDir(d) });
        }
        return list;
    }

    /// <summary>目录可用性检查。真读一次目录项，权限问题只有在枚举时才会暴露。</summary>
    private static string CheckDir(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return "路径为空";
            if (!Directory.Exists(path)) return "目录不存在";
            using (var e = Directory.EnumerateFileSystemEntries(path).GetEnumerator())
                e.MoveNext();
            return null;
        }
        catch (Exception ex) { return "目录不可读（" + ex.Message + "）"; }
    }

    /// <summary>
    /// 解析一份配置文本。解析失败返回 null 由调用方兜底成默认配置。
    /// 缺键（旧配置文件）时这里补齐默认值——向后兼容就落在这个方法上。
    /// </summary>
    public static Config Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            Config cfg = JsonSerializer.Deserialize<Config>(json, Opts);
            if (cfg == null) return null;

            Config d = new Config();
            cfg.Saved ??= new SavedState();
            cfg.Phase ??= new PhaseThresholds();
            cfg.Editors ??= d.Editors;
            cfg.Protect ??= d.Protect;
            cfg.AeRoots ??= d.AeRoots;
            return cfg;
        }
        catch { return null; }
    }

    public static Config Load()
    {
        string root = Environment.GetEnvironmentVariable("MEMCTL_ROOT");
        string probe = string.IsNullOrWhiteSpace(root)
            ? @"E:\var\tool\memctl.json"
            : Path.Combine(root, "tool", "memctl.json");

        Config cfg = null;
        try
        {
            if (File.Exists(probe)) cfg = Parse(File.ReadAllText(probe));
        }
        catch { }

        cfg ??= new Config();
        if (!string.IsNullOrWhiteSpace(root)) cfg.Root = root;
        cfg.Save();
        return cfg;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ToolDir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, Opts));
        }
        catch { }
    }
}
