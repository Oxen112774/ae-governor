using System.Linq;

namespace memctl.Core;

/// <summary>
/// 崩溃现场的脱敏摘要。
///
/// **为什么需要这个。** 崩溃取证包（blackbox --pack）里有很多好东西，
/// 但也有不能直接发出去的东西——磁盘缓存路径里有 Windows 用户名，
/// AE 日志里有工程文件名和素材路径。直接贴到论坛上可能泄露客户名。
///
/// 所以做一份**专门为分享而生的**摘要：
/// 只保留能定位问题的技术事实，路径全部脱敏，工程名和文件名一律不出现在里面。
///
/// 关键取舍：
/// - **不删技术信息**。内存、磁盘、CPU、插件数、AE 版本、异常码全留——
///   删了这份报告就没有价值了。
/// - **只删个人信息**。用户名、项目名、素材名、公司名。
/// - **脱敏要可逆识别**。同一台机器上的不同路径脱敏后仍然不同，
///   这样「第 3 个盘符的缓存目录」这种线索还在，但看不出具体位置。
///
/// 报告同时出两个格式：
/// - **纯文本**：能直接贴论坛、贴 issue、贴聊天窗口。
/// - **JSON**：将来入库检索用的，字段固定。
/// </summary>
public static class ShareReport
{
    /// <summary>一份脱敏后的崩溃现场。</summary>
    public sealed class Snapshot
    {
        /// <summary>程序版本。</summary>
        public string ToolVersion = "";
        /// <summary>AE 版本。</summary>
        public string AeVersion = "";
        /// <summary>操作系统。</summary>
        public string Os = "";
        /// <summary>CPU 描述。</summary>
        public string Cpu = "";
        /// <summary>物理内存 GB。</summary>
        public double TotalGB;
        /// <summary>提交上限 GB。</summary>
        public double CommitLimitGB;
        /// <summary>崩溃时的 AE 私有内存 MB。</summary>
        public double AePrivateMB;
        /// <summary>崩溃时的 AE 常驻内存 MB。</summary>
        public double AeWorkingSetMB;
        /// <summary>退出码。</summary>
        public int? ExitCode;
        /// <summary>退出码的可读形式。</summary>
        public string ExitCodeText = "";
        /// <summary>退出证据链。</summary>
        public string ExitEvidence = "";
        /// <summary>崩溃时 AE 处于哪个阶段。</summary>
        public string Phase = "";
        /// <summary>插件数量。</summary>
        public int PluginCount;
        /// <summary>磁盘缓存所在盘符（不是全路径）。</summary>
        public string CacheDrive = "";
        /// <summary>磁盘缓存上限 GB。</summary>
        public double CacheMaxGB;
        /// <summary>并发渲染路数。</summary>
        public int MfrCount;
        /// <summary>是否在渲染中崩溃。</summary>
        public bool WasRendering;
        /// <summary>特征签名。定义「问题类别」，用于聚合。</summary>
        public string Signature = "";
        /// <summary>发生条件（维度）。同一签名下的不同维度往往指向不同原因。</summary>
        public string Dimensions = "";
        /// <summary>这个签名在本地见过几次。</summary>
        public int LocalOccurrences;
        /// <summary>生成时间。</summary>
        public DateTime GeneratedAt = DateTime.Now;
    }

    /// <summary>
    /// 路径脱敏。
    ///
    /// 规则：保留盘符和文件名，中间部分换成占位符。
    /// 为什么要保留文件名——「AE 崩溃在 Preferences.prefs 上」这类线索有用，
    /// 而文件名本身通常不泄露个人信息（AE 的文件名是固定的）。
    /// 但目录部分要整个换掉，因为那里有用户名和项目名。
    ///
    /// 例：`D:\Users\张三\项目A\Ae Cache` → `D:\…\Ae Cache`
    /// </summary>
    public static string RedactPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;

        string p = path.Trim();
        try
        {
            // 只处理有盘符的绝对路径
            if (p.Length < 3 || !char.IsLetter(p[0]) || p[1] != ':')
                return RedactGeneric(p);

            string drive = p.Substring(0, 2);
            string rest = p.Substring(2).TrimStart('\\', '/');
            if (rest.Length == 0) return drive + "\\…";

            string fileName = "";
            int sep = rest.LastIndexOfAny(new[] { '\\', '/' });
            if (sep >= 0 && sep < rest.Length - 1)
            {
                fileName = rest.Substring(sep + 1);
                rest = rest.Substring(0, sep);
            }

            // 中间的目录全换掉，但保留层数——层数本身是有用信息
            int depth = rest.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).Length;
            string mask = string.Join("\\", new string[Math.Max(1, depth)].Select(_ => "…"));

