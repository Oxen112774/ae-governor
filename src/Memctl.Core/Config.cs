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

    /// <summary>AE 安装根目录，用来找 Support Files 与插件目录。</summary>
    public string[] AeRoots { get; set; } = { @"D:\AE", @"C:\Program Files\Adobe" };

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

    public static Config Load()
    {
        string root = Environment.GetEnvironmentVariable("MEMCTL_ROOT");
        string probe = string.IsNullOrWhiteSpace(root)
            ? @"E:\var\tool\memctl.json"
            : Path.Combine(root, "tool", "memctl.json");

        Config cfg = null;
        try
        {
            if (File.Exists(probe))
                cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(probe), Opts);
        }
        catch { }

        cfg ??= new Config();
        cfg.Saved ??= new SavedState();
        cfg.Phase ??= new PhaseThresholds();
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
