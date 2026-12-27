using System.Globalization;
using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// 采集脱敏快照所需的现场数据。
///
/// 这里的每个字段都只有一个来源，不做推测：
/// - 规格类（内存、CPU、磁盘）来自系统 API 的实测值
/// - 配置类（AE 版本、插件数、缓存位置、并发路数）来自 AE 偏好文件
/// - 崩溃类（退出码、阶段、内存占用）来自黑匣子记录和观察状态
///
/// 拿不到就留空或标"未识别"，绝不用默认值填充——
/// 默认值填出来的报告比没有报告更坏，因为它是假的。
/// </summary>
public static class ShareCollector
{
    /// <summary>采集一份快照。</summary>
    public static ShareReport.Snapshot Collect(Config cfg, GuardState lastState)
    {
        ShareReport.Snapshot s = new ShareReport.Snapshot();

        s.ToolVersion = System.Reflection.Assembly.GetEntryAssembly()?.GetName()?.Version?.ToString(3) ?? "未标注";
        s.GeneratedAt = DateTime.Now;

        // ── 机器规格 ──
        Snapshot sys = Snapshot.Sample();
        s.TotalGB = sys.TotalGB;
        s.CommitLimitGB = sys.CommitLimitGB;
        s.Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription + "  ·  " +
               System.Runtime.InteropServices.RuntimeInformation.OSArchitecture;
        s.Cpu = Environment.ProcessorCount + " 个逻辑处理器" + SafeCpuName();

        // ── AE 与偏好 ──
        AEPrefs prefs = null;
        try { prefs = AEPrefs.Find(cfg); } catch { }

        if (prefs != null)
        {
            s.AeVersion = prefs.AeVersion ?? "";

            string cacheDir = prefs.Get("Disk Cache Controls", "Folder 7");
            if (!string.IsNullOrWhiteSpace(cacheDir))
            {
                try
                {
                    string root = Path.GetPathRoot(cacheDir);
                    if (!string.IsNullOrEmpty(root) && char.IsLetter(root[0]))
                        s.CacheDrive = char.ToUpperInvariant(root[0]).ToString();
                }
                catch { }
            }

            s.CacheMaxGB = ParseGb(prefs.Get("Disk Cache Controls", "Max Size 3"));

            s.MfrCount = ParseInt(prefs.Get("Concurrent Frame Rendering", "Number of Concurrent Frame Renders"));
        }

        // ── 插件数量 ──
        s.PluginCount = CountPlugins(cfg, prefs);

        // ── 崩溃现场 ──
        if (lastState != null)
        {
            s.ExitCode = lastState.ExitCode;
            s.ExitCodeText = lastState.ExitCode.HasValue
                ? Guard.FormatExitCode(lastState.ExitCode.Value)
                : "未取到";
            s.ExitEvidence = lastState.ExitEvidence ?? "";
            s.Phase = lastState.Phase ?? "";
            s.AePrivateMB = lastState.PrivateMB;
            s.AeWorkingSetMB = lastState.WorkingSetMB;
        }
        else
        {
            s.ExitCodeText = "未取到";
        }

        // 是否在渲染中崩溃：阶段是 Rendering 就算是。
        // 这条很重要——同样一个崩溃码，渲染中和预览中完全是两回事。
        s.WasRendering = s.Phase != null &&
                          s.Phase.IndexOf("Render", StringComparison.OrdinalIgnoreCase) >= 0;

        // ── 本机同类崩溃出现过几次 ──
        s.LocalOccurrences = CountLocalOccurrences(cfg, s.ExitCode);

        // ── 签名放最后：它依赖上面所有字段 ──
        s.Signature = ShareReport.ComputeSignature(s);
        s.Dimensions = ShareReport.ComputeDimensions(s);

        return s;
    }

    /// <summary>读 CPU 型号。读不到就留空，不编。</summary>
    private static string SafeCpuName()
    {
        try
        {
            // 走 reg.exe 而不是 WMI——WMI 在有些机器上要几秒才起来，
            // 而这个函数在用户点"导出报告"时会被同步调到。
            string v = Reg.Value(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString");
            return string.IsNullOrWhiteSpace(v) ? "" : "  ·  " + v.Trim();
        }
        catch { return ""; }
    }

    /// <summary>
    /// 数插件。读不到返回 0（0 表示"没数出来"，不是"没有插件"）。
    ///
    /// 复用 AEPrefs.PluginFiles——它已经处理了多版本目录和特殊版本路径，
    /// 另写一套只会得出不同的数字。
    /// </summary>
    private static int CountPlugins(Config cfg, AEPrefs prefs)
    {
        try
        {
            string support = null;
            try { support = AePaths.KnownSupportFiles(cfg); } catch { }
            if (string.IsNullOrEmpty(support)) return 0;

            List<string> files = AEPrefs.PluginFiles(support);
            return files == null ? 0 : files.Count;
        }
        catch { return 0; }
    }

    /// <summary>
    /// 数本机同类崩溃出现过几次。
    ///
    /// 从黑匣子日志里数——那里已经记了每次 ae-exit 的 exitCode。
    /// 只数退出码相同的，不管别的：那正是"同一类问题"的判据。
    /// </summary>
    private static int CountLocalOccurrences(Config cfg, int? exitCode)
    {
        if (!exitCode.HasValue) return 0;
        try
        {
            string token = "exitCode=" + exitCode.Value;
            int n = 0;
            foreach (string line in BlackBox.Tail(cfg, 2000))
            {
                if (line.IndexOf("ae-exit", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (line.IndexOf(token, StringComparison.OrdinalIgnoreCase) < 0) continue;
                n++;
            }
            return n;
        }
        catch { return 0; }
    }

    /// <summary>解析成 GB。解析不了返回 0。</summary>
    private static double ParseGb(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        string s = raw.Trim().Trim('"', ' ');
        // AE 的缓存上限单位是 GB，值可能是 "40" 或 "40.5"
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            return v;
        return 0;
    }

    /// <summary>解析成整数。解析不了返回 0。</summary>
    private static int ParseInt(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        string s = raw.Trim().Trim('"', ' ');
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            return v;
        return 0;
    }
}
