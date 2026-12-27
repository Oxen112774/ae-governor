namespace memctl.Core;

/// <summary>
/// 性能干预的决策逻辑。
///
/// 为什么单独一个文件、而且放在 Core 而不是窗体里：
/// 「该不该给这个进程限额、限多少」是整个性能优化里唯一有判断力的部分，
/// 剩下的都是调 Win32。这段逻辑必须能被自检直接断言——否则每次改动
/// 都要真机跑一遍才知道有没有改坏。
///
/// 这里全部是纯函数：不读系统状态、不调 Win32、不写文件。
/// 输入由调用方（Governor / Executor）准备好。
/// </summary>
public static class PerfPolicy
{
    /// <summary>一次限额决策的结论。</summary>
    public sealed class Decision
    {
        /// <summary>该不该动手。</summary>
        public bool Apply;
        /// <summary>为什么。人话，要能直接显示给用户看。</summary>
        public string Reason = "";
        /// <summary>工作集上限（字节）。Apply 为 false 时无意义。</summary>
        public long CapBytes;
        /// <summary>上限对应多少 MB，显示用。</summary>
        public double CapMB => CapBytes / 1048576.0;

        public static Decision Skip(string why) => new Decision { Apply = false, Reason = why };
    }

    /// <summary>决策所需的输入。</summary>
    /// <param name="IsEditor">是不是剪辑软件（AE 等）。这类进程一律不限额。</param>
    /// <param name="IsProtected">在受保护名单里（系统进程等）。</param>
    /// <param name="IsForeground">是不是当前前台窗口的拥有者。</param>
    /// <param name="WorkingSetMB">当前工作集大小。</param>
    /// <param name="IdleSeconds">CPU 已经静止了多久。</param>
    /// <param name="CommittedMB">这个进程已经提交的内存。</param>
    /// <param name="AvailPhysMB">系统当前可用物理内存。</param>
    /// <param name="CapMB">期望的上限。0 表示不限额。</param>
    /// <param name="MinIdleSeconds">要静止多久才动它。</param>
    /// <param name="MinWorkingSetMB">占用低于这个值不值得管。</param>
    public static Decision DecideForLimit(
        bool isEditor, bool isProtected, bool isForeground,
        double workingSetMB, double idleSeconds, double committedMB,
        double availPhysMB, double capMB,
        int minIdleSeconds, int minWorkingSetMB)
    {
        if (capMB <= 0)
            return Decision.Skip("没有设上限，限额功能是关的");

        if (isEditor)
            return Decision.Skip("剪辑软件不限额");

        if (isProtected)
            return Decision.Skip("受保护进程不碰");

        if (isForeground)
            return Decision.Skip("正在前台用着的程序不限额");

        if (workingSetMB < minWorkingSetMB)
            return Decision.Skip($"占用只有 {workingSetMB:F0} MB，不值得管");

        if (idleSeconds < minIdleSeconds)
            return Decision.Skip($"才静止了 {idleSeconds:F0} 秒，再等等");

        // 提交量比工作集更说明问题：一个进程工作集 300 MB 但提交了 2 GB，
        // 说明它有大量被换出到页面文件的数据——那才是真正在压系统的部分。
        if (committedMB > workingSetMB * 1.5 && committedMB > 1024)
            return Decision.Skip($"提交量 {committedMB:F0} MB 远超工作集，说明它在用页面文件，限额帮不上忙");

        // 物理内存不紧张的时候限额没有意义：内核自己不会去裁，
        // 我们硬加一个上限只是提前制造未来的缺页。
        if (availPhysMB > 1024)
            return Decision.Skip($"物理内存还剩 {availPhysMB:F0} MB，不缺空间");

        long capBytes = (long)(capMB * 1048576.0);

        // 上限不能高于它当前的工作集——那等于没限。
        // 也不能低于 64 MB：限太狠会让进程陷入反复缺页的抖动，
        // 那比不限还慢。
        long currentBytes = (long)(workingSetMB * 1048576.0);
        if (capBytes >= currentBytes)
            return Decision.Skip($"上限 {capMB:F0} MB 已经大于它当前的 {workingSetMB:F0} MB，等于没限");

        const long floorMB = 64;
        if (capBytes < floorMB * 1048576L)
            capBytes = floorMB * 1048576L;

        return new Decision
        {
            Apply = true,
            CapBytes = capBytes,
            Reason = $"占用 {workingSetMB:F0} MB、静止 {idleSeconds:F0} 秒，限到 {capMB:F0} MB 以内"
        };
    }

