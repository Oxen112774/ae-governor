using System.Globalization;
using System.IO.Compression;
using System.Text;
using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// 黑匣子：每 IntervalSeconds 写一条轻量状态到滚动日志（S 行），事件立即写（E 行），
/// 异常退出时把最后 N 条 + 环境快照打成 zip 取证包。
///
/// 格式刻意用纯文本 key=value：约 130 字节一行，能用任何编辑器看、能 grep；
/// 时间一律 UTC，方便和 AE 自己的日志对时间线。拿不到的值写 "-"，绝不编数。
///
/// 所有 IO 失败一律吞掉并写一行 memctl.log——诊断丢了可以接受，影响主流程不行。
/// </summary>
public static class BlackBox
{
    private static readonly object Gate = new();
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static DateTime _lastRecord = DateTime.MinValue;

    /// <summary>会话开始：写一行 "# session start …"。一次性命令不会调用它。</summary>
    public static void SessionStart(Config cfg, string host)
    {
        if (!Enabled(cfg)) return;
        string line = $"# session start {Utc(DateTime.UtcNow)} host={host} os={Environment.OSVersion.Version}";
        Append(cfg, line);
    }

    /// <summary>按 IntervalSeconds 节流写一条 S 行。节流状态全进程一份。</summary>
    public static void Record(Config cfg, Outcome o)
    {
        if (!Enabled(cfg) || o?.Sample == null) return;
        DateTime now = DateTime.UtcNow;
        lock (Gate)
        {
            int interval = Math.Clamp(cfg.BlackBox.IntervalSeconds, 1, 3600);
            if (_lastRecord != DateTime.MinValue && (now - _lastRecord).TotalSeconds < interval) return;
            _lastRecord = now;
        }
        Append(cfg, FormatSample(o, now));
    }

    /// <summary>事件立即写一行 E。kind 用固定词表：ae-start / hung / recovered / ae-exit / phase。</summary>
    public static void Event(Config cfg, string kind, string detail)
    {
        if (!Enabled(cfg)) return;
        string line = $"E {Utc(DateTime.UtcNow)} {kind}" + (string.IsNullOrEmpty(detail) ? "" : " " + detail);
        Append(cfg, line);
    }

    /// <summary>跨两段（prev + 当前）取最后 count 行，顺序为旧到新。</summary>
    public static List<string> Tail(Config cfg, int count)
    {
        List<string> all = new List<string>();
        if (count <= 0) return all;

        foreach (string path in new[] { cfg.BlackBoxPrevPath, cfg.BlackBoxPath })
        {
            try
            {
                if (!File.Exists(path)) continue;
                using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using StreamReader sr = new StreamReader(fs, Encoding.UTF8);
                string line;
                while ((line = sr.ReadLine()) != null) all.Add(line);
            }
            catch { }
        }

        if (all.Count <= count) return all;
        return all.GetRange(all.Count - count, count);
    }

    public static string IncidentPath(Config cfg, DateTime localTime) =>
        Path.Combine(cfg.IncidentsDir, "incident-" + localTime.ToString("yyyyMMdd-HHmmss-fff", Inv) + ".zip");

    /// <summary>已生成的取证包，新的在前。</summary>
    public static List<string> ListIncidents(Config cfg)
    {
        List<string> list = new List<string>();
        try
        {
            if (!Directory.Exists(cfg.IncidentsDir)) return list;
            foreach (string f in Directory.GetFiles(cfg.IncidentsDir, "incident-*.zip"))
                list.Add(f);
            list.Sort((a, b) => string.CompareOrdinal(Path.GetFileName(b), Path.GetFileName(a)));
        }
        catch { }
        return list;
    }

