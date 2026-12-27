using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;
using memctl.Core;
using memctl.Probe;

namespace memctl.tray;

/// <summary>
/// 面板配色。全部按规格书写死，不从系统主题取色：
/// 这一屏是用来"扫一眼确认状态"的，颜色一多就没了重点，只剩装饰。
///
/// 为什么是浅色而且柔和：
/// 1) 浅色。AE 2024 之后的界面是深色，但**这个面板是独立窗口**，
///    不贴在 AE 的界面上，而是浮在桌面上——深色面板在浅色桌面上会很跳。
///    而且浅色底上的数字更接近"仪表盘"而不是"控制台"，扫一眼更轻松。
/// 2) 柔和。纯白卡片 + 纯黑文字是最刺眼的一种搭配，长时间看很累。
///    这里把底色压成暖灰、正文压成深灰而不是纯黑、边框再淡一档，
///    整体对比度降下来，看着像纸而不是像屏幕。
/// 3) 状态色降饱和。饱和度拉满的红绿在浅底上很跳，
///    这里的红是"陶土红"而不是"警报红"——照样一眼能分辨，但不刺眼。
/// </summary>
internal static class Palette
{
    // 底色层次：页面 → 卡片 → 轨道。
    // 卡片比页面亮一点点（不是纯白），轨道比卡片略深一点。
    // 三层都带一点暖调，避免冷灰带来的"机房感"。
    public static readonly Color Bg = Color.FromArgb(0xF4, 0xF2, 0xEE);
    public static readonly Color Card = Color.FromArgb(0xFC, 0xFB, 0xF9);
    public static readonly Color Line = Color.FromArgb(0xE7, 0xE3, 0xDC);
    public static readonly Color Track = Color.FromArgb(0xEE, 0xEA, 0xE3);

    // 文字层次：正文 → 次要 → 最弱。
    // 正文用深灰（#3A3936）而不是纯黑：纯黑在浅底上边缘太硬。
    public static readonly Color Fg = Color.FromArgb(0x3A, 0x39, 0x36);
    public static readonly Color Dim = Color.FromArgb(0x74, 0x71, 0x6B);
    public static readonly Color Mute = Color.FromArgb(0xA3, 0x9E, 0x96);

    // 状态色。饱和度都压了一档——浅底上要的是"能分辨"而不是"能看见"。
    public static readonly Color Blue = Color.FromArgb(0x5B, 0x8C, 0xC4);
    public static readonly Color Green = Color.FromArgb(0x5C, 0x9E, 0x74);
    public static readonly Color Amber = Color.FromArgb(0xC0, 0x92, 0x43);
    public static readonly Color Red = Color.FromArgb(0xC9, 0x63, 0x5E);

    // 标签底色：同一色相淡淡地铺一层，只留一点色味。
    public static readonly Color BlueSoft = Color.FromArgb(0xEC, 0xF1, 0xF7);
    public static readonly Color GreenSoft = Color.FromArgb(0xED, 0xF4, 0xEF);
    public static readonly Color AmberSoft = Color.FromArgb(0xF9, 0xF3, 0xE6);
    public static readonly Color RedSoft = Color.FromArgb(0xFA, 0xEE, 0xEC);
}

/// <summary>
/// 字体与绘制小工具。字体用点数（pt）创建，GDI+ 会按屏幕 DPI 换算成像素，
/// 所以高分屏上字号自动变大，不需要每个 DPI 造一份。
///
/// 字体族写的是 "Microsoft YaHei UI"：面板正文全是中文，Segoe UI 没有中文字形，
/// 会 fallback 到系统默认中文字体（多半是宋体），细笔画在深色底上会发虚。
/// 雅黑在 Windows 7 之后都是随系统装的，中文与西文都有专门的字形。
/// </summary>
internal static class UiKit
{
    /// <summary>正文 9.5pt。规格书要求全篇统一，只在标题上换字重。</summary>
    public static readonly Font Base = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);

    /// <summary>卡片标题 9pt 加粗。</summary>
    public static readonly Font Title = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold, GraphicsUnit.Point);

    public static readonly Font Strong = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold, GraphicsUnit.Point);

    /// <summary>
    /// 设计像素（96 DPI 下的数值）。
    ///
    /// 缩放交给 WinForms 的 AutoScaleMode.Dpi，这里只写设计值：
    /// 自己乘 DPI 会双重放大，而且 Graphics.FromHwnd(0) 在 PerMonitorV2 进程里
    /// 报的还是系统 DPI（本机 125% 却返回 96），第一版就是这么把中文键挤成两行的。
    /// </summary>
    public static int Px(int logical) => logical;

    /// <summary>圆角矩形路径。半径会被高度夹住，免得在细条上画出畸形。</summary>
    public static GraphicsPath Round(RectangleF r, float radius)
    {
        GraphicsPath path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 1f)
        {
            path.AddRectangle(r);
            return path;
        }

        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>
/// 自绘进度条。刻意不用 ProgressBar：那个控件在 6px 高度下只剩几个方块，
/// 颗粒感很重，轨道色和圆角也改不了。这里只画一条圆角轨道 + 圆角填充。
/// </summary>
internal sealed class Bar : Control
{
    private double _pct;
    private bool _hot;

    public Bar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Palette.Card;
        Height = Math.Max(5, UiKit.Px(6));
        TabStop = false;
    }

    public void Set(double pct, bool hot)
    {
        double v = double.IsNaN(pct) || double.IsInfinity(pct) ? 0 : Math.Max(0, Math.Min(100, pct));
        if (Math.Abs(v - _pct) < 0.05 && hot == _hot) return;
        _pct = v;
        _hot = hot;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        float h = Height;
        float r = h / 2f;
        using (GraphicsPath track = UiKit.Round(new RectangleF(0, 0, Width, h), r))
        using (SolidBrush tb = new SolidBrush(Palette.Track))
            g.FillPath(tb, track);

        if (_pct <= 0) return;

        // 极小的百分比也要看得见，所以填充宽度不小于一个端帽
        float w = (float)(Width * _pct / 100.0);
        if (w < h) w = h;
        if (w > Width) w = Width;

        using GraphicsPath fill = UiKit.Round(new RectangleF(0, 0, w, h), r);
        using SolidBrush fb = new SolidBrush(_hot ? Palette.Red : Palette.Blue);
        g.FillPath(fb, fill);
    }
}

/// <summary>阶段圆点。8px 实心圆，只有颜色变，不给文字上色。</summary>
internal sealed class Dot : Control
{
    private Color _color = Palette.Mute;

