namespace memctl.Core;

/// <summary>用户的意图。对外只暴露这两个，不暴露任何阈值。</summary>
public enum Intent
{
    /// <summary>我要流畅地剪：优先响应速度，宁可渲染慢一点。</summary>
    Smooth,
    /// <summary>我要尽快渲完：优先把 CPU 和内存喂给 AE。</summary>
    Render
}

/// <summary>
/// 一个阶段的完整策略。声明式、无副作用，改行为只需要改这张表。
/// </summary>
public sealed record PhasePolicy(
    Phase Phase,
    uint BackgroundMemoryPriority,
    uint EditorMemoryPriority,
    uint EditorCpuPriority,
    bool TrimBackground,
    bool AllowTrimEditor,
    int TrimBudget,
    bool RunPreflight,
    string Rationale);

/// <summary>
/// 阶段 × 意图 的策略表。这是整个项目唯一需要"调参"的地方。
/// </summary>
public static class PolicyTable
{
    private const uint VERY_LOW = Native.MEMORY_PRIORITY_VERY_LOW;
    private const uint LOW = Native.MEMORY_PRIORITY_LOW;
    private const uint NORMAL = Native.MEMORY_PRIORITY_NORMAL;

    private const uint BELOW_NORMAL_CPU = Native.BELOW_NORMAL_PRIORITY_CLASS;
    private const uint ABOVE_NORMAL_CPU = Native.ABOVE_NORMAL_PRIORITY_CLASS;
    private const uint HIGH_CPU = Native.HIGH_PRIORITY_CLASS;

    public static PhasePolicy For(Intent intent, Phase phase) => phase switch
    {
        Phase.Idle => new PhasePolicy(
            phase,
            BackgroundMemoryPriority: LOW,
            EditorMemoryPriority: NORMAL,
            EditorCpuPriority: ABOVE_NORMAL_CPU,
            TrimBackground: true,
            AllowTrimEditor: false,
            TrimBudget: 6,
            RunPreflight: false,
            Rationale: "AE 没开着，后台进程可以自由周转，只做低频整理"),

        Phase.Launching => new PhasePolicy(
            phase,
            BackgroundMemoryPriority: VERY_LOW,
            EditorMemoryPriority: NORMAL,
            EditorCpuPriority: HIGH_CPU,
            TrimBackground: true,
            AllowTrimEditor: false,
            TrimBudget: 10,
            RunPreflight: false,
            Rationale: "插件加载期要的是连续物理页，后台谁也别来抢"),

        Phase.Steady => new PhasePolicy(
            phase,
            BackgroundMemoryPriority: VERY_LOW,
            EditorMemoryPriority: NORMAL,
            EditorCpuPriority: ABOVE_NORMAL_CPU,
            TrimBackground: true,
            AllowTrimEditor: false,
            TrimBudget: intent == Intent.Render ? 8 : 4,
            RunPreflight: false,
            Rationale: "编辑期的风险是提交内存被一点点顶到上限，靠持续小步回收压住"),

        Phase.Caching => new PhasePolicy(
            phase,
            BackgroundMemoryPriority: VERY_LOW,
            EditorMemoryPriority: NORMAL,
            EditorCpuPriority: ABOVE_NORMAL_CPU,
            TrimBackground: true,
            AllowTrimEditor: false,
            TrimBudget: 6,
            RunPreflight: false,
            Rationale: "AE 正在把帧吃进内存做预览，这时候回收它等于把刚算好的缓存扔掉"),

        Phase.Rendering => new PhasePolicy(
            phase,
            BackgroundMemoryPriority: VERY_LOW,
            EditorMemoryPriority: NORMAL,
            EditorCpuPriority: intent == Intent.Render ? HIGH_CPU : ABOVE_NORMAL_CPU,
            TrimBackground: true,
            AllowTrimEditor: false,
            TrimBudget: 10,
            RunPreflight: true,
            Rationale: "并发渲染按路数成倍放大占用，只能在开始前限流，开始后救不回来"),

        _ => throw new ArgumentOutOfRangeException(nameof(phase))
    };
}