    /// <summary>
    /// 打一个取证包，返回 zip 路径；失败返回 null（原因写 memctl.log）。
    /// at 为空时用当前时间；传入固定时间便于调用方先算出路径再后台打包。
    /// </summary>
    public static string PackIncident(Config cfg, GuardState last, string reason, DateTime? at = null)
    {
        string zip = IncidentPath(cfg, at ?? DateTime.Now);
        string tmp = zip + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(cfg.IncidentsDir);

            bool aeLogIncluded = false;
            string aeLogNote = "未附带 AE 日志（未找到日志文件或已关闭 IncludeAeLog）。";
            string aeLogText = null;
            if (cfg.BlackBox.IncludeAeLog)
            {
                aeLogText = ReadAeLogTail(cfg, out string foundName);
                if (aeLogText != null)
                {
                    aeLogIncluded = true;
                    aeLogNote = "已附带 AE 日志尾部：" + foundName + "（最后 64 KB）。";
                }
            }

            string manifest = BuildManifest(cfg, last, reason, aeLogIncluded, aeLogNote);

            using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (ZipArchive za = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                AddText(za, "manifest.txt", manifest);
                AddText(za, "blackbox-tail.log", string.Join("\n", Tail(cfg, cfg.BlackBox.TailEntries)));
                AddText(za, "environment.txt", SafeDiag(cfg));
                AddText(za, "guard-state.json", last == null ? "" : Guard.SerializeState(last));
                AddText(za, "memctl-log-tail.txt", string.Join("\n", TailLines(cfg.LogPath, 50)));
                if (aeLogIncluded) AddText(za, "ae-log-tail.txt", aeLogText);
            }

            if (File.Exists(zip)) File.Delete(zip);
            File.Move(tmp, zip);
            PruneIncidents(cfg);
            return zip;
        }
        catch (Exception ex)
        {
            Log.Write(cfg.LogPath, "取证包生成失败：" + ex.Message);
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch { }
            return null;
        }
    }

    // ── 纯函数 ────────────────────────────────────────────────────

    /// <summary>S 行固定字段顺序：phase pid procs cpu priv ws avail phys commit pf vram gpuAe hung lvl。</summary>
    public static string FormatSample(Outcome o, DateTime utc)
    {
        Sample s = o?.Sample;
        Snapshot sys = s?.System ?? new Snapshot();
        AeSignals ae = s?.AfterFX;
        GpuSample gpu = s?.Gpu;
        bool aeOn = ae != null && ae.Exists;

        int pid = 0, procs = 0;
        if (s?.Procs != null)
        {
            foreach (ProcEntry p in s.Procs)
            {
                if (p == null || !string.Equals(p.Name, "AfterFX", StringComparison.OrdinalIgnoreCase)) continue;
                procs++;
                if (pid == 0) pid = p.Pid;
            }
        }

        double usedGB = sys.TotalGB <= 0 ? 0 : sys.UsedGB;
        double physPct = sys.TotalGB <= 0 ? 0 : usedGB / sys.TotalGB * 100;
        double availMB = sys.AvailGB * 1024.0;
        double commitUsedMB = sys.CommitUsedGB * 1024.0;
        double commitLimitMB = sys.CommitLimitGB * 1024.0;

        string pf = gpu != null && gpu.PageFileUsagePct >= 0 ? gpu.PageFileUsagePct.ToString("F1", Inv) : "-";
        GpuAdapter primary = gpu?.Primary;
        string vram = primary != null && primary.CapacityKnown && primary.UsageKnown && primary.DedicatedBytes > 0
            ? (primary.DedicatedUsed / 1048576.0).ToString("F0", Inv) + "/" + (primary.DedicatedBytes / 1048576.0).ToString("F0", Inv)
            : "-";
        string gpuAe = gpu != null && gpu.AeKnown ? gpu.AeDedicatedMB.ToString("F0", Inv) : "-";

        PressureLevel lvl = PressureLevel.Normal;
        if (o?.Readings != null)
            foreach (PressureReading r in o.Readings)
                if (r != null && r.Known && r.Level > lvl) lvl = r.Level;

        StringBuilder sb = new StringBuilder(160);
        sb.Append("S ").Append(Utc(utc));
        sb.Append(" phase=").Append(o?.Phase.ToString() ?? "Idle");
        sb.Append(" pid=").Append(pid > 0 ? pid.ToString(Inv) : "-");
        sb.Append(" procs=").Append(procs);
        sb.Append(" cpu=").Append(aeOn ? ae.CpuPercent.ToString("F1", Inv) : "-");
        sb.Append(" priv=").Append(aeOn ? ae.PrivateMB.ToString("F0", Inv) : "-");
        sb.Append(" ws=").Append(aeOn ? ae.WorkingSetMB.ToString("F0", Inv) : "-");
        sb.Append(" avail=").Append(availMB.ToString("F0", Inv));
        sb.Append(" phys=").Append(physPct.ToString("F1", Inv));
        sb.Append(" commit=").Append(commitUsedMB.ToString("F0", Inv)).Append('/').Append(commitLimitMB.ToString("F0", Inv));
        sb.Append(" pf=").Append(pf);
        sb.Append(" vram=").Append(vram);
        sb.Append(" gpuAe=").Append(gpuAe);
        sb.Append(" hung=").Append(o != null && o.AeHung ? "1" : "0");
        sb.Append(" lvl=").Append(lvl.ToString());
        return sb.ToString();
    }

    /// <summary>把 S 行解析回字典（ts 也放进 "ts" 键）。不是 S 行返回 false。</summary>
    public static bool TryParseSample(string line, out Dictionary<string, string> fields)
    {
        fields = null;
        if (string.IsNullOrWhiteSpace(line)) return false;
        string t = line.Trim();
        if (!t.StartsWith("S ", StringComparison.Ordinal)) return false;

        string[] parts = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return false;

        Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        map["ts"] = parts[1];
        for (int i = 2; i < parts.Length; i++)
        {
            int eq = parts[i].IndexOf('=');
            if (eq <= 0) continue;
            map[parts[i][..eq]] = parts[i][(eq + 1)..];
        }
        fields = map;
        return map.Count > 1;
    }

    // ── 写入 ──────────────────────────────────────────────────────

    private static bool Enabled(Config cfg) => cfg?.BlackBox != null && cfg.BlackBox.Enabled;

    private static string Utc(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", Inv);

    private static void Append(Config cfg, string line)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(cfg.ToolDir);
                string path = cfg.BlackBoxPath;
                double maxMb = cfg.BlackBox.MaxSegmentMB;
                long limit = (long)Math.Max(1024, maxMb * 1024 * 1024);

                if (File.Exists(path) && new FileInfo(path).Length >= limit)
                {
                    // 始终只有两段：当前段挪成 prev（覆盖旧的 prev），再新建当前段
                    File.Move(path, cfg.BlackBoxPrevPath, overwrite: true);
                }

                byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
                using FileStream fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                fs.Write(bytes, 0, bytes.Length);
            }
        }
        catch (Exception ex)
        {
            Log.Write(cfg.LogPath, "blackbox 写入失败：" + ex.Message);
        }
    }

    private static void AddText(ZipArchive za, string name, string content)
    {
        ZipArchiveEntry entry = za.CreateEntry(name, CompressionLevel.Optimal);
        using Stream s = entry.Open();
        byte[] bytes = new UTF8Encoding(false).GetBytes(content ?? "");
        s.Write(bytes, 0, bytes.Length);
    }

    private static string BuildManifest(Config cfg, GuardState last, string reason, bool aeLogIncluded, string aeLogNote)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("本包由 memctl 自动生成。除 ae-log-tail.txt 外只含路径与数值。");
        if (aeLogIncluded) sb.AppendLine("注意：ae-log-tail.txt 含 AE 日志内容，转发前请自行检查。");
        sb.AppendLine();
        sb.AppendLine("生成时间    " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv));
        sb.AppendLine("触发原因    " + (reason ?? "未注明"));
        if (last != null)
        {
            sb.AppendLine("判定依据    最后 PID " + last.Pid + " · 阶段 " + (last.Phase ?? "未知") +
                          " · 私有 " + last.PrivateMB.ToString("F0", Inv) + " MB" +
                          " · 常驻 " + last.WorkingSetMB.ToString("F0", Inv) + " MB" +
                          " · 最后观察 " + last.LastSeenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", Inv));
            if (!string.IsNullOrWhiteSpace(last.ExitEvidence))
                sb.AppendLine("退出证据    " + last.ExitEvidence +
                              (last.ExitTimeUtc.HasValue
                                  ? " · 取到退出码的时间 " + last.ExitTimeUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", Inv)
                                  : ""));
        }
        else
        {
            sb.AppendLine("判定依据    没有 guard-state.json 记录");
        }
        sb.AppendLine("AE 日志     " + aeLogNote);
        sb.AppendLine();
        sb.AppendLine("条目说明");
        sb.AppendLine("  manifest.txt          本文件");
        sb.AppendLine("  blackbox-tail.log     黑匣子最后 " + cfg.BlackBox.TailEntries + " 条（UTC 时间，字段顺序固定）");
        sb.AppendLine("  environment.txt       环境快照（路径与数值，不含文件内容）");
        sb.AppendLine("  guard-state.json      最后一次观测到的 AE 状态原样副本");
        sb.AppendLine("  memctl-log-tail.txt   memctl.log 最后 50 行");
        sb.AppendLine("  ae-log-tail.txt       AE 日志最后 64 KB（仅当存在日志且 IncludeAeLog 开启）");
        return sb.ToString();
    }

    private static string SafeDiag(Config cfg)
    {
        try { return Diag.Build(cfg); }
        catch (Exception ex) { return "环境快照生成失败：" + ex.Message; }
    }

    private static List<string> TailLines(string path, int count)
    {
        List<string> all = new List<string>();
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return all;
            using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using StreamReader sr = new StreamReader(fs, Encoding.UTF8);
            string line;
            while ((line = sr.ReadLine()) != null) all.Add(line);
        }
        catch { }
        if (all.Count <= count) return all;
        return all.GetRange(all.Count - count, count);
    }

    private static string ReadAeLogTail(Config cfg, out string foundName)
    {
        foundName = null;
        try
        {
            string versionDir = null;
            AEPrefs prefs = AEPrefs.Find(cfg);
            if (prefs != null) versionDir = Path.GetDirectoryName(prefs.FilePath);
            if (string.IsNullOrEmpty(versionDir))
            {
                List<string> dirs = AEPrefs.VersionDirs(cfg);
                if (dirs.Count > 0) versionDir = dirs[0];
            }
            if (string.IsNullOrEmpty(versionDir)) return null;

            string logs = Path.Combine(versionDir, "logs");
            if (!Directory.Exists(logs)) return null;

            FileInfo newest = null;
            foreach (string f in SafeFileEnumerator.Files(logs, allowReparseRoot: true))
            {
                try
                {
                    FileInfo fi = new FileInfo(f);
                    if (newest == null || fi.LastWriteTimeUtc > newest.LastWriteTimeUtc) newest = fi;
                }
                catch { }
            }
            if (newest == null) return null;

            const int maxBytes = 64 * 1024;
            using FileStream fs = new FileStream(newest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long start = Math.Max(0, fs.Length - maxBytes);
            fs.Seek(start, SeekOrigin.Begin);
            byte[] buf = new byte[fs.Length - start];
            int read = 0;
            while (read < buf.Length)
            {
                int n = fs.Read(buf, read, buf.Length - read);
                if (n <= 0) break;
                read += n;
            }
            foundName = newest.Name;
            return Encoding.UTF8.GetString(buf, 0, read);
        }
        catch { return null; }
    }

    private static void PruneIncidents(Config cfg)
    {
        try
        {
            int max = Math.Max(1, cfg.BlackBox.MaxIncidents);
            List<string> all = ListIncidents(cfg);
            for (int i = max; i < all.Count; i++)
            {
                try { File.Delete(all[i]); } catch { }
            }
        }
        catch { }
    }
}