    public Dot()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Palette.Card;
        int dot = Math.Max(8, UiKit.Px(8));
        Size = new Size(dot, dot);
        TabStop = false;
    }

    public void Set(Color color)
    {
        if (color.ToArgb() == _color.ToArgb()) return;
        _color = color;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.Clear(BackColor);
        int d = Math.Min(Width, Height);
        using SolidBrush b = new SolidBrush(_color);
        e.Graphics.FillEllipse(b, 0, 0, d - 1, d - 1);
    }
}

/// <summary>
/// 体检项的等级标签：浅底 + 同色字 + 小圆角。
/// 宽度按实测文字算，中英文混排时才不会一边留白一边挤。
/// </summary>
internal sealed class Badge : Control
{
    private string _text = "";
    private Color _fg = Palette.Dim;
    private Color _bg = Palette.Track;

    public Badge()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Palette.Card;
        Font = UiKit.Base;
        TabStop = false;
        Height = Math.Max(18, UiKit.Px(20));
        Width = UiKit.Px(34);
    }

    public void Set(string text, GuardLevel level)
    {
        _text = text ?? "";
        switch (level)
        {
            case GuardLevel.Fatal: _fg = Palette.Red; _bg = Palette.RedSoft; break;
            case GuardLevel.Warn: _fg = Palette.Amber; _bg = Palette.AmberSoft; break;
            case GuardLevel.Info: _fg = Palette.Blue; _bg = Palette.BlueSoft; break;
            default: _fg = Palette.Green; _bg = Palette.GreenSoft; break;
        }

        int pad = Math.Max(6, UiKit.Px(8));
        Size measured = TextRenderer.MeasureText(_text, Font);
        Width = measured.Width + pad * 2;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        using (GraphicsPath p = UiKit.Round(new RectangleF(0, 0, Width, Height), Math.Max(3, Height / 4f)))
        using (SolidBrush b = new SolidBrush(_bg))
            g.FillPath(b, p);

        TextRenderer.DrawText(g, _text, Font, new Rectangle(0, 0, Width, Height), _fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
}

/// <summary>
/// 会换行的说明文字。
///
/// AutoSize 的 Label 不会自己缩到父容器宽度：长路径、长建议会把整张卡片撑宽，
/// 于是窗口一缩小就出现横向滚动条。所以由窗体在尺寸变化时把可用宽度写进 MaximumSize。
/// </summary>
internal sealed class WrapLabel : Label
{
    /// <summary>同一行里左侧已被占用的宽度（例如键值对的键列），算可用宽度时要扣掉。</summary>
    public int ReservedWidth;

    public WrapLabel(string text, Color color, int reservedWidth = 0)
    {
        Text = text ?? "";
        ForeColor = color;
        BackColor = Palette.Card;
        AutoSize = true;
        UseMnemonic = false;      // 路径里的 & 不该被当成快捷键前缀
        ReservedWidth = reservedWidth;
    }
}

/// <summary>
/// 卡片：白底 + 1px 边框 + 8px 圆角，圆角用 GraphicsPath 画。
///
/// 不用 GroupBox：它自带一个凹进去的标题槽和系统配色，在这套浅色版式里显得很旧。
/// 卡片自身的 BackColor 是页面底色，只为了让圆角外面那四个小角露出背景色。
/// </summary>
internal sealed class Card : Panel
{
    public readonly TableLayoutPanel Body;

    /// <summary>标题右侧的次要说明（意图、计数之类）。</summary>
    public readonly Label Sub;

    public Card(string title)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);

        BackColor = Palette.Bg;
        Padding = new Padding(18, 14, 18, 16);
        Margin = new Padding(0, 0, 0, 14);
        Dock = DockStyle.Top;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        Body = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 0,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0)
        };
        Body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Controls.Add(Body);

        TableLayoutPanel head = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0, 0, 0, 12)
        };
        head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        head.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        Label t = new Label
        {
            Text = title,
            Font = UiKit.Title,
            ForeColor = Palette.Fg,
            BackColor = Palette.Card,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0)
        };
        Sub = new Label
        {
            Text = "",
            ForeColor = Palette.Mute,
            BackColor = Palette.Card,
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(8, 0, 0, 0)
        };
        head.Controls.Add(t, 0, 0);
        head.Controls.Add(Sub, 1, 0);

        PanelForm.StackAdd(Body, head);
    }

    /// <summary>追加一行内容。</summary>
    public void Add(Control c, int top = 0, int bottom = 0) => PanelForm.StackAdd(Body, c, top, bottom);

    /// <summary>
    /// Panel 不会把 Dock=Top 的子控件算进首选高度，不覆盖这里的话卡片高度会塌成 0，
    /// 一屏内容会全部叠在一起。
    /// </summary>
    public override Size GetPreferredSize(Size proposed)
    {
        int innerWidth = proposed.Width > 0 ? Math.Max(1, proposed.Width - Padding.Horizontal) : 0;
        int bodyHeight = Body?.GetPreferredSize(new Size(Math.Max(1, innerWidth), 0)).Height ?? 0;
        return new Size(Padding.Horizontal + Math.Max(1, innerWidth), Padding.Vertical + bodyHeight);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // 0.5px 偏移让 1px 边框落在像素中心，避免发虚
        RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using GraphicsPath path = UiKit.Round(r, 8f);
        using (SolidBrush fill = new SolidBrush(Palette.Card))
            g.FillPath(fill, path);
        using (Pen pen = new Pen(Palette.Line, 1f))
            g.DrawPath(pen, path);
    }
}

/// <summary>
/// 原生桌面面板。内容与原来的网页版一致（内存 → 阶段 → AE → 体检 → 预算 → 建议），
/// 但全部用 WinForms 控件画：不起监听、不开浏览器，点一下托盘就到眼前。
///
/// 两条约束决定了这里的分工：
/// 1) 采样与体检一律在别的线程跑（托盘后台采样线程 / 线程池），UI 线程只做赋值。
///    一次媒体缓存目录扫描就能把窗口拖成"未响应"，这个坑不想再踩一次。
/// 2) 所有数字由 Core 的 UiState / UiBudget 拼出来，窗体不重算任何公式——
///    面板与 `memctl budget` 给出两个数就是 bug。
/// </summary>
internal sealed class PanelForm : Form
{
    private static readonly (string Label, int W, int H)[] Resolutions =
    {
        ("1080p 横屏 1920×1080", 1920, 1080),
        ("2.5K 横屏 2560×1440", 2560, 1440),
        ("4K 横屏 3840×2160", 3840, 2160),
        ("1080p 竖屏 1080×1920", 1080, 1920)
    };

