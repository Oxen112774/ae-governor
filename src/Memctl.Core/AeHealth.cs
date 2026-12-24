using System.Diagnostics;
using memctl.Probe;

namespace memctl.Core;

/// <summary>AE 生命周期里值得留痕的几件事。只有 Hung / AbnormalExit 会弹气泡，其余只记录。</summary>
public enum HealthEventKind
{
    AeStarted,
    Hung,
    Recovered,
    AbnormalExit,
    CleanExit,
    /// <summary>进程确实没了，但拿不到退出码：既不能报异常，也不能报正常。</summary>
    ExitUncertain
}

/// <summary>一条健康事件。Title 为空表示只记录、不弹气泡。</summary>
public sealed class HealthEvent
{
    public HealthEventKind Kind;
    public string Title;
    public string Text;
    /// <summary>异常退出时附最后一次观测状态。</summary>
    public GuardState State;
}

/// <summary>
/// AE 崩溃与未响应观测。原来只活在托盘的 TrayContext.WatchHealth 里，
/// 下沉到 Core 之后托盘 / daemon / watch 三种宿主都能触发取证——
/// 否则无界面模式永远拿不到崩溃前的最后几行。
/// </summary>
public sealed class AeHealthWatcher
{
    private readonly Config _cfg;
    private readonly bool _packIncident;
    private readonly PhaseMachine _aePhase;

    /// <summary>上一轮 AE 是否在运行，用来捕捉"从有到无"这个边沿。</summary>
    private bool _aeWasRunning;

    /// <summary>缓存的 AE 主窗口句柄。进程换了或句柄失效才重新找。</summary>
    private IntPtr _aeHwnd = IntPtr.Zero;
    private int _aeHwndPid;

    private readonly HungWatcher _hung = new();
    private bool _hungAlerted;
    private bool _hungNow;

    /// <summary>每个已发现的 AfterFX 各留一个原生句柄：进程消失后就再也打不开了，必须提前持有。</summary>
    private sealed class TrackedAeProcess
    {
        public IntPtr Handle;
        public DateTime? StartUtc;
    }

    private readonly Dictionary<int, TrackedAeProcess> _processes = new();
    private readonly Dictionary<int, GuardState> _observed = new();
    private GuardState _lastExitState;
    private bool _hadAbnormalExit;
    private bool _hadUncertainExit;

    /// <summary>状态文件的上次写入依据：阶段变化或超过 15 秒才重写，避免每 2 秒一次磁盘写。</summary>
    private int _healthPid;
    private string _healthPhase;
    private DateTime _healthAt = DateTime.MinValue;

    public AeHealthWatcher(Config cfg, bool packIncident = true)
    {
        _cfg = cfg;
        _packIncident = packIncident;
        _aePhase = new PhaseMachine(cfg.Phase);
    }

    public bool AeWasRunning => _aeWasRunning;

    /// <summary>主窗口此刻是否无响应。黑匣子的 S 行要用。</summary>
    public bool Hung => _hungNow;

