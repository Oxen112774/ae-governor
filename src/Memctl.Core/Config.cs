using System.Text.Json;
using System.Text.Json.Serialization;
using memctl.Core;

namespace memctl;

/// <summary>
/// 保护/建议模式的阈值。默认值全部取自项目里已经存在的硬编码，
/// 只是把它们收拢到一处，让"什么时候算警告、什么时候算危险"只有一个出处。
/// </summary>
public sealed class ProtectThresholds
{
    /// <summary>与 Report.BuildFindings 原有的"已进入需要干预的区间"一致。</summary>
    public double CommitWarnPct { get; set; } = 82;

    /// <summary>与 UiMem.CommitHot 原有的一致：过了它系统随时可能杀进程。</summary>
    public double CommitCriticalPct { get; set; } = 90;

    /// <summary>💬 经验值：专用显存用到 85% 时再开一路并发渲染就容易报显存不足。</summary>
    public double VramWarnPct { get; set; } = 85;

    /// <summary>💬 经验值：95% 时多数工程已经跑不稳。</summary>
    public double VramCriticalPct { get; set; } = 95;

    /// <summary>与 UiMem.PhysHot 原有的一致。</summary>
    public double PhysWarnPct { get; set; } = 90;

    /// <summary>与 Preflight 第 3 项的阻断线一致（GB）。</summary>
    public double PhysCriticalAvailGB { get; set; } = 1.0;

    /// <summary>回到"警告线 − 5 个百分点"以下才复位，防止在阈值附近反复弹提示。</summary>
    public double HysteresisPct { get; set; } = 5;

    /// <summary>同一级别持续存在时的重复提醒间隔（分钟）。</summary>
    public double RepeatMinutes { get; set; } = 10;

    /// <summary>专用显存低于此值的适配器（核显 / 虚拟显卡）不算压力。</summary>
    public double MinVramGB { get; set; } = 1;
}

/// <summary>黑匣子与取证包设置。</summary>
public sealed class BlackBoxSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>作者要求 5~10 秒一条；默认取 5 秒。</summary>
    public int IntervalSeconds { get; set; } = 5;

    /// <summary>单段上限（MB，可带小数便于自检用 1 KB 触发轮转）。1 MB 约 8000 行 ≈ 11 小时，始终只保留当前段与上一段。</summary>
    public double MaxSegmentMB { get; set; } = 1;

    /// <summary>取证包带多少条黑匣子记录，默认 60 条 ≈ 5 分钟。</summary>
    public int TailEntries { get; set; } = 60;

    /// <summary>取证包最多保留多少个，超出删最旧。</summary>
    public int MaxIncidents { get; set; } = 20;

    /// <summary>取证包是否带 AE 日志尾部。注意该文件含 AE 日志内容，转发前需要自行检查。</summary>
    public bool IncludeAeLog { get; set; } = true;
}

/// <summary>一条插件冲突规则。每条都必须有出处。</summary>
public sealed class PluginRule
{
    /// <summary>插件文件名，不分大小写，例如 "Element.aex"。</summary>
    public string File { get; set; }

    /// <summary>一句话说明。</summary>
    public string Note { get; set; }

    /// <summary>出处链接。</summary>
    public string Source { get; set; }
}

/// <summary>一个固定页文件项的原状。恢复时按这份记录逐项重建，而不是一律删光。</summary>
public sealed class PagefileSettingBackup
{
    public string Name { get; set; }
    public uint InitialSize { get; set; }
    public uint MaximumSize { get; set; }
}

/// <summary>
/// 页文件整体原状：自动管理开关 + 全部固定项。
/// 只有这两样都拿到了才算有效快照——少一样就没法还原，只能提示人工处理。
/// </summary>
public sealed class PagefileBackup
{
    public bool? AutomaticManaged { get; set; }
    public List<PagefileSettingBackup> Settings { get; set; } = new();

    public bool IsValid()
    {
        if (!AutomaticManaged.HasValue || Settings == null) return false;
        foreach (PagefileSettingBackup setting in Settings)
            if (setting == null || string.IsNullOrWhiteSpace(setting.Name)) return false;
        return true;
    }
}

