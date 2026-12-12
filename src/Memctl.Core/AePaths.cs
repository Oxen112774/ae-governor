using System.Diagnostics;
using System.Text;

namespace memctl.Core;

/// <summary>一处 AE 安装。Exe 是 AfterFX.exe 的绝对路径，其余由此推出。</summary>
public sealed class AeLocation
{
    public string Exe;
    public string SupportFiles;
    public string InstallDir;
    /// <summary>AfterFX.exe 的文件版本，读不到就是 null。</summary>
    public string Version;
    /// <summary>这条线索是哪来的（正在运行的进程 / 注册表安装路径 / 配置 / 磁盘扫描）。</summary>
    public string Source;

    public string DirName => string.IsNullOrEmpty(InstallDir) ? "" : Path.GetFileName(InstallDir);
}

/// <summary>一次安装扫描的结果。Truncated 为真说明撞到了上限，报告里必须说出来。</summary>
public sealed class AeScanResult
{
    public readonly List<AeLocation> Found = new();
    public int DirsVisited;
    public bool Truncated;
    public double Seconds;
    public readonly List<string> Skipped = new();
}

/// <summary>一个偏好目录候选。MainFile 是挑出来的主偏好文件，null 表示这里有偏好文件之外的目录。</summary>
public sealed class PrefsCandidate
{
    public string Dir;
    public string MainFile;
    public string Version;
    /// <summary>「默认探测」或「安装目录」。</summary>
    public string Source;
    public bool Writable;
}

/// <summary>
/// 极简注册表读取。用 reg.exe 而不是 Microsoft.Win32.Registry：Core 的目标是最普通的
/// net10.0，注册表 API 需要 -windows 目标或额外依赖，而本项目不允许加依赖。
/// </summary>
public static class Reg
{
    /// <summary>查一个字符串值，取不到返回 null。</summary>
    public static string Value(string key, string name)
    {
        string output = Run("reg.exe", $"query \"{key}\" /v {name}");
        foreach (string line in output.Split('\n'))
        {
            string t = line.Trim();
            if (!t.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = t.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3) return string.Join(" ", parts, 2, parts.Length - 2);
        }
        return null;
    }

    /// <summary>查一个多字符串值（如 PagingFiles），按行拼回每一项。</summary>
    public static List<string> MultiString(string key, string name)
    {
        List<string> list = new List<string>();
        string output = Run("reg.exe", $"query \"{key}\" /v {name}");
        bool inValue = false;
        foreach (string line in output.Split('\n'))
        {
            string t = line.Trim();
            if (t.Length == 0) { inValue = false; continue; }

            if (!inValue)
            {
                if (!t.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
                int at = t.IndexOf("REG_MULTI_SZ", StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;
                string rest = t[(at + "REG_MULTI_SZ".Length)..].Trim();
                if (rest.Length > 0) list.Add(rest);
                inValue = true;
                continue;
            }

            // 后续行是同一项多字符串的续行
            list.Add(t);
        }
        return list;
    }

    /// <summary>递归列出某键下所有子键及其 InstallPath 之类的值，用于找 Adobe 安装路径。</summary>
    public static List<(string subKey, string name, string value)> Values(string key)
    {
        List<(string subKey, string name, string value)> list = new List<(string, string, string)>();
        string output = Run("reg.exe", $"query \"{key}\" /s");
        string sub = "";
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;

            if (!char.IsWhiteSpace(line[0]))
            {
                sub = line.Trim();
                continue;
            }

            string t = line.Trim();
            int reg = t.IndexOf("REG_", StringComparison.OrdinalIgnoreCase);
            if (reg <= 0) continue;

            string namePart = t[..reg].Trim();
            string rest = t[reg..].Trim();
            int sp = rest.IndexOf(' ');
            string value = sp < 0 ? "" : rest[(sp + 1)..].Trim();
            list.Add((sub, namePart, value));
        }
        return list;
    }

    private static string Run(string exe, string args)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using Process p = Process.Start(psi);
            string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return o;
        }
        catch { return ""; }
    }
}

/// <summary>
/// AE 路径探测。这个类存在的唯一理由是「特殊版本」：装在非默认目录、偏好被重定向，
/// 写死路径的命令在你机器上一律失效。所以所有路径都从这里出，各命令只消费结果。
/// </summary>
public static class AePaths
{
    /// <summary>磁盘扫描默认最多检查多少个目录。</summary>
    public const int MaxScanDirs = 4000;

    /// <summary>扫描时间上限（秒）。撞到它就提前收工并如实标注。</summary>
    public const double MaxScanSeconds = 6;

    /// <summary>
    /// 每个磁盘上先看这几个"安装常客"目录。安装器 99% 落在这里之一，
    /// 直接点名比遍历整盘快两个数量级——遍历 C: 到四层就有两万多个目录。
    /// </summary>
    private static readonly string[] CommonBases =
    {
        "Program Files", "Program Files (x86)", "Program Files (Arm)", "Adobe", "Adobe After Effects",
        "Applications", "Apps", "Software", "Tools", "Portable", "软件", "程序", "软件安装", "AE"
    };