    /// <summary>每轮采样后调用；内部沿用 15 秒节流写 guard-state.json。</summary>
    public List<HealthEvent> Feed(Outcome o)
    {
        List<HealthEvent> events = new List<HealthEvent>();
        AeSignals ae = o?.Sample?.AfterFX;
        bool running = ae != null && ae.Exists;

        if (running)
        {
            IntPtr hwnd = FindAeWindow(o.Sample, out int pid);
            _aePhase.Update(ae, out _);
            if (!_aeWasRunning)
            {
                _hadAbnormalExit = false;
                _hadUncertainExit = false;
                _lastExitState = null;
                BlackBox.Event(_cfg, "ae-start", pid > 0 ? "pid=" + pid : "");
                events.Add(new HealthEvent { Kind = HealthEventKind.AeStarted, Text = "AE 已启动" });
            }
            _aeWasRunning = true;

            // 每个 AfterFX 都要各自留句柄：主窗口换到另一个进程时，前一个进程若随后崩溃，
            // 不持有它的句柄就再也读不到退出码，只能漏报。
            SyncProcesses(o.Sample, events, sessionRunning: true);

            if (pid > 0)
            {
                DateTime? processStartUtc = _processes.TryGetValue(pid, out TrackedAeProcess tracked)
                    ? tracked.StartUtc
                    : null;
                string phase = _aePhase.Current.ToString();
                if (pid != _healthPid ||
                    !string.Equals(phase, _healthPhase, StringComparison.Ordinal) ||
                    (DateTime.UtcNow - _healthAt).TotalSeconds >= 15)
                {
                    if (Guard.RecordRunning(_cfg, pid, phase, ae.PrivateMB, ae.WorkingSetMB, processStartUtc))
                    {
                        _healthPid = pid;
                        _healthPhase = phase;
                        _healthAt = DateTime.UtcNow;
                    }
                }

                // 同 PID 也会销毁并重建主窗口；身份变化必须重新计三次，不能跨进程/窗口累计。
                if (_aeHwndPid != pid || _aeHwnd != hwnd)
                {
                    _hung.Feed(false);
                    _hungAlerted = false;
                }
                _aeHwnd = hwnd;
                _aeHwndPid = pid;

                bool hung = Native.IsWindowHung(_aeHwnd);
                _hungNow = hung;
                if (_hung.Feed(hung))
                {
                    _hungAlerted = true;
                    BlackBox.Event(_cfg, "hung", "count=" + _hung.Consecutive);
                    events.Add(new HealthEvent
                    {
                        Kind = HealthEventKind.Hung,
                        Title = "AE 未响应",
                        Text = $"主窗口已连续 {HungWatcher.DefaultThreshold} 次采样（约 {HungWatcher.DefaultThreshold * 2} 秒）没有响应。" +
                               "先别急着手动结束进程——崩溃日志往往就差最后几行。"
                    });
                }
                else if (!hung && _hungAlerted)
                {
                    _hungAlerted = false;
                    BlackBox.Event(_cfg, "recovered", "");
                    events.Add(new HealthEvent { Kind = HealthEventKind.Recovered, Text = "AE 主窗口恢复响应" });
                }
            }
            return events;
        }

        _hungNow = false;
        if (!_aeWasRunning) return events;

        _aeWasRunning = false;
        _aeHwnd = IntPtr.Zero;
        _aeHwndPid = 0;
        _hung.Feed(false);
        _hungAlerted = false;

        // 会话结束时把还活着的进程也结算一遍，然后统一落盘。
        SyncProcesses(null, events, sessionRunning: false);

        GuardState st = _lastExitState ?? Guard.ReadState(_cfg);
        if (st != null)
        {
            st.SessionHadAbnormalExit = _hadAbnormalExit;
            st.SessionHadUncertainExit = _hadUncertainExit;
            if (string.IsNullOrWhiteSpace(st.ExitEvidence))
                st.ExitEvidence = "没有可用进程退出码；偏好时间戳不足以判定退出原因";
            if (_hadAbnormalExit) st.ExitEvidence += "；本次会话更早有疑似异常退出";
            else if (_hadUncertainExit) st.ExitEvidence += "；本次会话更早有退出原因未知";
            Guard.RecordExit(_cfg, st);
        }
        ReleaseAllProcesses();

        ExitVerdict verdict = Guard.ClassifyExit(st, false, PrefsWriteUtc(_cfg));
        if (verdict == ExitVerdict.Clean)
        {
            BlackBox.Event(_cfg, "ae-exit", "verdict=Clean exitCode=0");
            Log.Write(_cfg.LogPath, "AE 正常退出（已跟踪进程退出码均为 0）");
            events.Add(new HealthEvent { Kind = HealthEventKind.CleanExit, Text = "AE 正常退出（已跟踪进程退出码均为 0）" });
        }
        else if (verdict == ExitVerdict.Uncertain)
        {
            BlackBox.Event(_cfg, "ae-exit", "verdict=Uncertain");
            Log.Write(_cfg.LogPath, "AE 会话结束，但至少一个进程没有可用退出码");
            events.Add(new HealthEvent
            {
                Kind = HealthEventKind.ExitUncertain,
                Text = "AE 会话结束，但至少一个进程的退出原因证据不足；不把偏好时间戳当作正常或异常退出的结论",
                State = st
            });
        }
        _hadAbnormalExit = false;
        _hadUncertainExit = false;
        _lastExitState = null;
        return events;
    }

    /// <summary>
    /// 对齐采样里的 AfterFX 集合：新出现的开句柄，消失的结算退出码。
    /// 采样没列出但句柄显示仍在运行时不结算——proc 列表偶发缺项不能当成退出。
    /// </summary>
    private void SyncProcesses(Sample sample, List<HealthEvent> events, bool sessionRunning)
    {
        Dictionary<int, ProcEntry> current = new Dictionary<int, ProcEntry>();
        foreach (ProcEntry p in sample?.Procs ?? new List<ProcEntry>())
        {
            if (p == null || p.Pid <= 0) continue;
            if (!string.Equals(p.Name, "AfterFX", StringComparison.OrdinalIgnoreCase)) continue;
            current[p.Pid] = p;
        }

        DateTime now = DateTime.UtcNow;
        foreach (var pair in current)
        {
            _processes.TryGetValue(pair.Key, out TrackedAeProcess tracked);
            _observed[pair.Key] = new GuardState
            {
                Pid = pair.Key,
                Phase = _aePhase.Current.ToString(),
                PrivateMB = pair.Value.PrivateMB,
                WorkingSetMB = pair.Value.WorkingSetMB,
                LastSeenUtc = now,
                ProcessStartUtc = tracked?.StartUtc
            };
        }

        foreach (int pid in _observed.Keys.Where(pid => !current.ContainsKey(pid)).ToList())
        {
            _processes.TryGetValue(pid, out TrackedAeProcess tracked);
            int? exitCode = null;
            bool stillRunning = false;
            if (tracked != null)
            {
                try
                {
                    if (Native.TryGetExitedProcessCode(tracked.Handle, out int code, out stillRunning))
                        exitCode = code;
                }
                catch { }
            }
            if (sessionRunning && stillRunning) continue;

            GuardState state = _observed[pid];
            state.ExitCode = exitCode;
            state.ExitTimeUtc = exitCode.HasValue ? now : null;
            state.ExitEvidence = exitCode.HasValue
                ? "进程退出码 " + Guard.FormatExitCode(exitCode.Value)
                : stillRunning ? "采样未列出该进程，但原生句柄显示它仍存活" : "进程消失且没有可用退出码";

            if (!exitCode.HasValue)
            {
                _hadUncertainExit = true;
                BlackBox.Event(_cfg, "ae-process-exit", $"pid={pid} verdict=Uncertain");
                if (sessionRunning)
                {
                    events.Add(new HealthEvent
                    {
                        Kind = HealthEventKind.ExitUncertain,
                        Text = $"AE 进程 {pid} 已退出，但退出码不可用；其它 AfterFX 仍在运行",
                        State = state
                    });
                }
            }
            else if (exitCode.Value == 0)
            {
                BlackBox.Event(_cfg, "ae-process-exit", $"pid={pid} verdict=Clean");
            }
            else
            {
                _hadAbnormalExit = true;
                events.Add(BuildAbnormalExit(state, exitCode.Value));
            }

            _lastExitState = state;
            CloseProcess(pid);
            _observed.Remove(pid);
        }

        foreach (int pid in current.Keys.Where(pid => !_processes.ContainsKey(pid)).ToList())
            TryOpenProcess(pid);
    }

