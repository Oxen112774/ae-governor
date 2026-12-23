using System.Runtime.InteropServices;
using System.Text;
using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// 诊断报告的原始数据。先收集、再排版：自检可以只喂假数据来验证
/// "报告里不会出现凭据类字段"，不必依赖本机真实状态。
/// </summary>
public sealed class DiagData
{
    public string Os = "";
    public string Cpu = "";
    public string Memory = "";
    public string Pagefile = "";
    public string Ae = "";
    public string AePath = "";
    public string Prefs = "";
    public string PrefsVariants = "";
    public string Plugins = "";
    public string Budget = "";
    public List<GuardItem> Items = new List<GuardItem>();
    public List<string> LogTail = new List<string>();
    public List<string> Notes = new List<string>();
}

/// <summary>
/// 诊断导出。目标只有一个：这个 txt 发给别人，对方就能判断"是不是同一类环境"，
/// 而不需要你把整台机器的信息交出去。所以只写路径与数值，绝不写文件内容。
/// </summary>
public static class Diag
{
    /// <summary>报告开头的用途说明。路径里会带用户名，这件事必须先讲清楚。</summary>
    public const string Preamble =
        "把这个文件发给别人就能复现你的环境：不含任何文件内容，只含路径与数值。" +
        "路径里会出现你的系统用户名（如 C:\\Users\\xxx\\…），这是判断环境所必需的；" +
        "除此之外不含凭据、环境变量、命令历史或其它个人内容。";

    /// <summary>出现这些词就说明报告被污染了。自检拿它当断言。</summary>
    private static readonly string[] SensitiveMarks =
    {
        "password", "passwd", "pwd=", "secret", "token=", "api_key", "apikey",
        "access_key", "secret_key", "private_key", "-----begin", "密码", "口令", "密钥"
    };

    public static bool LooksSensitive(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        string low = text.ToLowerInvariant();
        foreach (string m in SensitiveMarks)
            if (low.Contains(m)) return true;
        return false;
    }

    public static string Build(Config cfg) => Render(Collect(cfg), DateTime.Now);