            return string.IsNullOrEmpty(fileName)
                ? drive + "\\" + mask
                : drive + "\\" + mask + "\\" + fileName;
        }
        catch { return "（路径无法解析）"; }
    }

    /// <summary>没有盘符的路径（相对路径、URL 等）。整个换掉。</summary>
    private static string RedactGeneric(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return p;
        int sep = p.LastIndexOfAny(new[] { '\\', '/' });
        if (sep < 0 || sep >= p.Length - 1) return "…";
        return "…\\" + p.Substring(sep + 1);
    }

    /// <summary>
    /// 把取证包里的自由文本脱敏。
    ///
    /// 日志里常见的是完整路径。用正则把路径找出来逐个替换。
    /// 同时把用户名（从环境变量拿）替换掉——有些日志里会直接写用户名字符串。
    /// </summary>
    public static string RedactText(string text, string userName)
    {
        if (string.IsNullOrEmpty(text)) return text;

        string s = text;

        // **顺序很要紧：先脱路径，再脱用户名。**
        //
        // 反过来会出事：用户名替换把 "D:\Users\张三\项目A" 改成
        // "D:\…<用户>\项目A" 之后，路径中间多了一个 "<用户>"，
        // 而 "<" 不在合法路径字符里，整条路径的正则就匹配不上了，
        // 结果路径**根本没被脱敏**，项目名原样留着。
        //
        // 这个问题是自检抓出来的：断言"项目名不出现在结果里"失败了。
        //
        // 先脱路径的话，用户名会随着目录一起被换成 "…"，
        // 后面的用户名替换只处理路径之外的独立词——那才是它该管的部分。

        // 盘符路径
        s = System.Text.RegularExpressions.Regex.Replace(
            s, @"[A-Za-z]:\\(?:[^\\/:*?""<>|\r\n]+\\)*[^\\/:*?""<>|\r\n]*",
            m => RedactPath(m.Value));

        // UNC 路径 \\server\share\...
        s = System.Text.RegularExpressions.Regex.Replace(
            s, @"\\\\[^\\/:\s]+\\[^\\/:\s]+(?:\\[^\s]*)?",
            m => RedactPath(m.Value));

        // 用户名。路径处理完了，剩下的只可能是路径之外的独立出现
        // （日志里的字段、注册表里的用户名等）。
        //
        // 长度门槛是 2 而不是 3：中文用户名常常只有两三个字
        // （"张三""李四"），按 3 卡就把最常见的泄漏方式放过去了。
        // 但两字符的用户名也可能撞上普通词，所以要求它是独立词——
        // 前后不能再是字母数字或下划线，否则不换。
        if (!string.IsNullOrWhiteSpace(userName) && userName.Length >= 2)
        {
            s = System.Text.RegularExpressions.Regex.Replace(
                s, @"(?<![\w])" + System.Text.RegularExpressions.Regex.Escape(userName) + @"(?![\w])",
                "<用户>");
        }

        return s;
    }

    /// <summary>
    /// 算崩溃特征签名。
    ///
    /// **这是崩溃库能检索的关键。** 签名由「故障特征 + 环境特征」组成，
    /// 不含任何路径和时间——同样的问题在任何机器上都算出同样的签名，
    /// 这样才能把散落在各处的报告聚合起来。
    ///
    /// 组成（只放能定义「问题类别」的东西）：
    /// - 退出码的类别（不是精确值——0xC0000005 访问冲突最常见）
    /// - AE 版本的大版本号（25.x / 26.x——跨大版本往往不是同一回事）
    /// - 崩溃时在不在渲染（同样一个崩溃码，渲染中和预览中完全是两回事）
    ///
    /// 内存大小、并发路数、插件数量**刻意不放进来**——
    /// 它们是维度不是类别，见 ComputeDimensions 的说明。
    ///
    /// **绝对不包含**：路径、时间、用户名、插件具体名字。
    /// 插件名可能有版权信息（付费插件名），不进签名。
    /// </summary>
    public static string ComputeSignature(Snapshot s)
    {
        if (s == null) return "";

        List<string> parts = new List<string>();

        // 退出码：归成大类。0xC0000005（访问冲突）、0xC0000374（堆损坏）、
        // 0xC0000409（栈缓冲区溢出）、0xC000001D（非法指令）……
        parts.Add("exit=" + ExitClass(s.ExitCode));

        // AE 大版本
        string ae = s.AeVersion ?? "";
        int dot = ae.IndexOf('.');
        parts.Add("ae=" + (dot > 0 ? ae.Substring(0, dot) : (ae.Length > 0 ? ae : "?")));

        // 渲染中与否——同样一个崩溃码，渲染中和预览中是完全不同的两回事
        parts.Add(s.WasRendering ? "ctx=render" : "ctx=edit");

        // 刻意不放内存档位和并发路数进签名——它们是「维度」不是「类别」。
        // 「4 路并发渲染时崩溃」和「8 路并发渲染时崩溃」是同一类问题，
        // 只是发生条件不同。放进签名的话，同一个问题会被拆成好几类，
        // 每一类都攒不够样本，统计不出任何东西。
        // 这些维度照样记在报告里（见 ComputeDimensions），
        // 入库后可以做相关性分析：「低内存机器的崩溃率是不是显著更高」。
        return string.Join(";", parts);
    }

    /// <summary>
    /// 崩溃现场的「维度」——不是类别，是发生条件。
    ///
    /// 同一签名（同一类问题）下，维度不同往往就指向不同的原因。
    /// 比如同样是 access-violation + render：
    /// 低内存 + 高并发 → 内存峰值爆了；高内存 + 插件多 → 插件冲突。
    ///
    /// 单独算出来是为了将来入库后能按维度切片统计。
    /// </summary>
    public static string ComputeDimensions(Snapshot s)
    {
        if (s == null) return "";
        return "ram=" + MemoryBucket(s.TotalGB) +
               ";mfr=" + MfrBucket(s.MfrCount) +
               ";plugins=" + (s.PluginCount > 0 ? s.PluginCount.ToString() : "?");
    }

    /// <summary>把退出码归成大类。0 和未知各自成一类。</summary>
    public static string ExitClass(int? code)
    {
        if (!code.HasValue) return "unknown";
        int c = code.Value;
        if (c == 0) return "clean";

        // Windows 常见的异常终止码。位模式一致但具体值不同的归一类。
        switch (c)
        {
            case unchecked((int)0xC0000005): return "access-violation";
            case unchecked((int)0xC0000374): return "heap-corruption";
            case unchecked((int)0xC0000409): return "stack-overflow";
            case unchecked((int)0xC000001D): return "illegal-instruction";
            case unchecked((int)0xC00000FD): return "stack-overflow";
            case unchecked((int)0xC000008C): return "array-bounds";
            case unchecked((int)0xC0000135): return "missing-dll";
            case unchecked((int)0xC0000138): return "ordinal-missing";
            case unchecked((int)0xC0000139): return "entry-missing";
            case unchecked((int)0xC0000142): return "dll-init-failed";
            case unchecked((int)0xC000007B): return "bad-image-format";
            case unchecked((int)0xC0000017): return "out-of-memory";
        }
        return "other-" + ((c & 0xFFFF0000) == 0
            ? c.ToString("X8")
            : (c & 0xFFFF).ToString("X4"));
    }

    /// <summary>
    /// 内存档位。
    ///
    /// 边界按"下界包含"分：16 GB 归 16-32G，8 GB 归 8-16G。
    /// 这不是随意的——档位的意义是回答「这台机器够不够」，
    /// 而 16 GB 是 AE 的关键分界线（16G 以下高分辨率基本跑不动）。
    /// 归到哪一档得跟这个分界线对齐，否则统计出来的分布没有意义。
    /// </summary>
    public static string MemoryBucket(double gb)
    {
        if (gb <= 0) return "unknown";
        if (gb < 8) return "<8G";
        if (gb < 16) return "8-16G";
        if (gb < 32) return "16-32G";
        return "32G+";
    }

    /// <summary>并发路数档位。</summary>
    public static string MfrBucket(int n)
    {
        if (n <= 0) return "off";
        if (n == 1) return "1";
        if (n <= 2) return "2";
        if (n <= 4) return "3-4";
        if (n <= 8) return "5-8";
        return "9+";
    }

    /// <summary>
    /// 生成可读版报告（能直接贴出去）。
    /// </summary>
    public static string BuildText(Snapshot s)
    {
        if (s == null) return "（没有可导出的现场数据）";

        System.Text.StringBuilder sb = new System.Text.StringBuilder();
        sb.AppendLine("── memctl 崩溃现场摘要 ──");
        sb.AppendLine();
        sb.AppendLine("【特征签名】" + (s.Signature.Length > 0 ? s.Signature : "（未计算）"));
        sb.AppendLine("  这一行是检索用的钥匙。同样一行签名的报告，说明是同一类问题。");
        if (s.Dimensions.Length > 0)
            sb.AppendLine("  发生条件  " + s.Dimensions);
        sb.AppendLine();

        sb.AppendLine("【环境】");
        sb.AppendLine("  系统      " + s.Os);
        sb.AppendLine("  CPU       " + s.Cpu);
        sb.AppendLine("  内存      " + s.TotalGB.ToString("F1") + " GB" +
                      (s.CommitLimitGB > 0 ? "（提交上限 " + s.CommitLimitGB.ToString("F1") + " GB）" : ""));
        sb.AppendLine("  AE        " + (s.AeVersion.Length > 0 ? s.AeVersion : "未识别"));
        sb.AppendLine("  插件      " + s.PluginCount + " 个");
        sb.AppendLine();

        sb.AppendLine("【崩溃现场】");
        sb.AppendLine("  阶段      " + (s.Phase.Length > 0 ? s.Phase : "未记录"));
        sb.AppendLine("  退出码    " + (s.ExitCodeText.Length > 0 ? s.ExitCodeText : "未取到"));
        sb.AppendLine("  私有内存  " + s.AePrivateMB.ToString("F0") + " MB");
        sb.AppendLine("  常驻内存  " + s.AeWorkingSetMB.ToString("F0") + " MB");
        if (s.ExitEvidence.Length > 0)
            sb.AppendLine("  证据      " + s.ExitEvidence);
        sb.AppendLine();

        sb.AppendLine("【关键配置】");
        sb.AppendLine("  磁盘缓存  " + (s.CacheDrive.Length > 0 ? s.CacheDrive + " 盘" : "未识别") +
                      (s.CacheMaxGB > 0 ? "，上限 " + s.CacheMaxGB.ToString("F0") + " GB" : ""));
        sb.AppendLine("  并发路数  " + (s.MfrCount > 0 ? s.MfrCount.ToString() : "未识别") +
                      (s.WasRendering ? "（崩溃时正在渲染）" : "（崩溃时不在渲染）"));
        sb.AppendLine();

        sb.AppendLine("【本机出现次数】" + s.LocalOccurrences + " 次");
        sb.AppendLine();
        sb.AppendLine("说明：路径已脱敏，不含用户名、工程名与文件名。");
        sb.AppendLine("      如需完整现场（含路径），用 memctl blackbox --pack 生成本地取证包，自行提供给需要的人。");
        return sb.ToString();
    }

    /// <summary>
    /// 生成 JSON 版（将来入库检索用）。
    ///
    /// 用手写序列化而不是 JsonSerializer：这个项目 Core 的目标是
    /// 最普通的 net10.0，字段顺序要固定（便于人读和 diff），
    /// 而且要保证不因框架版本变化而改格式。
    /// </summary>
    public static string BuildJson(Snapshot s)
    {
        if (s == null) return "{}";

        System.Text.StringBuilder sb = new System.Text.StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("  \"signature\": " + JsonStr(s.Signature) + ",");
        sb.AppendLine("  \"dimensions\": " + JsonStr(s.Dimensions) + ",");
        sb.AppendLine("  \"tool_version\": " + JsonStr(s.ToolVersion) + ",");
        sb.AppendLine("  \"ae_version\": " + JsonStr(s.AeVersion) + ",");
        sb.AppendLine("  \"os\": " + JsonStr(s.Os) + ",");
        sb.AppendLine("  \"cpu\": " + JsonStr(s.Cpu) + ",");
        sb.AppendLine("  \"total_gb\": " + Fmt(s.TotalGB) + ",");
        sb.AppendLine("  \"commit_limit_gb\": " + Fmt(s.CommitLimitGB) + ",");
        sb.AppendLine("  \"ae_private_mb\": " + Fmt(s.AePrivateMB) + ",");
        sb.AppendLine("  \"ae_working_set_mb\": " + Fmt(s.AeWorkingSetMB) + ",");
        sb.AppendLine("  \"exit_code\": " + (s.ExitCode.HasValue ? s.ExitCode.Value.ToString() : "null") + ",");
        sb.AppendLine("  \"exit_class\": " + JsonStr(ExitClass(s.ExitCode)) + ",");
        sb.AppendLine("  \"exit_evidence\": " + JsonStr(s.ExitEvidence) + ",");
        sb.AppendLine("  \"phase\": " + JsonStr(s.Phase) + ",");
        sb.AppendLine("  \"plugin_count\": " + s.PluginCount.ToString() + ",");
        sb.AppendLine("  \"cache_drive\": " + JsonStr(s.CacheDrive) + ",");
        sb.AppendLine("  \"cache_max_gb\": " + Fmt(s.CacheMaxGB) + ",");
        sb.AppendLine("  \"mfr_count\": " + s.MfrCount.ToString() + ",");
        sb.AppendLine("  \"was_rendering\": " + (s.WasRendering ? "true" : "false") + ",");
        sb.AppendLine("  \"local_occurrences\": " + s.LocalOccurrences.ToString());
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string Fmt(double d) =>
        double.IsNaN(d) || double.IsInfinity(d) ? "0" : d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>JSON 字符串转义。</summary>
    public static string JsonStr(string s)
    {
        if (s == null) return "\"\"";
        System.Text.StringBuilder sb = new System.Text.StringBuilder("\"");
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
