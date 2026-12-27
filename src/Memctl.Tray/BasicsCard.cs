using System.Drawing;
using System.Windows.Forms;
using memctl.Core;

namespace memctl.tray;

/// <summary>
/// 基础设置卡片：路径类设置。
///
/// 和「高级设置」（阈值）分开是因为两类东西的用法不同：
/// 阈值是"偶尔微调"，路径是"装的时候定一次、偶尔搬一次"。
/// 混在一张卡里会让人找不到该去哪改。
///
/// 这一屏管四件事：
/// 1) 工作根目录 —— 配置、日志、黑匣子、取证包的总目录
/// 2) 日志目录 —— memctl.log，可以单独挪走
/// 3) 黑匣子目录 —— 闪退现场记录，体积大，建议放空间充裕的盘
/// 4) 取证包目录 —— 发给别人看的成品
/// 5) AE 相关的两个路径 —— 安装根与偏好目录
///
/// 改工作根是这里最危险的操作：配置文件会跟着搬家。
/// 所以搬完要在界面上明确说出来，并把指针写下去保证下次找得到。
/// </summary>
internal sealed class BasicsCard : Panel
{
    private readonly Config _cfg;
    private readonly Action _onApplied;

    private readonly PathField _rootField;
    private readonly PathField _logsField;
    private readonly PathField _blackBoxField;
    private readonly PathField _incidentsField;
    private readonly PathField _prefsField;
    private readonly TextBox _aeRootsBox;
    private readonly Label _status;
    private readonly Button _save;

    private bool _dirty;

    public BasicsCard(Config cfg, Action onApplied)
    {
        _cfg = cfg;
        _onApplied = onApplied;

        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);

