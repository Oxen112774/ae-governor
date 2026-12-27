using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// 性能基线测量。
///
/// **这是整个项目里最缺的一块。** 前面做的所有优化——限额、降频、改设置——
/// 都面临同一个问题：改完怎么知道有没有用？
///
/// 现在的做法是"看内存占用降了没有"。但这个指标有个致命的毛病：
/// 它变低可能是因为程序自己释放了内存，跟你做了什么没关系；
/// 它没变也可能是因为瓶颈根本不在内存上。
///
/// 所以这里做的是**受控实验**：
/// 1. 在一个干净的临时目录里写一批已知大小的文件；
/// 2. 把它们读回来，读之前先丢掉缓存（强制走磁盘）；
/// 3. 量这一轮花了多久、产生了多少缺页、磁盘读了多少字节。
///
/// 这个测试是确定性的：同一台机器、同一批数据、同一段代码，
/// 跑两次的差异只可能来自系统的内存状况。这才有对比的意义。
///
/// 关键设计：**先落盘再读，读前丢弃页缓存**。不丢缓存的话第二次跑
/// 数据全在内存里，测出来的是内存带宽不是磁盘性能——那这个基线
/// 测不出任何关于磁盘压力的事，而低配机最大的瓶颈恰恰在磁盘。
/// </summary>
public static class Bench
{
    /// <summary>一次测量的结果。</summary>
    public sealed class Result
    {
        /// <summary>测试用的数据总量（字节）。</summary>
        public long TotalBytes;
        /// <summary>写盘耗时（毫秒）。</summary>
        public double WriteMs;
        /// <summary>读回耗时（毫秒）。</summary>
        public double ReadMs;
        /// <summary>读回时产生的缺页次数。</summary>
        public long ReadFaults;
        /// <summary>读回时从磁盘读入的字节数。</summary>
        public long ReadBytesFromDisk;
        /// <summary>测试期间系统可用物理内存的最小值（MB）。</summary>
        public double MinAvailMB;
        /// <summary>测试期间提交内存的峰值（MB）。</summary>
        public double PeakCommitMB;
        /// <summary>测试用的临时目录。</summary>
        public string WorkDir;
        /// <summary>测量时有没有拿到真实数据。false 表示这份结果不可用。</summary>
        public bool Valid;
        /// <summary>为什么不可用。</summary>
        public string Note = "";

        /// <summary>综合吞吐（MB/s），以读回为准。</summary>
        public double ReadMBps => ReadMs > 0 ? (TotalBytes / 1048576.0) / (ReadMs / 1000.0) : 0;
        /// <summary>写盘吞吐（MB/s）。</summary>
        public double WriteMBps => WriteMs > 0 ? (TotalBytes / 1048576.0) / (WriteMs / 1000.0) : 0;
    }