    private readonly Config _cfg;
    private readonly Func<Outcome> _latest;

    private readonly Panel _scroll = new Panel();
    private readonly TableLayoutPanel _stack = new TableLayoutPanel();
    private readonly List<WrapLabel> _wraps = new List<WrapLabel>();

    private readonly Label _clock;
    private readonly Label _hostLabel;

    // 内存
    private readonly Label _memIntent, _physValue, _commitValue, _availValue, _commitFreeValue;
    private readonly Bar _physBar, _commitBar;
    private readonly Label _vramCap, _vramValue, _aeGpuValue;
    private readonly Bar _vramBar;

    // 阶段
    private readonly Dot _phaseDot;
    private readonly Label _phaseText;
    private readonly WrapLabel _phaseWhy;

    // AE
    private readonly WrapLabel _aeVersion, _aeProcs, _aeWs, _aePriv, _aeMfr, _aeCache, _aeInstall;
    private readonly WrapLabel _aeHint;

    // 体检
    private readonly Label _guardConc, _guardCounts;
    private readonly TableLayoutPanel _guardList;
    private string _guardShown;

    // 预算
    private readonly ComboBox _res, _depth;
    private readonly NumericUpDown _layers;
    private readonly Dictionary<string, Label> _budgetValues = new Dictionary<string, Label>();
    private readonly WrapLabel _budgetNote;

    // 进程
    private readonly TableLayoutPanel _procList;
    private string _procShown;

    // 高级设置
    private readonly SettingsCard _settings;

    // 基础设置（路径类）
    private readonly BasicsCard _basics;

    /// <summary>配置被改了之后通知外部（托盘那边要重置边沿触发状态）。</summary>
    private readonly Action _onConfigChanged;

    // 建议
    private readonly TableLayoutPanel _adviceList;
    private string _adviceShown;

    private readonly System.Windows.Forms.Timer _timer;

    // 体检结果由线程池产出，UI 线程只读快照，所以要有一把锁
    private readonly object _guardGate = new object();
    private GuardReport _guard;
    private List<ActionRecord> _notices;
    private AEPrefs _prefs;
    private int _guardBusy;
    private DateTime _guardAt = DateTime.MinValue;

    /// <summary>换行宽度重算的重入锁与排队标记，见 FitWraps / QueueFit。</summary>
    private bool _fitting;
    private bool _fitQueued;

    private UiState _current;

    public PanelForm(Config cfg, Func<Outcome> latest, Action onConfigChanged = null)
    {
        _cfg = cfg;
        _latest = latest;
        _onConfigChanged = onConfigChanged;

        // 标准标题栏 + 可缩放。不自绘标题栏：贴边、最大化、DPI 缩放这些系统行为
        // 一旦自己接管就会逐个出问题，而这套面板的价值全在内容上。
        Text = "memctl 面板";
        BackColor = Palette.Bg;
        Font = UiKit.Base;

        // 设计稿按 96 DPI 写，缩放交给框架：这样 125% 屏幕上版面比例与设计稿一致
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;

        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;
        KeyPreview = true;

        Size = new Size(PanelLayout.DefaultWidth, PanelLayout.DefaultHeight);
        MinimumSize = new Size(PanelLayout.MinWidth, PanelLayout.MinHeight);

        // ── 顶栏 ──
        TableLayoutPanel header = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = Px(46),
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Palette.Card,
            Padding = new Padding(Px(20), 0, Px(18), 0),
            Margin = new Padding(0)
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        Label brand = new Label
        {
            Text = "memctl 面板",
            Font = UiKit.Title,
            ForeColor = Palette.Fg,
            BackColor = Palette.Card,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0)
        };

