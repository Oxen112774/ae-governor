using System.Diagnostics;

namespace memctl.Core;

/// <summary>
/// 气泡建议的"可执行动作"。
///
/// **这是这个项目产品化的一步。** 之前的提醒都是纯文字：
/// "提交内存快满了，打开面板查看处理步骤"。
/// 用户看到了，然后呢？得自己打开面板、自己找那一项、自己改。
/// 对不太会用工具的人来说，这跟没提醒一样。
///
/// 所以气泡里直接放按钮。点一下就改，改完立刻能看到效果。
///
/// 三条设计原则：
///
/// 1. **每个动作必须能一句话说清"点了会发生什么"**。
///    按钮文案就是这句话，不写"确定""是"这种没信息量的字。
///
/// 2. **每个动作都必须可回退**。改 AE 偏好前先备份（`AEPrefs.Commit`
///    自己会做），改系统设置前先记原值（`Tuner` 已经做了）。
///    点错了能退回去。
///
/// 3. **做不到的事不要给按钮**。AE 正在运行的时候不能改它的偏好
///    （它退出时会把整份写回去，改了也白改）——这时候就不给这个动作，
///    而是说清楚为什么。
/// </summary>
public static class Actions
{
    /// <summary>一个可以一键执行的动作。</summary>
    public sealed class Action
    {
        /// <summary>按钮文案。必须说清点了会发生什么。</summary>
        public string Label = "";
        /// <summary>更详细的说明，鼠标悬停或气泡正文里显示。</summary>
        public string Detail = "";
        /// <summary>执行它。返回给用户看的一句话。</summary>
        public Func<string> Run;
        /// <summary>是否为主要按钮（视觉上更突出）。</summary>
        public bool Primary;
        /// <summary>
        /// 这个动作现在能不能做。做不到时给出原因——
        /// 原因会显示在气泡正文里，用户能理解为什么没有这个按钮。
        /// </summary>
        public Func<string> Unavailable;
        /// <summary>
        /// 这是不是一个"拒绝"类动作（用户说"以后别提醒我"）。
        /// 拒绝要记进配置，重启之后也不该再弹。
        /// </summary>
        public bool IsReject;

        /// <summary>现在能不能执行。不能的话返回原因，能的话返回 null。</summary>
        public string BlockReason()
        {
            if (Unavailable == null) return null;
            try { return Unavailable(); }
            catch { return "这一项暂时检查不了。"; }
        }
    }

    /// <summary>
    /// 一次气泡提醒：一句判断 + 若干可选动作。
    /// </summary>
    public sealed class Suggestion
    {
        /// <summary>气泡标题。</summary>
        public string Title = "";
        /// <summary>正文。一句话说清"发生了什么"。</summary>
        public string Body = "";
        /// <summary>可选动作。</summary>
        public List<Action> Actions = new();
        /// <summary>
        /// 这条建议的稳定标识。用来做冷却——同一条建议在一段时间内不重复弹。
        /// </summary>
        public string Key = "";
    }

    /// <summary>
    /// 构造"内存压力"这条建议。
    ///
    /// 触发条件：AE 在快速吃内存（私有内存斜率很高），同时提交内存逼近上限。
    /// 这个组合的典型原因就是工程里有高分辨率素材——4K 视频、
    /// 大尺寸图层、或者多个 HD 合成叠在一起。
    ///
    /// 但这里必须诚实：**我们看不到工程里到底有什么素材**。
    /// AE 不对外暴露工程内容，工具只能从运行时信号推断。
    /// 所以文案不能说"你的工程有 4K 素材"（那是编造），
    /// 而要说"AE 正在快速吃内存，通常是高分辨率素材或大合成"。
    /// </summary>
    public static Suggestion MemoryPressure(Config cfg, AEPrefs prefs, double slopeMBps, double commitPct,
        int mfrCurrent, int mfrSuggested)
    {
        Suggestion s = new Suggestion
        {
            Key = "mem.pressure",
            Title = "内存压力 · AE 正在快速吃内存",
            Body = $"AE 的私有内存还在以 {slopeMBps:F0} MB/秒 涨，提交内存已到 {commitPct:F0}%。" +
                   "这种情况通常是高分辨率素材（4K 视频、大尺寸图层）或多层合成叠在一起造成的。"
        };

        // 并发路数是这里最有效的杠杆：每一路并发渲染都持有一份完整缓冲，
        // 路数翻倍，内存峰值也翻倍。
        if (mfrCurrent > mfrSuggested && prefs != null)
        {
            s.Actions.Add(new Action
            {
                Label = $"并发路数 {mfrCurrent} → {mfrSuggested}",
                Detail = "每一路并发渲染各持一份缓冲。路数减半，内存峰值大致减半。",
                Primary = true,
                Unavailable = () => AeRunning()
                    ? "AE 正在运行，它退出时会把偏好整份写回去，现在改了会被覆盖。请完全退出 AE 后再改。"
                    : null,
                Run = () => ApplyMfr(cfg, prefs, mfrSuggested)
            });
        }

        // 磁盘缓存上限：缓存写满会中断渲染，缓存过大也会挤占提交空间。
        s.Actions.Add(new Action
        {
            Label = "把磁盘缓存上限降到 20 GB",
            Detail = "缓存不是越大越好。缓存写满会直接中断渲染，缓存过大也占提交空间。",
            Unavailable = () => AeRunning()
                ? "AE 正在运行，现在改磁盘缓存设置会被它退出时的写回覆盖。"
                : null,
            Run = () => ApplyCacheCap(cfg, prefs, 20)
        });

        s.Actions.Add(new Action
        {
            Label = "打开面板看详情",
            Detail = "看完整的压力读数、预算试算和预渲染建议。",
            Run = () => "已打开面板。"
        });

        // 用户必须有拒绝的选项。一个只能被动接受的提醒，
        // 用户第二次就会去关掉整个通知——那样连真警报也收不到了。
        s.Actions.Add(new Action
        {
            Label = "以后别提醒这个",
            Detail = "不再提这条建议，其它提醒照常。",
            IsReject = true,
            Run = () => "好，以后不再提这条。"
        });

        return s;
    }