    public static DiagData Collect(Config cfg)
    {
        DiagData d = new DiagData();
        Snapshot s = Snapshot.Sample();

        d.Os = RuntimeInformation.OSDescription + "  ·  " + RuntimeInformation.OSArchitecture +
               "  ·  " + RuntimeInformation.FrameworkDescription;

        string cpuName = null;
        try { cpuName = Reg.Value(@"HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString"); }
        catch { }
        d.Cpu = Environment.ProcessorCount + " 个逻辑处理器" +
                (string.IsNullOrWhiteSpace(cpuName) ? "（型号读不到）" : "  ·  " + cpuName.Trim());

        d.Memory = $"物理 {s.TotalGB:F2} GB（已用 {s.UsedGB:F2} / 可用 {s.AvailGB:F2}）" + Environment.NewLine +
                   $"提交 {s.CommitUsedGB:F2} / {s.CommitLimitGB:F2} GB（{s.CommitPct:F1}%，余量 {s.CommitFreeGB:F2} GB）";

        d.Pagefile = DescribePagefiles();

        // 体检结果只算一次：Guard.Run 要扫偏好目录和媒体缓存，重复跑纯属浪费
        GuardReport g = Guard.Run(cfg);
        d.Items = new List<GuardItem>(g.Items);
        d.Ae = DescribeAe(g);
        d.AePath = DescribeAePaths(cfg);

        AEPrefs prefs = null;
        try { prefs = AEPrefs.Find(cfg); }
        catch { }

        PathChoice root = cfg.ResolvePrefsRoot();
        long prefsLen = -1;
        if (prefs != null)
        {
            try { prefsLen = new FileInfo(prefs.FilePath).Length; } catch { }
        }
        d.Prefs = "偏好根      " + root.Path + "   （" + root.Source + "）" +
                  (string.IsNullOrEmpty(root.Warning) ? "" : Environment.NewLine + "警告        " + root.Warning) +
                  Environment.NewLine +
                  "主偏好文件  " + (prefs?.FilePath ?? "未找到") +
                  (prefs == null ? "" : "   （" + (prefsLen < 0 ? "大小读不到" : prefsLen + " 字节") + "）");
        d.PrefsVariants = DescribePrefFiles(cfg, prefs);

        string sf = AePaths.KnownSupportFiles(cfg);
        int plugs = AEPrefs.CountPlugins(sf);
        d.Plugins = sf == null
            ? "找不到 Plug-ins 目录（Support Files 未定位到）"
            : (plugs < 0 ? sf + " 下没有 Plug-ins 目录" : plugs + " 个 .aex/.plugin   ·   " + Path.Combine(sf, "Plug-ins"));

        BudgetReport b = Budget.Evaluate(cfg, s, new BudgetRequest());
        d.Budget = $"{b.TotalGB:F1} GB 总量 → 留给系统 {b.ReserveGB:F1} GB，能给 AE {b.AvailableGB:F1} GB" + Environment.NewLine +
                   $"1920×1080 @ 8bpc 40 层 → 单帧 {b.FrameMB:F1} MB · 可缓存 {b.CacheFrames:F0} 帧 / {b.CacheSeconds:F0} 秒 · {b.Verdict}" + Environment.NewLine +
                   $"建议 预览 1/{b.PreviewDivisor} 分辨率 · 并发 {b.MaxFrames} 路";

        d.LogTail = Tail(cfg.LogPath, 20);
        d.Notes.Add("体检结论  " + g.Conclusion);
        d.Notes.Add("工作目录  " + cfg.ToolDir);
        if (!string.IsNullOrWhiteSpace(cfg.RootNote))
            d.Notes.Add("目录回退  " + cfg.RootNote);
        d.Notes.Add("程序版本  " + (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "未标注"));
        return d;
    }