        TableLayoutPanel meta = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0)
        };
        _clock = new Label { Text = "—", ForeColor = Palette.Dim, BackColor = Palette.Card, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(Px(14), 0, 0, 0) };
        _hostLabel = new Label { Text = "", ForeColor = Palette.Dim, BackColor = Palette.Card, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(Px(14), 0, 0, 0) };
        Label tick = new Label { Text = "每秒刷新", ForeColor = Palette.Mute, BackColor = Palette.Card, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(Px(14), 0, 0, 0) };
        meta.Controls.Add(tick, 0, 0);
        meta.Controls.Add(_hostLabel, 1, 0);
        meta.Controls.Add(_clock, 2, 0);

        header.Controls.Add(brand, 0, 0);
        header.Controls.Add(meta, 1, 0);
        header.Paint += (_, e) =>
        {
            using Pen p = new Pen(Palette.Line, 1f);
            e.Graphics.DrawLine(p, 0, header.Height - 1, header.Width, header.Height - 1);
        };

        // ── 滚动容器：整个内容纵向滚动，窗口缩放时卡片宽度跟着变 ──
        _scroll.Dock = DockStyle.Fill;
        _scroll.AutoScroll = true;
        _scroll.BackColor = Palette.Bg;
        _scroll.Padding = new Padding(Px(20), Px(16), Px(20), Px(24));

        _stack.ColumnCount = 1;
        _stack.RowCount = 0;
        _stack.Dock = DockStyle.Top;
        _stack.AutoSize = true;
        _stack.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _stack.BackColor = Palette.Bg;
        _stack.Margin = new Padding(0);
        _stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _scroll.Controls.Add(_stack);

        // ── 六张卡片，顺序固定 ──
        Card memCard = BuildMemCard(out _memIntent, out _physValue, out _physBar,
            out _commitValue, out _commitBar, out _availValue, out _commitFreeValue,
            out _vramValue, out _vramBar, out _vramCap, out _aeGpuValue);
        StackAdd(_stack, memCard);

        Card phaseCard = BuildPhaseCard(out _phaseDot, out _phaseText, out _phaseWhy);
        StackAdd(_stack, phaseCard);

        Card aeCard = BuildAeCard(out _aeVersion, out _aeProcs, out _aeWs, out _aePriv,
            out _aeMfr, out _aeCache, out _aeInstall, out _aeHint);
        StackAdd(_stack, aeCard);

        Card guardCard = BuildGuardCard(out _guardConc, out _guardCounts, out _guardList);
        StackAdd(_stack, guardCard);

        Card budgetCard = BuildBudgetCard(out _res, out _depth, out _layers,
            out _budgetNote, _budgetValues);
        StackAdd(_stack, budgetCard);

        Card adviceCard = BuildAdviceCard(out _adviceList);
        StackAdd(_stack, adviceCard);

        Card procCard = BuildProcCard(out _procList);
        StackAdd(_stack, procCard);

        // 基础设置放最后：阈值是"少数人偶尔要调"的东西，不该占掉首屏。
        // 默认收起，需要时点「展开」。
        _settings = new SettingsCard(_cfg, OnSettingsApplied);
        StackAdd(_stack, _settings);

        // 基础设置（路径类）同样默认收起。放在高级设置前面——
        // 路径比阈值更常用（换盘、装绿色版都要动）。
        _basics = new BasicsCard(_cfg, OnSettingsApplied);
        StackAdd(_stack, _basics);

        // Fill 的控件要先加到集合里（z-order 最前），最后才分配剩余空间
        Controls.Add(_scroll);
        Controls.Add(header);

        SizeChanged += (_, _) => QueueFit();

        _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        _timer.Tick += (_, _) => Tick();

        FitWraps();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        // 自动缩放之后的实际尺寸可能比屏幕可用区域还大（例如 125% 的笔记本屏）。
        // 这时按工作区再夹一次，规则与 PanelLayout.ClampSize 一致。
        Rectangle work;
        try { work = Screen.FromControl(this).WorkingArea; }
        catch { work = new Rectangle(0, 0, Width, Height); }

        var (w, h) = PanelLayout.ClampSize(Width, Height, work.Width, work.Height);
        if (w != Width) Width = w;
        if (h != Height) Height = h;

        // 第一次显示后布局才真正稳定，这时再校一次换行宽度
        QueueFit();
    }

    // ── 布局小工具 ──────────────────────────────────────────────

    /// <summary>缩放系数见 UiKit.Scale：句柄建好后再取 DeviceDpi 会拿到错误的值。</summary>
    private static int Px(int logical) => UiKit.Px(logical);

    /// <summary>往单列堆叠容器里追加一行：宽度铺满、行高按内容。</summary>
    internal static void StackAdd(TableLayoutPanel t, Control c, int top = 0, int bottom = 0)
    {
        c.Dock = DockStyle.Top;
        c.Margin = new Padding(0, top, 0, bottom);
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.Controls.Add(c, 0, t.RowCount);
        t.RowCount = t.RowCount + 1;
    }

    private static TableLayoutPanel Stack()
    {
        TableLayoutPanel t = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 0,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0)
        };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return t;
    }

    private Label Value(string text = "—") => new Label
    {
        Text = text,
        ForeColor = Palette.Fg,
        BackColor = Palette.Card,
        AutoSize = true,
        Margin = new Padding(0)
    };

    private void Track(WrapLabel lb) => _wraps.Add(lb);

    /// <summary>
    /// 把可用内容宽度写进换行标签的 MaximumSize。
    ///
    /// 宽度只从窗体宽度推算，不从"父容器当前宽度"取：后者会把布局结果当成输入，
    /// 于是"标签变宽 → 内容变高 → 出现竖滚动条 → 可用宽度变窄 → 标签变窄"
    /// 变成正反馈，实测直接把栈跑爆（进程无日志消失）。这里一律预留一条滚动条的宽度，
    /// 让结果与滚动条是否出现无关，重算多少次都收敛。
    /// </summary>
    private void FitWraps()
    {
        if (_fitting) return;
        _fitting = true;
        try
        {
            int baseWidth = ContentWidth();
            foreach (WrapLabel lb in _wraps)
            {
                if (lb.IsDisposed) continue;

                int avail = baseWidth - lb.ReservedWidth;
                if (avail < Px(160)) avail = Px(160);

                Size next = new Size(avail, 0);
                if (lb.MaximumSize != next) lb.MaximumSize = next;
            }
        }
        finally
        {
            _fitting = false;
        }
    }

    /// <summary>卡片里可用的文字宽度：窗体宽 - 滚动容器内边距 - 卡片内边距 - 一条滚动条。</summary>
    private int ContentWidth()
    {
        int w = ClientSize.Width
                - _scroll.Padding.Horizontal
                - Px(36)                                   // 卡片左右内边距
                - SystemInformation.VerticalScrollBarWidth;
        return Math.Max(Px(240), w);
    }

    /// <summary>
    /// 把重算排到消息循环末尾。尺寸变化会在一次拖动里连发几十次，
    /// 同步重算每次都触发一轮布局，既慢又容易在事件里再进事件。
    /// </summary>
    private void QueueFit()
    {
        if (IsDisposed || Disposing) return;
        if (!IsHandleCreated)
        {
            FitWraps();
            return;
        }
        if (_fitQueued) return;
        _fitQueued = true;
        try
        {
            BeginInvoke(new Action(() =>
            {
                _fitQueued = false;
                if (!IsDisposed && !Disposing) FitWraps();
            }));
        }
        catch (InvalidOperationException)
        {
            _fitQueued = false;
        }
    }

    // ── 六张卡片 ────────────────────────────────────────────────

    private Card BuildMemCard(out Label intent, out Label physValue, out Bar physBar,
        out Label commitValue, out Bar commitBar, out Label avail, out Label commitFree,
        out Label vramValue, out Bar vramBar, out Label vramCap, out Label aeGpuValue)
    {
        Card card = new Card("内存");
        intent = card.Sub;

        physBar = new Bar();
        physValue = Value();
        card.Add(ProgressLine("物理内存", physValue, physBar), 0, Px(12));

        commitBar = new Bar();
        commitValue = Value();
        card.Add(ProgressLine("提交内存", commitValue, commitBar), 0, Px(14));

        vramBar = new Bar();
        vramValue = Value();
        Label cap = null;
        card.Add(ProgressLine("显存", vramValue, vramBar, c => cap = c), 0, Px(14));
        vramCap = cap;

        card.Add(KeyRow("可用物理", out WrapLabel availWrap));
        avail = availWrap;
        card.Add(KeyRow("提交余量", out WrapLabel freeWrap), Px(6), 0);
        commitFree = freeWrap;
        card.Add(KeyRow("AE 显存", out WrapLabel gpuWrap), Px(6), 0);
        aeGpuValue = gpuWrap;

        return card;
    }

    /// <summary>一条"说明 + 数值 + 进度条"。数值右对齐，和进度条长度一眼能对上。</summary>
    private TableLayoutPanel ProgressLine(string caption, Label value, Bar bar, Action<Label> onCaption = null)
    {
        TableLayoutPanel line = Stack();

        TableLayoutPanel head = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0)
        };
        head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        head.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        Label cap = new Label
        {
            Text = caption,
            ForeColor = Palette.Dim,
            BackColor = Palette.Card,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0)
        };
        value.Anchor = AnchorStyles.Right;
        value.Margin = new Padding(Px(8), 0, 0, 0);
        onCaption?.Invoke(cap);
        head.Controls.Add(cap, 0, 0);
        head.Controls.Add(value, 1, 0);

        StackAdd(line, head, 0, Px(6));
        StackAdd(line, bar);
        return line;
    }

    /// <summary>一行"键 + 值"。键列固定宽度，值可以换行。</summary>
    private TableLayoutPanel KeyRow(string key, out WrapLabel value, int keyWidth = 76, Color? color = null)
    {
        int width = Px(keyWidth);
        TableLayoutPanel row = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0)
        };
        // 键列用 AutoSize + 最小宽度，而不是固定像素：
        // 固定宽度在某些 DPI 下会被表格压缩，中文键直接被折行/加省略号（本机实测）。
        // 有了最小宽度，各行键列宽度一致，既对齐又不会截断。
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        Label k = new Label
        {
            Text = key,
            ForeColor = Palette.Mute,
            BackColor = Palette.Card,
            AutoSize = true,
            MinimumSize = new Size(width, 0),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, Px(6), 0)
        };
        value = new WrapLabel("—", color ?? Palette.Fg, width + Px(6));
        Track(value);

        row.Controls.Add(k, 0, 0);
        row.Controls.Add(value, 1, 0);
        return row;
    }

    private Card BuildPhaseCard(out Dot dot, out Label text, out WrapLabel why)
    {
        Card card = new Card("当前阶段");

        TableLayoutPanel row = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        dot = new Dot { Margin = new Padding(0, Px(7), Px(9), 0) };
        text = new Label
        {
            Text = "正在读取…",
            Font = UiKit.Strong,       // 只换字重不换字号：阶段名要突出，但不该比正文大
            ForeColor = Palette.Fg,
            BackColor = Palette.Card,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0)
        };
        row.Controls.Add(dot, 0, 0);
        row.Controls.Add(text, 1, 0);
        card.Add(row, 0, Px(6));

        why = new WrapLabel("—", Palette.Dim);
        Track(why);
        card.Add(why);

        return card;
    }

    private Card BuildAeCard(out WrapLabel version, out WrapLabel procs, out WrapLabel ws,
        out WrapLabel priv, out WrapLabel mfr, out WrapLabel cache, out WrapLabel install,
        out WrapLabel hint)
    {
        Card card = new Card("After Effects");

        card.Add(KeyRow("版本", out version));
        card.Add(KeyRow("进程", out procs), Px(6), 0);
        card.Add(KeyRow("常驻内存", out ws), Px(6), 0);
        card.Add(KeyRow("私有内存", out priv), Px(6), 0);
        card.Add(KeyRow("并发渲染", out mfr), Px(6), 0);
        card.Add(KeyRow("磁盘缓存", out cache), Px(6), 0);
        card.Add(KeyRow("安装目录", out install, 88), Px(6), 0);

        hint = new WrapLabel(
            "未检测到 AE。如果它装在非默认目录（绿色版或特殊版本），先用 memctl detect 扫描，" +
            "再用 memctl config --ae-root <路径> 指定安装根目录。", Palette.Dim)
        {
            Visible = false
        };
        Track(hint);
        card.Add(hint, Px(12), 0);

        return card;
    }

    private Card BuildGuardCard(out Label conc, out Label counts, out TableLayoutPanel list)
    {
        Card card = new Card("崩溃与稳定性体检");
        counts = card.Sub;

        conc = Value("正在体检…");
        conc.ForeColor = Palette.Dim;
        card.Add(conc, 0, Px(10));

        list = Stack();
        card.Add(list, 0, 0);

        return card;
    }

    private Card BuildBudgetCard(out ComboBox res, out ComboBox depth, out NumericUpDown layers,
        out WrapLabel note, Dictionary<string, Label> values)
    {
        Card card = new Card("内存预算");

        // 三个规格并排。改任意一个都即时重算，公式仍然在 Core 里
        TableLayoutPanel form = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0)
        };
        for (int i = 0; i < 3; i++) form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        res = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            BackColor = Palette.Card,
            ForeColor = Palette.Fg,
            Dock = DockStyle.Top,
            Margin = new Padding(0, Px(5), Px(10), 0),
            // 下拉列表是系统画的，不设 OwnerDraw 就会在深色面板里弹出一块白底。
            DrawMode = DrawMode.OwnerDrawFixed
        };
        foreach (var r in Resolutions) res.Items.Add(r.Label);
        res.SelectedIndex = 0;
        res.DrawItem += DrawComboItem;

        depth = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            BackColor = Palette.Card,
            ForeColor = Palette.Fg,
            Dock = DockStyle.Top,
            Margin = new Padding(0, Px(5), Px(10), 0),
            DrawMode = DrawMode.OwnerDrawFixed
        };
        depth.Items.AddRange(new object[] { "8 bpc（默认，最省）", "16 bpc（每像素翻倍）", "32 bpc（再翻倍）" });
        depth.SelectedIndex = 0;
        depth.DrawItem += DrawComboItem;

        layers = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 500,
            Value = 40,
            BackColor = Palette.Card,
            ForeColor = Palette.Fg,
            Dock = DockStyle.Top,
            Margin = new Padding(0, Px(5), 0, 0)
        };

        AddField(form, 0, "分辨率", res);
        AddField(form, 1, "位深", depth);
        AddField(form, 2, "图层数", layers);
        card.Add(form, 0, Px(14));

        foreach (string key in new[] { "单帧体积", "可缓存", "可用内存", "建议预览", "建议并发", "评估" })
        {
            card.Add(KeyRow(key, out WrapLabel v), Px(4), 0);
            values[key] = v;
        }

        note = new WrapLabel("—", Palette.Dim);
        Track(note);
        card.Add(note, Px(12), 0);

        Label foot = new Label
        {
            Text = "单帧 = 宽 × 高 × 位深字节数（精确）；可缓存秒数是量级估算 · 与 memctl budget 同源",
            ForeColor = Palette.Mute,
            BackColor = Palette.Card,
            AutoSize = true,
            Margin = new Padding(0)
        };
        card.Add(foot, Px(10), 0);

        res.SelectedIndexChanged += (_, _) => RenderBudget();
        depth.SelectedIndexChanged += (_, _) => RenderBudget();
        layers.ValueChanged += (_, _) => RenderBudget();

        return card;
    }

    /// <summary>
    /// 下拉列表项的自绘。ComboBox 的弹出列表由系统绘制，不接管的话
    /// 会在深色面板里弹出一块白底，与整体割裂。
    /// 选中项给一点浅底，正文用前景色，字体跟随控件。
    /// </summary>
    private static void DrawComboItem(object sender, DrawItemEventArgs e)
    {
        ComboBox box = sender as ComboBox;
        if (box == null || e.Index < 0) return;

        bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;

        // 选中态用蓝色系的浅底而不是 Track：浅色主题下 Track 和 Card 只差几个
        // 亮度级，选中项会看不出高亮，等于没有选中反馈。
        Color back = selected ? Palette.BlueSoft : Palette.Card;
        Color fore = selected ? Palette.Fg : Palette.Dim;

        using (SolidBrush b = new SolidBrush(back))
            e.Graphics.FillRectangle(b, e.Bounds);

        string text = box.Items[e.Index]?.ToString() ?? "";
        TextRenderer.DrawText(e.Graphics, text, box.Font,
            new Rectangle(e.Bounds.X + 4, e.Bounds.Y, e.Bounds.Width - 8, e.Bounds.Height),
            fore, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    private void AddField(TableLayoutPanel form, int col, string caption, Control input)
    {
        TableLayoutPanel cell = Stack();
        Label cap = new Label
        {
            Text = caption,
            ForeColor = Palette.Dim,
            BackColor = Palette.Card,
            AutoSize = true,
            Margin = new Padding(0)
        };
        StackAdd(cell, cap, 0, Px(2));
        StackAdd(cell, input);
        cell.Margin = new Padding(0, 0, col == 2 ? 0 : Px(6), 0);
        form.Controls.Add(cell, col, 0);
    }

    /// <summary>
    /// 高级设置保存后的回调。
    ///
    /// 阈值改完要立刻影响判定。托盘持有的 Governor 与面板持有的是同一个 Config 实例，
    /// 而 PhaseMachine 构造时拿的是 cfg.Phase 的引用——所以改属性就够，不用重建状态机。
    /// 但保护模式的边沿触发器记着旧档位，得重置一下，否则改完阈值后
    /// 要等下一次越过新阈值才会重新提示。
    /// </summary>
    private void OnSettingsApplied()
    {
        _onConfigChanged?.Invoke();
        _settings.Reload();
        _basics.RefreshFromConfig();
    }

    private Card BuildAdviceCard(out TableLayoutPanel list)
    {
        Card card = new Card("建议");
        list = Stack();
        card.Add(list);
        return card;
    }

    /// <summary>
    /// 进程内存榜。同名进程合并成一行并标出份数——
    /// AE 单开就是十几个子进程，逐个列出来反而看不出谁在占内存。
    /// </summary>
    private Card BuildProcCard(out TableLayoutPanel list)
    {
        Card card = new Card("内存占用前 8");
        list = Stack();
        card.Add(list);
        return card;
    }

    // ── 刷新 ────────────────────────────────────────────────────

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);

        if (Visible)
        {
            // 打开就先刷一次，别让用户对着空窗口等一秒
            Tick();
            _timer.Start();
        }
        else
        {
            // 隐藏时停表：面板看不见的时候不该继续算 UI 文案
            _timer.Stop();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 关窗口只是把面板收起来：托盘还在跑，采样也没停。
        // 真正的退出走托盘的「退出」，那条路直接 Dispose，不经过这里。
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Esc 收起面板，和点关闭按钮一个效果
        if (keyData == Keys.Escape && Visible)
        {
            Hide();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void Tick()
    {
        try
        {
            UiState st = BuildState();
            if (st != null)
            {
                _current = st;
                Render(st);
            }
        }
        catch (Exception ex)
        {
            Log.Write(_cfg.LogPath, "panel 渲染异常：" + ex.Message);
        }

        MaybeRefreshGuard();
    }

    /// <summary>
    /// 面板的数据全部来自托盘后台线程的采样结果，这里只读快照。
    /// 不在 UI 线程重新采样：进程枚举偶尔会卡住，卡的应该是后台线程。
    /// </summary>
    private UiState BuildState()
    {
        Outcome o = _latest?.Invoke();
        if (o?.Sample == null) return null;

        GuardReport g;
        List<ActionRecord> notices;
        AEPrefs prefs;
        lock (_guardGate)
        {
            g = _guard;
            notices = _notices;
            prefs = _prefs;
        }

        return UiState.Build(_cfg, o.Sample, o.Phase, g, notices, prefs, o.Readings);
    }

    /// <summary>
    /// 体检 30 秒一次就够（要扫媒体缓存目录，可能几十 GB），
    /// 而且必须在后台线程跑——把它放在 Tick 里同步执行，窗口会一顿一顿的。
    /// </summary>
    private void MaybeRefreshGuard()
    {
        if ((DateTime.UtcNow - _guardAt).TotalSeconds < 30) return;
        if (Interlocked.CompareExchange(ref _guardBusy, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(_ => RefreshGuardWork());
    }

    private void RefreshGuardWork()
    {
        try
        {
            // 复用托盘后台线程这一轮的采样与体检结果，不再单独重采一遍
            Outcome o = _latest?.Invoke();
            Snapshot snap = o?.Sample?.System;
            GpuSample gpu = o?.Sample?.Gpu;

            GuardReport guard = Guard.Run(_cfg, snap, gpu);

            AEPrefs prefs = null;
            try { prefs = AEPrefs.Find(_cfg); }
            catch { }

            List<ActionRecord> notices = null;
            if (o?.Sample != null)
            {
                try { notices = Preflight.Check(_cfg, o.Sample, o.Sample.AfterFX, prefs, guard); }
                catch { }
            }

            lock (_guardGate)
            {
                _guard = guard;
                _prefs = prefs;
                _notices = notices;
                _guardAt = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            Log.Write(_cfg.LogPath, "panel 体检异常：" + ex.Message);
            // 失败也把时间推一格，否则会每秒重试一次
            _guardAt = DateTime.UtcNow;
        }
        finally
        {
            Interlocked.Exchange(ref _guardBusy, 0);
        }
    }

    private void Render(UiState st)
    {
        _clock.Text = st.Time;
        _hostLabel.Text = st.Host;
        _memIntent.Text = st.Phase.Intent;

        // ── 内存 ──
        UiMem m = st.Mem;
        _physValue.Text = $"{m.UsedGB:F1} / {m.TotalGB:F1} GB · {m.PhysPct:F0}%";
        _physBar.Set(m.PhysPct, m.PhysHot);
        _commitValue.Text = $"{m.CommitUsedGB:F1} / {m.CommitLimitGB:F1} GB · {m.CommitPct:F0}%";
        _commitBar.Set(m.CommitPct, m.CommitHot);
        _availValue.Text = $"{m.AvailGB:F2} GB";
        _commitFreeValue.Text = $"{m.CommitFreeGB:F2} GB" +
                                (m.CommitHot ? $"　提交已过 {m.CommitCriticalPct:F0}%，随时可能杀进程" : "");

        if (m.GpuKnown)
        {
            _vramCap.Text = "显存" + (string.IsNullOrEmpty(m.GpuName) ? "" : " · " + m.GpuName);
            _vramValue.Text = $"{m.GpuUsedGB:F1} / {m.GpuTotalGB:F1} GB · {m.GpuPct:F0}%";
            _vramBar.Set(m.GpuPct, m.GpuHot);
        }
        else
        {
            _vramCap.Text = "显存";
            _vramValue.Text = "无法判定（" + m.GpuReason + "）";
            _vramBar.Set(0, false);
        }

        // ── 阶段 ──
        UiPhase p = st.Phase;
        bool isAe = string.Equals(p.Editor, "AfterFX", StringComparison.OrdinalIgnoreCase);
        // 阶段是按内存行为判的，可能落在别的剪辑软件上（比如剪映在渲染）。
        // 不是 AfterFX 时把对象写进标题，否则用户会以为是 AE 在渲染。
        _phaseText.Text = !string.IsNullOrEmpty(p.Editor) && !isAe ? $"{p.Text}（{p.Editor}）" : p.Text;
        _phaseDot.Set(PhaseColor(p.Key));
        _phaseWhy.Text = (isAe ? "对象 AfterFX · " : "") + p.Why;

        // ── AE ──
        UiAe a = st.Ae;
        _aeVersion.Text = a.Found
            ? "AE " + (string.IsNullOrEmpty(a.Version) ? "版本未知" : a.Version)
            : "未检测到";
        _aeProcs.Text = a.Found ? $"{a.Procs} 个 AfterFX 进程" : "—";
        _aeWs.Text = a.Procs > 0 ? $"{a.WsMB:F0} MB" : "—";
        _aePriv.Text = a.Procs > 0 ? $"{a.PrivMB:F0} MB" : "—";
        _aeGpuValue.Text = a.GpuMB >= 0 ? $"{a.GpuMB:F0} MB" : "无法判定";
        _aeMfr.Text = (a.MfrOn ? "开启 · " : "关闭 · ") + a.Mfr + " · 预留 CPU " + a.ReserveCpu;
        _aeCache.Text = string.IsNullOrEmpty(a.CacheDir)
            ? "偏好里没有磁盘缓存项"
            : a.CacheDir +
              (string.IsNullOrEmpty(a.CacheMaxGB) ? "" : "（上限 " + a.CacheMaxGB + " GB）") +
              (a.CacheFreeGB >= 0 ? " · 盘剩 " + a.CacheFreeGB.ToString("F1") + " GB" : "");
        _aeInstall.Text = string.IsNullOrEmpty(a.Install) ? "未知（用 memctl detect 扫一遍）" : a.Install;
        _aeHint.Visible = !a.Found;

        RenderGuard(st.Guard);
        RenderBudget();
        RenderAdvice(st.Advice);
        RenderProcs(st.Procs);
    }

    /// <summary>
    /// 进程内存榜。内容变化时才重建控件，避免每秒闪一次。
    /// </summary>
    private void RenderProcs(List<UiProc> procs)
    {
        string sig = string.Join("\n", (procs ?? new List<UiProc>()).Select(p =>
            p.Name + "|" + p.WorkingSetMB.ToString("F0") + "|" + p.Count + "|" + p.IsEditor));
        if (sig == _procShown) return;
        _procShown = sig;

        _procList.SuspendLayout();
        ClearRows(_procList);

        if (procs == null || procs.Count == 0)
        {
            WrapLabel empty = new WrapLabel("没有采样到进程。", Palette.Mute);
            Track(empty);
            StackAdd(_procList, empty);
        }
        else
        {
            foreach (UiProc p in procs)
            {
                TableLayoutPanel row = new TableLayoutPanel
                {
                    ColumnCount = 3,
                    RowCount = 1,
                    Dock = DockStyle.Top,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Palette.Card,
                    Margin = new Padding(0)
                };
                row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                row.RowStyles.Add(new RowStyle(SizeType.AutoSize));

                Label name = new Label
                {
                    Text = p.Count > 1 ? $"{p.Name} × {p.Count}" : p.Name,
                    ForeColor = p.IsEditor ? Palette.Fg : Palette.Dim,
                    Font = p.IsEditor ? UiKit.Strong : UiKit.Base,
                    BackColor = Palette.Card,
                    AutoSize = true,
                    Anchor = AnchorStyles.Left,
                    Margin = new Padding(0)
                };

                Label priv = new Label
                {
                    Text = $"私有 {p.PrivateMB:F0} MB",
                    ForeColor = Palette.Mute,
                    BackColor = Palette.Card,
                    AutoSize = true,
                    Anchor = AnchorStyles.Right,
                    Margin = new Padding(Px(12), 0, 0, 0)
                };

                Label ws = new Label
                {
                    Text = $"{p.WorkingSetMB:F0} MB",
                    ForeColor = Palette.Dim,
                    BackColor = Palette.Card,
                    AutoSize = true,
                    Anchor = AnchorStyles.Right,
                    Margin = new Padding(Px(16), 0, 0, 0)
                };

                row.Controls.Add(name, 0, 0);
                row.Controls.Add(priv, 1, 0);
                row.Controls.Add(ws, 2, 0);
                StackAdd(_procList, row, 0, Px(4));
            }
        }

        _procList.ResumeLayout(true);
        _procList.Parent?.PerformLayout();
        _stack.PerformLayout();
        FitWraps();
    }

    private static Color PhaseColor(string key) => key switch
    {
        "launching" => Palette.Amber,
        "steady" => Palette.Green,
        "caching" => Palette.Blue,
        "rendering" => Palette.Red,
        _ => Palette.Mute
    };

    /// <summary>
    /// 体检项重建。体检结果 30 秒才换一次，按引用比较——每秒重建几十个控件
    /// 会闪，也会把用户正在滚动的列表顶回去。
    /// </summary>
    private void RenderGuard(UiGuard g)
    {
        _guardConc.Text = g.Conclusion;
        _guardCounts.Text = g.CountsText;

        // 每秒都会拿到一个新的 UiGuard 实例，所以只能比内容，不能比引用：
        // 比引用等于每秒重建一遍控件，既闪又把正在滚动的列表顶回去。
        string sig = g.CountsText + "|" + g.Conclusion + "|" +
                     string.Join("\n", g.Items.Select(i =>
                         i.Level + "\u001f" + i.TitleText + "\u001f" + i.Actual + "\u001f" + i.Advice));
        if (sig == _guardShown) return;
        _guardShown = sig;

        _guardList.SuspendLayout();
        ClearRows(_guardList);

        if (g.Items.Count == 0)
        {
            WrapLabel empty = new WrapLabel("还没有体检结果。", Palette.Mute);
            Track(empty);
            StackAdd(_guardList, empty);
        }

        for (int i = 0; i < g.Items.Count; i++)
        {
            UiGuardItem it = g.Items[i];

            TableLayoutPanel row = new TableLayoutPanel
            {
                ColumnCount = 2,
                RowCount = 0,
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Palette.Card,
                Margin = new Padding(0)
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            // 等级标签和标题同一行，实测值与建议接在右边那一列往下走。
            // 不再套一层子 TableLayoutPanel：嵌套的 AutoSize 表格在动态增删行时
            // 会把首行摆到卡片边界外面（表现为一块空白），扁平结构没有这个问题。
            Badge badge = new Badge { Margin = new Padding(0, Px(2), Px(10), 0), Anchor = AnchorStyles.Left | AnchorStyles.Top };
            badge.Set(it.LevelText, it.Level);
            row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            row.Controls.Add(badge, 0, 0);
            row.RowCount = 1;

            row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            row.Controls.Add(new Label
            {
                Text = it.TitleText,
                ForeColor = Palette.Fg,
                BackColor = Palette.Card,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 0, 0, Px(2))
            }, 1, 0);

            if (!string.IsNullOrEmpty(it.Actual))
            {
                WrapLabel actual = new WrapLabel(it.Actual, Palette.Dim) { ReservedWidth = Px(58) };
                Track(actual);
                row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                row.Controls.Add(actual, 1, row.RowCount);
                row.RowCount = row.RowCount + 1;
            }
            if (it.AdviceText != null)
            {
                WrapLabel advice = new WrapLabel(it.AdviceText, Palette.Dim) { ReservedWidth = Px(58) };
                Track(advice);
                row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                row.Controls.Add(advice, 1, row.RowCount);
                row.RowCount = row.RowCount + 1;
            }

            StackAdd(_guardList, row, 0, 0);

            if (i < g.Items.Count - 1)
            {
                Panel sep = new Panel { Height = 1, BackColor = Palette.Track, Margin = new Padding(0, Px(9), 0, Px(9)) };
                StackAdd(_guardList, sep);
            }
        }

        _guardList.ResumeLayout(true);
        // 动态增删行之后，卡片的高度是"上一次布局"算出来的；不往上推一次，
        // 新加的行会被卡片自己的边界裁掉（表现为一块空白）。
        _guardList.Parent?.PerformLayout();
        _stack.PerformLayout();
        FitWraps();
    }

    private void RenderAdvice(List<string> advice)
    {
        string sig = string.Join("\n", advice ?? new List<string>());
        if (sig == _adviceShown) return;
        _adviceShown = sig;

        _adviceList.SuspendLayout();
        ClearRows(_adviceList);

        if (advice == null || advice.Count == 0)
        {
            WrapLabel empty = new WrapLabel("目前没有需要处理的事项。", Palette.Mute);
            Track(empty);
            StackAdd(_adviceList, empty);
        }
        else
        {
            for (int i = 0; i < advice.Count; i++)
            {
                TableLayoutPanel row = new TableLayoutPanel
                {
                    ColumnCount = 2,
                    RowCount = 1,
                    Dock = DockStyle.Top,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Palette.Card,
                    Margin = new Padding(0)
                };
                row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Px(18)));
                row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                row.RowStyles.Add(new RowStyle(SizeType.AutoSize));

                Label idx = new Label
                {
                    Text = (i + 1) + ".",
                    ForeColor = Palette.Mute,
                    BackColor = Palette.Card,
                    AutoSize = true,
                    Anchor = AnchorStyles.Left | AnchorStyles.Top,
                    Margin = new Padding(0)
                };
                WrapLabel txt = new WrapLabel(advice[i], Palette.Fg, Px(18));
                Track(txt);

                row.Controls.Add(idx, 0, 0);
                row.Controls.Add(txt, 1, 0);
                StackAdd(_adviceList, row, 0, Px(6));
            }
        }

        _adviceList.ResumeLayout(true);
        _adviceList.Parent?.PerformLayout();
        _stack.PerformLayout();
        FitWraps();
    }

    /// <summary>清空一个堆叠容器，并把里面的换行标签从跟踪表摘掉（否则会对已释放控件设尺寸）。</summary>
    private void ClearRows(TableLayoutPanel t)
    {
        foreach (Control c in t.Controls.Cast<Control>().ToArray())
        {
            Prune(c);
            t.Controls.Remove(c);
            c.Dispose();
        }
        t.Controls.Clear();
        t.RowStyles.Clear();
        t.RowCount = 0;
    }

    private void Prune(Control root)
    {
        if (root is WrapLabel w) _wraps.Remove(w);
        foreach (Control c in root.Controls) Prune(c);
    }

    /// <summary>
    /// 预算重算。窗体只负责把用户改的三个规格喂回去，公式仍然只有 Budget 那一份。
    /// </summary>
    private void RenderBudget()
    {
        UiState st = _current;
        if (st?.Budget == null) return;

        var r = Resolutions[Math.Clamp(_res.SelectedIndex, 0, Resolutions.Length - 1)];
        BudgetRequest req = new BudgetRequest
        {
            Width = r.W,
            Height = r.H,
            Depth = _depth.SelectedIndex switch { 1 => 16, 2 => 32, _ => 8 },
            Layers = (int)_layers.Value,
            Fps = 30
        };

        UiBudget b = UiBudget.From(_cfg, st.Budget.TotalGB, req);

        bool over = b.OverBudget;
        foreach (var row in b.Rows())
        {
            if (!_budgetValues.TryGetValue(row.Label, out Label lb)) continue;
            lb.Text = row.Value;

            if (row.Label == "单帧体积" || row.Label == "可缓存")
                lb.ForeColor = over ? Palette.Red : Palette.Fg;
            else if (row.Label == "评估")
                lb.ForeColor = b.Verdict switch
                {
                    "严重超预算" => Palette.Red,
                    "吃紧" => Palette.Amber,
                    "可用" => Palette.Green,
                    _ => Palette.Blue
                };
        }

        _budgetNote.Text = b.Note;
    }
}