    /// <summary>
    /// 构造"后台干扰项"这条建议。
    ///
    /// 这一类是纯系统设置，改了立刻见效，而且完全可回退——
    /// 比改 AE 偏好更安全，适合做成一键动作。
    /// </summary>
    public static Suggestion Interference(Config cfg, GuardItem gameDvr, GuardItem power, GuardItem sysMain)
    {
        Suggestion s = new Suggestion
        {
            Key = "perf.interference",
            Title = "性能 · 有后台在抢资源",
            Body = "这几项跟 AE 崩溃无关，但纯在抢 CPU 和磁盘带宽。低配机上关掉通常立竿见影。"
        };

        if (gameDvr != null && gameDvr.Actual != null && gameDvr.Actual.StartsWith("开着"))
        {
            s.Actions.Add(new Action
            {
                Label = "关掉后台录制",
                Detail = "Windows 在后台持续编码画面。老机器没有硬件编码器，编码全落在 CPU 上。",
                Primary = true,
                Run = () =>
                {
                    Tuner.Result r = Tuner.DisableGameDvr(cfg);
                    if (r.Ok) { try { cfg.SaveOrThrow(); } catch { } }
                    return r.Message;
                }
            });
        }

        if (power != null && power.Actual != null && power.Actual.Contains("节能"))
        {
            s.Actions.Add(new Action
            {
                Label = "切到高性能电源计划",
                Detail = "节能模式会主动压 CPU 频率。插电剪片子时切高性能会快一些。",
                Run = () =>
                {
                    Tuner.Result r = Tuner.SetPowerPlan(cfg, "high");
                    if (r.Ok) { try { cfg.SaveOrThrow(); } catch { } }
                    return r.Message;
                }
            });
        }

        if (sysMain != null && sysMain.Actual != null && sysMain.Actual.Contains("正在运行") &&
            sysMain.Actual.Contains("固态盘"))
        {
            s.Actions.Add(new Action
            {
                Label = "停掉预读取",
                Detail = "固态盘上预读取没用，但它会跟 AE 写磁盘缓存抢 I/O 带宽。",
                Run = () =>
                {
                    Tuner.Result r = Tuner.DisableSysMain(cfg);
                    if (r.Ok) { try { cfg.SaveOrThrow(); } catch { } }
                    return r.Message;
                }
            });
        }

        s.Actions.Add(new Action
        {
            Label = "打开面板看详情",
            Detail = "看全部干扰项。",
            Run = () => "已打开面板。"
        });

        s.Actions.Add(new Action
        {
            Label = "以后别提醒这个",
            Detail = "不再提这条建议，其它提醒照常。",
            IsReject = true,
            Run = () => "好，以后不再提这条。"
        });

        return s;
    }

    /// <summary>AE 是不是正在运行。运行中不能改它的偏好。</summary>
    public static bool AeRunning()
    {
        try
        {
            Process[] p = Process.GetProcessesByName("AfterFX");
            try { return p.Length > 0; }
            finally { foreach (Process x in p) x.Dispose(); }
        }
        catch { return false; }
    }

    /// <summary>把并发路数改成指定值。</summary>
    public static string ApplyMfr(Config cfg, AEPrefs prefs, int n)
    {
        if (prefs == null) return "没找到 AE 偏好目录，改不了。";
        bool ok = prefs.Set("Concurrent Frame Rendering", "Number of Concurrent Frame Renders", n.ToString());
        if (!ok) return "写不进偏好文件。";
        string bak = prefs.Commit();
        Log.Write(cfg.LogPath, $"气泡动作：并发路数 → {n}（备份 {bak}）");
        return $"并发路数已改成 {n} 路。原文件备份在 {bak}，下次启动 AE 生效。";
    }

    /// <summary>把磁盘缓存上限改成指定 GB。</summary>
    public static string ApplyCacheCap(Config cfg, AEPrefs prefs, int gb)
    {
        if (prefs == null) return "没找到 AE 偏好目录，改不了。";
        bool ok = prefs.Set("Disk Cache Controls", "Max Size 3", gb.ToString());
        if (!ok) return "写不进偏好文件。";
        string bak = prefs.Commit();
        Log.Write(cfg.LogPath, $"气泡动作：磁盘缓存上限 → {gb} GB（备份 {bak}）");
        return $"磁盘缓存上限已改成 {gb} GB。原文件备份在 {bak}，下次启动 AE 生效。";
    }
}