    public static string Render(DiagData d, DateTime at)
    {
        const int W = 74;
        StringBuilder sb = new StringBuilder(8192);

        sb.AppendLine("memctl · 诊断报告");
        sb.AppendLine("生成时间  " + at.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("用途      " + Preamble);
        sb.AppendLine(new string('─', W));

        void Section(string title, string body)
        {
            sb.AppendLine(title);
            sb.AppendLine(new string('─', W));
            sb.AppendLine((body ?? "").TrimEnd());
            sb.AppendLine();
        }

        Section("系统", "操作系统  " + d.Os + Environment.NewLine +
                        "CPU       " + d.Cpu + Environment.NewLine +
                        "内存      " + d.Memory);

        Section("页文件", d.Pagefile);

        Section("After Effects", d.Ae + Environment.NewLine + d.AePath);

        Section("偏好文件", d.Prefs);

        Section("偏好文件清单（判断是不是特殊版本就看这一节）", d.PrefsVariants);

        Section("插件", d.Plugins);

        Section("预算结论", d.Budget);

        StringBuilder guard = new StringBuilder();
        int fatal = 0, warn = 0, info = 0, ok = 0;
        foreach (GuardItem i in d.Items)
        {
            if (i.Level == GuardLevel.Fatal) fatal++;
            else if (i.Level == GuardLevel.Warn) warn++;
            else if (i.Level == GuardLevel.Info) info++;
            else ok++;

            guard.AppendLine("[" + i.LevelText + "] " + i.Title);
            guard.AppendLine("    实测  " + i.Actual);
            if (!string.IsNullOrEmpty(i.Advice)) guard.AppendLine("    建议  " + i.Advice);
            if (i.FixId != null) guard.AppendLine("    修复  可自动修复（memctl guard --fix）");
        }
        guard.AppendLine();
        guard.AppendLine($"合计  致命 {fatal} · 警告 {warn} · 参考 {info} · 正常 {ok}");
        foreach (string n in d.Notes) guard.AppendLine(n);
        Section("体检", guard.ToString());

        Section("最近 20 条日志", d.LogTail.Count == 0
            ? "（日志为空或尚未生成）"
            : string.Join(Environment.NewLine, d.LogTail));

        sb.AppendLine(new string('─', W));
        sb.AppendLine("报告结束。这个文件里没有任何文件内容，可以放心转发。");
        return sb.ToString();
    }

    private static string DescribePagefiles()
    {
        List<string> lines = new List<string>();

        List<string> configured = new List<string>();
        try
        {
            configured = Reg.MultiString(
                @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "PagingFiles");
        }
        catch { }

        if (configured.Count == 0)
            lines.Add("注册表里没有 PagingFiles 项 —— 页文件由 Windows 自动管理，位置随系统盘");

        foreach (string raw in configured)
        {
            string item = (raw ?? "").Trim();
            if (item.Length == 0) continue;

            string file = item;
            string sizes = "";
            int sp = item.IndexOf(' ');
            if (sp > 0)
            {
                file = item[..sp];
                sizes = item[(sp + 1)..].Trim();
            }
            lines.Add(DescribePagefile(file, sizes));
        }

        // 注册表说的和磁盘上真实存在的可能不一致，两边都列出来才有诊断价值
        foreach (string pf in AEPrefs.FindPagefiles())
        {
            bool listed = false;
            foreach (string l in lines)
                if (l.StartsWith(pf, StringComparison.OrdinalIgnoreCase)) { listed = true; break; }
            if (!listed) lines.Add(DescribePagefile(pf, ""));
        }

        if (lines.Count == 0) lines.Add("没有发现 pagefile.sys（所有固定磁盘都查过）");
        return string.Join(Environment.NewLine, lines);
    }

    private static string DescribePagefile(string file, string sizes)
    {
        StringBuilder sb = new StringBuilder(file);

        // "?:\pagefile.sys" 是注册表里"由系统自动管理"的写法，不是真的有个问号盘
        bool auto = file.StartsWith("?", StringComparison.Ordinal);
        if (auto)
        {
            sb.Append("   ← 由 Windows 自动管理（位置与大小随系统盘，不固定）");
            return sb.ToString();
        }

        try
        {
            FileInfo fi = new FileInfo(file);
            if (!fi.Exists) sb.Append("   ← 文件不存在（可能只在重启后生效）");
            else sb.Append($"   实际 {fi.Length / 1073741824.0:F2} GB");
        }
        catch (Exception ex)
        {
            // pagefile.sys 在多数机器上不允许普通用户读元数据，读不到要如实说，不能写 0
            sb.Append("   大小读不到（" + ex.GetType().Name + "，通常需要管理员权限）");
        }

        if (!string.IsNullOrEmpty(sizes))
        {
            string[] parts = sizes.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2) sb.Append($"   配置 初始 {parts[0]} MB / 最大 {parts[1]} MB");
            else sb.Append("   配置 " + sizes);
        }

        try
        {
            if (file.Length >= 2 && file[1] == ':')
            {
                sb.Append(Native.IsSeekPenaltyDevice(file[0]) ? "   机械盘" : "   固态盘");
                DriveInfo di = new DriveInfo(Path.GetPathRoot(file));
                sb.Append($"   盘剩 {di.AvailableFreeSpace / 1073741824.0:F1} GB");
            }
        }
        catch { }

        return sb.ToString();
    }

    private static string DescribeAe(GuardReport probe)
    {
        bool running = probe.AeRunning;
        string version = probe.AeVersion ?? "未探测到";

        return "版本        " + (version == "未探测到" ? version : "AE " + version) +
               "   ·   " + (running ? "正在运行" : "未运行") +
               Environment.NewLine +
               "进程数      " + CountAe() +
               Environment.NewLine +
               "偏好路径    " + (probe.PrefsPath ?? "未找到（可用 memctl config --prefs-dir 指定）");
    }

