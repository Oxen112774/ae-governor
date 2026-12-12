using memctl.Probe;

namespace memctl.Core;

/// <summary>工程规格。分辨率、位深、帧率、图层数是唯一能问到用户的四个参数。</summary>
public sealed class BudgetRequest
{
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    /// <summary>8 / 16 / 32 位每通道。这是最容易被无意中放大内存的开关。</summary>
    public int Depth { get; set; } = 8;
    public double Fps { get; set; } = 30;
    public int Layers { get; set; } = 40;
}

public sealed class BudgetReport
{
    public double TotalGB;
    public double ReserveGB;
    public double AvailableGB;
    public double FrameMB;
    public double CacheRatio;
    public double CacheSeconds;
    public double CacheFrames;
    public int PreviewDivisor;
    public int MaxFrames;
    public string Verdict = "";
    public readonly List<string> Notes = new();
    public readonly List<string> Actions = new();
}

/// <summary>
/// 内存预算评估。
///
/// 只做一种计算是"确定"的：单帧 RGBA 体积 = 宽 × 高 × 每像素字节数。
/// 其余全部是**量级估算**，系数在注释里写清楚了，不要当成精确值宣传。
/// </summary>
public static class Budget
{
    /// <summary>8bpc = 4 字节/像素（RGBA 各 1 字节），16bpc 翻倍，32bpc 再翻倍。</summary>
    public static double BytesPerPixel(int depth) => 4.0 * (depth / 8.0);

    public static BudgetReport Evaluate(Config cfg, Snapshot s, BudgetRequest req)
    {
        double total = s != null && s.TotalGB > 0 ? s.TotalGB : 16;
        return Evaluate(cfg, total, req);
    }

    /// <summary>
    /// 按已知的总内存评估。抽成单独入口是为了让面板与自检能喂同一组输入：
    /// 页面拿到的初值和命令行的数字必须出自同一段代码，否则两边会各说一套。
    /// </summary>
    public static BudgetReport Evaluate(Config cfg, double totalGB, BudgetRequest req)
    {
        BudgetReport r = new BudgetReport();

        r.TotalGB = totalGB > 0 ? totalGB : 16;
        // 系统地板：Windows 自己 + 输入法 + 显卡驱动常驻。经验值，占总量 18% 且不低于配置下限。
        r.ReserveGB = Math.Max(cfg.ReserveFloorGB, r.TotalGB * 0.18);
        // 上限取 70%：即使内存全空，也不该指望 AE 能吃掉九成
        r.AvailableGB = Math.Max(2.0, Math.Min(r.TotalGB - r.ReserveGB, r.TotalGB * 0.70));

        r.FrameMB = req.Width * (double)req.Height * BytesPerPixel(req.Depth) / 1048576.0;

        // 图层越多，留给"已渲染帧"的比例越小，因为图层缓冲和插件私有堆要先占掉一块。
        // 78% 起步，每层扣 0.4%，下限 30%。这是经验系数，不是实测。
        r.CacheRatio = Math.Clamp(0.78 - req.Layers * 0.004, 0.30, 0.78);

        r.CacheFrames = r.AvailableGB * 1024 * r.CacheRatio / r.FrameMB;
        r.CacheSeconds = req.Fps > 0 ? r.CacheFrames / req.Fps : 0;

        long px = (long)req.Width * req.Height;
        if (px >= 3840L * 2160L * 9 / 10) r.PreviewDivisor = r.AvailableGB < 12 ? 4 : 2;
        else if (px >= 1920L * 1080L * 9 / 10) r.PreviewDivisor = r.AvailableGB < 8 ? 2 : 1;
        else if (px >= 1280L * 720L * 9 / 10) r.PreviewDivisor = r.AvailableGB < 6 ? 2 : 1;
        else r.PreviewDivisor = 1;

        int t = Environment.ProcessorCount;
        int frames = Math.Max(2, t / 4);
        if (r.AvailableGB < 8) frames = Math.Min(frames, 4);
        if (r.AvailableGB < 6) frames = Math.Min(frames, 3);
        r.MaxFrames = Math.Min(frames, Math.Max(2, cfg.MaxConcurrentFrames));

        r.Verdict = r.CacheSeconds < 8 ? "严重超预算"
            : r.CacheSeconds < 25 ? "吃紧"
            : r.CacheSeconds < 90 ? "可用"
            : "宽裕";

        // 预算越紧，并发路数越要往下压——超预算的工程再开 6 路等于必然爆内存
        if (r.Verdict == "严重超预算") r.MaxFrames = Math.Min(r.MaxFrames, 2);
        else if (r.Verdict == "吃紧") r.MaxFrames = Math.Min(r.MaxFrames, 3);

        r.Notes.Add($"单帧 {req.Width}×{req.Height} @ {req.Depth}bpc = {r.FrameMB:F1} MB（这个是算出来的，不是估的）");
        if (req.Depth >= 16)
            r.Notes.Add($"{req.Depth}bpc 每像素是 8bpc 的 {req.Depth / 8.0:F0} 倍。燃剪绝大多数镜头用 8bpc 就够");
        r.Notes.Add($"可用内存 {r.AvailableGB:F1} GB，按 {req.Layers} 层估算可缓存约 {r.CacheFrames:F0} 帧 / {r.CacheSeconds:F0} 秒预览");

        if (req.Depth > 8)
            r.Actions.Add("把工程位深改回 8bpc，除非确实需要 HDR 或多次校色叠加");
        if (r.PreviewDivisor > 1)
            r.Actions.Add($"预览改成 1/{(r.PreviewDivisor == 3 ? "3" : r.PreviewDivisor.ToString())} 分辨率，只有最终输出才用完整分辨率");
        if (req.Layers >= 40)
            r.Actions.Add("把同类的层打包成预合成，先单独渲染成素材再回贴——这是低内存机器最有效的结构性手段");
        if (r.CacheSeconds < 25)
            r.Actions.Add("重图层（粒子、3D、模糊、发光）先预渲染成中间素材，避免每帧重算");
        r.Actions.Add($"并发帧渲染锁到 {r.MaxFrames} 路，别用自动");
        r.Actions.Add("素材优先转成中间格式（ProRes / DNxHR）：H.264 解码更吃 CPU 和内存");

        return r;
    }
}
