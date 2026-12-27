using System.Text;

namespace memctl.Core;

/// <summary>
/// 性能调优的实际执行。
///
/// 放在 Core 而不是命令行里，是为了托盘菜单和命令行走同一份代码——
/// 两边给出的结论必须一致，不然用户会怀疑哪个是真的。
///
/// 三条铁律：
/// 1. **改之前先读原值**，原值写进配置的 Saved 里；
/// 2. **读不到原值就不改**（拿不到就退不了，那就不动）；
/// 3. **改完能原样还原**，包括"原本就没有这个键"这种情况。
/// </summary>
public static class Tuner
{
    /// <summary>一次调整的结果。</summary>
    public sealed class Result
    {
        public bool Ok;
        public string Title = "";
        public string Message = "";
        /// <summary>是否已经改动了系统。没改动就不需要还原。</summary>
        public bool Changed;
    }

    /// <summary>后台录制的注册表位置。</summary>
    private const string GameDvrKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\GameDVR";
    private const string GameConfigKey = @"HKEY_CURRENT_USER\System\GameConfigStore";

    /// <summary>三个内置电源计划的 GUID。Windows 上到处都能查到这三个。</summary>
    public const string HighPowerScheme = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    public const string BalancedPowerScheme = "381b4222-f694-41f0-9685-ff5bb260df2e";
    public const string SaverPowerScheme = "a1841308-3541-4fab-bc81-f71556f20b4a";

    /// <summary>
    /// 关掉后台录制。
    ///
    /// 改的是 HKCU（当前用户），不需要管理员权限。
    ///
    /// 两个注册表位置都要改：AppCaptureEnabled 是主开关，
    /// GameDVR_Enabled 管的是"最近片段"那一路。只关一个不彻底。
    /// </summary>
    public static Result DisableGameDvr(Config cfg)
    {
        Result r = new Result { Title = "后台录制" };

        string appBefore = Reg.Value(GameDvrKey, "AppCaptureEnabled");
        string cfgBefore = Reg.Value(GameConfigKey, "GameDVR_Enabled");

        cfg.Saved.GameDvrAppCaptureOriginal = appBefore;
        cfg.Saved.GameDvrEnabledOriginal = cfgBefore;
        cfg.Saved.GameDvrAppCaptureExisted = appBefore != null;
        cfg.Saved.GameDvrEnabledExisted = cfgBefore != null;

        bool ok1 = RunReg($"add \"{GameDvrKey}\" /v AppCaptureEnabled /t REG_DWORD /d 0 /f");
        bool ok2 = RunReg($"add \"{GameConfigKey}\" /v GameDVR_Enabled /t REG_DWORD /d 0 /f");

        if (!ok1 || !ok2)
        {
            r.Ok = false;
            r.Message = "改注册表失败。两个开关没能都关掉，建议手动去「设置 → 游戏 → 捕获」里确认。";
            return r;
        }

        cfg.Saved.GameDvrApplied = true;
        r.Ok = true;
        r.Changed = true;
        r.Message = "后台录制已关闭。它原先在持续编码画面，闲置时也占 CPU 和 GPU 编码通道。";
        return r;
    }

    /// <summary>
    /// 停掉 SysMain 预读取。
    ///
    /// 用 sc config 改启动类型，再 stop。
    ///
    /// 关键：**必须先读出原启动类型**。读不到就不改——
    /// 改完不知道原来是什么，还原时就只能瞎猜，那比不改更糟。
    ///
    /// 这个操作需要管理员权限，普通权限下会失败。失败就如实说失败。
    /// </summary>
    public static Result DisableSysMain(Config cfg)
    {
        Result r = new Result { Title = "SysMain 预读取" };

        string startType = ReadServiceStartType("SysMain");
        if (startType == null)
        {
            r.Ok = false;
            r.Message = "读不到 SysMain 的启动类型。不知道原来是什么就不改——那样还原不了。";
            return r;
        }

        if (!RunSc("config SysMain start= disabled"))
        {
            r.Ok = false;
            r.Message = "改不动 SysMain。这个操作需要管理员权限，用管理员身份运行一次就行。";
            return r;
        }

        RunSc("stop SysMain");

        cfg.Saved.SysMainStartTypeOriginal = startType;
        cfg.Saved.SysMainApplied = true;
        r.Ok = true;
        r.Changed = true;
        r.Message = "SysMain 已停止（原本的启动类型 " + startType + " 已记下，可原样还原）。" +
                    "固态盘上这一项通常能腾出点磁盘带宽。";
        return r;
    }

    /// <summary>切电源计划。</summary>
    public static Result SetPowerPlan(Config cfg, string which)
    {
        Result r = new Result { Title = "电源计划" };

        string guid, label;
        switch ((which ?? "").Trim().ToLowerInvariant())
        {
            case "high": guid = HighPowerScheme; label = "高性能"; break;
            case "balanced": guid = BalancedPowerScheme; label = "平衡"; break;
            case "saver": guid = SaverPowerScheme; label = "节能"; break;
            default:
                r.Ok = false;
                r.Message = "不认识的电源计划：" + which + "。可用：high / balanced / saver。";
                return r;
        }

        string before = Interference.ActivePowerSchemeGuid();
        if (string.IsNullOrEmpty(before))
        {
            r.Ok = false;
            r.Message = "读不到当前电源计划的 GUID，改了之后没法还原，不动。";
            return r;
        }

        if (!RunPowerCfg("/setactive " + guid))
        {
            r.Ok = false;
            r.Message = "切换电源计划失败。";
            return r;
        }

        cfg.Saved.PowerSchemeOriginal = before;
        cfg.Saved.PowerSchemeOriginalName = Interference.ActivePowerPlan();
        cfg.Saved.PowerApplied = true;
        r.Ok = true;
        r.Changed = true;
        r.Message = "电源计划已切到「" + label + "」。CPU 在高负载时不会被主动降频。";
        return r;
    }