    private static int CountAe()
    {
        System.Diagnostics.Process[] ps = Array.Empty<System.Diagnostics.Process>();
        try
        {
            ps = System.Diagnostics.Process.GetProcessesByName("AfterFX");
            return ps.Length;
        }
        catch { return 0; }
        finally
        {
            foreach (System.Diagnostics.Process p in ps) p.Dispose();
        }
    }

    private static string DescribeAePaths(Config cfg)
    {
        StringBuilder sb = new StringBuilder();

        string exe = AePaths.RunningExe();
        sb.AppendLine("AfterFX.exe  " + (exe ?? "读不到（AE 未运行；运行中会取进程映像路径）"));

        string sf = AePaths.KnownSupportFiles(cfg);
        sb.AppendLine("Support Files  " + (sf ?? "未找到"));

        sb.AppendLine("安装根目录（配置）");
        foreach (PathChoice c in cfg.ResolveAeRoots())
            sb.AppendLine("  " + c.Path + "   [" + c.Source + "]" + (c.Usable ? "" : "   " + c.Warning));

        List<string> reg = AePaths.RegistrySupportFiles();
        sb.AppendLine("注册表登记  " + (reg.Count == 0 ? "无" : string.Join(" | ", reg)));

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 偏好目录里的文件名清单。文件名就是最直接的版本线索：
    /// 「… 设置.txt」是中文版，「… Prefs.txt」是英文版，分项文件缺失则说明这份偏好不完整。
    /// </summary>
    private static string DescribePrefFiles(Config cfg, AEPrefs prefs)
    {
        string dir = prefs != null ? Path.GetDirectoryName(prefs.FilePath) : null;
        if (dir == null)
        {
            List<string> dirs = AEPrefs.VersionDirs(cfg);
            if (dirs.Count > 0) dir = dirs[0];
        }

        if (dir == null || !Directory.Exists(dir))
            return "没有可列出的版本目录";

        string[] files;
        try { files = Directory.GetFiles(dir); }
        catch (Exception ex) { return dir + "  读取失败：" + ex.Message; }

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("版本目录  " + dir);

        int shown = 0;
        foreach (string f in files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(f);
            bool interesting = name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("Prefs", StringComparison.OrdinalIgnoreCase) ||
                               name.EndsWith(".log", StringComparison.OrdinalIgnoreCase);
            if (!interesting) continue;

            if (shown++ >= 40)
            {
                sb.AppendLine("  … 其余文件省略");
                break;
            }

            long len = -1;
            try { len = new FileInfo(f).Length; } catch { }

            string kind = "";
            if (prefs != null && string.Equals(f, prefs.FilePath, StringComparison.OrdinalIgnoreCase)) kind = "← 主偏好文件";
            else if (name.Contains("indep", StringComparison.OrdinalIgnoreCase)) kind = "分项";
            else if (name.Contains("MC Prefs", StringComparison.OrdinalIgnoreCase)) kind = "MC Prefs（XML，与偏好文本无关）";
            else if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) kind = "日志";

            sb.AppendLine("  " + name + "   " + (len < 0 ? "大小读不到" : len + " 字节") + "   " + kind);
        }

        sb.AppendLine("说明  「… 设置.txt」= 中文版命名，「… Prefs.txt」= 英文版命名；缺少 -indep-* 分项说明这份偏好不完整");
        return sb.ToString().TrimEnd();
    }

    /// <summary>日志尾部若干行。只用来看时间线，不参与任何判断。</summary>
    private static List<string> Tail(string path, int count)
    {
        List<string> lines = new List<string>();
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return lines;

            string[] all = File.ReadAllLines(path);
            int start = Math.Max(0, all.Length - count);
            for (int i = start; i < all.Length; i++) lines.Add(all[i]);
        }
        catch { }
        return lines;
    }
}
