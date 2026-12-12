using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;
using memctl.Core;
using memctl.Probe;

namespace memctl.tray;

internal static class TrayProgram
{
    /// <summary>已经在跑的那个实例监听的事件名。第二个实例只负责叫它把面板亮出来。</summary>
    internal const string ShowPanelEventName = "memctl.tray.showpanel";

    /// <summary>带这个参数启动时，驻留托盘后立刻把面板打开，方便做快捷方式与自动化验证。</summary>
    private const string PanelArg = "--panel";

    [STAThread]
    private static void Main(string[] args)
    {
        bool wantPanel = args != null &&
                         args.Any(a => string.Equals(a, PanelArg, StringComparison.OrdinalIgnoreCase));

        using Mutex single = new Mutex(true, "memctl.tray.single", out bool first);
        if (!first)
        {
            // 已经有实例在跑：不能开第二个托盘图标（会出现两个圆点、两份采样），
            // 也不能一声不响地退出——用户双击本来就期望"把面板叫出来"。
            // 用命名事件把请求转给那个实例，然后自己退出。
            RequestShowPanel();
            return;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        // 高 DPI 必须显式声明，否则高分屏上整个窗口按位图拉伸，文字发虚
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.Run(new TrayContext(wantPanel));
    }

    private static void RequestShowPanel()
    {
        // 对方可能正好在启动过程中还没建好事件，所以重试几次而不是一撞就走
        for (int i = 0; i < 20; i++)
        {
            try
            {
                using EventWaitHandle ev = EventWaitHandle.OpenExisting(ShowPanelEventName);
                ev.Set();
                return;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }
}

/// <summary>
/// 托盘常驻。采样与决策跑在后台线程，界面只负责显示，
/// 这样即使进程枚举偶发卡住也不会把右键菜单拖死。
/// </summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly Config _cfg;
    private readonly Governor _gov;
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _header;
    private readonly ToolStripMenuItem _sub;
    private readonly ToolStripMenuItem _intentSmooth;
    private readonly ToolStripMenuItem _intentRender;
    private readonly ToolStripMenuItem _autoStart;
    private readonly ToolStripMenuItem _pause;
    private readonly System.Windows.Forms.Timer _ui;
    private readonly Dictionary<Phase, Icon> _icons = new();

    private readonly object _gate = new object();
    private Outcome _last;
    private string _error;
    private Phase _lastPhase = Phase.Idle;
    private volatile bool _paused;
    private volatile bool _running = true;
    private DateTime _lastAlert = DateTime.MinValue;
    private StatusForm _statusForm;

    /// <summary>桌面面板。全进程只允许有一个，关掉窗口只是隐藏，不销毁。</summary>
    private PanelForm _panel;

    /// <summary>托盘退出时唤醒事件等待线程。默认状态就是"已经退出"，免得线程空等。</summary>
    private readonly EventWaitHandle _showEvent;

    /// <summary>"把面板叫出来"的请求。别的进程或本进程都能置位，UI 线程在 Refresh 里消费。</summary>
    private volatile bool _showPanel;

    /// <summary>未响应计数与"同一次卡死只提示一次"的状态。</summary>
    private readonly HungWatcher _hung = new();

    /// <summary>缓存的 AE 主窗口句柄。进程换了或句柄失效才重新找。</summary>
    private IntPtr _aeHwnd = IntPtr.Zero;
    private int _aeHwndPid;

    /// <summary>上一轮 AE 是否在运行，用来捕捉"从有到无"这个边沿。</summary>
    private bool _aeWasRunning;

    /// <summary>状态文件的上次写入依据：阶段变化或超过 15 秒才重写，避免每 2 秒一次磁盘写。</summary>
    private int _healthPid;
    private string _healthPhase;
    private DateTime _healthAt = DateTime.MinValue;

    /// <summary>待发气泡。采样线程只入队，UI 线程负责真正弹出来。</summary>
    private volatile string _pendingTitle;
    private volatile string _pendingText;
    private volatile ToolTipIcon _pendingIcon;

    public TrayContext(bool openPanelNow)
    {
        _cfg = Config.Load();
        Native.EnablePrivileges();
        _gov = new Governor(_cfg);

        BuildIcons();
        _menu = new ContextMenuStrip();

        // 面板放在第一项：托盘图标的主要用途就是"点开看一眼"，
        // 之前的实现是去起一个本地 HTTP 服务再拉浏览器，代价和收益完全不成比例。
        _menu.Items.Add(Item("打开面板", OpenPanel));
        _menu.Items.Add(new ToolStripSeparator());

        _header = new ToolStripMenuItem("正在读取…") { Enabled = false };
        _sub = new ToolStripMenuItem("") { Enabled = false };
        _menu.Items.Add(_header);
        _menu.Items.Add(_sub);
        _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add(Item("查看状态", () => OpenStatus()));
        _menu.Items.Add(Item("立即回收一轮", TrimNow));
        _menu.Items.Add(Item("渲染前预检", RunPreflight));

        _pause = new ToolStripMenuItem("暂停干预", null, (_, _) => TogglePause()) { CheckOnClick = false };
        _menu.Items.Add(_pause);

        ToolStripMenuItem intent = new ToolStripMenuItem("意图");
        _intentSmooth = new ToolStripMenuItem("流畅地剪", null, (_, _) => SetIntent(Intent.Smooth));
        _intentRender = new ToolStripMenuItem("尽快渲完", null, (_, _) => SetIntent(Intent.Render));
        intent.DropDownItems.Add(_intentSmooth);
        intent.DropDownItems.Add(_intentRender);
        _menu.Items.Add(intent);

        _menu.Items.Add(new ToolStripSeparator());
        _autoStart = new ToolStripMenuItem("开机自启", null, (_, _) => ToggleAutostart())
        {
            Checked = _cfg.Saved.AutostartApplied
        };
        _menu.Items.Add(_autoStart);
        _menu.Items.Add(Item("打开日志", OpenLog));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Item("退出", ExitApp));

        // NotifyIcon 的创建和 Visible 赋值是两处可能抛异常的地方（图标资源、资源管理器未就绪、
        // 会话被锁等）。以前这里在对象初始化器里直接 Visible=true，一抛异常整个托盘静默消失，
        // 用户只会看到"双击没反应"。现在分开写并把失败喊出来。
        NotifyIcon icon = null;
        try
        {
            icon = new NotifyIcon
            {
                Icon = _icons[Phase.Idle],
                Text = "memctl · 启动中",
                ContextMenuStrip = _menu
            };
            icon.DoubleClick += (_, _) => OpenStatus();
            // 左键单击直接开面板：托盘图标最容易触发的动作就是"点一下"，
            // 让它等于打开面板而不是弹菜单，才像个桌面小软件。
            icon.MouseClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Left) OpenPanel();
            };
            icon.Visible = true;
        }
        catch (Exception ex)
        {
            try { icon?.Dispose(); } catch { }
            ReportTrayFailure(ex);
            Environment.Exit(1);
            return;
        }
        _icon = icon;