    /// <summary>
    /// 还原所有改过的东西。
    ///
    /// 逐项还原，一项失败不影响其它项——全都有问题的情况很少见，
    /// 不能因为一项失败就什么都不还原。
    /// </summary>
    public static List<Result> Undo(Config cfg)
    {
        List<Result> list = new List<Result>();

        if (cfg.Saved.GameDvrApplied)
        {
            Result r = new Result { Title = "后台录制" };
            RestoreDword(GameDvrKey, "AppCaptureEnabled",
                cfg.Saved.GameDvrAppCaptureOriginal, cfg.Saved.GameDvrAppCaptureExisted);
            RestoreDword(GameConfigKey, "GameDVR_Enabled",
                cfg.Saved.GameDvrEnabledOriginal, cfg.Saved.GameDvrEnabledExisted);
            cfg.Saved.GameDvrApplied = false;
            r.Ok = true;
            r.Changed = true;
            r.Message = "后台录制恢复到原状态。";
            list.Add(r);
        }

        if (cfg.Saved.SysMainApplied && !string.IsNullOrEmpty(cfg.Saved.SysMainStartTypeOriginal))
        {
            Result r = new Result { Title = "SysMain 预读取" };
            string t = cfg.Saved.SysMainStartTypeOriginal;
            bool ok = RunSc("config SysMain start= " + t.ToLowerInvariant());
            if (ok) RunSc("start SysMain");
            cfg.Saved.SysMainApplied = false;
            r.Ok = ok;
            r.Changed = ok;
            r.Message = ok
                ? "SysMain 启动类型已回到 " + t + "，并已重新启动。"
                : "SysMain 启动类型没能改回去，需要手动处理（services.msc）。";
            list.Add(r);
        }

        if (cfg.Saved.PowerApplied && !string.IsNullOrEmpty(cfg.Saved.PowerSchemeOriginal))
        {
            Result r = new Result { Title = "电源计划" };
            bool ok = RunPowerCfg("/setactive " + cfg.Saved.PowerSchemeOriginal);
            if (ok)
            {
                cfg.Saved.PowerApplied = false;
                r.Ok = true;
                r.Changed = true;
                r.Message = "电源计划已回到「" +
                    (cfg.Saved.PowerSchemeOriginalName ?? cfg.Saved.PowerSchemeOriginal) + "」。";
            }
            else
            {
                r.Ok = false;
                r.Message = "电源计划没能还原，需要手动在「电源选项」里改回去。";
            }
            list.Add(r);
        }

        if (list.Count == 0)
        {
            list.Add(new Result { Ok = true, Title = "无需还原", Message = "没有需要还原的调整。" });
        }
        return list;
    }

    /// <summary>
    /// 还原一个 DWORD 注册表值。
    ///
    /// existed 为 false 表示"这个值原本就不存在"，那就要删掉——
    /// 留一个 0 上去和"原本没有"不是一回事。
    /// </summary>
    private static void RestoreDword(string key, string name, string original, bool existed)
    {
        if (!existed)
        {
            RunReg($"delete \"{key}\" /v {name} /f");
            return;
        }
        if (string.IsNullOrWhiteSpace(original)) return;
        RunReg($"add \"{key}\" /v {name} /t REG_DWORD /d {original} /f");
    }

    /// <summary>
    /// 读服务的启动类型。
    ///
    /// 从 sc query 的输出里抠 "START_TYPE : AUTO_START (2)" 里的数字。
    /// 读不到返回 null——调用方必须据此拒绝修改。
    /// </summary>
    public static string ReadServiceStartType(string service)
    {
        try
        {
            var r = ProcessRunner.Run("sc.exe", "query " + service, 8000);
            if (r.ExitCode != 0) return null;
            foreach (string line in (r.Output ?? "").Split('\n'))
            {
                string t = line.Trim();
                if (!t.StartsWith("START_TYPE", StringComparison.OrdinalIgnoreCase)) continue;
                int sp = t.IndexOf(':');
                if (sp < 0) continue;
                string v = t.Substring(sp + 1).Trim();
                int lp = v.LastIndexOf('(');
                int rp = v.LastIndexOf(')');
                if (lp >= 0 && rp > lp) return v.Substring(lp + 1, rp - lp - 1).Trim();
                return v;
            }
            return null;
        }
        catch { return null; }
    }

    private static bool RunReg(string args)
    {
        try
        {
            var r = ProcessRunner.Run("reg.exe", args, 8000);
            return r.ExitCode == 0;
        }
        catch { return false; }
    }

    private static bool RunSc(string args)
    {
        try
        {
            var r = ProcessRunner.Run("sc.exe", args, 8000);
            return r.ExitCode == 0;
        }
        catch { return false; }
    }

    private static bool RunPowerCfg(string args)
    {
        try
        {
            var r = ProcessRunner.Run("powercfg.exe", args, 8000);
            return r.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// 把当前干扰项状态整理成一段给面板看的文字。
    /// </summary>
    public static string DescribeStatus(Config cfg, AEPrefs prefs)
    {
        StringBuilder sb = new StringBuilder();
        List<GuardItem> items = Interference.Run(cfg, prefs);
        foreach (GuardItem it in items)
        {
            sb.AppendLine(it.Title + "：" + it.Actual);
        }
        return sb.ToString();
    }
}
