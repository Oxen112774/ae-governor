using System.Drawing;
using System.Windows.Forms;
using memctl.Core;

namespace memctl.tray;

/// <summary>
/// 高级设置卡片。
///
/// 这一屏要做的事：把原本只能手改 memctl.json 的阈值暴露成可点的控件。
/// 之前 20 多个参数全埋在 JSON 里，普通用户根本不知道它们存在——
///
/// 几条设计上的讲究：
/// 1) 折叠。默认收起。阈值是"少数人偶尔要调"的东西，不该占掉首屏。
/// 2) 即时生效但延迟落盘。改完立刻影响判定，但只有点「保存」才写盘——
///    免得拖一个滑块就在磁盘上留下几十次写入。
/// 3) 校验在 Core 里（Settings.Validate），界面只负责把拒绝理由显示出来。
///    这样约束逻辑能被自检覆盖，不用拉起窗口就能测。
/// 4) 有脏标记。没改过就不显示「保存」，避免用户对着一个没变化的按钮发呆。
/// </summary>
internal sealed class SettingsCard : Panel
{
    private readonly Config _cfg;
    private readonly Action _onApplied;

    private readonly TableLayoutPanel _rows;
    private readonly Button _save;
    private readonly Button _reset;
    private readonly Button _fold;
    private readonly Label _status;
    private readonly Panel _footPanel;
    private readonly Dictionary<string, NumField> _inputs = new Dictionary<string, NumField>();

    /// <summary>控件当前显示的值与配置里的值是否已经不一致。</summary>
    private bool _dirty;

    public SettingsCard(Config cfg, Action onApplied)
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
            Text = "高级设置",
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
        fold.Click += (_, _) => Toggle();
        _fold = fold;

        head.Controls.Add(title, 0, 0);
        head.Controls.Add(_status, 1, 0);
        head.Controls.Add(fold, 2, 0);
        Controls.Add(head);

        _rows = new TableLayoutPanel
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
        _rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Controls.Add(_rows);

        BuildRows();

        TableLayoutPanel foot = new TableLayoutPanel
        {
            ColumnCount = 3,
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
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _save = MakeButton("保存");
        _save.Enabled = false;
        _save.Click += (_, _) => Save();

        _reset = MakeButton("恢复默认");
        _reset.Click += (_, _) => ResetDefaults();

        foot.Controls.Add(new Label { Text = "", BackColor = Palette.Card }, 0, 0);
        foot.Controls.Add(_reset, 1, 0);
        foot.Controls.Add(_save, 2, 0);
        Controls.Add(foot);

        _footPanel = foot;
    }

