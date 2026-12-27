using System.Diagnostics;
using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// 干扰项体检。
///
/// **这一层是"减少竞争"里最实在的部分。** 与限额、降频这些"动别人进程"
/// 的手段不同，这里查的是系统级的后台开销——它们跟 AE 一点关系都没有，
/// 纯粹是在抢 CPU、GPU 编码器和磁盘带宽。
///
/// 对低配机用户来说，这几项的收益往往比任何内存调度都大，
/// 而且改动是纯系统设置，不碰用户数据，可以原样还原。
///
/// 每一项都必须回答三个问题：
/// 1. 现在是什么状态（读出来的事实，不是猜的）
/// 2. 它在造成什么开销（为什么值得管）
/// 3. 怎么关、怎么还原（用户要能自己撤销）
///
/// 读不到状态时一律说"无法判定"，绝不猜。这是这个项目一贯的底线。
/// </summary>
public static class Interference
{
    /// <summary>GameDVR 的注册表位置。</summary>
    private const string GameDvrKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\GameDVR";
    private const string GameConfigKey = @"HKEY_CURRENT_USER\System\GameConfigStore";

    /// <summary>
    /// 查后台录制（GameDVR / Xbox Game Bar）。
    ///
    /// Win10 1903 之后 Windows 默认开着"后台录制"：系统持续在内存里
    /// 维护一个循环缓冲区，把最近几十秒的画面编码成视频。
    ///
    /// 对低配机这是实打实的开销：
    /// - 没有硬件编码器的老机器，编码完全落在 CPU 上，能吃掉可观的一核；
    /// - 它要读写那个循环缓冲区，持续占内存和磁盘带宽；
    /// - 它还占着 GPU 的编码通道。
    ///
    /// 对剪片子的人更是白付代价——他们根本不玩游戏，这个录制从头到尾
    /// 没有任何用处。
    ///
    /// 两处注册表都要看：AppCaptureEnabled 是主开关，
    /// GameDVR_Enabled 是"最近片段"那一路。只关一个不彻底。
    /// </summary>
    public static GuardItem CheckGameDvr()
    {
        string appCapture, gameDvr;
        try
        {
            appCapture = Reg.Value(GameDvrKey, "AppCaptureEnabled");
            gameDvr = Reg.Value(GameConfigKey, "GameDVR_Enabled");
        }
        catch (Exception ex)
        {
            return Info("后台录制", "无法判定：" + Errors.Friendly(ex), null);
        }

        if (appCapture == null && gameDvr == null)
            return Info("后台录制", "无法判定（注册表里没有这两项，可能是系统版本较旧）",
                "在「设置 → 游戏 → 捕获」里看一眼后台录制开关。");

        bool on = false;
        bool known = false;
        if (appCapture != null) { on = appCapture.Trim() != "0"; known = true; }
        if (gameDvr != null) { on = on || gameDvr.Trim() != "0"; known = true; }

        if (!known)
            return Info("后台录制", "无法判定（注册表值读到了但格式不对）", null);

        if (!on)
            return Info("后台录制", "已关闭", "开着会持续编码画面，闲置时也占 CPU。低配机上值得关。");

        return new GuardItem
        {
            Level = GuardLevel.Warn,
            Title = "后台录制",
            Actual = "开着。Windows 在后台持续编码画面，闲置时也在占 CPU 和 GPU 编码通道",
            Advice = "剪片子用不到这个功能。关掉它能省下一份持续的 CPU 开销。\n" +
                     "关闭方式：memctl tune --gamedvr（改的是 HKCU，改完可原样还原）\n" +
                     "也可以手动去「设置 → 游戏 → 捕获」里关。"
        };
    }

