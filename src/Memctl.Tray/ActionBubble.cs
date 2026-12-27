using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using memctl.Core;

namespace memctl.tray;

/// <summary>
/// 动作气泡。
///
/// **为什么要自己画，不用系统的 ShowBalloonTip。**
///
/// 系统气泡（NotifyIcon.ShowBalloonTip）是 Windows 原生的通知样式，
/// 看起来统一，但它**不能带按钮**——只能显示文字，用户想动手就得
/// 自己去找菜单。对不太会用工具的人来说，看到一句"建议降低并发路数"
/// 然后不知道去哪改，等于没提示。
///
/// 所以这里自绘一个：贴着屏幕右下角弹出来，圆角卡片，跟系统通知一个观感，
/// 但底下是真正能点的按钮。点一下就改，改完立刻能看到效果。
///
/// 几个实现要点：
/// 1) 整个窗口自绘（无边框 + Region 圆角），跟迷你悬浮窗同一套做法。
/// 2) 一次只显示一个。新的来了就替换旧的，不排队——排队的通知会过期，
///    用户看到的是一条已经没意义的建议。
/// 3) 自动消失，但**鼠标悬停时不消失**——用户正在读的时候不能把它抽走。
/// 4) 做不了的动作不放按钮，但要在正文里说明原因。用户会想"为什么没有
///    那个按钮"，不解释就变成 bug 了。
/// </summary>
internal sealed class ActionBubble : Form
{
    private readonly Actions.Suggestion _suggestion;
    private readonly Action<string> _onAction;
    /// <summary>用户点了"以后别提醒"。回调参数是这条建议的标识。</summary>
    private readonly Action<string> _onReject;

    private readonly List<Button> _buttons = new();
    /// <summary>做不了的动作及原因。要显示给用户。</summary>
    private readonly List<string> _blocked = new();

    /// <summary>鼠标悬停时暂停自动消失。</summary>
    private bool _hover;

    private readonly System.Windows.Forms.Timer _timer;

    /// <summary>自动消失的毫秒数。用户读文字需要时间，给得比系统气泡长。</summary>
    private const int AutoHideMs = 20000;

    public ActionBubble(Actions.Suggestion suggestion, Action<string> onAction, Action<string> onReject)
    {
        _suggestion = suggestion;
        _onAction = onAction;
        _onReject = onReject;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        TopMost = true;      // 通知就该在别的窗口上面，不然用户看不到
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Palette.Bg;

        BuildButtons();
        LayoutContent();

        UpdateRegion();
        PositionNearTray();

        MouseEnter += (_, _) => { _hover = true; };
        MouseLeave += (_, _) => { _hover = false; };
        MouseDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseUp += OnMouseUp;

        _timer = new System.Windows.Forms.Timer { Interval = 500 };
        _timer.Tick += (_, _) =>
        {
            // 悬停时不自动消失：用户正在读的时候把它抽走是最烦人的
            if (_hover) return;
            _timer.Stop();
            Close();
        };
        _timer.Start();

        HandleCreated += (_, _) => ApplyToolWindowStyle();
    }

    /// <summary>建按钮。做不到的动作不放按钮，但记下原因。</summary>
    private void BuildButtons()
    {
        foreach (Actions.Action act in _suggestion.Actions)
        {
            string blocked = act.BlockReason();
            if (blocked != null)
            {
                _blocked.Add(act.Label + "：" + blocked);
                continue;
            }

            Button b = new Button
            {
                Text = act.Label,
                FlatStyle = FlatStyle.Flat,
                BackColor = act.Primary ? Palette.Blue : Palette.Track,
                ForeColor = act.Primary ? Color.White : Palette.Fg,
                AutoSize = false,
                Height = UiKit.Px(30),
                Cursor = Cursors.Hand,
                Font = UiKit.Base,
                TextAlign = ContentAlignment.MiddleCenter,
                TabStop = true
            };
            // FlatStyle 的按钮没有边框，在浅底上会和卡片糊在一起
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = act.Primary ? Palette.Blue : Palette.Line;
            b.FlatAppearance.MouseOverBackColor = act.Primary ? Palette.Blue : Palette.Card;

            b.Tag = act;
            b.Click += OnButtonClick;

            _buttons.Add(b);
            Controls.Add(b);
        }
    }

