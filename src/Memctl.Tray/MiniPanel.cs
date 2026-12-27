using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using memctl.Core;
using memctl.Probe;

namespace memctl.tray;

/// <summary>
/// 迷你悬浮窗。
///
/// 为什么要有它：完整面板信息量很大（六张卡片 + 高级设置），剪片的时候挡住屏幕不合适；
/// 但"提交内存快满了"这种事又必须一眼看见。所以拆成两层：
/// 这个小条只放三样最要命的东西，其余仍在完整面板里。
///
/// 设计上刻意做得很小（约 210×64），并且默认贴在屏幕右上角——
/// 那是任务栏之外最不碍事的位置。
///
/// 实现要点：
/// 1) 整个窗口自绘（FormBorderStyle.None + 自绘背景）。系统标题栏在这么小的窗口上
///    既占地方又没法做圆角。
/// 2) 用 WS_EX_TOOLWINDOW 隐藏任务栏按钮——它不该在任务栏上占一个位置。
/// 3) 可拖动，拖到屏幕边缘自动吸附并对齐。松手后记住位置。
/// 4) 双击展开完整面板；右上角 × 收起自己（托盘仍在跑）。
/// 5) 透明度可调但默认不透明：半透明在深色底上会跟 AE 的界面糊在一起。
/// </summary>
internal sealed class MiniPanel : Form
{
    private readonly Func<Outcome> _latest;
    private readonly Action _onExpand;
    private readonly Action _onHide;

    /// <summary>
    /// 提交内存危险线。构造时从配置里取一次——和保护模式用的是同一个阈值，
    /// 这样小条变红和完整面板变红的时机完全一致。
    /// </summary>
    private readonly double _commitCriticalPct;

    // 三块读数
    private string _commitText = "--";
    private double _commitPct;
    private string _phaseText = "";
    private Color _phaseColor = Palette.Mute;
    private string _aeText = "";
    private string _availText = "";

    /// <summary>危险状态：提交内存过了危险线，整条描边转红。</summary>
    private bool _danger;

    /// <summary>当前贴在哪一侧。吸附时决定窗口往左还是往右靠。</summary>
    private Edge _edge = Edge.Right;

    private enum Edge { Left, Right }

    /// <summary>拖动起点。存屏幕坐标而不是控件坐标，跨 DPI 也不会跳。</summary>
    private Point _dragStart;
    private bool _dragging;

    /// <summary>悬停时高亮「×」。</summary>
    private bool _closeHot;

    /// <summary>悬停时高亮整条（提示可以拖）。</summary>
    private bool _bodyHot;

    public MiniPanel(Func<Outcome> latest, Action onExpand, Action onHide, double commitCriticalPct)
    {
        _latest = latest;
        _onExpand = onExpand;
        _onHide = onHide;
        _commitCriticalPct = commitCriticalPct;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Palette.Bg;

        Size = new Size(MiniLayout.Width, MiniLayout.Height);
        MinimumSize = new Size(MiniLayout.Width, MiniLayout.Height);
        MaximumSize = new Size(MiniLayout.Width, MiniLayout.Height);

        // 不参与 Alt+Tab，也不进任务栏
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;

        // 圆角要靠 Region，WinForms 没有原生圆角窗体
        UpdateRegion();

        MouseDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseUp += OnMouseUp;
        MouseDoubleClick += (_, _) => _onExpand?.Invoke();
        MouseEnter += (_, _) => { _bodyHot = true; Invalidate(); };
        MouseLeave += (_, _) => { _bodyHot = false; _closeHot = false; Invalidate(); };

        // 句柄建好之后才能改扩展样式
        HandleCreated += (_, _) => ApplyToolWindowStyle();
    }

    /// <summary>
    /// 给窗口加上 WS_EX_TOOLWINDOW。
    ///
    /// ShowInTaskbar = false 已经能把它从任务栏去掉，但 Alt+Tab 列表里仍会出现。
    /// 改扩展样式是唯一可靠的办法——ShowInTaskbar 在窗体句柄创建后设置不生效。
    /// </summary>
    private void ApplyToolWindowStyle()
    {
        try
        {
            const int GWL_EXSTYLE = -20;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            const int WS_EX_APPWINDOW = 0x00040000;

            IntPtr h = Handle;
            int ex = Native.GetWindowLong(h, GWL_EXSTYLE);
            if (ex == 0) return;

            // 去掉 APPWINDOW（否则任务栏强制显示）、加上 TOOLWINDOW（不进 Alt+Tab）
            ex &= ~WS_EX_APPWINDOW;
            ex |= WS_EX_TOOLWINDOW;
            Native.SetWindowLong(h, GWL_EXSTYLE, ex);
        }
        catch { }
    }