    /// <summary>
    /// 查 SysMain（Superfetch）。
    ///
    /// 它的作用是把常用数据预读进内存。对机械盘有意义，对 SSD 基本无用。
    /// 更麻烦的是它的预读会和 AE 的磁盘缓存写入抢 I/O 带宽——
    /// AE 正在写缓存时，SysMain 在旁边读别的文件，两边都变慢。
    ///
    /// 判定介质类型用现有的 IsSeekPenaltyDevice（问驱动这盘是不是机械盘），
    /// 不靠猜。
    /// </summary>
    public static GuardItem CheckSysMain(char cacheDrive)
    {
        // 读介质类型要调 Win32，非 Windows 上会抛。
        // 这里自己兜住：单项检查失败只降级成"无法判定"，
        // 不该把异常抛给调用方——调用方可能是自检，
        // 一旦抛上去整个自检就中断了。
        bool isHdd;
        try
        {
            isHdd = Native.IsSeekPenaltyDevice(cacheDrive);
        }
        catch (Exception ex)
        {
            return Info("SysMain 预读取", "无法判定：" + Errors.Friendly(ex), null);
        }

        string state = ServiceState("SysMain");

        if (state == null)
            return Info("SysMain 预读取", "无法判定（读不到服务状态）", null);

        if (state == "Running")
        {
            if (isHdd)
                return Info("SysMain 预读取", "正在运行。这块盘是机械盘，预读取对它有用，建议保留",
                    "机械盘上关掉预读取反而会让常用数据的读取变慢。");
            return new GuardItem
            {
                Level = GuardLevel.Warn,
                Title = "SysMain 预读取",
                Actual = "正在运行。这块盘是固态盘，预读取对它没用，但它会跟 AE 的磁盘缓存抢 I/O",
                Advice = "固态盘上关掉它通常能让 AE 写缓存更顺畅。\n" +
                         "关闭方式：memctl tune --sysmain（可还原）"
            };
        }

        return Info("SysMain 预读取", "已停止", "固态盘上停着是合理的；机械盘上停着可能会让读取变慢。");
    }

    /// <summary>
    /// 查杀毒软件的实时扫描。
    ///
    /// Windows Defender 的实时防护会扫描每一个被读写的文件。
    /// AE 渲染时每帧都要写盘、读盘，扫描器就跟在后面一个一个看——
    /// 在低配机上这能吃掉可观的 CPU 和磁盘带宽。
    ///
    /// 排除掉 AE 的缓存目录和工程目录，是收益明确、风险可控的做法：
    /// 那些目录里全是素材和缓存帧，不是可执行文件。
    ///
    /// 注意这是"降低防护范围"，所以只提示、不自动改。
    /// </summary>
    public static GuardItem CheckDefender(Config cfg, AEPrefs prefs)
    {
        if (prefs == null)
            return Info("杀软实时扫描", "无法判定（没找到 AE 偏好目录，扫不到该排除什么）", null);

        string cacheDir = prefs.Get("Disk Cache Controls", "Folder 7");
        if (string.IsNullOrWhiteSpace(cacheDir))
            return Info("杀软实时扫描", "无法判定（AE 没设磁盘缓存目录）", null);

        return new GuardItem
        {
            Level = GuardLevel.Info,
            Title = "杀软实时扫描",
            Actual = "AE 的磁盘缓存目录是 " + cacheDir + "，渲染时这里的每个文件都会被扫描一遍",
            Advice = "把这几个目录加进杀软排除项，渲染时的 I/O 会顺畅不少：\n" +
                     "  · 磁盘缓存目录（上面这个）\n" +
                     "  · AE 插件目录\n" +
                     "  · 你的工程目录\n" +
                     "这些都是素材和缓存帧，不是可执行文件，排除掉不会降低防护能力。\n" +
                     "Defender 的排除项在「Windows 安全中心 → 病毒和威胁防护 → 管理设置 → 排除项」里加。"
        };
    }

    /// <summary>
    /// 查电源计划。
    ///
    /// Windows 默认的"平衡"计划会在 CPU 有负载时主动降频，
    /// 笔记本上更明显（电池供电时更保守）。
    /// 渲染时这一点影响很直接——同样的活儿，降频跑就是慢。
    ///
    /// 但这不能一刀切：切到"高性能"会让笔记本更热更费电，
    /// 插电和用电池是两种完全不同的处境。所以只提示，不自动切。
    /// </summary>
    public static GuardItem CheckPowerPlan()
    {
        string scheme;
        try { scheme = ActivePowerPlan(); }
        catch (Exception ex)
        {
            return Info("电源计划", "无法判定：" + Errors.Friendly(ex), null);
        }
        if (scheme == null)
            return Info("电源计划", "无法判定（读不到当前电源计划）", null);

        if (scheme == "高性能")
            return Info("电源计划", "已经是高性能计划", "CPU 不会被主动降频，渲染时是满速。");

        if (scheme == "节能")
            return new GuardItem
            {
                Level = GuardLevel.Warn,
                Title = "电源计划",
                Actual = "当前是「节能」计划。CPU 会被主动限制频率，渲染会明显变慢",
                Advice = "剪片子的时候切到「高性能」或「平衡」（电源图标 → 电源计划）。\n" +
                         "命令行：memctl tune --power high（可还原）\n" +
                         "注意：高性能计划会让笔记本更热、更费电，用电池时不建议。"
            };

        return new GuardItem
        {
            Level = GuardLevel.Info,
            Title = "电源计划",
            Actual = "当前是「平衡」计划。CPU 在高负载时可能被降频",
            Advice = "平衡计划会在渲染时稍微压一下 CPU 频率。插电剪片子时切「高性能」会快一些。\n" +
                     "命令行：memctl tune --power high（可还原）\n" +
                     "用电池时别切，续航掉得很快。"
        };
    }

