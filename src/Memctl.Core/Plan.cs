using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace memctl.Core;

public sealed class PlanComp
{
    public string name { get; set; }
    public int layers { get; set; }
    public int effects { get; set; }
    public int heavy { get; set; }
    public double weight { get; set; }
    public int used { get; set; }
}

public sealed class PlanReport
{
    public string project { get; set; }
    public List<PlanComp> comps { get; set; } = new List<PlanComp>();
}

/// <summary>二进制扫描命中的一类重负载特征。</summary>
public sealed class PlanHit
{
    public string label;
    public int count;
    public string note;
}

/// <summary>
/// 预渲染清单。
///
/// 两条路，精度不同，必须分开说明：
///   1) AE 脚本（推荐）：AE 自己的对象模型读工程，合成/图层/效果都是准确的。
///   2) 二进制扫描：不打开 AE 也能看出工程有多重，但只能给出"特征命中次数"，定位不到具体合成。
/// </summary>
public static class Plan
{
    public const string ScriptName = "memctl-report.jsx";
    public const string ReportName = "plan.json";

    public static string ScriptPath(Config cfg) => Path.Combine(cfg.ToolDir, ScriptName);
    public static string ReportPath(Config cfg) => Path.Combine(cfg.ToolDir, ReportName);

    /// <summary>
    /// 重负载效果的识别表：特征串 → (标签, 权重, 说明)。
    ///
    /// 这里优先用 AE 内部存储的 matchName（如 adbe glo2），而不是显示名。
    /// 早期版本用 "glow" / "blur" 这种短词，在真实预设工程里会把参数名、注释文本一并算进去，
    /// 一份只有 Mir 预设的工程曾因此报出 126 处 "Glow"。短词不可靠，这是实测出来的。
    /// </summary>
    private static readonly (string key, string label, double weight, string why)[] Heavy =
    {
        ("trapcode particular", "Trapcode Particular", 6, "粒子系统，每帧都要重算几十万粒子"),
        ("trapcode form", "Trapcode Form", 6, "粒子体积场，内存随粒子数线性增长"),
        ("trapcode mir", "Trapcode Mir", 5, "三维曲面场，需要逐帧生成顶点"),
        ("plexus", "Plexus", 6, "点线连接，需要保存全部顶点与邻接关系"),
        ("element 3d", "Element 3D", 6, "真正的三维渲染，占用独立的 GPU/CPU 缓冲"),
        ("optical flares", "Optical Flares", 5, "光斑合成，半分辨率逐帧累积"),
        ("cc particle world", "CC Particle World", 5, "内置粒子，渲染成本高但便宜于第三方"),
        ("cc particle systems", "CC Particle Systems II", 4, "二维粒子"),
        ("sapphire", "Sapphire 系列", 3, "Boris 插件族，单实例开销中等但常叠很多层"),
        ("s_glow", "Sapphire Glow", 3, "多遍模糊叠加"),
        ("s_glint", "Sapphire Glint", 3, "高光提取 + 多遍缩放"),
        ("continuum", "Continuum 系列", 3, "Boris 插件族"),
        ("deep glow", "Deep Glow", 2.5, "多级模糊叠加"),
        ("starglow", "Starglow", 2, "多方向光晕"),
        ("adbe fractal noise", "Fractal Noise", 3, "分形噪声，每帧重新生成"),
        ("adbe turbulent displace", "Turbulent Displace", 2.5, "逐像素位移采样"),
        ("adbe displacement map", "Displacement Map", 2.5, "逐像素二次采样"),
        ("adbe camera lens blur", "Camera Lens Blur", 3, "景深模糊，半径大时极慢"),
        ("adbe gaussian blur 2", "Gaussian Blur", 2, "大半径时开销陡增"),
        ("adbe glo2", "Glow", 2, "多遍降采样模糊")
    };

    // ── AE 脚本 ───────────────────────────────────────────────────

    /// <summary>生成在 AE 里运行的脚本。用 AE 自己的对象模型读，结果是准的。</summary>
    public static string BuildScript(Config cfg)
    {
        string outPath = ReportPath(cfg).Replace("\\", "\\\\");

        return """
(function () {
    var OUT = "__OUT__";
    var f = new File(OUT);
    f.encoding = "UTF-8";
    if (!f.open("w")) { alert("无法写入 " + OUT); return; }

    var kws = [
        ["particular", 6], ["form", 5], ["plexus", 6], ["element", 6],
        ["optical flares", 5], ["sapphire", 3], ["continuum", 3], ["bcc", 3],
        ["fractal noise", 3], ["turbulent displace", 2.5], ["displacement", 2.5],
        ["camera lens blur", 3], ["gaussian blur", 2], ["glow", 2],
        ["particle", 5], ["starglow", 2]
    ];

    function score(name, match) {
        var s = ("" + name + " " + match).toLowerCase();
        var best = 0;
        for (var i = 0; i < kws.length; i++) {
            if (s.indexOf(kws[i][0]) >= 0 && kws[i][1] > best) best = kws[i][1];
        }
        return best;
    }

    function esc(v) {
        return ("" + v).replace(/\\/g, "\\\\").replace(/"/g, '\\"');
    }

    var proj = app.project;
    var rows = [];
    for (var i = 1; i <= proj.numItems; i++) {
        var it = proj.item(i);
        if (!(it instanceof CompItem)) continue;

        var effects = 0, heavy = 0, w = 0;
        for (var j = 1; j <= it.numLayers; j++) {
            var ly = it.layer(j);
            if (ly.threeDLayer) { w += 3; heavy++; }
            var parade = ly.property("ADBE Effect Parade");
            if (!parade) continue;
            for (var k = 1; k <= parade.numProperties; k++) {
                var fx = parade.property(k);
                effects++;
                var sc = score(fx.name, fx.matchName);
                if (sc > 0) { heavy++; w += sc; }
            }
        }
        w += effects * 0.6 + it.numLayers * 0.4;

        rows.push('{"name":"' + esc(it.name) + '","layers":' + it.numLayers +
                  ',"effects":' + effects + ',"heavy":' + heavy +
                  ',"weight":' + Math.round(w * 10) / 10 +
                  ',"used":' + it.usedIn.length + '}');
    }

    f.write('{"project":"' + esc(proj.file ? proj.file.fsName : "(未保存)") +
            '","comps":[' + rows.join(",") + ']}');
    f.close();
    alert("memctl：已写入 " + OUT);
})();
""".Replace("__OUT__", outPath);
    }