        BackColor = Palette.Bg;
        Padding = new Padding(18, 14, 18, 16);
        Margin = new Padding(0, 0, 0, 14);
        Dock = DockStyle.Top;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        TableLayoutPanel head = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0, 0, 0, 12)
        };
        head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        head.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        Label title = new Label
        {
            Text = "基础设置",
            Font = UiKit.Title,
            ForeColor = Palette.Fg,
            BackColor = Palette.Card,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0)
        };

        _status = new Label
        {
            Text = "",
            ForeColor = Palette.Mute,
            BackColor = Palette.Card,
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 0, UiKit.Px(10), 0)
        };

        Button fold = MakeButton("展开");
        fold.Click += (_, _) => Toggle(fold);

        head.Controls.Add(title, 0, 0);
        head.Controls.Add(_status, 1, 0);
        head.Controls.Add(fold, 2, 0);
        Controls.Add(head);

        TableLayoutPanel body = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 0,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0),
            Visible = false
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Controls.Add(body);

        // ── 工作根 ──
        _rootField = new PathField("工作根目录");
        _rootField.Value = _cfg.Root;
        _rootField.PathChanged += (_, _) => MarkDirty();
        AddRow(body, "工作根目录",
            "配置、日志、黑匣子、取证包的总目录。改它会把配置文件一起搬过去，" +
            "旧目录的内容保留不删。",
            _rootField);

        AddSeparator(body, "可以单独挪走的三处");

        _logsField = new PathField("日志目录");
        _logsField.Value = _cfg.LogsDir;
        _logsField.PathChanged += (_, _) => MarkDirty();
        AddRow(body, "日志目录",
            "memctl.log 的位置。每条干预与气泡都往里写，系统盘紧的话挪到别的盘。",
            _logsField);

        _blackBoxField = new PathField("黑匣子目录");
        _blackBoxField.Value = _cfg.BlackBoxDir;
        _blackBoxField.PathChanged += (_, _) => MarkDirty();
        AddRow(body, "黑匣子目录",
            "闪退现场的滚动记录，几秒一条，体积比普通日志大一个量级。建议放空间充裕的盘。",
            _blackBoxField);

        _incidentsField = new PathField("取证包目录");
        _incidentsField.Value = _cfg.IncidentsDirOverride;
        _incidentsField.PathChanged += (_, _) => MarkDirty();
        AddRow(body, "取证包目录",
            "崩溃时自动打包的取证 zip（含 AE 日志尾部），是发给别人看的成品。",
            _incidentsField);

        AddSeparator(body, "AE 相关");

        _prefsField = new PathField("AE 偏好目录");
        _prefsField.Value = _cfg.PrefsDir;
        _prefsField.PathChanged += (_, _) => MarkDirty();
        AddRow(body, "AE 偏好目录",
            "绿色版常把偏好重定向到别处。留空走默认探测（%APPDATA%\\Adobe\\After Effects）。",
            _prefsField);

        _aeRootsBox = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Palette.Card,
            ForeColor = Palette.Fg,
            Font = UiKit.Base,
            Height = 56,
            Dock = DockStyle.Fill
        };
        _aeRootsBox.Text = string.Join(Environment.NewLine, _cfg.AeRoots ?? Array.Empty<string>());
        _aeRootsBox.TextChanged += (_, _) => MarkDirty();
        AddRow(body, "AE 安装根目录",
            "一行一个。留空则用默认探测（D:\\AE 与 C:\\Program Files\\Adobe）。",
            _aeRootsBox);

        // ── 底部按钮 ──
        TableLayoutPanel foot = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0, 12, 0, 0),
            Visible = false
        };
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _save = MakeButton("保存");
        _save.Enabled = false;
        _save.Click += (_, _) => Save();

        foot.Controls.Add(new Label { Text = "", BackColor = Palette.Card }, 0, 0);
        foot.Controls.Add(_save, 1, 0);
        Controls.Add(foot);

        _body = body;
        _foot = foot;
    }

    private readonly Panel _body;
    private readonly Panel _foot;

    private void Toggle(Button fold)
    {
        bool open = !_body.Visible;
        _body.Visible = open;
        _foot.Visible = open;
        fold.Text = open ? "收起" : "展开";
    }

    private static Button MakeButton(string text)
    {
        Button b = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = Palette.Track,
            ForeColor = Palette.Fg,
            AutoSize = true,
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(6, 0, 0, 0),
            Cursor = Cursors.Hand
        };
        b.FlatAppearance.BorderColor = Palette.Line;
        b.FlatAppearance.BorderSize = 1;
        return b;
    }

    /// <summary>加一行：左边名称 + 说明，右边控件。</summary>
    private static void AddRow(TableLayoutPanel parent, string name, string hint, Control input)
    {
        TableLayoutPanel row = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0, 0, 0, 10)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 300));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        TableLayoutPanel caption = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 2,
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Palette.Card,
            Margin = new Padding(0)
        };
        caption.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        Label n = new Label
        {
            Text = name,
            ForeColor = Palette.Fg,
            BackColor = Palette.Card,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0)
        };
        Label h = new Label
        {
            Text = hint,
            ForeColor = Palette.Mute,
            BackColor = Palette.Card,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 2, UiKit.Px(12), 0)
        };
        h.MaximumSize = new Size(UiKit.Px(360), 0);

        caption.Controls.Add(n, 0, 0);
        caption.Controls.Add(h, 0, 1);
        caption.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        caption.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        row.Controls.Add(caption, 0, 0);
        row.Controls.Add(input, 1, 0);
        PanelForm.StackAdd(parent, row);
    }

    /// <summary>分组小标题。</summary>
    private static void AddSeparator(TableLayoutPanel parent, string text)
    {
        Label sep = new Label
        {
            Text = text,
            ForeColor = Palette.Mute,
            BackColor = Palette.Card,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 0, 8)
        };
        PanelForm.StackAdd(parent, sep);
    }

    private void MarkDirty()
    {
        _dirty = true;
        _save.Enabled = true;
    }

    /// <summary>
    /// 保存。改工作根是这里唯一有副作用的操作——它会搬配置文件，
    /// 所以要单独处理，并把结果明明白白告诉用户。
    /// </summary>
    private void Save()
    {
        // 1) 先逐项校验路径。有问题就不往下走，避免改了一半。
        string bad = PathSettings.ValidateDir(_rootField.Value);
        if (bad != null) { Fail("工作根目录：" + bad); return; }

        bad = PathSettings.ValidateDir(_logsField.Value);
        if (bad != null) { Fail("日志目录：" + bad); return; }

        bad = PathSettings.ValidateDir(_blackBoxField.Value);
        if (bad != null) { Fail("黑匣子目录：" + bad); return; }

        bad = PathSettings.ValidateDir(_incidentsField.Value);
        if (bad != null) { Fail("取证包目录：" + bad); return; }

        bad = PathSettings.ValidateDir(_prefsField.Value);
        if (bad != null) { Fail("AE 偏好目录：" + bad); return; }

        // AE 安装根：每一行都得是存在的目录
        List<string> roots = new List<string>();
        foreach (string line in (_aeRootsBox.Text ?? "").Split('\n'))
        {
            string t = line.Trim().TrimEnd('\r', '\\', '/');
            if (string.IsNullOrWhiteSpace(t)) continue;
            if (!Directory.Exists(t)) { Fail("AE 安装根目录不存在：" + t); return; }
            roots.Add(t);
        }

        // 2) 改工作根——它要搬配置文件，单独走
        string moveNote = null;
        string rootProblem = PathSettings.ChangeRoot(_cfg, _rootField.Value, out moveNote);
        if (rootProblem != null) { Fail(rootProblem); return; }

        // 3) 其余路径：只改"往哪写"，不动配置本身
        string p = PathSettings.ChangeDataDir(_cfg.LogsDir, _logsField.Value);
        if (p != null) { Fail("日志目录：" + p); return; }
        _cfg.LogsDir = _logsField.Value;

        p = PathSettings.ChangeDataDir(_cfg.BlackBoxDir, _blackBoxField.Value);
        if (p != null) { Fail("黑匣子目录：" + p); return; }
        _cfg.BlackBoxDir = _blackBoxField.Value;

        p = PathSettings.ChangeDataDir(_cfg.IncidentsDirOverride, _incidentsField.Value);
        if (p != null) { Fail("取证包目录：" + p); return; }
        _cfg.IncidentsDirOverride = _incidentsField.Value;

        _cfg.PrefsDir = _prefsField.Value;
        _cfg.AeRoots = roots.ToArray();

        // 4) 落盘
        try
        {
            _cfg.SaveOrThrowLocked();
        }
        catch (Exception ex)
        {
            Fail("写盘失败：" + ex.Message);
            return;
        }

        _dirty = false;
        _save.Enabled = false;

        if (!string.IsNullOrWhiteSpace(moveNote))
        {
            _status.Text = "已保存 · 工作根已迁移";
            _status.ForeColor = Palette.Green;
            MessageBox.Show(moveNote, "工作根已更改",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            _status.Text = "已保存";
            _status.ForeColor = Palette.Green;
        }

        _onApplied?.Invoke();
    }

    private void Fail(string reason)
    {
        _status.Text = reason;
        _status.ForeColor = Palette.Red;
    }

    /// <summary>外部改了配置之后把界面同步过来。</summary>
    public void RefreshFromConfig()
    {
        if (_dirty) return;
        _rootField.Value = _cfg.Root;
        _logsField.Value = _cfg.LogsDir;
        _blackBoxField.Value = _cfg.BlackBoxDir;
        _incidentsField.Value = _cfg.IncidentsDirOverride;
        _prefsField.Value = _cfg.PrefsDir;
        _aeRootsBox.Text = string.Join(Environment.NewLine, _cfg.AeRoots ?? Array.Empty<string>());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _aeRootsBox.Font?.Dispose();
            _status.Font?.Dispose();
        }
        base.Dispose(disposing);
    }
}