    /// <summary>跑完所有干扰项检查。</summary>
    public static List<GuardItem> Run(Config cfg, AEPrefs prefs)
    {
        List<GuardItem> items = new List<GuardItem>();

        // 每一项都单独包一层 try：一项挂掉（比如某个注册表项读不了）
        // 不能连累其它项一起消失。用户宁可少看一项，也不想看一份残缺的清单。
        Add(items, "后台录制", () => CheckGameDvr());
        Add(items, "SysMain 预读取", () =>
        {
            char drive = 'C';
            string cacheDir = prefs?.Get("Disk Cache Controls", "Folder 7");
            if (!string.IsNullOrWhiteSpace(cacheDir))
            {
                string root = Path.GetPathRoot(cacheDir);
                if (!string.IsNullOrEmpty(root) && root.Length >= 1 && char.IsLetter(root[0]))
                    drive = char.ToUpperInvariant(root[0]);
            }
            return CheckSysMain(drive);
        });
        Add(items, "杀软实时扫描", () => CheckDefender(cfg, prefs));
        Add(items, "电源计划", () => CheckPowerPlan());

        return items;
    }

    /// <summary>跑一项检查。挂了就补一条"无法判定"，不抛。</summary>
    private static void Add(List<GuardItem> items, string title, Func<GuardItem> check)
    {
        try
        {
            GuardItem it = check();
            if (it != null) items.Add(it);
        }
        catch (Exception ex)
        {
            items.Add(new GuardItem
            {
                Level = GuardLevel.Info,
                Title = title,
                Actual = "无法判定：" + Errors.Friendly(ex),
                Advice = "这一项检查没跑起来，不影响其它项。"
            });
        }
    }

    private static GuardItem Info(string title, string actual, string advice) =>
        new GuardItem { Level = GuardLevel.Info, Title = title, Actual = actual, Advice = advice };

    /// <summary>
    /// 读服务的当前状态。
    /// 返回 "Running" / "Stopped" / 其它状态字符串；读不到返回 null。
    /// </summary>
    public static string ServiceState(string name)
    {
        try
        {
            Process[] p = Process.GetProcessesByName(name);
            try
            {
                if (p.Length > 0) return "Running";
                return "Stopped";
            }
            finally
            {
                foreach (Process x in p) x.Dispose();
            }
        }
        catch { return null; }
    }

    /// <summary>
    /// 读当前电源计划的名字（"平衡" / "高性能" / "节能" / 其它）。
    ///
    /// 走 powercfg 而不是 P/Invoke powrprof.dll：前者是系统自带的命令行工具，
    /// 在任何 Windows 上都跑得起来；后者要额外声明一堆结构体。
    /// 读不到返回 null——宁可说"无法判定"，也不猜一个方案名。
    /// </summary>
    public static string ActivePowerPlan()
    {
        try
        {
            var r = ProcessRunner.Run("powercfg.exe", "/getactivescheme", 5000);
            if (r.ExitCode != 0) return null;
            string outp = r.Output ?? "";
            // 输出形如：电源方案 GUID: 381b4222-... (平衡)
            int lp = outp.LastIndexOf('(');
            int rp = outp.LastIndexOf(')');
            if (lp >= 0 && rp > lp) return outp.Substring(lp + 1, rp - lp - 1);
            return null;
        }
        catch { return null; }
    }

    /// <summary>当前电源计划的 GUID。</summary>
    public static string ActivePowerSchemeGuid()
    {
        try
        {
            var r = ProcessRunner.Run("powercfg.exe", "/getactivescheme", 5000);
            if (r.ExitCode != 0) return null;
            string outp = r.Output ?? "";
            int idx = outp.IndexOf(':');
            if (idx < 0) return null;
            string rest = outp.Substring(idx + 1).Trim();
            int sp = rest.IndexOf(' ');
            return sp > 0 ? rest.Substring(0, sp) : rest;
        }
        catch { return null; }
    }
}