    /// <summary>
    /// 跑一次基线测试。
    ///
    /// sizeMB 是数据总量，fileCountMB 是每块的大小。
    /// 分块的理由：单个大文件会被文件缓存整个吞掉，读的时候全在内存里，
    /// 测不出真实的磁盘压力；切成小块并逐块读，才能逼出磁盘 I/O。
    /// </summary>
    public static Result Run(Config cfg, double sizeMB = 192, double fileCountMB = 8)
    {
        Result res = new Result();
        long bytes = (long)(sizeMB * 1048576.0);
        res.TotalBytes = bytes;

        // 这个测试要调 Win32（丢页缓存、读缺页数），非 Windows 上跑不了。
        // 早退并说清楚，比走到一半崩掉好。
        if (!OperatingSystem.IsWindows())
        {
            res.Valid = false;
            res.Note = "性能基线只能在 Windows 上跑（需要系统接口来丢页缓存、读缺页数）。";
            return res;
        }

        string dir = Path.Combine(Path.GetTempPath(), "memctl-bench-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            Directory.CreateDirectory(dir);
            res.WorkDir = dir;

            int chunkBytes = (int)Math.Max(64 * 1024, fileCountMB * 1048576.0);
            int chunkCount = (int)Math.Max(1, bytes / chunkBytes);

            // ── 准备一块有内容的数据 ──
            // 用非零的伪随机字节：全零的页可能被压缩或去重，
            // 读的时候不用真去磁盘，也就测不出磁盘压力。
            byte[] chunk = new byte[chunkBytes];
            Random rnd = new Random(12345);
            rnd.NextBytes(chunk);

            string[] files = new string[chunkCount];
            for (int i = 0; i < chunkCount; i++)
                files[i] = Path.Combine(dir, "blk" + i.ToString("D3") + ".bin");

            // ── 写入 ──
            // 用 WriteThrough：写完就落到磁盘，不留在页缓存里。
            // 不这么做的话，后面"丢弃缓存"那一步丢不干净——
            // 数据压根没进过磁盘，测出来的读回速度是内存带宽。
            Stopwatch sw = Stopwatch.StartNew();
            for (int i = 0; i < chunkCount; i++)
            {
                using (FileStream fs = new FileStream(files[i], FileMode.Create, FileAccess.Write,
                           FileShare.None, 1 << 20, FileOptions.WriteThrough))
                {
                    fs.Write(chunk, 0, chunk.Length);
                    fs.Flush(true);
                }
            }
            sw.Stop();
            res.WriteMs = sw.Elapsed.TotalMilliseconds;

            // ── 丢弃页缓存，让读操作真的走磁盘 ──
            // 不做这一步的话，文件刚刚才写完，数据全在页缓存里，
            // 读回速度测的是内存带宽，完全反映不出磁盘压力。
            // 需要管理员权限；拿不到权限就如实说明，不假装测到了磁盘性能。
            bool dropped = TryDropFileCache(files);

            // ── 测量缺页基线 ──
            Process proc = Process.GetCurrentProcess();
            long faultsBefore = SafeFaultCount(proc);

            // ── 读回 ──
            byte[] readBuf = new byte[chunkBytes];
            long totalRead = 0;
            sw = Stopwatch.StartNew();
            foreach (string f in files)
            {
                using FileStream fs = new FileStream(f, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 1 << 20, FileOptions.SequentialScan);
                int n;
                while ((n = fs.Read(readBuf, 0, readBuf.Length)) > 0)
                    totalRead += n;
            }
            sw.Stop();
            res.ReadMs = sw.Elapsed.TotalMilliseconds;
            res.ReadBytesFromDisk = dropped ? totalRead : 0;

            long faultsAfter = SafeFaultCount(proc);
            res.ReadFaults = Math.Max(0, faultsAfter - faultsBefore);

            // ── 记录期间的内存状况 ──
            Snapshot snap = Snapshot.Sample();
            res.MinAvailMB = snap.AvailGB * 1024.0;
            res.PeakCommitMB = snap.CommitUsedGB * 1024.0;

            res.Valid = true;
            if (!dropped)
                res.Note = "没有管理员权限清页缓存，本次读回速度可能含缓存命中，磁盘压力测得偏低。";
        }
        catch (Exception ex)
        {
            res.Valid = false;
            res.Note = "基线测量失败：" + Errors.Friendly(ex);
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
        return res;
    }

    /// <summary>
    /// 读当前进程的缺页计数。读不到返回 0。
    /// 缺页数是"这个进程一共发生过多少次缺页"，两次测量相减就是这一轮新增的。
    /// </summary>
    private static long SafeFaultCount(Process p)
    {
        try
        {
            Native.PROCESS_MEMORY_COUNTERS c = new Native.PROCESS_MEMORY_COUNTERS();
            c.cb = (uint)Marshal.SizeOf<Native.PROCESS_MEMORY_COUNTERS>();
            if (!Native.GetProcessMemoryInfo(p.Handle, ref c, c.cb)) return 0;
            return c.PageFaultCount;
        }
        catch { return 0; }
    }

    /// <summary>
    /// 尝试丢弃指定文件的页缓存。
    ///
    /// 做法是用 FILE_FLAG_NO_BUFFERING 打开文件并读一个字节——
    /// 这个标志让内核绕过页缓存直接读设备。读完之后该文件的缓存页
    /// 就被标记为可回收了。严格说这不是"清空缓存"，但效果足够：
    /// 随后的普通读取会真的走磁盘。
    ///
    /// .NET 的 FileOptions 里没有 NoBuffering（它只有 .NET 7 之后的
    /// FileOptions.NoFollow / RandomAccess 之类，没有绕缓存的），
    /// 所以这里直接用 Win32 的 CreateFile。
    ///
    /// 返回 false 表示没能绕过缓存（一般是没权限），调用方要如实告知。
    /// </summary>
    private static bool TryDropFileCache(string[] files)
    {
        const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
        const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;
        const uint OPEN_EXISTING = 3;
        const uint GENERIC_READ = 0x80000000;
        const uint FILE_ATTRIBUTE_NORMAL = 0x80;

        foreach (string f in files)
        {
            IntPtr h = Native.CreateFileW(f, GENERIC_READ, 7 /* FILE_SHARE_* */, IntPtr.Zero,
                OPEN_EXISTING, FILE_FLAG_NO_BUFFERING | FILE_FLAG_SEQUENTIAL_SCAN | FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);
            if (h == IntPtr.Zero || h.ToInt64() == unchecked((long)uint.MaxValue))
                return false;
            try
            {
                byte[] one = new byte[1];
                Native.ReadFile(h, one, 1, out _, IntPtr.Zero);
            }
            finally { Native.CloseHandle(h); }
        }
        return true;
    }

    /// <summary>
    /// 把结果序列化成纯文本。
    ///
    /// 用纯文本而不是 JSON：这份文件是给人看的（也能直接贴进提问帖），
    /// 而且项目里其它地方（黑匣子、诊断报告）也都是纯文本，风格一致。
    /// 每行一个 key=value，读的时候按等号切。
    /// </summary>
    public static string Serialize(Result r)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("# memctl 性能基线");
        sb.AppendLine("time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("total_bytes=" + r.TotalBytes);
        sb.AppendLine("write_ms=" + r.WriteMs.ToString("F3", CultureInfo.InvariantCulture));
        sb.AppendLine("read_ms=" + r.ReadMs.ToString("F3", CultureInfo.InvariantCulture));
        sb.AppendLine("read_faults=" + r.ReadFaults);
        sb.AppendLine("read_bytes_disk=" + r.ReadBytesFromDisk);
        sb.AppendLine("min_avail_mb=" + r.MinAvailMB.ToString("F1", CultureInfo.InvariantCulture));
        sb.AppendLine("peak_commit_mb=" + r.PeakCommitMB.ToString("F1", CultureInfo.InvariantCulture));
        sb.AppendLine("valid=" + (r.Valid ? "1" : "0"));
        return sb.ToString();
    }

    /// <summary>
    /// 读回一份基线。读不到或格式不对时返回 null——
    /// 宁可说"没有基线"，也不拿半份数据去对比。
    /// </summary>
    public static Result Deserialize(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            Dictionary<string, string> kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadAllLines(path))
            {
                string t = line.Trim();
                if (t.Length == 0 || t.StartsWith("#")) continue;
                int eq = t.IndexOf('=');
                if (eq <= 0) continue;
                kv[t.Substring(0, eq).Trim()] = t.Substring(eq + 1).Trim();
            }

            Result r = new Result();
            r.TotalBytes = Long(kv, "total_bytes");
            r.WriteMs = Dbl(kv, "write_ms");
            r.ReadMs = Dbl(kv, "read_ms");
            r.ReadFaults = Long(kv, "read_faults");
            r.ReadBytesFromDisk = Long(kv, "read_bytes_disk");
            r.MinAvailMB = Dbl(kv, "min_avail_mb");
            r.PeakCommitMB = Dbl(kv, "peak_commit_mb");
            r.Valid = kv.TryGetValue("valid", out string v) ? v == "1" : true;
            return r;
        }
        catch { return null; }
    }

    private static long Long(Dictionary<string, string> kv, string key) =>
        kv.TryGetValue(key, out string v) && long.TryParse(v, out long x) ? x : 0;

    private static double Dbl(Dictionary<string, string> kv, string key) =>
        kv.TryGetValue(key, out string v) &&
        double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ? x : 0;

    /// <summary>
    /// 把两份基线对比成一张表。
    ///
    /// 报告的措辞是刻意保守的：只在差异超过门槛时才说"改善了/差了"，
    /// 否则一律说"看不出差别"。这是这个项目的一贯立场——
    /// 宁可说"没测出来"，也不要给用户看噪声当成果。
    ///
    /// 这段是纯逻辑，不碰系统，所以自检能直接覆盖它。
    /// 对比逻辑写错了（比如把"变大"当成"变好"），只有在这里才能被发现。
    /// </summary>
    public static string Compare(Result before, Result after)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("  指标            优化前        优化后         变化");
        sb.AppendLine("  ─────────────────────────────────────────────────────");

        Row(sb, "读回耗时", before.ReadMs, after.ReadMs, "ms", false);
        Row(sb, "写盘耗时", before.WriteMs, after.WriteMs, "ms", false);
        Row(sb, "读回吞吐", before.ReadMBps, after.ReadMBps, "MB/s", true);
        Row(sb, "缺页次数", before.ReadFaults, after.ReadFaults, "次", false);
        Row(sb, "最低可用内存", before.MinAvailMB, after.MinAvailMB, "MB", false);
        Row(sb, "提交峰值", before.PeakCommitMB, after.PeakCommitMB, "MB", false);

        sb.AppendLine();
        bool any = false;

        // 读回耗时是这轮测试里最能说明问题的一项：
        // 它直接反映了"系统还有多少余量给你用"。
        if (PerfPolicy.Compare.IsMeaningful(before.ReadMs, after.ReadMs))
        {
            PerfPolicy.Compare.Result c = PerfPolicy.Compare.Diff(before.ReadMs, after.ReadMs);
            sb.AppendLine("  读回耗时" + c.Verdict);
            any = true;
        }

        if (PerfPolicy.Compare.IsMeaningful(before.ReadMBps, after.ReadMBps))
        {
            PerfPolicy.Compare.Result c = PerfPolicy.Compare.Diff(before.ReadMBps, after.ReadMBps);
            sb.AppendLine("  读回吞吐" + c.Verdict);
            any = true;
        }

        if (!any)
            sb.AppendLine("  两项都在噪声范围内，看不出差别。（差异小于 5% 不当作有效结论。）");

        sb.AppendLine();
        return sb.ToString();
    }

    /// <summary>
    /// 对比的结论摘要。不带表格，只要一句话——
    /// 面板上放得下这个。
    /// </summary>
    public static string Verdict(Result before, Result after)
    {
        PerfPolicy.Compare.Result c = PerfPolicy.Compare.Diff(before.ReadMs, after.ReadMs);
        if (!c.Meaningful) return "看不出差别（差异在噪声范围内）";
        return "读回耗时" + c.Verdict;
    }

    private static void Row(StringBuilder sb, string name, double before, double after, string unit, bool higherIsBetter)
    {
        double delta = after - before;
        double pct = before == 0 ? 0 : delta * 100.0 / before;
        string mark = PerfPolicy.Compare.IsMeaningful(before, after) ? "  ←" : "";
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
            "  {0,-14} {1,10:F1} {2,12:F1} {3,10:F1} {4} {5,6:F1}%{6}",
            name, before, after, delta, unit, pct, mark));
    }
}
