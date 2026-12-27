using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// AE 全过程的五个阶段。
///
/// 为什么不把"导入 / 编辑 / 导出"都单列：从进程外部能观测到的证据不足以稳定区分它们。
/// 导入和编辑的签名几乎一样（CPU 低、私有提交缓慢上升），导出和渲染也一样（多进程、CPU 高）。
/// 与其编一个看起来精细、实际经常误判的状态机，不如把确实可分得开的五段做好。
/// </summary>
public enum Phase
{
    /// <summary>AE 没在运行。</summary>
    Idle,
    /// <summary>刚启动，正在加载插件与初始化。内存曲线最陡的一段。</summary>
    Launching,
    /// <summary>编辑/导入等常规工作：CPU 不高，私有提交缓慢爬升。</summary>
    Steady,
    /// <summary>正在做 RAM 预览或编辑缓存：AE 主动吃内存，这是它该做的事。</summary>
    Caching,
    /// <summary>渲染队列 / 多帧渲染 / 导出：多进程并发，内存占用按并发路数放大。</summary>
    Rendering
}

/// <summary>阶段判定阈值。全部可从配置文件覆盖，便于不同机器调参。</summary>
public sealed class PhaseThresholds
{
    /// <summary>启动后多少秒内算"正在启动"。</summary>
    public double LaunchWindowSeconds { get; set; } = 20;

    /// <summary>AE 占用整机 CPU 到该百分比即视为渲染（24 线程机器上 55% 约等于 13 核满载）。</summary>
    public double RenderCpuPercent { get; set; } = 55;

    /// <summary>AE 在前台且 CPU 超过该值，视为正在做预览缓存。</summary>
    public double CacheCpuPercent { get; set; } = 20;

    /// <summary>私有提交上升斜率超过该值（MB/秒），即便 CPU 不高也判定为渲染。</summary>
    public double RenderSlopeMBps { get; set; } = 40;
}

/// <summary>
/// 阶段状态机。判定只依赖可观测信号，规则是纯函数式的，可以直接单测。
/// </summary>
public sealed class PhaseMachine
{
    private readonly PhaseThresholds _t;
    private DateTime _enteredAt = DateTime.UtcNow;

    public PhaseMachine(PhaseThresholds thresholds)
    {
        _t = thresholds ?? new PhaseThresholds();
    }

    public Phase Current { get; private set; } = Phase.Idle;

    public TimeSpan InPhaseFor => DateTime.UtcNow - _enteredAt;

    /// <summary>由信号推导目标阶段，不改变内部状态。便于单测。</summary>
    public Phase Classify(AeSignals ae)
    {
        if (ae == null || !ae.Exists) return Phase.Idle;
        if (ae.UptimeSeconds < _t.LaunchWindowSeconds) return Phase.Launching;

        // 多进程是并发帧渲染最硬的证据：MFR 一开，AE 会派生出渲染子进程
        if (ae.ProcessCount >= 2) return Phase.Rendering;
        if (ae.CpuPercent >= _t.RenderCpuPercent) return Phase.Rendering;
        if (ae.PrivateSlopeMBps >= _t.RenderSlopeMBps) return Phase.Rendering;

        // 预览缓存要求"在前台"：AE 在后台时吃掉的那点 CPU 更可能是脚本、
        // 后台渲染或同步 IO，不是在攒帧缓存。把它算成 Caching 会让策略表
        // 按"AE 正在攒缓存"来处理，而实际上它并没有可被回收的缓存。
        //
        // 以前这里连着写了两句，第二句把第一句完全覆盖，Foreground 条件等于没写。
        // 判定条件与 PhaseThresholds.CacheCpuPercent 的注释保持一致。
        if (ae.Foreground && ae.CpuPercent >= _t.CacheCpuPercent) return Phase.Caching;

        return Phase.Steady;
    }

    /// <summary>推进一帧，返回阶段是否发生变化。</summary>
    public bool Update(AeSignals ae, out Phase previous)
    {
        previous = Current;
        Phase next = Classify(ae);
        if (next == Current) return false;
        Current = next;
        _enteredAt = DateTime.UtcNow;
        return true;
    }

    public void Reset()
    {
        Current = Phase.Idle;
        _enteredAt = DateTime.UtcNow;
    }
}

/// <summary>
/// 阶段的中文名与颜色键。命令行和面板共用这一份，
/// 否则同一个阶段在两个地方会有两种叫法，用户没法把面板和终端对上。
/// </summary>
public static class PhaseNames
{
    public static string Text(Phase p) => p switch
    {
        Phase.Idle => "空闲（AE 未运行）",
        Phase.Launching => "启动 · 加载插件",
        Phase.Steady => "编辑 · 常规工作",
        Phase.Caching => "预览 · 正在吃内存缓存",
        Phase.Rendering => "渲染 / 导出 · 峰值段",
        _ => "未知"
    };

    /// <summary>页面 CSS 用的键（中文不适合当类名）。</summary>
    public static string Key(Phase p) => p switch
    {
        Phase.Idle => "idle",
        Phase.Launching => "launching",
        Phase.Steady => "steady",
        Phase.Caching => "caching",
        Phase.Rendering => "rendering",
        _ => "idle"
    };
}