    /// <summary>
    /// 排版：算正文高度、排按钮、定窗口大小。
    ///
    /// 按钮怎么摆由 Core 的 BubbleLayout 算——那段是纯函数，自检能直接验。
    /// 这里只负责把算出来的坐标套到控件上，以及量文字。
    /// </summary>
    private void LayoutContent()
    {
        int pad = UiKit.Px(16);
        int width = UiKit.Px(400);
        int bodyW = width - pad * 2;

        int bodyH = MeasureHeight(_suggestion.Body, UiKit.Base, bodyW);

        int y = pad + UiKit.Px(24);

        // 被跳过的动作逐条列出来
        int blockedH = 0;
        foreach (string note in _blocked)
            blockedH += MeasureHeight(note, UiKit.Base, bodyW - UiKit.Px(12)) + UiKit.Px(4);

        // 按钮区：按文字宽度排，排不下就换行
        int btnY = y + bodyH + (blockedH > 0 ? UiKit.Px(8) + blockedH : 0) + UiKit.Px(12);

        List<int> widths = new List<int>();
        foreach (Button b in _buttons)
            widths.Add(MeasureWidth(b.Text, UiKit.Base) + UiKit.Px(24));

        List<BubbleLayout.Placed> placed = BubbleLayout.Arrange(
            widths, bodyW, pad, btnY, UiKit.Px(30), UiKit.Px(8), UiKit.Px(8));

        for (int i = 0; i < _buttons.Count && i < placed.Count; i++)
        {
            BubbleLayout.Placed p = placed[i];
            _buttons[i].SetBounds(p.X, p.Y, p.Width, p.Height);
        }

        int height = BubbleLayout.TotalHeight(placed, btnY, UiKit.Px(30), pad);
        Size = new Size(width, height);
    }

    /// <summary>
    /// 量一段文字在给定宽度下需要的高度（像素）。
    ///
    /// 用离屏 bitmap 的 Graphics 来量——Graphics.MeasureString 支持换行，
    /// 而 TextRenderer.MeasureText 没有"按宽度折行"的测法（它只有单行版本）。
    /// 离屏 bitmap 的开销是一次性的（1×1 像素），量完就扔。
    /// </summary>
    private static int MeasureHeight(string text, Font font, int width)
    {
        try
        {
            using Bitmap bmp = new Bitmap(1, 1);
            using Graphics g = Graphics.FromImage(bmp);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            SizeF sz = g.MeasureString(text, font, width, StringFormat.GenericTypographic);
            int h = (int)Math.Ceiling(sz.Height);
            return h <= 0 ? 16 : h;
        }
        catch { return 16; }
    }

    /// <summary>量一段文字单行显示的宽度（像素）。</summary>
    private static int MeasureWidth(string text, Font font)
    {
        try
        {
            using Bitmap bmp = new Bitmap(1, 1);
            using Graphics g = Graphics.FromImage(bmp);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            return (int)Math.Ceiling(g.MeasureString(text, font).Width);
        }
        catch { return 80; }
    }

    private void OnButtonClick(object sender, EventArgs e)
    {
        if (sender is not Button b) return;
        if (b.Tag is not Actions.Action act) return;

        _timer.Stop();

        // 用户明确说"以后别提醒"——这条要真记下来。
        // 一个只能被动接受的提醒，用户第二次就会去关掉整个通知，
        // 那连真警报也收不到了。
        if (act.IsReject)
        {
            try { _onReject?.Invoke(_suggestion.Key); }
            catch { }
            _onAction?.Invoke("好，以后不再提这条。");
            Close();
            return;
        }

        string message;
        try
        {
            message = act.Run?.Invoke() ?? "已完成。";
        }
        catch (Exception ex)
        {
            message = "执行失败：" + Errors.Friendly(ex);
        }
        _onAction?.Invoke(act.Label + "：\n" + message);
        Close();
    }