public sealed class SavedState
{
    public string TempOriginal { get; set; }
    public string TmpOriginal { get; set; }
    /// <summary>TEMP / TMP 原本是否存在。没这一位就分不清"原本没有"和"没记下来"。</summary>
    public bool TempOriginalExists { get; set; }
    public bool TmpOriginalExists { get; set; }
    /// <summary>REG_SZ / REG_EXPAND_SZ。猜错会改变 %变量% 的展开语义，所以必须原样记下来。</summary>
    public string TempOriginalType { get; set; }
    public string TmpOriginalType { get; set; }
    public bool TempSnapshotComplete { get; set; }
    public bool TempApplied { get; set; }
    public bool PagefileApplied { get; set; }
    public bool PriorityApplied { get; set; }
    public bool AutostartApplied { get; set; }
    /// <summary>
    /// 托盘自启是否已注册。
    ///
    /// 为什么要跟 AutostartApplied 分开：CLI 的 apply --autostart 与托盘菜单
    /// 注册的是两个不同的任务（一个跑 daemon，一个跑托盘），以前却共用
    /// 同一个任务名 memctl 和同一个标志位——两边互相覆盖，开一个关掉另一个，
    /// 菜单上的勾还显示着错的状态。
    /// </summary>
    public bool TrayAutostartApplied { get; set; }
    /// <summary>v1.1.1 及更早只存了页文件路径列表；信息不足，不能据此安全回退。</summary>
    public string PagefileOriginal { get; set; }
    public PagefileBackup PagefileBackup { get; set; }
    /// <summary>undo 已开始但还没确认成功。期间系统可能只恢复了一半。</summary>
    public bool PagefileRestorePending { get; set; }

    // ── 性能调优（memctl tune）的回退记录 ──
    // 每一项都要记两样：原值是什么、原本存不存在。
    // 少了"存不存在"这一位，就分不清"原本是 1"和"原本没这个键"，
    // 还原时就会留下一个本不该存在的键。

    /// <summary>后台录制开关是否被本工具改过。</summary>
    public bool GameDvrApplied { get; set; }
    /// <summary>AppCaptureEnabled 的原值。</summary>
    public string GameDvrAppCaptureOriginal { get; set; }
    /// <summary>AppCaptureEnabled 原本是否存在。</summary>
    public bool GameDvrAppCaptureExisted { get; set; }
    /// <summary>GameDVR_Enabled 的原值。</summary>
    public string GameDvrEnabledOriginal { get; set; }
    /// <summary>GameDVR_Enabled 原本是否存在。</summary>
    public bool GameDvrEnabledExisted { get; set; }

    /// <summary>SysMain 是否被本工具改过。</summary>
    public bool SysMainApplied { get; set; }
    /// <summary>SysMain 原本的启动类型（2=自动 3=手动 4=禁用）。</summary>
    public string SysMainStartTypeOriginal { get; set; }

    /// <summary>电源计划是否被本工具改过。</summary>
    public bool PowerApplied { get; set; }
    /// <summary>原本的电源计划 GUID。</summary>
    public string PowerSchemeOriginal { get; set; }
    /// <summary>原本的电源计划名字，只用于显示。</summary>
    public string PowerSchemeOriginalName { get; set; }

    /// <summary>
    /// 用户是否已经看过首次运行引导。
    ///
    /// 记在这里而不是托盘的内存里：托盘重启（开机自启、更新重启）之后
    /// 不该再弹一次。用户点「跳过」就是明确表示"我不想看"，
    /// 反复弹是骚扰。
    /// </summary>
    public bool OnboardingDone { get; set; }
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
    public string Root { get; set; }

    /// <summary>根目录回退说明。非空表示默认根不可用、自动换到了哪里，status/diag 里展示。</summary>
    [JsonIgnore] public string RootNote { get; set; }

    public Config()
    {
        Root = ResolveDefaultRoot(out string note);
        RootNote = note;
    }

    /// <summary>
    /// 默认工作根：优先 E:\var（历史默认），不可用时回退到本地数据目录。
    /// 为什么不直接用 exe 目录：便携包常放在 U 盘或只读介质上，本地数据目录永远可写。
    /// 想固定位置：环境变量 MEMCTL_ROOT，或配置文件里的 Root，两者都会覆盖这里的默认值。
    /// </summary>
    private static string ResolveDefaultRoot(out string note)
    {
        note = null;
        const string preferred = @"E:\var";
        bool usable = false;
        try
        {
            // E 盘存在时保持老行为：自动创建 E:\var；盘不存在时 CreateDirectory 会失败 → 回退。
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(preferred);
                usable = AePaths.CanWrite(preferred);
            }
        }
        catch { usable = false; }

        if (usable) return preferred;