    // ── 报告读取 ─────────────────────────────────────────────────

    public static PlanReport Read(Config cfg)
    {
        string p = ReportPath(cfg);
        if (!File.Exists(p)) return null;
        try
        {
            return JsonSerializer.Deserialize<PlanReport>(File.ReadAllText(p, Encoding.UTF8));
        }
        catch { return null; }
    }

    /// <summary>
    /// 挑选值得预渲染的合成。
    /// 规则：只有被其它合成引用的（used &gt;= 1）才值得整体预渲染——
    /// 根合成预渲染等于把成片再压一遍，没有意义。
    /// </summary>
    public static List<PlanComp> Rank(PlanReport r, int top)
    {
        if (r?.comps == null) return new List<PlanComp>();
        List<PlanComp> nested = r.comps.FindAll(c => c.used >= 1);
        List<PlanComp> pool = nested.Count > 0 ? nested : r.comps;
        pool.Sort((a, b) => b.weight.CompareTo(a.weight));
        return pool.Count > top ? pool.GetRange(0, top) : pool;
    }

    // ── 二进制扫描 ───────────────────────────────────────────────

    /// <summary>
    /// 不打开 AE 的粗略体检。AE 2014 之后的 .aep 是 gzip 压缩的 RIFX，先解压再找特征串。
    /// 只能给出"命中次数"，因为不解析块结构就无法定位到具体合成——这一点必须如实说明。
    /// </summary>
    public static (List<PlanHit> hits, bool compressed, long bytes) Scan(string path, long maxBytes = 512L * 1024 * 1024)
    {
        List<PlanHit> hits = new List<PlanHit>();
        bool compressed = false;
        long size = 0;

        byte[] buf;
        try
        {
            using FileStream fs = File.OpenRead(path);
            if (fs.Length > maxBytes)
                throw new InvalidDataException($"文件 {fs.Length} 字节，超过扫描上限 {maxBytes} 字节；未执行扫描。");

            if (fs.Length > 2)
            {
                int b0 = fs.ReadByte();
                int b1 = fs.ReadByte();
                fs.Position = 0;
                compressed = b0 == 0x1F && b1 == 0x8B;
            }

            if (compressed)
            {
                // 只限制压缩后的大小不够：几十 KB 的 gzip 能解出几个 GB。
                using GZipStream gz = new GZipStream(fs, CompressionMode.Decompress);
                buf = ReadBounded(gz, maxBytes, "AEP 解压后");
            }
            else
            {
                buf = ReadBounded(fs, maxBytes, "AEP 文件");
            }
            size = buf.Length;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch
        {
            return (hits, compressed, 0);
        }

        foreach (var h in Heavy)
        {
            int n = CountAscii(buf, h.key) + CountUtf16(buf, h.key);
            if (n > 0)
                hits.Add(new PlanHit { label = h.label, count = n, note = h.why });
        }

        hits.Sort((a, b) => b.count.CompareTo(a.count));
        return (hits, compressed, size);
    }

    /// <summary>边读边计数，超过上限立刻停止并抛错——不把内存交给一个未知大小的输入。</summary>
    private static byte[] ReadBounded(Stream input, long maxBytes, string label)
    {
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));

        using MemoryStream ms = new MemoryStream();
        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"{label}超过扫描上限 {maxBytes} 字节；已停止读取，未执行特征扫描。");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static int CountAscii(byte[] data, string needle) =>
        CountBytes(data, Encoding.ASCII.GetBytes(needle.ToLowerInvariant()), false);

    private static int CountUtf16(byte[] data, string needle) =>
        CountBytes(data, Encoding.Unicode.GetBytes(needle.ToLowerInvariant()), true);

    /// <summary>大小写不敏感的字节计数。UTF-16 场景下按字符边界对齐扫描。</summary>
    private static int CountBytes(byte[] data, byte[] pattern, bool utf16)
    {
        if (pattern.Length == 0 || data.Length < pattern.Length) return 0;
        int hits = 0;
        int step = utf16 ? 2 : 1;
        for (int i = 0; i + pattern.Length <= data.Length; i += step)
        {
            bool ok = true;
            for (int j = 0; j < pattern.Length; j++)
            {
                byte b = data[i + j];
                byte want = pattern[j];
                if (b == want) continue;
                // ASCII 只在小写目标上折叠；UTF-16 的低字节位于偶数位
                bool lowByte = !utf16 || (j % 2) == 0;
                if (lowByte && b >= 65 && b <= 90) b = (byte)(b + 32);
                if (b != want) { ok = false; break; }
            }
            if (ok) hits++;
        }
        return hits;
    }
}