        Thread worker = new Thread(Work) { IsBackground = true, Name = "memctl-governor" };
        worker.Start();

        _ui = new System.Windows.Forms.Timer { Interval = 1000 };
        _ui.Tick += (_, _) => Refresh();
        _ui.Start();

        SyncIntentMenu();

        // 命名事件：别的进程（第二次启动 memctl-tray、或快捷方式带 --panel）
        // 靠它把"打开面板"这个请求递进来。窗口句柄会在面板隐藏/重建后失效，
        // 事件名则是稳定的，所以选事件而不是 FindWindow。
        try
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, TrayProgram.ShowPanelEventName);
            Thread waiter = new Thread(WatchShowRequests)
            {
                IsBackground = true,
                Name = "memctl-show-panel"
            };
            waiter.Start();
        }
        catch (Exception ex)
        {
            // 拿不到事件只影响"另一个进程叫面板"，托盘本身照常工作
            Log.Write(_cfg.LogPath, "tray 面板事件创建失败：" + ex.Message);
            _showEvent = null;
        }

        // 只弹这一次：托盘图标本身没有存在感（还可能被折叠进溢出区），
        // 不说一句用户不会知道自己到底装上没有。
        try
        {
            _icon.ShowBalloonTip(6000, "memctl 已在托盘运行", "左键打开面板，右键打开菜单", ToolTipIcon.Info);
            Log.Write(_cfg.LogPath, "tray 已驻留托盘");
        }
        catch (Exception ex)
        {
            Log.Write(_cfg.LogPath, "tray 启动气泡失败：" + ex.Message);
        }

        // 带 --panel 启动时直接把面板打开，省掉一次点击
        if (openPanelNow) OpenPanel();
    }

    /// <summary>
    /// 等别的进程来叫面板。这里只置一个标志，真正的窗口操作留给 UI 线程的刷新循环——
    /// NotifyIcon 和窗体都不是线程安全的，跨线程直接 Show 会偶发死锁。
    /// </summary>
    private void WatchShowRequests()
    {
        while (_running)
        {
            try
            {
                if (_showEvent == null) return;
                if (!_showEvent.WaitOne(500)) continue;
            }
            catch { return; }

            _showPanel = true;
        }
    }

    private static ToolStripMenuItem Item(string text, Action action) =>
        new ToolStripMenuItem(text, null, (_, _) => action());

    /// <summary>取最新一次巡检结果，供状态窗口读取。</summary>
    public Outcome Latest()
    {
        lock (_gate) return _last;
    }

    private void Work()
    {
        while (_running)
        {
            Outcome o = null;
            try
            {
                // 暂停时只巡检不动手，数字仍然是活的
                o = _paused ? _gov.Peek() : _gov.Tick();
                lock (_gate)
                {
                    _last = o;
                    _error = null;
                }
                if (!_paused) LogActions(o);
            }
            catch (Exception ex)
            {
                lock (_gate) { _error = ex.Message; }
                Log.Write(_cfg.LogPath, "tray tick 异常：" + ex.Message);
            }

            // 崩溃/未响应属于观测，不算"干预"，所以暂停时也照报
            if (o != null) WatchHealth(o);

            for (int i = 0; i < 4 && _running; i++) Thread.Sleep(500);
        }
    }

    /// <summary>
    /// 崩溃与未响应的观测。用同一轮采样结果判"从有到无"，不额外枚举进程。
    /// 气泡只入队、由 UI 线程发：NotifyIcon 不是线程安全的，采样线程直接弹会偶发丢提示。
    /// </summary>
    private void WatchHealth(Outcome o)
    {
        AeSignals ae = o.Sample.Ae;
        bool running = ae != null && ae.Exists;

        if (running)
        {
            int pid = FirstAePid();
            if (pid > 0)
            {
                // 每轮都写状态文件没有意义：阶段变化或过了 15 秒才刷新一次，
                // 这样"最后观察时间"的精度够用，也不会把磁盘写成筛子。
                string phase = o.Phase.ToString();
                if (pid != _healthPid ||
                    !string.Equals(phase, _healthPhase, StringComparison.Ordinal) ||
                    (DateTime.UtcNow - _healthAt).TotalSeconds >= 15)
                {
                    Guard.RecordRunning(_cfg, pid, phase, ae.PrivateMB, ae.WorkingSetMB);
                    _healthPid = pid;
                    _healthPhase = phase;
                    _healthAt = DateTime.UtcNow;
                }

                if (_aeHwnd == IntPtr.Zero || _aeHwndPid != pid)
                {
                    _aeHwnd = Native.FindMainWindow(pid);
                    _aeHwndPid = pid;
                }

                if (_hung.Feed(Native.IsWindowHung(_aeHwnd)))
                {
                    QueueBalloon("AE 未响应",
                        $"主窗口已连续 {HungWatcher.DefaultThreshold} 次采样（约 {HungWatcher.DefaultThreshold * 2} 秒）没有响应。" +
                        "先别急着手动结束进程——崩溃日志往往就差最后几行。",
                        ToolTipIcon.Warning);
                }
            }
            _aeWasRunning = true;
            return;
        }

        if (!_aeWasRunning) return;

        _aeWasRunning = false;
        _aeHwnd = IntPtr.Zero;
        _aeHwndPid = 0;
        _hung.Feed(false);

        GuardState st = Guard.ReadState(_cfg);
        ExitVerdict verdict = Guard.ClassifyExit(st, false, PrefsWriteUtc());
        if (verdict == ExitVerdict.Suspect && st != null)
        {
            QueueBalloon("AE 异常退出",
                $"崩溃前的状态已记录：阶段 {st.Phase ?? "未知"} · 私有 {st.PrivateMB:F0} MB · 最后观察 {st.LastSeenUtc.ToLocalTime():HH:mm:ss}。",
                ToolTipIcon.Error);
        }
        else if (verdict == ExitVerdict.Clean)
        {
            Log.Write(_cfg.LogPath, "tray AE 正常退出（偏好文件在其后被回写过）");
        }
    }

    private void QueueBalloon(string title, string text, ToolTipIcon icon)
    {
        _pendingTitle = title;
        _pendingText = text;
        _pendingIcon = icon;
        Log.Write(_cfg.LogPath, "tray 气泡：" + title);
    }

    /// <summary>在 UI 线程把待发气泡弹出去。没有待发内容时什么也不做。</summary>
    private void FlushBalloon()
    {
        string title = _pendingTitle;
        if (title == null) return;

        string text = _pendingText;
        ToolTipIcon icon = _pendingIcon;
        _pendingTitle = null;
        _pendingText = null;

        _icon.ShowBalloonTip(8000, title, text, icon);
    }

    private static int FirstAePid()
    {
        Process[] ps = Array.Empty<Process>();
        try
        {
            ps = Process.GetProcessesByName("AfterFX");
            return ps.Length > 0 ? ps[0].Id : 0;
        }
        catch { return 0; }
        finally
        {
            foreach (Process p in ps) p.Dispose();
        }
    }

    /// <summary>
    /// 主偏好文件的最后写入时间。AE 正常退出会把整份偏好回写，
    /// 这是外部唯一能拿到的收尾痕迹；拿不到就宁可判成"疑似异常退出"。
    /// </summary>
    private DateTime? PrefsWriteUtc()
    {
        try
        {
            AEPrefs prefs = AEPrefs.Find(_cfg);
            if (prefs == null) return null;
            return File.GetLastWriteTimeUtc(prefs.FilePath);
        }
        catch { return null; }
    }

    private void LogActions(Outcome o)
    {
        if (o.PhaseChanged) Log.Write(_cfg.LogPath, $"tray phase -> {o.Phase}");
        foreach (ActionRecord a in o.Result.Actions)
        {
            if (a.Kind == ActionKind.MemoryPriority) continue;
            Log.Write(_cfg.LogPath, $"[{o.Phase}] {a.Tag} {a.Target} {a.MB:F0}MB — {a.Reason}");
        }
    }

    private void Refresh()
    {
        FlushBalloon();

        // 别的进程举过"打开面板"的牌子。放在这个 UI 线程定时器里消费，
        // 是为了让所有窗口操作都发生在同一个线程上。
        if (_showPanel)
        {
            _showPanel = false;
            OpenPanel();
        }

        Outcome o;
        string err;
        lock (_gate) { o = _last; err = _error; }

        if (err != null && o == null)
        {
            _icon.Text = "memctl · 读取失败";
            _header.Text = "读取失败：" + err;
            return;
        }
        if (o == null) return;

        var (text, _) = PhaseText(o.Phase);
        _icon.Icon = _icons[o.Phase];

        Snapshot s = o.Sample.System;
        AeSignals ae = o.Sample.Ae;
        string editor = ae.Exists && ae.PrivateMB > 0
            ? $"{ae.Name} {ae.PrivateMB / 1024.0:F1}G"
            : "无剪辑器";

        string tip = _paused
            ? $"memctl · 已暂停 · {s.CommitPct:F0}%"
            : $"memctl · {text} {s.CommitPct:F0}% · {editor}";
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;

        _header.Text = _paused
            ? $"已暂停 · {text}   提交 {s.CommitPct:F0}%   可用 {s.AvailGB:F1} GB"
            : $"{text}   提交 {s.CommitPct:F0}%   可用 {s.AvailGB:F1} GB";

        _sub.Text = _paused ? "只观测不介入" : Clip(o.Policy.Rationale, 52);

        if (_paused)
        {
            _lastPhase = o.Phase;
            return;
        }

        if (o.Phase != _lastPhase)
        {
            if (o.Phase == Phase.Rendering && AlertAllowed())
            {
                _icon.ShowBalloonTip(5000, "AE 进入渲染阶段",
                    "内存峰值段。后台已压到最低优先级，并发路数改不了了——下次开渲前记得先预检。",
                    ToolTipIcon.Warning);
            }
            else if (o.Phase == Phase.Launching)
            {
                _icon.ShowBalloonTip(3000, "AE 正在启动",
                    "插件加载期最吃连续物理页，已把后台内存优先级压到最低。",
                    ToolTipIcon.Info);
            }
            _lastPhase = o.Phase;
        }

        foreach (ActionRecord n in o.Notices)
        {
            if (!n.Blocking) continue;
            if (!AlertAllowed()) break;
            _icon.ShowBalloonTip(8000, "预检发现阻断项", n.Reason, ToolTipIcon.Error);
            break;
        }
    }

    private bool AlertAllowed()
    {
        if ((DateTime.UtcNow - _lastAlert).TotalSeconds < 120) return false;
        _lastAlert = DateTime.UtcNow;
        return true;
    }

    private static (string, ConsoleColor) PhaseText(Phase p) => p switch
    {
        Phase.Idle => ("空闲", ConsoleColor.DarkGray),
        Phase.Launching => ("启动 加载插件", ConsoleColor.Yellow),
        Phase.Steady => ("编辑 常规工作", ConsoleColor.Green),
        Phase.Caching => ("预览 吃内存", ConsoleColor.Cyan),
        Phase.Rendering => ("渲染 峰值段", ConsoleColor.Red),
        _ => ("未知", ConsoleColor.Gray)
    };

    private void OpenStatus()
    {
        if (_statusForm != null && !_statusForm.IsDisposed)
        {
            _statusForm.Activate();
            return;
        }
        _statusForm = new StatusForm(_cfg, Latest, () => _statusForm = null);
        _statusForm.Show();
        _statusForm.Activate();
    }

    /// <summary>
    /// 打开桌面面板。窗体自己管自己的刷新定时器与数据来源，
    /// 托盘这边只保证一件事：同一时刻只有一个面板。
    /// </summary>
    private void OpenPanel()
    {
        try
        {
            if (_panel != null && !_panel.IsDisposed)
            {
                if (!_panel.Visible) _panel.Show();
                if (_panel.WindowState == FormWindowState.Minimized)
                    _panel.WindowState = FormWindowState.Normal;
                _panel.Activate();
                _panel.BringToFront();
                return;
            }

            _panel = new PanelForm(_cfg, Latest);
            _panel.Disposed += (_, _) => _panel = null;
            _panel.Show();
            _panel.Activate();
            Log.Write(_cfg.LogPath, "tray 打开面板");
        }
        catch (Exception ex)
        {
            Log.Write(_cfg.LogPath, "tray 面板异常：" + ex.Message);
            MessageBox.Show(ex.Message, "面板没能打开", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// 托盘起不来必须喊出来。这是 WinExe，没有控制台可看，所以三路同时打：
    /// 日志、消息框、以及被终端附上时的 stderr（VS/终端里调试能看到）。
    /// </summary>
    private void ReportTrayFailure(Exception ex)
    {
        string message = "托盘图标创建失败：" + ex.GetType().Name + "：" + ex.Message;
        Log.Write(_cfg.LogPath, message);
        try { Console.Error.WriteLine(message); } catch { }
        try
        {
            MessageBox.Show(message + Environment.NewLine + Environment.NewLine +
                "日志已写入：" + _cfg.LogPath + Environment.NewLine +
                "需要看实时读数可以直接跑 memctl-tray --panel 或 memctl watch。",
                "memctl 未能驻留托盘", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch { }
    }

    private void TogglePause()
    {
        _paused = !_paused;
        _pause.Checked = _paused;
        _pause.Text = _paused ? "恢复干预" : "暂停干预";
        Log.Write(_cfg.LogPath, _paused ? "tray 暂停干预" : "tray 恢复干预");
    }

    private void TrimNow()
    {
        try
        {
            Sample s = new Sampler().Collect(_cfg);
            ActionResult r = new Executor().TrimAll(s, _cfg, false);
            Snapshot after = Snapshot.Sample();
            string msg = r.TrimmedCount == 0
                ? "没有可回收的进程。"
                : $"回收 {r.TrimmedCount} 个进程，可用 {s.System.AvailGB:F2} → {after.AvailGB:F2} GB。";
            _icon.ShowBalloonTip(3000, "回收完成", msg, ToolTipIcon.Info);
            Log.Write(_cfg.LogPath, "tray trim " + msg);
        }
        catch (Exception ex)
        {
            _icon.ShowBalloonTip(3000, "回收失败", ex.Message, ToolTipIcon.Error);
        }
    }

    private void RunPreflight()
    {
        try
        {
            Sample s = new Sampler().Collect(_cfg);
            List<ActionRecord> list = Preflight.Check(_cfg, s.System, s.Ae, AEPrefs.Find(_cfg));
            bool blocking = list.Any(x => x.Blocking);

            string body = string.Join(Environment.NewLine,
                list.Take(6).Select(x => (x.Blocking ? "[阻断] " : "[提示] ") + x.Reason));
            if (list.Count > 6) body += Environment.NewLine + $"… 另有 {list.Count - 6} 条";

            MessageBox.Show(body, blocking ? "预检：有阻断项" : "预检：可以开渲",
                MessageBoxButtons.OK, blocking ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "预检失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SetIntent(Intent intent)
    {
        _cfg.Intent = intent;
        _cfg.Save();
        SyncIntentMenu();
    }

    private void SyncIntentMenu()
    {
        _intentSmooth.Checked = _cfg.Intent == Intent.Smooth;
        _intentRender.Checked = _cfg.Intent == Intent.Render;
    }

    /// <summary>
    /// 开关自启。只有任务计划真的返回成功才改本地状态，
    /// 否则会出现"菜单显示已开启但实际没注册上"的假象。
    /// </summary>
    private void ToggleAutostart()
    {
        string exe = Application.ExecutablePath;
        bool already = _cfg.Saved.AutostartApplied;
        string args = already
            ? "/Delete /TN memctl /F"
            : $"/Create /TN memctl /TR \"{exe}\" /SC ONLOGON /RL LIMITED /F";

        try
        {
            ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using Process p = Process.Start(psi);
            string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(10000);

            if (p.HasExited && p.ExitCode == 0)
            {
                _cfg.Saved.AutostartApplied = !already;
                _cfg.Save();
                _autoStart.Checked = _cfg.Saved.AutostartApplied;
            }
            else
            {
                // 状态没变，菜单勾选也保持原样
                _autoStart.Checked = already;
                MessageBox.Show("修改自启失败：\r\n" + output.Trim(),
                    "memctl", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            _autoStart.Checked = already;
            MessageBox.Show("修改自启失败：" + ex.Message, "memctl", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OpenLog()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_cfg.LogPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打不开日志", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ExitApp()
    {
        _running = false;
        _ui.Stop();
        try { _panel?.Dispose(); } catch { }
        try { _showEvent?.Dispose(); } catch { }
        _icon.Visible = false;
        _icon.Dispose();
        ExitThread();
    }

    private void BuildIcons()
    {
        _icons[Phase.Idle] = Make(Color.FromArgb(140, 140, 140));
        _icons[Phase.Launching] = Make(Color.FromArgb(240, 170, 30));
        _icons[Phase.Steady] = Make(Color.FromArgb(40, 190, 110));
        _icons[Phase.Caching] = Make(Color.FromArgb(40, 170, 220));
        _icons[Phase.Rendering] = Make(Color.FromArgb(225, 60, 60));
    }

    private static Icon Make(Color color)
    {
        Bitmap bmp = new Bitmap(16, 16);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using SolidBrush b = new SolidBrush(color);
            g.FillEllipse(b, 2, 2, 12, 12);
            using Pen p = new Pen(Color.FromArgb(60, Color.Black), 1);
            g.DrawEllipse(p, 2, 2, 12, 12);
        }
        IntPtr h = bmp.GetHicon();
        try { return Icon.FromHandle(h); }
        finally { bmp.Dispose(); }
    }

    private static string Clip(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}

/// <summary>
/// 状态窗口。第一页是一秒刷新一次实时读数，第二页是内存预算试算。
/// 独立成类是为了让 Form 自己管理计时器，避免托盘那边再挂一堆界面状态。
/// </summary>
internal sealed class StatusForm : Form
{
    private readonly Config _cfg;
    private readonly Func<Outcome> _get;
    private readonly Action _onClosed;
    private readonly TextBox _live;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Label _budget;
    private readonly ComboBox _res;
    private readonly ComboBox _depth;
    private readonly NumericUpDown _layers;

    private static readonly (string label, int w, int h)[] Resolutions =
    {
        ("1080p 横屏 1920×1080", 1920, 1080),
        ("2.5K 横屏 2560×1440", 2560, 1440),
        ("4K 横屏 3840×2160", 3840, 2160),
        ("1080p 竖屏 1080×1920", 1080, 1920)
    };

    public StatusForm(Config cfg, Func<Outcome> get, Action onClosed)
    {
        _cfg = cfg;
        _get = get;
        _onClosed = onClosed;

        Text = "memctl 状态";
        Width = 560; Height = 520;
        StartPosition = FormStartPosition.CenterScreen;
        MinimizeBox = false;
        Font = new Font("Microsoft YaHei UI", 9F);

        TabControl tabs = new TabControl { Dock = DockStyle.Fill };

        // ── 实时 ──
        TabPage pageLive = new TabPage("实时");
        _live = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            Dock = DockStyle.Fill,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.None,
            Font = new Font("Consolas", 9.5F),
            BackColor = Color.FromArgb(250, 250, 251)
        };
        pageLive.Controls.Add(_live);
        tabs.TabPages.Add(pageLive);

        // ── 预算 ──
        TabPage pageBudget = new TabPage("预算");
        TableLayoutPanel grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 116,
            ColumnCount = 2,
            Padding = new Padding(8)
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _res = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
        foreach (var r in Resolutions) _res.Items.Add(r.label);
        _res.SelectedIndex = 0;

        _depth = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
        _depth.Items.AddRange(new object[] { "8 bpc（默认，最省）", "16 bpc（翻倍）", "32 bpc（再翻倍）" });
        _depth.SelectedIndex = 0;

        _layers = new NumericUpDown { Minimum = 1, Maximum = 500, Value = 40, Width = 240 };

        grid.Controls.Add(new Label { Text = "分辨率", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        grid.Controls.Add(_res, 1, 0);
        grid.Controls.Add(new Label { Text = "位深", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        grid.Controls.Add(_depth, 1, 1);
        grid.Controls.Add(new Label { Text = "图层数", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 2);
        grid.Controls.Add(_layers, 1, 2);

        _budget = new Label
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            Font = new Font("Consolas", 9.5F),
            Text = ""
        };
        pageBudget.Controls.Add(_budget);
        pageBudget.Controls.Add(grid);
        tabs.TabPages.Add(pageBudget);

        Controls.Add(tabs);

        _res.SelectedIndexChanged += (_, _) => ComputeBudget();
        _depth.SelectedIndexChanged += (_, _) => ComputeBudget();
        _layers.ValueChanged += (_, _) => ComputeBudget();

        _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        _timer.Tick += (_, _) => RefreshLive();
        _timer.Start();

        RefreshLive();
        ComputeBudget();
        FormClosed += (_, _) => { _timer.Stop(); _onClosed?.Invoke(); };
    }

    private void RefreshLive()
    {
        Outcome o = _get();
        if (o == null) return;

        Snapshot s = o.Sample.System;
        var (text, _) = PhaseOf(o.Phase);

        List<string> lines = new List<string>
        {
            $"阶段      {text}",
            $"依据      {o.Policy.Rationale}",
            "",
            $"物理      {s.UsedGB:F2} / {s.TotalGB:F2} GB   可用 {s.AvailGB:F2} GB",
            $"提交      {s.CommitUsedGB:F2} / {s.CommitLimitGB:F2} GB   {s.CommitPct:F1}%",
            $"意图      {(_cfg.Intent == Intent.Render ? "尽快渲完" : "流畅地剪")}",
            ""
        };

        AeSignals ae = o.Sample.Ae;
        if (ae.Exists)
        {
            lines.Add($"主编辑器  {ae.Name}   {ae.ProcessCount} 个进程");
            lines.Add($"          常驻 {ae.WorkingSetMB:F0} MB   私有 {ae.PrivateMB:F0} MB");
            lines.Add("");
        }

        lines.Add("常驻内存前 6");
        int i = 0;
        foreach (var g in o.Sample.Procs
                     .GroupBy(p => p.Name)
                     .Select(x => (name: x.Key, ws: x.Sum(p => p.WorkingSetMB)))
                     .OrderByDescending(x => x.ws))
        {
            if (i++ >= 6) break;
            lines.Add($"  {g.name,-22}{g.ws,7:F0} MB");
        }

        if (o.Result.Any)
        {
            lines.Add("");
            lines.Add("最近一轮动作");
            int j = 0;
            foreach (ActionRecord a in o.Result.Actions)
            {
                if (j++ >= 6) { lines.Add("  …"); break; }
                lines.Add($"  [{a.Tag}] {a.Target}");
            }
        }

        string next = string.Join(Environment.NewLine, lines);
        if (_live.Text != next) _live.Text = next;
    }

    private void ComputeBudget()
    {
        var r = Resolutions[Math.Max(0, _res.SelectedIndex)];
        BudgetRequest req = new BudgetRequest
        {
            Width = r.w,
            Height = r.h,
            Depth = _depth.SelectedIndex switch { 1 => 16, 2 => 32, _ => 8 },
            Layers = (int)_layers.Value,
            Fps = 30
        };

        BudgetReport br = Budget.Evaluate(_cfg, Snapshot.Sample(), req);
        _budget.Text =
            $"工程      {req.Width}×{req.Height} @ {req.Depth}bpc   {req.Layers} 层" + Environment.NewLine +
            $"单帧      {br.FrameMB:F1} MB" + Environment.NewLine +
            $"可缓存    {br.CacheFrames:F0} 帧 / {br.CacheSeconds:F0} 秒预览" + Environment.NewLine +
            $"评估      {br.Verdict}" + Environment.NewLine +
            $"建议      预览 1/{br.PreviewDivisor} 分辨率 · 并发 {br.MaxFrames} 路" + Environment.NewLine +
            Environment.NewLine +
            "单帧体积是精确计算；秒数为量级估算。" + Environment.NewLine +
            "逐合成清单请用 memctl plan。";

        _budget.ForeColor = br.Verdict switch
        {
            "严重超预算" => Color.FromArgb(200, 40, 40),
            "吃紧" => Color.FromArgb(180, 120, 0),
            "可用" => Color.FromArgb(20, 120, 60),
            _ => Color.FromArgb(20, 90, 140)
        };
    }

    private static (string, Color) PhaseOf(Phase p) => p switch
    {
        Phase.Idle => ("空闲（AE 未运行）", Color.Gray),
        Phase.Launching => ("启动 · 加载插件", Color.DarkOrange),
        Phase.Steady => ("编辑 · 常规工作", Color.SeaGreen),
        Phase.Caching => ("预览 · 正在吃内存", Color.SteelBlue),
        Phase.Rendering => ("渲染 / 导出 · 峰值段", Color.Firebrick),
        _ => ("未知", Color.Gray)
    };
}
