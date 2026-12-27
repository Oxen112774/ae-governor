using memctl.Probe;

namespace memctl.Core;

public sealed class Outcome
{
    public Sample Sample;
    public Phase Phase;
    public bool PhaseChanged;
    public PhasePolicy Policy;
    public ActionResult Result = new ActionResult();
    public readonly List<ActionRecord> Notices = new();

    /// <summary>四个资源轴的本轮读数。</summary>
    public List<PressureReading> Readings = new();
    /// <summary>本轮该提示的保护建议（经过边沿触发与冷却）。</summary>
    public List<ProtectAdvice> Advice = new();
    /// <summary>本轮产生的 AE 健康事件（启动 / 未响应 / 恢复 / 异常退出 / 正常退出）。</summary>
    public List<HealthEvent> HealthEvents = new();
    /// <summary>AE 主窗口此刻是否无响应。黑匣子 S 行用。</summary>
    public bool AeHung;
}

/// <summary>
/// 调度器：采样 → 判阶段 → 取策略 → 执行 → 解释。
/// 这一层不含任何平台调用细节，方便测试与替换。
/// </summary>
public sealed class Governor
{
    private readonly Config _cfg;
    private readonly Sampler _sampler = new();
    private readonly PhaseMachine _machine;
    private readonly Executor _executor = new();

    /// <summary>只有长驻宿主（托盘 / daemon / watch）才开启：黑匣子、崩溃观测、保护边沿触发。</summary>
    private readonly AeHealthWatcher _health;
    private readonly ProtectTracker _tracker;

    private DateTime _prefsAt = DateTime.MinValue;
    private AEPrefs _prefs;
    private Phase _preflightPhase = Phase.Idle;
    private DateTime _preflightAt = DateTime.MinValue;

    public Governor(Config cfg, bool monitor = false, string host = "memctl")
    {
        _cfg = cfg;
        _machine = new PhaseMachine(cfg.Phase);
        if (monitor)
        {
            _health = new AeHealthWatcher(cfg);
            _tracker = new ProtectTracker(cfg);
            BlackBox.SessionStart(cfg, host);
        }
    }

    public Phase CurrentPhase => _machine.Current;

    public Outcome Tick(Sample sample = null, bool force = false)
    {
        Sample s = sample ?? _sampler.Collect(_cfg);

        bool changed = _machine.Update(s.Ae, out _);

        Outcome o = new Outcome
        {
            Sample = s,
            Phase = _machine.Current,
            PhaseChanged = changed,
            Policy = PolicyTable.For(_cfg.Intent, _machine.Current)
        };

        o.Result = _executor.Run(s, o.Phase, o.Policy, _cfg, force);

        AEPrefs prefs = CachedPrefs();
        if (o.Policy.RunPreflight && NeedsPreflight())
        {
            _preflightPhase = o.Phase;
            _preflightAt = DateTime.UtcNow;
            o.Notices.AddRange(Preflight.Check(_cfg, s, s.AfterFX, prefs));
        }

        // 保护模式：只读判定 + 边沿触发，不写偏好、不下发任何动作
        o.Readings = Protect.Read(_cfg, s, prefs);
        List<ProtectAdvice> eval = Protect.Evaluate(_cfg, s, prefs, o.Readings);
        o.Advice = _tracker != null ? _tracker.Feed(eval, o.Readings, DateTime.UtcNow) : eval;

        // 崩溃 / 未响应属于观测，不算干预；暂停时走 Peek 也要喂
        if (_health != null)
        {
            o.HealthEvents = _health.Feed(o);
            o.AeHung = _health.Hung;
        }

        if (_tracker != null) RecordMonitor(o);

        return o;
    }

    private bool NeedsPreflight()
    {
        if (_preflightPhase != _machine.Current) return true;
        return (DateTime.UtcNow - _preflightAt).TotalSeconds > 300;
    }

    /// <summary>偏好文件读取有磁盘 IO，缓存 20 秒足够。</summary>
    private AEPrefs CachedPrefs()
    {
        if (_prefs != null && (DateTime.UtcNow - _prefsAt).TotalSeconds < 20) return _prefs;
        _prefs = AEPrefs.Find(_cfg);
        _prefsAt = DateTime.UtcNow;
        return _prefs;
    }

    /// <summary>
    /// 配置被改了（高级设置界面保存后）时调用。
    ///
    /// 阈值本身不用做什么：PhaseMachine 持有的是 cfg.Phase 的引用，
    /// 改属性立刻生效。
    ///
    /// 要重置的是保护模式的边沿触发状态：ProtectTracker 记着"上次是什么档位"，
    /// 用户刚把警告线从 82 调到 70，当前占用 75% 本该立刻提示，
    /// 但追踪器还记着"没越线"，要等下次越过 82 才会再说——那是旧阈值了。
    /// </summary>
    public void NotifyConfigChanged()
    {
        _tracker?.Reset();
        // 偏好缓存也可能因为配置改动而失效（比如改了安装根）
        InvalidatePrefs();
    }

    public void InvalidatePrefs()
    {
        _prefs = null;
        _prefsAt = DateTime.MinValue;
    }

    /// <summary>只读巡检：采样并判阶段，但不执行任何动作。status 用这个。</summary>
    public Outcome Peek(Sample sample = null)
    {
        Sample s = sample ?? _sampler.Collect(_cfg);
        bool changed = _machine.Update(s.Ae, out _);
        Outcome o = new Outcome
        {
            Sample = s,
            Phase = _machine.Current,
            PhaseChanged = changed,
            Policy = PolicyTable.For(_cfg.Intent, _machine.Current)
        };

        AEPrefs prefs = CachedPrefs();
        o.Readings = Protect.Read(_cfg, s, prefs);
        o.Advice = Protect.Evaluate(_cfg, s, prefs, o.Readings);
        if (_health != null)
        {
            o.HealthEvents = _health.Feed(o);
            o.AeHung = _health.Hung;
        }
        RecordMonitor(o);
        return o;
    }

    private void RecordMonitor(Outcome o)
    {
        if (_tracker == null) return;
        if (o.PhaseChanged) BlackBox.Event(_cfg, "phase", "phase=" + o.Phase);
        BlackBox.Record(_cfg, o);
    }

    public List<ProcEntry> SampleProcs() => _sampler.Collect(_cfg).Procs;
}