    private void Toggle()
    {
        bool open = !_rows.Visible;
        _rows.Visible = open;
        _footPanel.Visible = open;
        _fold.Text = open ? "收起" : "展开";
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
            Padding = new Padding(UiKit.Px(12), UiKit.Px(4), UiKit.Px(12), UiKit.Px(4)),
            Margin = new Padding(UiKit.Px(6), 0, 0, 0),
            Cursor = Cursors.Hand
        };
        // FlatStyle 的按钮默认没有边框，在浅底上会和卡片"融"在一起，
        // 看着像一块没画完的色块。补一条淡边框把轮廓勾出来。
        b.FlatAppearance.BorderColor = Palette.Line;
        b.FlatAppearance.BorderSize = 1;
        return b;
    }

    /// <summary>
    /// 为每个参数生成一行：名称 + 说明在左，输入框在右。
    /// 说明用小字灰字放在名字下面——参数名要说清是什么，说明要说清为什么。
    /// </summary>
    private void BuildRows()
    {
        foreach (SettingDef def in Settings.All())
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
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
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

            Label name = new Label
            {
                Text = def.Label,
                ForeColor = Palette.Fg,
                BackColor = Palette.Card,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0)
            };
            Label hint = new Label
            {
                Text = def.Hint,
                ForeColor = Palette.Mute,
                BackColor = Palette.Card,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 2, UiKit.Px(12), 0)
            };
            // 说明文字也要能换行，否则长句会把输入框挤出屏幕
            hint.MaximumSize = new Size(UiKit.Px(430), 0);

            caption.Controls.Add(name, 0, 0);
            caption.Controls.Add(hint, 0, 1);
            caption.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            caption.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            NumField input = new NumField
            {
                Minimum = def.Min,
                Maximum = def.Max,
                Decimals = def.Decimals,
                Step = def.Decimals == 0 ? 1 : 0.1,
                Value = Clamp(def.Get(_cfg), def),
                Width = UiKit.Px(104),
                Margin = new Padding(UiKit.Px(10), 0, 0, 0)
            };
            input.ValueChanged += (_, _) => OnInputChanged(def);

            _inputs[def.Key] = input;

            row.Controls.Add(caption, 0, 0);
            row.Controls.Add(input, 1, 0);
            PanelForm.StackAdd(_rows, row);
        }

        _rows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
    }

    private static double Clamp(double v, SettingDef def)
    {
        if (v < def.Min) return def.Min;
        if (v > def.Max) return def.Max;
        return v;
    }

    /// <summary>控件值变了就标脏，并顺手做一次校验——非法值立刻变红，不用等点保存。</summary>
    private void OnInputChanged(SettingDef def)
    {
        _dirty = true;
        _save.Enabled = true;

        NumField input = _inputs[def.Key];
        string problem = Settings.Validate(_cfg, def, input.Value);
        if (problem == null)
        {
            input.MarkError(false);
            _status.Text = "";
            _status.ForeColor = Palette.Mute;
        }
        else
        {
            input.MarkError(true);
            _status.Text = def.Label + "：" + problem;
            _status.ForeColor = Palette.Red;
        }
    }

    /// <summary>
    /// 保存。把所有控件的当前值收集起来交给 Core 校验并写盘。
    /// 任一项不合法就整批拒绝——界面上已经标红了，这里只是把理由说完整。
    /// </summary>
    private void Save()
    {
        Dictionary<string, double> values = new Dictionary<string, double>();
        foreach (SettingDef def in Settings.All())
        {
            NumField input = _inputs[def.Key];
            values[def.Key] = (double)input.Value;
        }

        string problem = Settings.Apply(_cfg, values);
        if (problem != null)
        {
            _status.Text = problem;
            _status.ForeColor = Palette.Red;
            return;
        }

        _dirty = false;
        _save.Enabled = false;
        _status.Text = "已保存";
        _status.ForeColor = Palette.Green;

        // 阈值改完要立刻影响判定：托盘那边持有的就是同一个 Config 实例，
        // 但阶段机的阈值是构造时拷贝的引用，得让它重新读一次。
        _onApplied?.Invoke();
    }

    private void ResetDefaults()
    {
        DialogResult r = MessageBox.Show(
            "把所有阈值恢复成出厂默认值？\n\n" +
            "只改阈值，不动 AE 安装路径、偏好目录和回退记录。",
            "恢复默认", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (r != DialogResult.OK) return;

        Settings.ResetToDefaults(_cfg);
        try { _cfg.SaveOrThrowLocked(); }
        catch (Exception ex)
        {
            _status.Text = "写盘失败：" + ex.Message;
            _status.ForeColor = Palette.Red;
            return;
        }

        Reload();
        _status.Text = "已恢复默认";
        _status.ForeColor = Palette.Green;
        _onApplied?.Invoke();
    }

    /// <summary>从配置重新读一遍控件的值。恢复默认后用。</summary>
    public void Reload()
    {
        foreach (SettingDef def in Settings.All())
        {
            NumField input = _inputs[def.Key];
            double v = Clamp(def.Get(_cfg), def);
            if (input.Value != v) input.Value = v;
            input.MarkError(false);
        }
        _dirty = false;
        _save.Enabled = false;
    }

    /// <summary>外部改了配置（比如命令行）之后调用，把界面同步过来。</summary>
    public void RefreshFromConfig()
    {
        if (!_dirty) Reload();
    }
}
