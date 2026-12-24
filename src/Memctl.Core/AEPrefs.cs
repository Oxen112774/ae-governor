using System.Text;
using memctl.Core;

namespace memctl;

/// <summary>
/// After Effects 偏好设置读写。AE 的偏好文件是「节 + 键 = 值」的纯文本，
/// 文件名随语言变化（中文版是「设置.txt」），内容里的非 ASCII 用转义表示，
/// 所以只需逐行定位即可安全修改，改前一律留备份。
/// </summary>
public sealed class AEPrefs
{
    public string FilePath;
    public string AeVersion;
    public Encoding Enc = new UTF8Encoding(false);
    public bool HasBom;

    private string[] _lines;
    private string _newline = "\r\n";
    private readonly List<PendingEdit> _pending = new();

    private sealed class PendingEdit
    {
        public string Section;
        public string Key;
        public string Value;
    }

    public static AEPrefs Find(Config cfg)
    {
        foreach (string dir in VersionDirs(cfg))
        {
            string main = PickMainFile(dir);
            if (main == null) continue;

            AEPrefs p = new AEPrefs { FilePath = main, AeVersion = Path.GetFileName(dir) };
            p.Load();
            return p;
        }
        return null;
    }

    /// <summary>按解析出的偏好根（用户覆盖优先）列出各版本目录，版本号从大到小。</summary>
    public static List<string> VersionDirs(Config cfg)
    {
        PathChoice root = cfg.ResolvePrefsRoot();
        return VersionDirs(root.Path);
    }

    public static List<string> VersionDirs(string root)
    {
        List<string> list = new List<string>();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return list;

        List<(System.Version v, string dir)> found = new List<(System.Version v, string dir)>();
        try
        {
            foreach (string d in Directory.GetDirectories(root))
            {
                if (!System.Version.TryParse(Path.GetFileName(d), out System.Version v)) continue;
                found.Add((v, d));
            }
        }
        catch { }

        found.Sort((a, b) => b.v.CompareTo(a.v));
        foreach (var f in found) list.Add(f.dir);
        return list;
    }