        string fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "memctl");
        try { Directory.CreateDirectory(fallback); } catch { }
        note = "默认工作根 " + preferred + " 不存在或不可写，已回退到 " + fallback +
               "。想固定位置：设环境变量 MEMCTL_ROOT，或改配置文件里的 Root。";
        return fallback;
    }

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

    /// <summary>
    /// 后台进程的工作集上限（MB）。0 表示不启用限额。
    ///
    /// 这是"限额"而不是"清扫"：平时不碰，系统真缺内存了内核才裁超限的部分。
    /// 相比周期性 EmptyWorkingSet，它不会制造 I/O 尖峰——低配机上这点很关键。
    /// </summary>
    public int BackgroundWorkingSetCapMB { get; set; } = 0;

    /// <summary>
    /// 是否启用动作气泡（带按钮的那种提醒）。
    ///
    /// 关掉之后托盘只保留系统的纯文字气泡，不再弹带按钮的窗口。
    /// 用户拒绝过的建议也会记在这里，重置这个列表就能恢复。
    /// </summary>
    public bool UseActionBubbles { get; set; } = true;

    /// <summary>
    /// 用户明确拒绝过的建议标识。
    ///
    /// 记在配置里而不是内存里：托盘重启之后不该又弹一遍用户已经拒绝的东西。
    /// </summary>
    public List<string> RejectedBubbles { get; set; } = new();

    /// <summary>
    /// 是否给后台程序开效率模式（EcoQoS）。
    ///
    /// 开了以后内核把那些程序挪到能效核上跑，CPU 少给它们算力。
    /// 对"挂着但用不着快"的程序（浏览器、聊天软件）很有用，
    /// 但用户要是嫌"程序反应变慢了"，这个开关必须能关。
    /// </summary>
    public bool UseEcoQos { get; set; } = false;

    /// <summary>
    /// 提交内存水位分档联动。
    ///
    /// 默认开启「预警 → 轻制动 → 强制让路」三档渐进制动：
    /// 平时不动，内存吃紧时按档位把闲置后台的 CPU、磁盘 I/O、工作集逐层压下去，
    /// 水位回落自动还原。所有动作都只针对非保护、非前台、非编辑器进程，
    /// 不冻结、不杀进程，且可在高级设置里整块关掉。
    /// </summary>
    public ThrottleSettings Throttle { get; set; } = new ThrottleSettings();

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

    /// <summary>
    /// 保护模式的四个资源轴阈值。属性名不叫 Protect：上面那个 Protect 是"绝不碰的进程名单"，
    /// 两者同名会让旧配置里的进程数组直接反序列化失败。
    /// </summary>
    public ProtectThresholds ProtectCfg { get; set; } = new ProtectThresholds();

    /// <summary>黑匣子（滚动状态日志）与异常退出取证包。</summary>
    public BlackBoxSettings BlackBox { get; set; } = new BlackBoxSettings();

    /// <summary>
    /// 插件冲突规则表。默认只有 Element 3D 一条——它是 Adobe 官方唯一一篇具名第三方插件的
    /// 崩溃专文；查不到官方或厂商出处的条目一律不收录，宁可漏报也不放大误报。
    /// </summary>
    public PluginRule[] PluginRules { get; set; } = DefaultPluginRules.ToArray();

    /// <summary>默认规则表。Element.aex 文件名 ⚠️ 未在装有 E3D 的机器上核实，按常见安装名暂定。</summary>
    public static readonly PluginRule[] DefaultPluginRules =
    {
        new PluginRule
        {
            File = "Element.aex",
            Note = "Adobe 官方有此插件的崩溃专文：保持插件与 AE 最新；显存吃紧时降低设置或场景复杂度",
            Source = "https://helpx.adobe.com/after-effects/desktop/troubleshooting/fixed-and-known-issues/how-to-avoid-crashes-and-caching-problems-with-video-copilot-ele.html"
        }
    };

    /// <summary>
    /// 日志目录覆盖。留空表示跟随 <see cref="Root"/>。
    ///
    /// 为什么单独拎出来：日志是最容易撑爆一个盘的东西——每条干预、每次气泡
    /// 都往里写，日积月累能到几十 MB。有些人的系统盘就是很紧，
    /// 把日志挪到别的盘比什么都实际。
    /// </summary>
    public string LogsDir { get; set; }

    /// <summary>
    /// 黑匣子目录覆盖。留空表示跟随 <see cref="Root"/>。
    ///
    /// 黑匣子是排查闪退时唯一的现场记录，采样间隔只有几秒，
    /// 体积比普通日志大一个量级——更需要放在空间充裕的地方。
    /// </summary>
    public string BlackBoxDir { get; set; }

    /// <summary>
    /// 取证包目录覆盖。留空表示跟随 <see cref="Root"/>。
    ///
    /// 取证包是发给别人看的成品，体积大（带 AE 日志尾部），
    /// 放大了不适合发，放大了占地方。单独指定最实用。
    /// </summary>
    public string IncidentsDirOverride { get; set; }

    [JsonIgnore] public string ToolDir => Path.Combine(Root, "tool");
    [JsonIgnore] public string TempDir => Path.Combine(Root, "tmp");
    [JsonIgnore] public string CacheDir => Path.Combine(Root, "cache");
    [JsonIgnore] public string ConfigPath => Path.Combine(ToolDir, "memctl.json");

    /// <summary>普通日志路径。跟随 <see cref="LogsDir"/>，未指定时在工具目录下。</summary>
    [JsonIgnore]
    public string LogPath => Path.Combine(
        string.IsNullOrWhiteSpace(LogsDir) ? ToolDir : LogsDir, "memctl.log");

    /// <summary>黑匣子路径。跟随 <see cref="BlackBoxDir"/>，未指定时在工具目录下。</summary>
    [JsonIgnore]
    public string BlackBoxPath => Path.Combine(
        string.IsNullOrWhiteSpace(BlackBoxDir) ? ToolDir : BlackBoxDir, "blackbox.log");

    /// <summary>黑匣子的上一段。必须和 <see cref="BlackBoxPath"/> 同目录——轮转是整段搬移。</summary>
    [JsonIgnore]
    public string BlackBoxPrevPath => Path.Combine(
        string.IsNullOrWhiteSpace(BlackBoxDir) ? ToolDir : BlackBoxDir, "blackbox.prev.log");

    /// <summary>取证包目录。跟随 <see cref="IncidentsDirOverride"/>，未指定时在工具目录下。</summary>
    [JsonIgnore]
    public string IncidentsDir => string.IsNullOrWhiteSpace(IncidentsDirOverride)
        ? Path.Combine(ToolDir, "incidents")
        : IncidentsDirOverride;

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
            cfg.ProtectCfg ??= new ProtectThresholds();
            cfg.BlackBox ??= new BlackBoxSettings();
            cfg.PluginRules ??= DefaultPluginRules.ToArray();
            return cfg;
        }
        catch { return null; }
    }

    public static Config Load()
    {
        string root = Environment.GetEnvironmentVariable("MEMCTL_ROOT");

        // 探测路径必须和写入路径（ConfigPath）同源。
        // 以前这里硬编码 E:\var\tool\memctl.json，而写入走的是 cfg.ConfigPath
        // ——后者在 E:\var 不可用时会回退到 %LOCALAPPDATA%\memctl。
        // 两个路径不一致的直接后果：在没有 E 盘的机器上，用户改过的意图、
        // AE 安装根、偏好目录每次启动都丢失（读不到自己刚写的文件）。
        Config defaults = new Config();
        string effectiveRoot = !string.IsNullOrWhiteSpace(root) ? root : defaults.Root;

        // 候选依次尝试：
        // 1) 环境变量指定的根
        // 2) 默认根（E:\var 或回退目录）
        // 3) 指针文件记着的根——工作根被用户改过时靠它找回配置
        // 4) 老的 E:\var 位置——升级兼容
        List<string> probes = new List<string>();
        void AddProbe(string p)
        {
            if (!string.IsNullOrWhiteSpace(p) && !probes.Contains(p, StringComparer.OrdinalIgnoreCase))
                probes.Add(p);
        }

        AddProbe(Path.Combine(effectiveRoot, "tool", "memctl.json"));
        string pointerRoot = PathSettings.ReadPointer(defaults);
        if (!string.IsNullOrWhiteSpace(pointerRoot))
            AddProbe(Path.Combine(pointerRoot, "tool", "memctl.json"));
        AddProbe(@"E:\var\tool\memctl.json");

        string probe = probes.FirstOrDefault(p => File.Exists(p));
        bool fromLegacy = probe != null && !probes[0].Equals(probe, StringComparison.OrdinalIgnoreCase);

        Config cfg = defaults;
        bool invalidExisting = false;
        try
        {
            if (probe != null)
            {
                Config parsed = Parse(File.ReadAllText(probe));
                if (parsed == null) invalidExisting = true;
                else
                {
                    cfg = parsed;
                    if (!string.IsNullOrWhiteSpace(root)) cfg.Root = root;
                    else if (!RootUsable(cfg.Root)) cfg.Root = effectiveRoot;
                }
            }
        }
        catch { invalidExisting = true; }

        if (invalidExisting)
            Log.Write(cfg.LogPath, "配置文件读取或解析失败，本次使用默认配置且保留原文件：" + probe);
        else if (fromLegacy && probe != null)
        {
            // 从别的位置读到的（指针指向的根、或老位置），落到当前生效的位置，
            // 以后不必再管兼容
            try { cfg.Save(); Log.Write(cfg.LogPath, "已把配置迁移到 " + cfg.ConfigPath); }
            catch { }
        }
        else if (!File.Exists(cfg.ConfigPath))
            cfg.Save(); // 首次运行生成一份；已有文件不在启动时重写，免得把别人刚写的状态盖回去

        // 指针始终记着当前生效的根——这样用户改了工作根，下次启动找得到
        if (!string.IsNullOrWhiteSpace(cfg.Root))
            PathSettings.WritePointer(cfg, cfg.Root);

        return cfg;
    }

    /// <summary>
    /// 这个根目录还能不能当工作根用：能建出来、且写得到才算数。
    /// 只判"目录存在"不够——挂载点掉了、权限被回收的目录都还存在但写不进去。
    /// </summary>
    private static bool RootUsable(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        try
        {
            Directory.CreateDirectory(dir);
            return AePaths.CanWrite(dir);
        }
        catch { return false; }
    }

    /// <summary>
    /// 保存普通设置（意图、路径、开机自启等）。锁内先取磁盘上的最新回退状态再写，
    /// 否则托盘这类长期持有 Config 的调用方会把 CLI 刚写入的系统快照整份抹掉。
    /// </summary>
    public void Save()
    {
        try { SaveOrThrowLocked(); }
        catch { }
    }

    /// <summary>
    /// 保存普通设置，失败时抛异常。
    ///
    /// 为什么要单独一个会抛的版本：Save() 把异常吞掉是给"命令行顺手改个设置"
    /// 用的——那会儿失败了也不该中断后续流程。但高级设置界面必须让用户知道
    /// "没保存成功"，否则界面上显示的值和磁盘上的值就不一致了，
    /// 用户会以为改上了其实没改。
    ///
    /// 锁内先取磁盘上的最新回退状态再写，否则托盘这类长期持有 Config 的调用方
    /// 会把 CLI 刚写入的系统快照整份抹掉。
    /// </summary>
    public void SaveOrThrowLocked()
    {
        using FileStream lockStream = AcquireAdjustmentLock();
        if (File.Exists(ConfigPath))
        {
            Config disk = Parse(File.ReadAllText(ConfigPath));
            if (disk == null) throw new InvalidOperationException("配置文件无法解析，已拒绝覆盖。");
            Saved = disk.Saved;
        }
        SaveOrThrow();
    }

    /// <summary>直接落盘。调用方必须已持有系统调整锁，并且确认 Saved 是磁盘上的最新状态。</summary>
    public void SaveOrThrow()
    {
        Directory.CreateDirectory(ToolDir);
        AtomicFiles.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, Opts));
    }

    /// <summary>只改回退状态的某一项，其余字段一律以磁盘为准。</summary>
    public void UpdateSavedState(Action<SavedState> update)
    {
        using FileStream lockStream = AcquireAdjustmentLock();
        Config target = this;
        if (File.Exists(ConfigPath))
        {
            target = Parse(File.ReadAllText(ConfigPath))
                     ?? throw new InvalidOperationException("配置文件无法解析，已拒绝修改回退状态。");
            target.Root = Root; // 保留本次进程实际在用的根（MEMCTL_ROOT 可能覆盖了文件里的值）
        }
        update(target.Saved);
        target.SaveOrThrow();
        Saved = target.Saved;
    }

    /// <summary>系统级调整的跨进程互斥。锁文件常驻不删，删掉已打开的锁文件会让后来者拿到另一把锁。</summary>
    private FileStream AcquireAdjustmentLock()
    {
        Directory.CreateDirectory(ToolDir);
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                return new FileStream(Path.Combine(ToolDir, "system-adjustments.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("另一个 memctl 正在修改配置或系统设置，等待 10 秒仍未取得锁。", ex);
                Thread.Sleep(50);
            }
        }
    }
}