    /// <summary>无边框窗口要用 Region 才能有圆角，否则 Windows 会把四角抠成方块。</summary>
    private void UpdateRegion()
    {
        using GraphicsPath path = UiKit.Round(new RectangleF(0, 0, Width, Height), MiniLayout.CornerRadius);
        Region = new Region(path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        RectangleF body = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);

        // 背景：卡片色，危险时淡淡地铺一层红味（不用饱和红底，太跳）
        Color bg = _danger ? Palette.RedSoft : Palette.Card;
        using (GraphicsPath path = UiKit.Round(body, MiniLayout.CornerRadius))
        using (SolidBrush b = new SolidBrush(bg))
            g.FillPath(b, path);

        // 描边：平时几乎看不见，悬停或危险时才明显
        Color border = _danger ? Palette.Red
                    : (_bodyHot ? Palette.Line : Palette.Track);
        using (GraphicsPath path = UiKit.Round(body, MiniLayout.CornerRadius))
        using (Pen pen = new Pen(border, _danger || _bodyHot ? 1.4f : 1f))
            g.DrawPath(pen, path);

        int pad = MiniLayout.Pad;

        // ── 顶行：阶段圆点 + 阶段名 + 关闭按钮 ──
        int dotSize = MiniLayout.DotSize;
        using (SolidBrush b = new SolidBrush(_phaseColor))
            g.FillEllipse(b, pad, 13, dotSize, dotSize);

        TextRenderer.DrawText(g, _phaseText, UiKit.Strong,
            new Rectangle(pad + dotSize + 7, 8, Width - pad * 2 - dotSize - 7 - 16, 18),
            _danger ? Palette.Red : Palette.Fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        // 关闭按钮：悬停时才显出底色，平时只有一个淡淡的 ×
        const int closeSize = 16;
        int closeX = Width - pad - closeSize;
        Rectangle closeRect = new Rectangle(closeX, 7, closeSize, closeSize);
        if (_closeHot)
        {
            using SolidBrush b = new SolidBrush(Palette.RedSoft);
            g.FillEllipse(b, closeRect);
        }
        TextRenderer.DrawText(g, "×", UiKit.Base, closeRect,
            _closeHot ? Palette.Red : Palette.Mute,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        // ── 中行：提交内存百分比 + 细进度条 ──
        // 横向空间的分配见 Core 的 MiniLayout：左边 30px 给「提交」标签，
        // 44px 给百分比，剩下的都给进度条，右边 52px 给「可用 4.6G」。
        // 进度条至少要 40px 才看得出比例——窄成一小段就只是个装饰。
        TextRenderer.DrawText(g, "提交", UiKit.Base,
            new Rectangle(MiniLayout.CommitLabelX, 30, 30, 16),
            Palette.Dim, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        TextRenderer.DrawText(g, _commitText, UiKit.Strong,
            new Rectangle(MiniLayout.CommitValueX, 30, MiniLayout.CommitValueWidth, 16),
            _danger ? Palette.Red : Palette.Fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        int barX = MiniLayout.BarX;
        int barW = MiniLayout.BarWidth;
        if (barW > 24)
        {
            RectangleF track = new RectangleF(barX, MiniLayout.BarY, barW, MiniLayout.BarHeight);
            using (GraphicsPath p = UiKit.Round(track, MiniLayout.BarHeight / 2f))
            using (SolidBrush b = new SolidBrush(Palette.Track))
                g.FillPath(b, p);

            double pct = Math.Clamp(_commitPct, 0, 100);
            float w = (float)(barW * pct / 100.0);
            if (w > 0)
            {
                if (w < MiniLayout.BarHeight) w = MiniLayout.BarHeight;   // 极小也要看得见
                RectangleF fill = new RectangleF(barX, MiniLayout.BarY,
                    Math.Min(w, barW), MiniLayout.BarHeight);
                using (GraphicsPath p = UiKit.Round(fill, MiniLayout.BarHeight / 2f))
                using (SolidBrush b = new SolidBrush(_danger ? Palette.Red : Palette.Blue))
                    g.FillPath(b, p);
            }
        }

        TextRenderer.DrawText(g, "可用", UiKit.Base,
            new Rectangle(MiniLayout.AvailLabelX, 30, 22, 16),
            Palette.Dim, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, _availText, UiKit.Base,
            new Rectangle(MiniLayout.AvailValueX, 30, 30, 16),
            Palette.Fg, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        // ── 底行：AE 内存 ──
        TextRenderer.DrawText(g, _aeText, UiKit.Base,
            new Rectangle(pad, 45, Width - pad * 2, 16),
            Palette.Dim, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    /// <summary>
    /// 刷新读数。由托盘的 UI 定时器调用。
    ///
    /// 方法名不叫 Update：Control 已经有 Update() 了，同名会遮蔽基类成员，
    /// 编译器会警告，而且以后想调基类的刷新就得先写 base.Update()，容易忘。
    /// </summary>
    public void RefreshReadings()
    {
        Outcome o = _latest?.Invoke();
        if (o?.Sample == null) { Invalidate(); return; }

        Snapshot s = o.Sample.System;
        _commitPct = s.CommitPct;
        _commitText = s.CommitPct.ToString("F0") + "%";
        _availText = s.AvailGB.ToString("F1") + "G";

        AeSignals ae = o.Sample.AfterFX;
        if (ae != null && ae.Exists)
        {
            _phaseText = PhaseNames.Text(o.Phase);
            _phaseColor = PhaseColor(o.Phase);
            _aeText = "AE " + ae.PrivateMB.ToString("F0") + " MB 私有 · " +
                      ae.WorkingSetMB.ToString("F0") + " MB 常驻";
        }
        else
        {
            _phaseText = "AE 未运行";
            _phaseColor = Palette.Mute;
            _aeText = "后台进程受控中 · " + o.Sample.Procs.Count + " 个进程";
        }

        // 危险线取自配置，和保护模式用的是同一个阈值
        _danger = _commitCriticalPct > 0 && s.CommitPct >= _commitCriticalPct;

        Invalidate();
    }

    /// <summary>阶段对应的圆点颜色。和面板里的取值保持一致。</summary>
    private static Color PhaseColor(Phase p) => p switch
    {
        Phase.Launching => Palette.Amber,
        Phase.Steady => Palette.Green,
        Phase.Caching => Palette.Blue,
        Phase.Rendering => Palette.Red,
        _ => Palette.Mute
    };

    // ── 拖动与吸附 ──

    private void OnMouseDown(object sender, MouseEventArgs e)
    {
        // 点在关闭按钮上不触发拖动
        Rectangle closeRect = new Rectangle(Width - 12 - 16, 7, 16, 16);
        if (closeRect.Contains(e.Location))
        {
            _onHide?.Invoke();
            return;
        }

        _dragging = true;
        _dragStart = Cursor.Position;
        Capture = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        // 关闭按钮悬停高亮
        Rectangle closeRect = new Rectangle(Width - 12 - 16, 7, 16, 16);
        bool hot = closeRect.Contains(e.Location);
        if (hot != _closeHot) { _closeHot = hot; Invalidate(); }

        if (!_dragging) return;

        Point now = Cursor.Position;
        int dx = now.X - _dragStart.X;
        int dy = now.Y - _dragStart.Y;
        Location = new Point(Left + dx, Top + dy);
        _dragStart = now;
    }

    private void OnMouseUp(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Capture = false;
        SnapToEdge();
    }

    /// <summary>
    /// 拖完之后贴到最近的屏幕边缘。
    ///
    /// 贴边而不是停在随手放的地方，是为了让它永远不挡事——
    /// 用户不会记得自己把它放哪了，但一定记得它在右上角。
    /// </summary>
    private void SnapToEdge()
    {
        Rectangle wa = Screen.FromControl(this).WorkingArea;
        int margin = MiniLayout.EdgeMargin;

        bool leftHalf = Left + Width / 2 < wa.Left + wa.Width / 2;
        _edge = leftHalf ? Edge.Left : Edge.Right;

        int x = leftHalf ? wa.Left + margin : wa.Right - Width - margin;
        int y = Math.Clamp(Top, wa.Top + margin, wa.Bottom - Height - margin);

        Location = new Point(x, y);
    }

    /// <summary>贴到指定屏幕的右上角。第一次显示时用。</summary>
    public void PlaceAtDefault(Screen screen = null)
    {
        screen ??= Screen.PrimaryScreen;
        if (screen == null) return;
        Rectangle wa = screen.WorkingArea;
        _edge = Edge.Right;
        Location = new Point(wa.Right - Width - MiniLayout.DefaultMargin,
                            wa.Top + MiniLayout.DefaultMargin);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateRegion();
    }
}