    private void TryOpenProcess(int pid)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION | Native.SYNCHRONIZE, false, pid);
            if (handle == IntPtr.Zero) return;

            using Process candidate = Process.GetProcessById(pid);
            if (!string.Equals(candidate.ProcessName, "AfterFX", StringComparison.OrdinalIgnoreCase)) return;

            DateTime? started = null;
            try { started = candidate.StartTime.ToUniversalTime(); } catch { }

            _processes[pid] = new TrackedAeProcess { Handle = handle, StartUtc = started };
            handle = IntPtr.Zero;

            if (_observed.TryGetValue(pid, out GuardState state)) state.ProcessStartUtc = started;
        }
        catch { }
        finally
        {
            if (handle != IntPtr.Zero) Native.CloseHandle(handle);
        }
    }

    private void CloseProcess(int pid)
    {
        if (!_processes.TryGetValue(pid, out TrackedAeProcess tracked)) return;
        try { Native.CloseHandle(tracked.Handle); } catch { }
        _processes.Remove(pid);
    }

    private void ReleaseAllProcesses()
    {
        foreach (int pid in _processes.Keys.ToList()) CloseProcess(pid);
        _observed.Clear();
    }

    private HealthEvent BuildAbnormalExit(GuardState st, int exitCode)
    {
        DateTime at = DateTime.Now;
        string zip = BlackBox.IncidentPath(_cfg, at);
        string rel = Path.Combine("incidents", Path.GetFileName(zip));
        string evidence = Guard.FormatExitCode(exitCode);
        BlackBox.Event(_cfg, "ae-exit", $"verdict=Suspect pid={st.Pid} exitCode={evidence} package={rel}");

        // 打包要扫缓存目录、跑体检，1~2 秒起步，不能在采样线程里同步做完再返回。
        // zip 路径由时间戳直接算出，气泡里可以先给出路径，文件随后落盘。
        if (_packIncident)
            Task.Run(() => BlackBox.PackIncident(_cfg, st,
                $"AE 进程 {st.Pid} 疑似异常退出（非零进程退出码 {evidence}）", at));

        return new HealthEvent
        {
            Kind = HealthEventKind.AbnormalExit,
            Title = "AE 疑似异常退出",
            Text = $"PID {st.Pid} 退出码 {evidence}。崩溃前的状态已记录：阶段 {st.Phase ?? "未知"} · 私有 {st.PrivateMB:F0} MB · 最后观察 {st.LastSeenUtc.ToLocalTime():HH:mm:ss}。 取证包：{zip}",
            State = st
        };
    }

    private static IntPtr FindAeWindow(Sample sample, out int pid)
    {
        pid = 0;
        IntPtr found = IntPtr.Zero;
        foreach (ProcEntry p in sample?.Procs ?? new List<ProcEntry>())
        {
            if (p == null || !string.Equals(p.Name, "AfterFX", StringComparison.OrdinalIgnoreCase)) continue;
            if (pid == 0) pid = p.Pid;
            IntPtr hwnd = Native.FindMainWindow(p.Pid);
            if (hwnd == IntPtr.Zero) continue;
            pid = p.Pid;
            found = hwnd;
            break;
        }
        return found;
    }

    /// <summary>
    /// 主偏好文件的最后写入时间，只作为报告里的一条时间线索。
    /// AE 和本工具都会在运行期间写偏好，所以它不能证明进程是正常还是异常退出。
    /// </summary>
    public static DateTime? PrefsWriteUtc(Config cfg)
    {
        try
        {
            AEPrefs prefs = AEPrefs.Find(cfg);
            if (prefs == null) return null;
            return File.GetLastWriteTimeUtc(prefs.FilePath);
        }
        catch { return null; }
    }
}