    /// <summary>
    /// 名字像 AE 安装目录（或像"软件总目录"）就再往下探一层。
    /// 这一层是漏检的主要来源，所以宁可放宽一点。
    /// </summary>
    private static bool LooksAeLike(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;

        if (name.IndexOf("After Effects", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (name.IndexOf("AfterEffects", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (name.IndexOf("Adobe", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (name.Equals("AE", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith("AE", StringComparison.OrdinalIgnoreCase) && name.Length > 2 && char.IsDigit(name[2])) return true;

        // 软件总目录的常见叫法：真正的安装目录还在下一层
        foreach (string w in new[] { "软件", "程序", "Program", "App", "Tool", "Portable", "Software" })
            if (name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) return true;

        return false;
    }

    /// <summary>注册表里登记的安装路径。绿色版通常没登记，但登记过的一定最准。</summary>
    public static List<string> RegistrySupportFiles()
    {
        List<string> list = new List<string>();
        foreach (var v in Reg.Values(@"HKLM\SOFTWARE\Adobe\After Effects"))
        {
            if (!string.Equals(v.name, "InstallPath", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrWhiteSpace(v.value)) continue;
            list.Add(v.value.Trim().TrimEnd('\\'));
        }
        return list;
    }

    /// <summary>正在运行的 AE 的 exe 路径。拿不到返回 null（权限或已退出）。</summary>
    public static string RunningExe()
    {
        Process[] ps = Array.Empty<Process>();
        try
        {
            ps = Process.GetProcessesByName("AfterFX");
            foreach (Process p in ps)
            {
                try { return p.MainModule?.FileName; } catch { }
            }
        }
        catch { }
        finally
        {
            foreach (Process p in ps) p.Dispose();
        }
        return null;
    }

    /// <summary>
    /// 快速线索（不扫盘）：注册表 + 运行中的进程 + 配置里的安装根目录。
    /// 插件计数、Support Files 定位走这个，避免每次预检都去遍历磁盘。
    /// </summary>
    public static string KnownSupportFiles(Config cfg)
    {
        foreach (string sf in RegistrySupportFiles())
            if (File.Exists(Path.Combine(sf, "AfterFX.exe"))) return sf;

        string exe = RunningExe();
        if (!string.IsNullOrEmpty(exe))
        {
            string dir = Path.GetDirectoryName(exe);
            if (!string.IsNullOrEmpty(dir)) return dir;
        }

        foreach (PathChoice c in cfg.ResolveAeRoots())
        {
            if (!c.Usable) continue;

            string sf = TrySupportFiles(c.Path);
            if (sf != null) return sf;

            string[] subs;
            try { subs = Directory.GetDirectories(c.Path); }
            catch { continue; }

            foreach (string d in subs)
            {
                sf = TrySupportFiles(d);
                if (sf != null) return sf;
            }
        }
        return null;
    }

    /// <summary>判断一个目录本身是否就是 Support Files（里面得有 AfterFX.exe）。</summary>
    public static string TrySupportFiles(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        try
        {
            string trimmed = dir.TrimEnd('\\', '/');
            if (File.Exists(Path.Combine(trimmed, "AfterFX.exe"))) return trimmed;

            string sf = Path.Combine(trimmed, "Support Files");
            if (File.Exists(Path.Combine(sf, "AfterFX.exe"))) return sf;
        }
        catch { }
        return null;
    }

    /// <summary>
    /// 全量探测：运行中的进程 → 注册表 → 配置根目录 → 有限深度磁盘扫描。
    /// 明确不做全盘深度遍历，漏掉非常规目录是设计取舍，输出里必须写清楚。
    /// </summary>
    public static AeScanResult Scan(Config cfg, int maxDirs = MaxScanDirs, double maxSeconds = MaxScanSeconds)
    {
        AeScanResult r = new AeScanResult();
        DateTime start = DateTime.UtcNow;
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Consider(string exe, string source)
        {
            if (string.IsNullOrWhiteSpace(exe)) return;
            try
            {
                string full = Path.GetFullPath(exe.Trim());
                if (!File.Exists(full)) return;
                if (!seen.Add(full)) return;

                string sf = Path.GetDirectoryName(full);
                AeLocation loc = new AeLocation
                {
                    Exe = full,
                    SupportFiles = sf,
                    InstallDir = string.IsNullOrEmpty(sf) ? null : Path.GetDirectoryName(sf),
                    Source = source
                };
                try { loc.Version = FileVersionInfo.GetVersionInfo(full).FileVersion; } catch { }
                r.Found.Add(loc);
            }
            catch { }
        }

        // 1) 正在运行的进程：AE 正在跑时这是最可靠的线索，连扫描都不用
        try
        {
            foreach (Process p in Process.GetProcessesByName("AfterFX"))
            {
                try { Consider(p.MainModule?.FileName, "正在运行的进程"); }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        // 2) 注册表：正规安装一定会登记
        foreach (string sf in RegistrySupportFiles())
            Consider(Path.Combine(sf, "AfterFX.exe"), "注册表安装路径");

        // 3) 配置里的安装根目录（用户已经知道装在哪时最快）
        foreach (PathChoice c in cfg.ResolveAeRoots())
        {
            if (!c.Usable)
            {
                r.Skipped.Add(c.Path + "（" + c.Warning + "）");
                continue;
            }

            string sf = TrySupportFiles(c.Path);
            if (sf != null) { Consider(Path.Combine(sf, "AfterFX.exe"), "配置 " + c.Source); continue; }

            string[] subs;
            try { subs = Directory.GetDirectories(c.Path); }
            catch { continue; }
            foreach (string d in subs)
            {
                sf = TrySupportFiles(d);
                if (sf != null) Consider(Path.Combine(sf, "AfterFX.exe"), "配置 " + c.Source);
            }
        }

        // 4) 定点扫描：每个固定磁盘只看「盘符 + 常见安装目录」，再往下最多两层。
        //    不遍历整盘：C: 到四层就有两万多个目录，那是分钟级开销换不来相称的收益。
        void Probe(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            if (r.DirsVisited >= maxDirs || (DateTime.UtcNow - start).TotalSeconds > maxSeconds)
            {
                r.Truncated = true;
                return;
            }
            r.DirsVisited++;

            // 这个目录本身就是 Support Files，或者它下面有 Support Files
            string sf = TrySupportFiles(dir);
            if (sf != null) Consider(Path.Combine(sf, "AfterFX.exe"), "磁盘扫描");
        }

        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
            }
            catch { continue; }

            string root = drive.RootDirectory.FullName;
            List<string> bases = new List<string> { root.TrimEnd('\\') };
            foreach (string b in CommonBases) bases.Add(Path.Combine(root, b));

            foreach (string baseDir in bases)
            {
                if (r.Truncated) break;

                Probe(baseDir);
                if (r.Truncated) break;

                string[] children;
                try
                {
                    if (!Directory.Exists(baseDir)) continue;
                    children = Directory.GetDirectories(baseDir);
                }
                catch { continue; }

                foreach (string child in children)
                {
                    if (r.Truncated) break;

                    Probe(child);
                    if (!LooksAeLike(Path.GetFileName(child))) continue;

                    // 名字像 AE/Adobe 的目录再往下一层：Support Files 通常就挂在这一层
                    string[] grandchildren;
                    try { grandchildren = Directory.GetDirectories(child); }
                    catch { continue; }

                    foreach (string gc in grandchildren)
                    {
                        if (r.Truncated) break;
                        Probe(gc);
                    }
                }
            }
            if (r.Truncated) break;
        }

        r.Seconds = (DateTime.UtcNow - start).TotalSeconds;
        return r;
    }


    /// <summary>
    /// 偏好目录候选：默认位置（或用户覆盖）下的各版本目录，加上安装目录旁可能存在的偏好目录。
    /// 后者是绿色版的典型形态——偏好跟着程序走，不写到 %APPDATA%。
    /// </summary>
    public static List<PrefsCandidate> PrefsCandidates(Config cfg, AeScanResult scan = null)
    {
        List<PrefsCandidate> list = new List<PrefsCandidate>();
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string dir, string source)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            try { dir = Path.GetFullPath(dir).TrimEnd('\\'); }
            catch { return; }
            if (!seen.Add(dir)) return;

            string main = AEPrefs.PickMainFile(dir);
            if (main == null) return;   // 没有主偏好文件的目录列出来只会干扰判断

            list.Add(new PrefsCandidate
            {
                Dir = dir,
                MainFile = main,
                Version = Path.GetFileName(dir),
                Source = source,
                Writable = CanWrite(dir)
            });
        }

        PathChoice root = cfg.ResolvePrefsRoot();
        foreach (string d in AEPrefs.VersionDirs(root.Path)) Add(d, root.Source);

        // 安装目录就在哪，偏好可能就在旁边（绿色版常见：程序目录\Preferences\26.0）
        scan ??= Scan(cfg);
        foreach (AeLocation loc in scan.Found)
        {
            foreach (string baseDir in new[] { loc.InstallDir, loc.SupportFiles })
            {
                if (string.IsNullOrEmpty(baseDir)) continue;
                Add(baseDir, "安装目录");
                foreach (string leaf in new[] { "Preferences", "Prefs", "偏好设置", "Settings" })
                    Add(Path.Combine(baseDir, leaf), "安装目录");

                string[] subs;
                try { subs = Directory.GetDirectories(baseDir); }
                catch { continue; }
                foreach (string s in subs)
                {
                    if (!System.Version.TryParse(Path.GetFileName(s), out _)) continue;
                    Add(s, "安装目录");
                }
            }
        }
        return list;
    }

    /// <summary>真写一次再删掉。只看 ACL 会误判只读介质和权限继承。</summary>
    public static bool CanWrite(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, ".memctl-write-test");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }
}