    /// <summary>贴到屏幕右下角、任务栏上方——托盘图标大致在那个方向。</summary>
    private void PositionNearTray()
    {
        Rectangle wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1040);
        Location = new Point(wa.Right - Width - UiKit.Px(16), wa.Bottom - Height - UiKit.Px(16));
    }

    private void UpdateRegion()
    {
        using GraphicsPath path = UiKit.Round(new RectangleF(0, 0, Width, Height), UiKit.Px(10));
        Region = new Region(path);
    }

    /// <summary>跟迷你窗一样，不进 Alt+Tab。</summary>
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
            ex &= ~WS_EX_APPWINDOW;
            ex |= WS_EX_TOOLWINDOW;
            Native.SetWindowLong(h, GWL_EXSTYLE, ex);
        }
        catch { }
    }

    // ── 拖动 ──
    private Point _dragStart;
    private bool _dragging;

    private void OnMouseDown(object sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _dragging = true;
            _dragStart = new Point(Cursor.Position.X - Left, Cursor.Position.Y - Top);
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        Location = new Point(Cursor.Position.X - _dragStart.X, Cursor.Position.Y - _dragStart.Y);
    }

    private void OnMouseUp(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        // 拖出屏幕就拉回来——气泡被拖丢了用户就找不到了
        Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        if (Left < wa.Left) Left = wa.Left;
        if (Top < wa.Top) Top = wa.Top;
        if (Right > wa.Right) Left = wa.Right - Width;
        if (Bottom > wa.Bottom) Top = wa.Bottom - Height;
    }

    /// <summary>
    /// 背景。
    ///
    /// 刻意不调 base.OnPaintBackground：那个默认实现会用 BackColor 把整个
    /// 客户区填满方块，而气泡是圆角的——填出来的方角会露在 Region 外面，
    /// 看起来像个方块贴了个圆角贴图。
    ///
    /// 什么都不做即可：Region 已经把圆角外的部分裁掉了，露不出来。
    /// </summary>
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // 留空，理由见上。
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // 必须先调 base：WinForms 的绘制流程靠它把 Paint 事件转发给子控件，
        // 不调的话底下的按钮一个都画不出来（它们是真实的 Button 子控件，
        // 不是自绘的）。这一步不能省。
        base.OnPaint(e);

        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        RectangleF body = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (GraphicsPath path = UiKit.Round(body, UiKit.Px(10)))
        using (SolidBrush b = new SolidBrush(Palette.Card))
            g.FillPath(b, path);

        using (GraphicsPath path = UiKit.Round(body, UiKit.Px(10)))
        using (Pen pen = new Pen(Palette.Line, 1f))
            g.DrawPath(pen, path);

        int pad = UiKit.Px(16);

        // ── 标题 ──
        TextRenderer.DrawText(g, _suggestion.Title, UiKit.Strong,
            new Rectangle(pad, pad, Width - pad * 2 - UiKit.Px(24), UiKit.Px(22)),
            Palette.Fg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        // ── 关闭 × ──
        TextRenderer.DrawText(g, "×", UiKit.Base,
            new Rectangle(Width - pad - UiKit.Px(20), pad - UiKit.Px(2), UiKit.Px(20), UiKit.Px(20)),
            Palette.Mute, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        // ── 正文（自动换行）──
        int bodyY = pad + UiKit.Px(24);
        int bodyW = Width - pad * 2;
        int bodyH = MeasureHeight(_suggestion.Body, UiKit.Base, bodyW);

        TextRenderer.DrawText(g, _suggestion.Body, UiKit.Base,
            new Rectangle(pad, bodyY, bodyW, bodyH),
            Palette.Dim, TextFormatFlags.Left | TextFormatFlags.WordBreak);

        // ── 做不了的动作及原因 ──
        int y = bodyY + bodyH + UiKit.Px(8);
        foreach (string note in _blocked)
        {
            int h = MeasureHeight(note, UiKit.Base, bodyW - UiKit.Px(12));
            TextRenderer.DrawText(g, "· " + note, UiKit.Base,
                new Rectangle(pad, y, bodyW - UiKit.Px(12), h),
                Palette.Mute, TextFormatFlags.Left | TextFormatFlags.WordBreak);
            y += h + UiKit.Px(4);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer?.Stop();
            _timer?.Dispose();
            foreach (Button b in _buttons) b.Dispose();
        }
        base.Dispose(disposing);
    }
}