    /// <summary>
    /// 在一个版本目录里挑出主偏好文件。文件名随语言变：「... 设置.txt」/「... Prefs.txt」，
    /// 同目录还有 -effects / -paint / -indep-* 等分项文件，必须只认主文件。
    /// </summary>
    public static string PickMainFile(string dir)
    {
        string[] txts;
        try { txts = Directory.GetFiles(dir, "*.txt"); }
        catch { return null; }

        foreach (string f in txts)
        {
            string n = Path.GetFileNameWithoutExtension(f);
            if (n.EndsWith(" 设置", StringComparison.OrdinalIgnoreCase) ||
                n.EndsWith(" Prefs", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("Prefs", StringComparison.OrdinalIgnoreCase))
                return f;
        }

        foreach (string f in txts)
        {
            string n = Path.GetFileName(f);
            if (n.Contains("Prefs", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("设置", StringComparison.OrdinalIgnoreCase))
            {
                if (n.Contains("indep", StringComparison.OrdinalIgnoreCase)) continue;
                if (n.Contains("MC Prefs", StringComparison.OrdinalIgnoreCase)) continue;
                return f;
            }
        }
        return null;
    }

    public void Load()
    {
        LoadDisk();
        _pending.Clear();
    }

    private void LoadDisk()
    {
        byte[] bytes = File.ReadAllBytes(FilePath);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            Enc = new UTF8Encoding(true);
            HasBom = true;
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            Enc = Encoding.Unicode;
        }
        else
        {
            Enc = new UTF8Encoding(false);
        }

        string text = Enc.GetString(bytes);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        _newline = text.Contains("\r\n") ? "\r\n" : "\n";
        _lines = text.Split('\n');
        for (int i = 0; i < _lines.Length; i++)
            _lines[i] = _lines[i].TrimEnd('\r');
    }

    /// <summary>读取某节下的键值，找不到返回 null。</summary>
    public string Get(string section, string key)
    {
        int start = FindSection(section);
        if (start < 0) return null;
        for (int i = start + 1; i < _lines.Length; i++)
        {
            string t = _lines[i].Trim();
            if (t.StartsWith("[")) break;
            if (t.StartsWith("\"" + key + "\"", StringComparison.OrdinalIgnoreCase))
            {
                int eq = t.IndexOf('=');
                if (eq < 0) return null;
                return Unquote(t[(eq + 1)..].Trim());
            }
        }
        return null;
    }

    /// <summary>写入某节下的键值，节或键不存在时补一行。返回是否真的改动。</summary>
    public bool Set(string section, string key, string value)
    {
        bool changed = SetCore(section, key, value);
        // 即使用户要的值与这份旧快照相同，也属于显式意图：磁盘上的值可能已被另一个实例改掉。
        _pending.RemoveAll(x => string.Equals(x.Section, section, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
        _pending.Add(new PendingEdit { Section = section, Key = key, Value = value });
        return changed;
    }

    private bool SetCore(string section, string key, string value)
    {
        bool unchanged;
        string existing = Get(section, key);
        if (existing != null)
        {
            if (existing == value) return false;
            unchanged = false;
        }
        else
        {
            unchanged = true;
        }

        int start = FindSection(section);
        if (start < 0)
        {
            Array.Resize(ref _lines, _lines.Length + 3);
            _lines[^3] = "";
            _lines[^2] = "[\"" + section + "\"]";
            _lines[^1] = "\t\"" + key + "\" = " + value;
            return true;
        }

        if (!unchanged)
        {
            for (int i = start + 1; i < _lines.Length; i++)
            {
                string t = _lines[i].Trim();
                if (t.StartsWith("[")) break;
                if (t.StartsWith("\"" + key + "\"", StringComparison.OrdinalIgnoreCase))
                {
                    int eq = _lines[i].IndexOf('=');
                    _lines[i] = _lines[i][..(eq + 1)] + " " + value;
                    return true;
                }
            }
        }

        // 键不存在：插到本节末尾
        int insertAt = start + 1;
        for (int i = start + 1; i < _lines.Length; i++)
        {
            string t = _lines[i].Trim();
            if (t.StartsWith("[")) break;
            insertAt = i + 1;
        }
        List<string> list = _lines.ToList();
        list.Insert(insertAt, "\t\"" + key + "\" = " + value);
        _lines = list.ToArray();
        return true;
    }

    /// <summary>
    /// 写回磁盘，先备份。跨进程锁内重读最新文件再重放本次修改，
    /// 否则另一个 memctl 实例先写进去的内容会被这份旧快照整份覆盖。
    /// 锁文件不删除：删掉一个已被别人打开的锁文件，后来者会拿到另一把锁。
    /// </summary>
    public string Commit(bool allowAeRunning = false)
    {
        if (!allowAeRunning && Guard.IsAeRunning())
            throw new InvalidOperationException("AE 正在运行，已停止写入偏好，避免覆盖 AE 的改动。");

        using FileStream lockStream = AcquireLock();
        if (!allowAeRunning && Guard.IsAeRunning())
            throw new InvalidOperationException("等待偏好锁期间 AE 已启动，已停止写入。");

        PendingEdit[] edits = _pending.ToArray();
        LoadDisk();
        foreach (PendingEdit edit in edits) SetCore(edit.Section, edit.Key, edit.Value);

        string bak = FilePath + ".memctl.bak";
        if (!File.Exists(bak)) File.Copy(FilePath, bak, false);

        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < _lines.Length; i++)
        {
            sb.Append(_lines[i]);
            if (i < _lines.Length - 1) sb.Append(_newline);
        }
        AtomicFiles.WriteAllBytes(FilePath, Enc.GetBytes(sb.ToString()));
        _pending.Clear();
        return bak;
    }

    private FileStream AcquireLock()
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                return new FileStream(FilePath + ".memctl.lock", FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("另一个 memctl 实例正在写偏好，等待 5 秒后仍未取得锁。", ex);
                Thread.Sleep(50);
            }
        }
    }

    private int FindSection(string section)
    {
        string want = "[\"" + section + "\"]";
        for (int i = 0; i < _lines.Length; i++)
        {
            if (string.Equals(_lines[i].Trim(), want, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return s[1..^1];
        return s;
    }

    /// <summary>探测各卷根目录下是否存在 pagefile.sys。比读注册表或 WMI 更省事。</summary>
    public static string[] FindPagefiles()
    {
        List<string> found = new List<string>();
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                string p = Path.Combine(d.RootDirectory.FullName, "pagefile.sys");
                if (File.Exists(p)) found.Add(p);
            }
            catch { }
        }
        return found.ToArray();
    }

    /// <summary>
    /// 找到 AE 安装目录下的 Support Files。线索按可靠程度排：注册表登记的真实安装路径、
    /// 正在运行的进程、配置里的安装根目录。特殊版本经常没写进配置，前两条比根目录更准。
    /// </summary>
    public static string FindSupportFiles(Config cfg) => AePaths.KnownSupportFiles(cfg);

    /// <summary>枚举 Plug-ins 目录下全部 .aex/.plugin。找不到目录返回 null（与"0 个"区分开）。</summary>
    public static List<string> PluginFiles(string supportFiles)
    {
        if (supportFiles == null) return null;
        string dir = Path.Combine(supportFiles, "Plug-ins");
        if (!Directory.Exists(dir)) return null;
        List<string> list = new List<string>();
        try
        {
            foreach (string f in SafeFileEnumerator.Files(dir, allowReparseRoot: true))
            {
                string e = Path.GetExtension(f).ToLowerInvariant();
                if (e == ".aex" || e == ".plugin") list.Add(f);
            }
        }
        catch { }
        return list;
    }

    public static int CountPlugins(string supportFiles)
    {
        List<string> files = PluginFiles(supportFiles);
        return files == null ? -1 : files.Count;
    }
}
