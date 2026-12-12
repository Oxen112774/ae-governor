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

    private DateTime _prefsAt = DateTime.MinValue;
    private AEPrefs _prefs;
    private Phase _preflightPhase = Phase.Idle;
    private DateTime _preflightAt = DateTime.MinValue;

    public Governor(Config cfg)
    {
        _cfg = cfg;
        _machine = new PhaseMachine(cfg.Phase);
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

        if (o.Policy.RunPreflight && NeedsPreflight())
        {
            _preflightPhase = o.Phase;
            _preflightAt = DateTime.UtcNow;
            AEPrefs prefs = CachedPrefs();
            o.Notices.AddRange(Preflight.Check(_cfg, s.System, s.Ae, prefs));
        }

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

    public void InvalidatePrefs()
    {
        _prefs = null;
        _prefsAt = DateTime.MinValue;
    }

    /// <summary>只读巡检：采样并判阶段，但不执行任何动作。status 用这个。</summary>
    public Outcome Peek()
    {
        Sample s = _sampler.Collect(_cfg);
        _machine.Update(s.Ae, out _);
        return new Outcome
        {
            Sample = s,
            Phase = _machine.Current,
            Policy = PolicyTable.For(_cfg.Intent, _machine.Current)
        };
    }

    public List<ProcEntry> SampleProcs() => _sampler.Collect(_cfg).Procs;
}
