using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;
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
    private readonly ToolStripMenuItem _miniToggle;
    private readonly ToolStripMenuItem _pause;
    private readonly System.Windows.Forms.Timer _ui;
    private readonly Dictionary<Phase, Icon> _icons = new();

    private readonly object _gate = new object();
    private readonly object _actionGate = new object();
    private int _manualActionBusy;
    private Outcome _last;
    private string _error;
    private Phase _lastPhase = Phase.Idle;
    private volatile bool _paused;
    private volatile bool _running = true;
    private DateTime _lastAlert = DateTime.MinValue;
    private readonly GuardAlertTracker _envAlerts = new();
    private DateTime _lastEnvCheckUtc = DateTime.UtcNow;
    private int _envCheckBusy;
    /// <summary>桌面面板。全进程只允许有一个，关掉窗口只是隐藏，不销毁。</summary>
    private PanelForm _panel;

    /// <summary>
    /// 迷你悬浮窗。同一时刻最多一个，收到托盘菜单里开关。
    /// 它和完整面板共用同一份 Outcome 数据，不额外采样。
    /// </summary>
    private MiniPanel _mini;

    /// <summary>托盘退出时唤醒事件等待线程。默认状态就是"已经退出"，免得线程空等。</summary>
    private readonly EventWaitHandle _showEvent;

    /// <summary>"把面板叫出来"的请求。别的进程或本进程都能置位，UI 线程在 Refresh 里消费。</summary>
    private volatile bool _showPanel;

    /// <summary>待发气泡。采样线程只入队，UI 线程负责真正弹出来（每次刷新弹一条）。</summary>
    private readonly ConcurrentQueue<(string Title, string Text, ToolTipIcon Icon)> _balloons = new();
    private readonly ConcurrentQueue<Action> _uiActions = new();

    public TrayContext(bool openPanelNow)
    {
        _cfg = Config.Load();
        Native.EnablePrivileges();
        _gov = new Governor(_cfg, monitor: true, host: "memctl-tray");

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

        _menu.Items.Add(Item("查看状态", () => OpenPanel()));
        _menu.Items.Add(Item("立即回收一轮", TrimNow));
        _menu.Items.Add(Item("渲染前预检", RunPreflight));

        _miniToggle = new ToolStripMenuItem("迷你悬浮窗", null, (_, _) => ToggleMini())
        {
            CheckOnClick = false,
            Checked = false
        };
        _menu.Items.Add(_miniToggle);

        _pause = new ToolStripMenuItem("暂停干预", null, (_, _) => TogglePause()) { CheckOnClick = false };
        _menu.Items.Add(_pause);

        ToolStripMenuItem intent = new ToolStripMenuItem("意图");
        _intentSmooth = new ToolStripMenuItem("流畅地剪", null, (_, _) => SetIntent(Intent.Smooth));
        _intentRender = new ToolStripMenuItem("尽快渲完", null, (_, _) => SetIntent(Intent.Render));
        intent.DropDownItems.Add(_intentSmooth);
        intent.DropDownItems.Add(_intentRender);
        _menu.Items.Add(intent);

        // 命令行有、托盘原先够不着的能力，在这里接上。
        // 原则：托盘菜单是 CLI 的一个视图，不是另一套实现——
        // 每项都直接调用 Core 里同一份逻辑，两边不会给出不同答案。
        ToolStripMenuItem tools = new ToolStripMenuItem("工具");
        tools.DropDownItems.Add(Item("内存预算试算", ShowBudget));
        tools.DropDownItems.Add(Item("探测 AE 安装路径", ShowDetect));
        tools.DropDownItems.Add(Item("预渲染清单", ShowPlan));
        tools.DropDownItems.Add(Item("导出诊断报告", ExportDiag));
        _menu.Items.Add(tools);

        _menu.Items.Add(new ToolStripSeparator());
        _autoStart = new ToolStripMenuItem("开机自启", null, (_, _) => ToggleAutostart())
        {
            // 初值查任务计划的真实状态，不看配置里的标志位——
            // 任务可能被别人删了，标志位还写着 true。
            Checked = false,
            CheckOnClick = false
        };
        _menu.Items.Add(_autoStart);
        _menu.Items.Add(Item("打开日志", OpenLog));
        _menu.Items.Add(Item("打开取证包目录", OpenIncidents));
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
            icon.DoubleClick += (_, _) => OpenPanel();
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

        // 自启勾选状态查任务计划的真实结果，不看配置里的标志位
        ThreadPool.QueueUserWorkItem(_ =>
        {
            bool registered = Autostart.IsRegistered(Autostart.Mode.Tray);
            PostUi(() =>
            {
                if (_autoStart == null) return;
                _autoStart.Checked = registered;
                try { _cfg.UpdateSavedState(saved => saved.TrayAutostartApplied = registered); }
                catch { }
            });
        });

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

        // 启动环境预检放线程池：reg.exe / 扫插件目录可能花一两秒，不能拖慢托盘出现
        ThreadPool.QueueUserWorkItem(_ => StartupEnvCheck());
    }

    /// <summary>
    /// 启动时后台体检：警告/致命项列出具体标题。之后每 10 分钟复检，
    /// 只有致命项会按标题冷却再提醒——普通警告不反复弹。
    /// </summary>
    private void StartupEnvCheck()
    {
        // 与周期复检共用同一个忙标志：首次体检若因扫缓存超过 10 分钟，不能让周期任务插进来重跑。
        if (Interlocked.CompareExchange(ref _envCheckBusy, 1, 0) != 0) return;
        try
        {
            GuardReport rep = Guard.Run(_cfg);
            _lastEnvCheckUtc = DateTime.UtcNow;
            PublishEnvCheck(rep, startup: true);
        }
        catch (Exception ex)
        {
            Log.Write(_cfg.LogPath, "tray 启动环境预检异常：" + ex.Message);
        }
        finally { Interlocked.Exchange(ref _envCheckBusy, 0); }
    }

    private void MaybeRepeatEnvCheck()
    {
        if ((DateTime.UtcNow - _lastEnvCheckUtc).TotalMinutes < 10) return;
        if (Interlocked.CompareExchange(ref _envCheckBusy, 1, 0) != 0) return;

        _lastEnvCheckUtc = DateTime.UtcNow;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { PublishEnvCheck(Guard.Run(_cfg), startup: false); }
            catch (Exception ex) { Log.Write(_cfg.LogPath, "tray 周期环境预检异常：" + ex.Message); }
            finally { Interlocked.Exchange(ref _envCheckBusy, 0); }
        });
    }

    private void PublishEnvCheck(GuardReport rep, bool startup)
    {
        int fatal = rep.Count(GuardLevel.Fatal);
        int warn = rep.Count(GuardLevel.Warn);

        if (_envAlerts.ShouldAlert(rep.Items, DateTime.UtcNow))
        {
            string detail = string.Join("；", rep.Items
                .Where(x => x.Level == GuardLevel.Fatal)
                .Take(2)
                .Select(x => x.Title + "：" + x.Actual));
            QueueBalloon(startup ? "环境预检 · 致命项" : "环境预检 · 致命项提醒",
                Clip($"致命 {fatal} · 警告 {warn}。{detail}。打开面板查看处理步骤。", 240), ToolTipIcon.Error);
        }
        else if (startup && fatal == 0 && warn > 0)
        {
            string titles = string.Join("、", rep.Items
                .Where(x => x.Level == GuardLevel.Warn)
                .Select(x => x.Title)
                .Distinct()
                .Take(3));
            QueueBalloon("环境预检",
                Clip($"发现 {warn} 项值得处理：{titles}。打开面板查看详情", 240), ToolTipIcon.Warning);
        }

        Log.Write(_cfg.LogPath, $"tray {(startup ? "启动" : "周期")}环境预检 warn={warn} fatal={fatal}");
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
                o = _paused ? _gov.Peek() : TickWithGate();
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

            // 崩溃/未响应属于观测，不算"干预"，所以暂停时也照报（Peek 也会喂健康观测）
            if (o != null) HandleHealth(o);
            MaybeRepeatEnvCheck();

            for (int i = 0; i < 4 && _running; i++) Thread.Sleep(500);
        }
    }

    private Outcome TickWithGate()
    {
        lock (_actionGate) return _gov.Tick();
    }

    /// <summary>
    /// 把 Core 产出的健康事件变成气泡。事件判定与取证在 AeHealthWatcher，
    /// 托盘只负责显示；证据不足的退出只写日志，不弹"异常"气泡。
    /// </summary>
    private void HandleHealth(Outcome o)
    {
        if (o?.HealthEvents == null) return;
        foreach (HealthEvent e in o.HealthEvents)
        {
            Log.Write(_cfg.LogPath, $"tray 健康事件 {e.Kind}：{e.Text}");
            if (string.IsNullOrEmpty(e.Title)) continue;
            ToolTipIcon icon = e.Kind == HealthEventKind.AbnormalExit ? ToolTipIcon.Error : ToolTipIcon.Warning;
            QueueBalloon(e.Title, e.Text, icon);
        }
    }

    private void QueueBalloon(string title, string text, ToolTipIcon icon)
    {
        _balloons.Enqueue((title, text, icon));
        Log.Write(_cfg.LogPath, "tray 气泡：" + title);
    }

    private void PostUi(Action action) => _uiActions.Enqueue(action);

    /// <summary>在 UI 线程把待发气泡弹出去。没有待发内容时什么也不做。</summary>
    private void FlushBalloon()
    {
        if (!_balloons.TryDequeue(out var b)) return;
        _icon.ShowBalloonTip(8000, b.Title, b.Text, b.Icon);
    }

    private void LogActions(Outcome o)
    {
        if (o.PhaseChanged) Log.Write(_cfg.LogPath, $"tray phase -> {o.Phase}");
        foreach (ActionRecord a in o.Result.Actions)
        {
            if (a.Kind == ActionKind.MemoryPriority) continue;
            Log.Write(_cfg.LogPath, $"[{o.Phase}] {a.Tag} {a.Target} {a.MB:F0}MB — {a.Reason}");
        }
        if (o.Advice != null)
            foreach (ProtectAdvice a in o.Advice)
                Log.Write(_cfg.LogPath, "[保护] " + a.Text);
    }

    private void Refresh()
    {
        while (_uiActions.TryDequeue(out Action action))
        {
            try { action(); }
            catch (Exception ex) { Log.Write(_cfg.LogPath, "tray UI 回调异常：" + ex.Message); }
        }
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

        // 迷你悬浮窗复用同一份 Outcome：托盘的 UI 定时器是 1 秒一次，
        // 正好够它刷新，不需要额外的采样定时器。
        if (_mini != null && !_mini.IsDisposed)
        {
            try { _mini.Update(); }
            catch (Exception ex) { Log.Write(_cfg.LogPath, "tray 迷你窗刷新异常：" + ex.Message); }
        }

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
        GpuAdapter gp = o.Sample.Gpu?.Primary;
        if (!_paused && ae.Exists && gp != null && gp.Evaluable)
            tip += $" · 显存 {gp.DedicatedPct:F0}%";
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

        // 保护模式：危险级不受 120 秒冷却限制；警告级沿用冷却。
        // Advice 已经由 ProtectTracker 做过边沿触发与 10 分钟重复间隔，这里只负责显示。
        if (o.Advice != null)
        {
            foreach (ProtectAdvice adv in o.Advice)
            {
                if (adv.Level == PressureLevel.Critical)
                {
                    _icon.ShowBalloonTip(8000, "保护模式 · 危险", adv.Text, ToolTipIcon.Error);
                }
                else if (adv.Level == PressureLevel.Watch && AlertAllowed())
                {
                    _icon.ShowBalloonTip(8000, "保护模式 · 警告", adv.Text, ToolTipIcon.Warning);
                }
            }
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

    /// <summary>
    /// 开关迷你悬浮窗。
    ///
    /// 开着的时候它常驻屏幕右上角，只显示三样最要命的东西：
    /// 阶段、提交内存百分比、AE 内存。双击展开完整面板。
    ///
    /// 它和完整面板共用托盘后台线程产出的同一份 Outcome，不额外采样——
    /// 两份采样意味着两倍的进程枚举，而且两边数字可能对不上。
    /// </summary>
    private void ToggleMini()
    {
        if (_mini != null && !_mini.IsDisposed)
        {
            HideMini();
            return;
        }

        try
        {
            double critical = _cfg.ProtectCfg?.CommitCriticalPct ?? 90;
            MiniPanel mini = new MiniPanel(Latest, OpenPanel, HideMini, critical);
            mini.PlaceAtDefault();
            mini.Show();
            _mini = mini;
            mini.Disposed += (_, _) => _mini = null;
            _miniToggle.Checked = true;
            Log.Write(_cfg.LogPath, "tray 迷你悬浮窗已打开");
        }
        catch (Exception ex)
        {
            Log.Write(_cfg.LogPath, "tray 迷你悬浮窗打开失败：" + ex.Message);
            MessageBox.Show("迷你悬浮窗没能打开：\r\n" + ex.Message,
                "memctl", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>收掉迷你悬浮窗。托盘继续跑。</summary>
    private void HideMini()
    {
        try
        {
            if (_mini != null && !_mini.IsDisposed)
            {
                _mini.Close();
                _mini.Dispose();
            }
        }
        catch { }
        _mini = null;
        if (_miniToggle != null) _miniToggle.Checked = false;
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

            _panel = new PanelForm(_cfg, Latest, () => _gov.NotifyConfigChanged());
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
        if (Interlocked.CompareExchange(ref _manualActionBusy, 1, 0) != 0)
        {
            QueueBalloon("操作进行中", "请等当前手动操作完成后再试。", ToolTipIcon.Info);
            return;
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string title = "回收完成";
            string msg;
            ToolTipIcon icon = ToolTipIcon.Info;
            try
            {
                Sample s;
                ActionResult r;
                lock (_actionGate)
                {
                    s = new Sampler().Collect(_cfg);
                    r = new Executor().TrimAll(s, _cfg, false);
                }
                Snapshot after = Snapshot.Sample();
                msg = r.TrimmedCount == 0
                    ? "没有可回收的进程。"
                    : $"回收 {r.TrimmedCount} 个进程，可用 {s.System.AvailGB:F2} → {after.AvailGB:F2} GB。";
                Log.Write(_cfg.LogPath, "tray trim " + msg);
            }
            catch (Exception ex)
            {
                title = "回收失败";
                msg = ex.Message;
                icon = ToolTipIcon.Error;
            }
            finally { Interlocked.Exchange(ref _manualActionBusy, 0); }
            QueueBalloon(title, msg, icon);
        });
    }

    private void RunPreflight()
    {
        if (Interlocked.CompareExchange(ref _manualActionBusy, 1, 0) != 0)
        {
            QueueBalloon("操作进行中", "请等当前手动操作完成后再试。", ToolTipIcon.Info);
            return;
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string body;
            bool blocking = false;
            bool failed = false;
            try
            {
                Sample s = new Sampler().Collect(_cfg);
                List<ActionRecord> list = Preflight.Check(_cfg, s, s.AfterFX, AEPrefs.Find(_cfg));
                blocking = list.Any(x => x.Blocking);
                body = string.Join(Environment.NewLine,
                    list.Take(6).Select(x => (x.Blocking ? "[阻断] " : "[提示] ") + x.Reason));
                if (list.Count > 6) body += Environment.NewLine + $"… 另有 {list.Count - 6} 条";
            }
            catch (Exception ex)
            {
                body = ex.Message;
                failed = true;
            }
            finally { Interlocked.Exchange(ref _manualActionBusy, 0); }

            PostUi(() => MessageBox.Show(body,
                failed ? "预检失败" : blocking ? "预检：有阻断项" : "预检：可以开渲",
                MessageBoxButtons.OK,
                failed || blocking ? MessageBoxIcon.Warning : MessageBoxIcon.Information));
        });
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
    ///
    /// 走 Autostart 统一入口：托盘的任务名与命令行那条分开，
    /// 两边不再互相覆盖，标志位也各记各的。
    /// </summary>
    private void ToggleAutostart()
    {
        string exe = Application.ExecutablePath;
        _autoStart.Enabled = false;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            string error = null;
            bool registered = Autostart.IsRegistered(Autostart.Mode.Tray);

            try
            {
                if (registered)
                {
                    if (!Autostart.Remove(Autostart.Mode.Tray, out error))
                        error = error ?? "注销任务失败";
                }
                else
                {
                    if (!Autostart.Apply(Autostart.Mode.Tray, exe, out error))
                        error = error ?? "注册任务失败";
                }
            }
            catch (Exception ex) { error = ex.Message; }

            bool nowRegistered = error == null && Autostart.IsRegistered(Autostart.Mode.Tray);

            PostUi(() =>
            {
                _autoStart.Enabled = true;
                if (error == null)
                {
                    try { _cfg.UpdateSavedState(saved => saved.TrayAutostartApplied = nowRegistered); }
                    catch (Exception ex) { error = "任务已修改，但本地状态没保存成功：" + ex.Message; }
                }
                _autoStart.Checked = nowRegistered;
                if (error != null)
                    MessageBox.Show("修改自启失败：\r\n" + error,
                        "memctl", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            });
        });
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

    private void OpenIncidents()
    {
        try
        {
            Directory.CreateDirectory(_cfg.IncidentsDir);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + _cfg.IncidentsDir + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打不开取证包目录", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ── 命令行能力的托盘入口 ────────────────────────────────────
    // 全部在后台线程跑完再回 UI 线程弹窗：扫描磁盘、读偏好都可能要几秒，
    // 卡在 UI 线程上会让托盘图标停止响应。

    /// <summary>内存预算试算。用的就是 Budget.Evaluate，与命令行同一份公式。</summary>
    private void ShowBudget()
    {
        RunInBackground("内存预算", () =>
        {
            Snapshot s = Snapshot.Sample();
            BudgetReport r = Budget.Evaluate(_cfg, s, new BudgetRequest());

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("本机物理内存 " + r.TotalGB.ToString("F1") + " GB");
            sb.AppendLine("留给系统   " + r.ReserveGB.ToString("F1") + " GB");
            sb.AppendLine("能给 AE    " + r.AvailableGB.ToString("F1") + " GB");
            sb.AppendLine();
            sb.AppendLine("默认规格（1920×1080 @ 8bpc 40 层）");
            sb.AppendLine("  单帧体积  " + r.FrameMB.ToString("F1") + " MB");
            sb.AppendLine("  可缓存    " + r.CacheFrames.ToString("F0") + " 帧 / " + r.CacheSeconds.ToString("F0") + " 秒");
            sb.AppendLine("  评估      " + r.Verdict);
            sb.AppendLine("  建议      预览 1/" + r.PreviewDivisor + " 分辨率 · 并发 " + r.MaxFrames + " 路");
            sb.AppendLine();
            sb.AppendLine("按收益排序：");
            foreach (string a in r.Actions) sb.AppendLine("  · " + a);
            sb.AppendLine();
            sb.AppendLine("改规格试算用命令行：memctl budget --w=3840 --h=2160 --depth=32 --layers=80");
            return sb.ToString();
        });
    }

    /// <summary>探测 AE 安装路径。走 AePaths.Scan，与 memctl detect 同一套扫描。</summary>
    private void ShowDetect()
    {
        RunInBackground("探测 AE 安装路径", () =>
        {
            AeScanResult scan = AePaths.Scan(_cfg);
            StringBuilder sb = new StringBuilder();

            if (scan.Found.Count == 0)
            {
                sb.AppendLine("没有找到 AfterFX.exe。");
                sb.AppendLine("可能是装在移动盘/U盘，或目录层级比扫描深度更深。");
                sb.AppendLine();
                sb.AppendLine("手动指定：memctl config --ae-root \"<安装目录>\"");
                return sb.ToString();
            }

            sb.AppendLine("找到 " + scan.Found.Count + " 处安装：");
            foreach (AeLocation loc in scan.Found)
            {
                sb.AppendLine();
                sb.AppendLine("  " + loc.Exe);
                sb.AppendLine("  安装目录  " + (loc.InstallDir ?? "未知"));
                sb.AppendLine("  文件版本  " + (loc.Version ?? "读不到") + "   线索  " + loc.Source);
            }
            sb.AppendLine();
            sb.AppendLine("指定其中之一：");
            sb.AppendLine("  memctl config --ae-root \"" + (scan.Found[0].InstallDir ?? scan.Found[0].SupportFiles) + "\"");
            sb.AppendLine();
            sb.AppendLine("扫了 " + scan.DirsVisited + " 个目录，用时 " + scan.Seconds.ToString("F1") + " 秒" +
                          (scan.Truncated ? "（撞到扫描上限，结果可能不全）" : ""));
            return sb.ToString();
        });
    }

    /// <summary>预渲染清单。读的是 memctl plan --emit 生成的报告文件。</summary>
    private void ShowPlan()
    {
        RunInBackground("预渲染清单", () =>
        {
            PlanReport r = Plan.Read(_cfg);
            if (r == null)
            {
                return "还没有分析结果。\n\n" +
                       "两种做法：\n" +
                       "  memctl plan --emit            在 AE 里跑一次脚本，得到逐合成清单（准确）\n" +
                       "  memctl plan --scan=工程.aep   不打开 AE 的粗略体检（只有特征命中次数）";
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("按收益排序的预渲染清单：");
            sb.AppendLine();
            int i = 1;
            foreach (PlanComp c in Plan.Rank(r, 12))
            {
                sb.AppendLine("  " + (i++).ToString().PadLeft(2) + ". " + c.name);
                sb.AppendLine("      权重 " + c.weight.ToString("F1") +
                              "   图层 " + c.layers + "   效果 " + c.effects +
                              "   引用 " + c.used);
            }
            sb.AppendLine();
            sb.AppendLine("只有被其它合成引用的才值得整体预渲染——根合成预渲染等于把成片再压一遍。");
            sb.AppendLine("完整清单用命令行：memctl plan");
            return sb.ToString();
        });
    }

    /// <summary>导出诊断报告。生成的文件和命令行 memctl diag 是同一份。</summary>
    private void ExportDiag()
    {
        RunInBackground("导出诊断报告", () =>
        {
            string text = Diag.Build(_cfg);
            Directory.CreateDirectory(_cfg.ToolDir);
            string path = Path.Combine(_cfg.ToolDir,
                "diag-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
            File.WriteAllText(path, text, new UTF8Encoding(true));
            return "已生成诊断报告：\n\n" + path + "\n\n" +
                   "大小 " + new FileInfo(path).Length + " 字节\n" +
                   "只含路径与数值，不含文件内容，可以直接转发。";
        });
    }

    /// <summary>
    /// 后台跑一段可能很慢的活，做完再回 UI 线程弹窗。
    /// 返回值就是要显示的正文；异常会被兜住并显示出来。
    /// </summary>
    private void RunInBackground(string title, Func<string> work)
    {
        if (Interlocked.CompareExchange(ref _manualActionBusy, 1, 0) != 0)
        {
            QueueBalloon("操作进行中", "请等当前手动操作完成后再试。", ToolTipIcon.Info);
            return;
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            string body;
            bool failed = false;
            try { body = work(); }
            catch (Exception ex) { body = ex.Message; failed = true; }
            finally { Interlocked.Exchange(ref _manualActionBusy, 0); }

            PostUi(() => MessageBox.Show(body, title,
                MessageBoxButtons.OK,
                failed ? MessageBoxIcon.Warning : MessageBoxIcon.Information));
        });
    }

    private void ExitApp()
    {
        _running = false;
        _ui.Stop();
        try { _panel?.Dispose(); } catch { }
        try { _mini?.Dispose(); } catch { }
        try { _showEvent?.Dispose(); } catch { }
        _icon.Visible = false;
        _icon.Dispose();
        foreach (Icon icon in _icons.Values) icon.Dispose();
        ExitThread();
    }

    private void BuildIcons()
    {
        _icons[Phase.Idle] = Make(Color.FromArgb(140, 146, 158));
        _icons[Phase.Launching] = Make(Palette.Amber);
        _icons[Phase.Steady] = Make(Palette.Green);
        _icons[Phase.Caching] = Make(Palette.Blue);
        _icons[Phase.Rendering] = Make(Palette.Red);
    }

    /// <summary>
    /// 生成托盘图标。
    ///
    /// 一次画出 16/20/24/32/48 五个尺寸塞进同一个 Icon：Windows 会按当前
    /// 缩放比例挑最合适的那一档。只给 16x16 的话，125% 屏上会被放大，
    /// 圆点边缘发虚——这是通知区域图标最常见的糊法。
    /// </summary>
    private static Icon Make(Color color)
    {
        int[] sizes = { 16, 20, 24, 32, 48 };

        // 手工拼 ICO：ICONDIR + 若干 ICONDIRENTRY + 每张 PNG 图。
        // 用 PNG 压缩而不是 BMP，48x48 那张 BMP 有 9 KB，PNG 只要几百字节。
        using MemoryStream pngs = new MemoryStream();
        List<(int size, int offset, int length)> entries = new List<(int, int, int)>();

        foreach (int size in sizes)
        {
            using Bitmap bmp = new Bitmap(size, size);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                // 圆心留出 1/16 边距，避免贴边被系统裁掉
                float inset = size / 16f;
                float d = size - inset * 2;
                using SolidBrush b = new SolidBrush(color);
                g.FillEllipse(b, inset, inset, d, d);
                // 深色描边：在浅色任务栏上也能看清轮廓
                using Pen p = new Pen(Color.FromArgb(140, Color.Black), Math.Max(1f, size / 16f));
                g.DrawEllipse(p, inset, inset, d, d);
            }

            using MemoryStream ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            byte[] bytes = ms.ToArray();

            int offset = (int)pngs.Position;
            pngs.Write(bytes, 0, bytes.Length);
            entries.Add((size, offset, bytes.Length));
        }

        byte[] pngData = pngs.ToArray();

        using MemoryStream ico = new MemoryStream();
        using BinaryWriter w = new BinaryWriter(ico);

        // ICONDIR
        w.Write((ushort)0);              // reserved
        w.Write((ushort)1);              // type: 1 = icon
        w.Write((ushort)entries.Count);

        // ICONDIRENTRY[]
        int dataStart = 6 + 16 * entries.Count;
        foreach (var e in entries)
        {
            w.Write((byte)(e.size >= 256 ? 0 : e.size));
            w.Write((byte)(e.size >= 256 ? 0 : e.size));
            w.Write((byte)0);            // 调色板数
            w.Write((byte)0);            // reserved
            w.Write((ushort)1);          // color planes
            w.Write((ushort)32);         // 位深
            w.Write(e.length);
            w.Write(dataStart + e.offset);
        }

        w.Write(pngData);
        w.Flush();

        ico.Position = 0;
        return new Icon(ico);
    }

    private static string Clip(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
