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
    private Process _aeProcess;
    private int _aeProcessPid;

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
                BlackBox.Event(_cfg, "ae-start", pid > 0 ? "pid=" + pid : "");
                events.Add(new HealthEvent { Kind = HealthEventKind.AeStarted, Text = "AE 已启动" });
            }
            _aeWasRunning = true;

            if (pid > 0)
            {
                TrackProcess(pid);
                DateTime? processStartUtc = null;
                try
                {
                    if (_aeProcess != null && _aeProcessPid == pid)
                        processStartUtc = _aeProcess.StartTime.ToUniversalTime();
                }
                catch { }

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

        GuardState st = Guard.ReadState(_cfg);
        int? exitCode = null;
        DateTime? exitTimeUtc = null;
        if (st != null && st.Pid == _aeProcessPid) TryReadExit(out exitCode, out exitTimeUtc);
        DateTime? prefsWrite = PrefsWriteUtc(_cfg);
        ExitVerdict verdict = Guard.ClassifyExit(st, false, prefsWrite, exitCode);
        if (st != null)
        {
            st.ExitCode = exitCode;
            st.ExitTimeUtc = exitTimeUtc;
            st.ExitEvidence = exitCode.HasValue
                ? "进程退出码 " + Guard.FormatExitCode(exitCode.Value)
                : "没有可用进程退出码；偏好时间戳不足以判定退出原因";
            Guard.RecordExit(_cfg, st);
        }
        ReleaseProcess();

        if (verdict == ExitVerdict.Suspect && st != null)
        {
            DateTime at = DateTime.Now;
            string zip = BlackBox.IncidentPath(_cfg, at);
            string rel = Path.Combine("incidents", Path.GetFileName(zip));
            string evidence = exitCode.HasValue ? Guard.FormatExitCode(exitCode.Value) : "未知";
            BlackBox.Event(_cfg, "ae-exit", "verdict=Suspect exitCode=" + evidence + " package=" + rel);

            // 打包要扫缓存目录、跑体检，1~2 秒起步，不能在采样线程里同步做完再返回。
            // zip 路径由时间戳直接算出，气泡里可以先给出路径，文件随后落盘。
            if (_packIncident)
                Task.Run(() => BlackBox.PackIncident(_cfg, st,
                    "AE 疑似异常退出（非零进程退出码 " + evidence + "）", at));

            events.Add(new HealthEvent
            {
                Kind = HealthEventKind.AbnormalExit,
                Title = "AE 疑似异常退出",
                Text = $"进程退出码 {evidence}。崩溃前的状态已记录：阶段 {st.Phase ?? "未知"} · 私有 {st.PrivateMB:F0} MB · 最后观察 {st.LastSeenUtc.ToLocalTime():HH:mm:ss}。 取证包：{zip}",
                State = st
            });
        }
        else if (verdict == ExitVerdict.Clean)
        {
            BlackBox.Event(_cfg, "ae-exit", "verdict=Clean exitCode=0");
            Log.Write(_cfg.LogPath, "AE 正常退出（进程退出码 0）");
            events.Add(new HealthEvent { Kind = HealthEventKind.CleanExit, Text = "AE 正常退出（进程退出码 0）" });
        }
        else if (verdict == ExitVerdict.Uncertain)
        {
            BlackBox.Event(_cfg, "ae-exit", "verdict=Uncertain");
            Log.Write(_cfg.LogPath, "AE 已退出，但没有可用退出码，退出原因证据不足");
            events.Add(new HealthEvent
            {
                Kind = HealthEventKind.ExitUncertain,
                Text = "AE 已退出，退出原因证据不足；未将偏好时间戳当作正常或异常退出的定论",
                State = st
            });
        }
        return events;
    }

    private void TrackProcess(int pid)
    {
        if (_aeProcess != null && _aeProcessPid == pid) return;
        ReleaseProcess();
        try
        {
            Process candidate = Process.GetProcessById(pid);
            if (!string.Equals(candidate.ProcessName, "AfterFX", StringComparison.OrdinalIgnoreCase))
            {
                candidate.Dispose();
                return;
            }
            _aeProcess = candidate;
            _aeProcessPid = pid;
        }
        catch { }
    }

    private void TryReadExit(out int? exitCode, out DateTime? exitTimeUtc)
    {
        exitCode = null;
        exitTimeUtc = null;
        if (_aeProcess == null) return;
        try
        {
            if (!_aeProcess.HasExited) return;
            exitCode = _aeProcess.ExitCode;
            try { exitTimeUtc = _aeProcess.ExitTime.ToUniversalTime(); } catch { }
        }
        catch { }
    }

    private void ReleaseProcess()
    {
        try { _aeProcess?.Dispose(); } catch { }
        _aeProcess = null;
        _aeProcessPid = 0;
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
    /// 主偏好文件的最后写入时间，只作为体检报告的时间线索。
    /// AE 或 memctl 都可能在运行期间写偏好，所以它不能证明进程是正常还是异常退出。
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
