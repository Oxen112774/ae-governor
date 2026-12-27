namespace memctl.Core;

/// <summary>
/// 气泡该不该弹、弹哪一条。
///
/// **这是整个气泡功能里最容易做坏的地方。**
/// 提醒做多了会变成骚扰：用户正在剪片子，屏幕上每半分钟蹦出来一个气泡，
/// 他会把这个软件当成病毒，然后关掉通知。
///
/// 所以规则很严：
///
/// 1. **一次只弹一条**。同时弹多个等于什么都没说。
/// 2. **同一条建议有冷却**。问题是"现在正在发生"的，不是"刚刚发生过"的，
///    同一个问题反复弹只会让人烦，不会让人更警觉。
/// 3. **要用户能拒绝**。用户点了"以后别提醒"，那就真的别再提醒——
///    这条必须真的生效，否则用户会觉得这个软件不听话。
/// 4. **条件必须够硬**。宁可漏报也不要误报：一条假警报会让用户
///    对后面所有真警报都失去信任。
///
/// 这些都是纯函数，不碰窗口、不碰系统，所以自检能直接断言。
/// </summary>
public static class BubblePolicy
{
    /// <summary>
    /// 冷却时间（分钟）。同一条建议在这个窗口内不重复弹。
    ///
    /// 取 30 分钟是权衡出来的：短于 10 分钟用户会觉得"怎么老弹"，
    /// 长于 60 分钟则可能在用户已经处理完之后还在弹。
    /// </summary>
    public const double CooldownMinutes = 30;

    /// <summary>
    /// 内存压力建议的触发门槛。
    ///
    /// **AE 私有内存的增长速率**（MB/秒）：AE 读 4K 素材时，
    /// 每一帧的原始像素都要进内存，斜率会明显高于普通编辑。
    /// 30 MB/s 是个保守值——普通剪辑操作到不了这个数。
    ///
    /// **提交内存占比**：光有斜率不够，还得看整体水位。
    /// AE 快速吃内存但提交量还很宽裕，那是好事（说明它吃得下），
    /// 不该打扰用户。
    ///
    /// **同时满足两个条件才提示**，这是"宁可漏报不要误报"的体现。
    /// </summary>
    public const double MinSlopeMBps = 30;
    public const double MinCommitPct = 70;

    /// <summary>
    /// 判断当前状态该不该弹气泡。
    ///
    /// 返回要弹的建议（null 表示不弹）。
    /// </summary>
    /// <param name="aeSlopeMBps">AE 私有内存增长速率。负数或 0 表示没在快速吃。</param>
    /// <param name="commitPct">提交内存占用百分比。</param>
    /// <param name="mfrCurrent">当前并发路数。0 表示读不到。</param>
    /// <param name="mfrSuggested">建议的并发路数。</param>
    /// <param name="interferenceWarn">干扰项里有没有"确实在抢资源"的。</param>
    public static Actions.Suggestion Decide(
        Config cfg, AEPrefs prefs,
        double aeSlopeMBps, double commitPct,
        int mfrCurrent, int mfrSuggested,
        bool interferenceWarn, DateTime utcNow, BubbleTracker tracker)
    {
        if (tracker == null) return null;

        // 内存压力优先——它最紧急，而且往往是最难自己发现的
        //（用户只会觉得"卡"，不会想到是素材太大）。
        if (aeSlopeMBps >= MinSlopeMBps && commitPct >= MinCommitPct)
        {
            Actions.Suggestion s = Actions.MemoryPressure(
                cfg, prefs, aeSlopeMBps, commitPct, mfrCurrent, mfrSuggested);

            if (tracker.ShouldShow(s.Key, utcNow, CooldownMinutes))
                return s;

            // 用户明确拒绝过这一条：那就别再提它了，
            // 但可以退回去看看别的建议——拒绝一条不等于拒绝全部。
            if (!tracker.IsRejected(s.Key))
            {
                // 只是冷却中：用户正在处理这个问题，不该被别的事打断。
                return null;
            }
        }

        // 干扰项：持续存在才提示，而且冷却更久——
        // 这类问题不紧急，用户什么时候想处理都行。
        if (interferenceWarn)
        {
            // 构造干扰项建议时要读系统状态，那些调用可能抛异常
            // （读不到磁盘介质、注册表被锁、平台不支持）。
            // 一条建议构造不出来不该让整个判断崩掉——
            // 崩掉意味着连内存压力那条建议也一起没了。
            Actions.Suggestion s;
            try
            {
                s = Actions.Interference(
                    cfg,
                    Interference.CheckGameDvr(),
                    Interference.CheckPowerPlan(),
                    Interference.CheckSysMain('C'));
            }
            catch { return null; }

            if (tracker.ShouldShow(s.Key, utcNow, CooldownMinutes * 4))
                return s;
        }

        return null;
    }
}

/// <summary>
/// 气球的冷却与拒绝记账。
///
/// 两个状态分开记：
/// - **冷却**：这条建议刚弹过，短时间内不重复。
/// - **拒绝**：用户说了"以后别提醒"，永久不再弹这条。
///
/// 分开的理由：拒绝是用户的明确意志，不能因为冷却过期就又弹出来。
/// 那等于不尊重用户的决定。
/// </summary>
public sealed class BubbleTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _lastShown = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _rejected = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 该不该弹这条建议。
    ///
    /// 顺序很重要：先看拒绝，再看冷却。
    /// 用户拒绝过的，冷却到期也不弹。
    /// </summary>
    public bool ShouldShow(string key, DateTime utcNow, double cooldownMinutes)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        lock (_gate)
        {
            if (_rejected.Contains(key)) return false;

            if (_lastShown.TryGetValue(key, out DateTime last) &&
                (utcNow - last).TotalMinutes < Math.Max(0, cooldownMinutes))
                return false;

            _lastShown[key] = utcNow;
            return true;
        }
    }

    /// <summary>用户拒绝了这条建议。永久不再弹。</summary>
    public void Reject(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (_gate)
        {
            _rejected.Add(key);
            _lastShown.Remove(key);
        }
    }

    /// <summary>用户处理完了（或者只是这次不想被打扰）。下次冷却到期后可以再弹。</summary>
    public void Dismiss(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (_gate)
        {
            // 不动 _rejected——"这次别说了"和"永远别说了"是两回事
            _lastShown.Remove(key);
        }
    }

    /// <summary>这条建议被用户拒绝过吗。给自检和设置界面用。</summary>
    public bool IsRejected(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_gate) { return _rejected.Contains(key); }
    }

    /// <summary>已经拒绝的建议列表。</summary>
    public List<string> RejectedKeys()
    {
        lock (_gate) { return new List<string>(_rejected); }
    }
}