    /// <summary>
    /// 该不该给这个进程开 EcoQoS。
    ///
    /// 与限额不同，EcoQoS 对"还在用"的程序也值得开——只要它不是用户
    /// 正在操作的。浏览器在你剪片子的时候一直挂着，没必要给它全速。
    ///
    /// 但有两个前提：
    /// 一是必须不是剪辑软件（AE 自己的子进程不能降频）；
    /// 二是必须不是当前前台——用户正在打字的那个窗口，降频会直接感觉到卡。
    /// </summary>
    public static Decision DecideForEcoQos(
        bool isEditor, bool isProtected, bool isForeground,
        double workingSetMB, double idleSeconds,
        int minIdleSeconds, int minWorkingSetMB)
    {
        if (isEditor)
            return Decision.Skip("剪辑软件不降频");

        if (isProtected)
            return Decision.Skip("受保护进程不碰");

        if (isForeground)
            return Decision.Skip("正在前台用着的程序不降频");

        if (workingSetMB < minWorkingSetMB)
            return Decision.Skip($"占用只有 {workingSetMB:F0} MB，降频省不下多少");

        if (idleSeconds < minIdleSeconds)
            return Decision.Skip($"才静止了 {idleSeconds:F0} 秒，再等等");

        return new Decision
        {
            Apply = true,
            Reason = $"占用 {workingSetMB:F0} MB 且已静止 {idleSeconds:F0} 秒，切到效率模式让它少占算力"
        };
    }

    /// <summary>
    /// 把当前实测的指标和一组基线对比，判断"有没有变好"。
    ///
    /// 这是性能优化里最容易被跳过、但其实最关键的一步：
    /// 没有对比，所有优化都是自我感觉。
    ///
    /// 判定用的是"相对变化"而不是绝对阈值，因为不同机器的基数差太远：
    /// 16 GB 机器上省 200 MB 是大事，64 GB 机器上就是零头。
    /// </summary>
    public static class Compare
    {
        /// <summary>对比结果。</summary>
        public sealed class Result
        {
            public double Before;
            public double After;
            /// <summary>变化量（After - Before）。负数表示变小。</summary>
            public double Delta => After - Before;
            /// <summary>相对变化百分比。正数表示变大。</summary>
            public double DeltaPct => Before == 0 ? 0 : (After - Before) * 100.0 / Before;
            /// <summary>是否算变好了。变小为改善。</summary>
            public bool Improved => After < Before;
            /// <summary>
            /// 差异是否大到值得说。没有达到这个幅度就叫"看不出差别"。
            /// 由 Diff() 计算，不单独赋值。
            /// </summary>
            public bool Meaningful;

            public string Verdict
            {
                get
                {
                    if (!Meaningful) return "看不出差别";
                    return Improved ? $"改善了 {Math.Abs(DeltaPct):F1}%" : $"反而差了 {Math.Abs(DeltaPct):F1}%";
                }
            }
        }

        /// <summary>
        /// 变化幅度不到 5% 就当"看不出差别"。
        ///
        /// 为什么要有这个门槛：机器负载每时每刻都在波动，两次采样差个
        /// 1~3% 属于正常噪声。把它报告成"提升了 2%"是在给用户看噪声，
        /// 比不给结论更糟——他会以为工具真的有效。
        /// </summary>
        public const double MeaningfulThresholdPct = 5.0;

        public static Result Diff(double before, double after)
        {
            Result r = new Result { Before = before, After = after };
            // 判定"是否有意义"要看相对幅度，但方向永远以 After < Before 为改善
            r.Meaningful = IsMeaningful(before, after);
            return r;
        }

        /// <summary>变化幅度达到多少才算有意义（百分比）。</summary>
        public static bool IsMeaningful(double before, double after)
        {
            if (before == 0) return false;
            double pct = Math.Abs((after - before) * 100.0 / before);
            return pct >= MeaningfulThresholdPct;
        }
    }
}
