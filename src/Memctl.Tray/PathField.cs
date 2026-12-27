using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using memctl.Core;

namespace memctl.tray;

/// <summary>
/// 路径输入框：只读显示 + 「浏览…」+「打开」。
///
/// 为什么不做成能直接敲的输入框：
/// 路径手敲容易打错一个反斜杠，而"打错了但看着像对的"最难受——
/// 工具会默默往一个奇怪的地方写文件，用户以为没生效。
/// 所以显示部分只读，改路径只能通过浏览对话框，那里选出来的路径一定是存在的。
///
/// 但仍保留「打开」按钮：改完路径要能立刻看到那个目录，
/// 这是确认"改对没有"最直接的办法。
/// </summary>
internal sealed class PathField : UserControl
{
    private readonly Label _path;
    private readonly Button _browse;
    private readonly Button _open;

    /// <summary>用户选了新路径时触发。参数是新路径（可能为空 = 跟随默认）。</summary>
    public event EventHandler PathChanged;

    private string _value = "";
    private string _caption;

    /// <summary>
    /// 当前路径。留空表示"跟随默认"。
    /// </summary>
    /// <remarks>
    /// Browsable(false) 是必须的：UserControl 的属性默认会被设计器序列化，
    /// 而 string 之外的类型不配 CodeDom 序列化器会在编译期报 WFO1000。
    /// 这个控件纯代码构建，不进设计器，直接关掉。
    /// </remarks>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Value
    {
        get => _value;
        set
        {
            _value = value ?? "";
            _path.Text = string.IsNullOrWhiteSpace(_value) ? "（跟随默认）" : _value;
            _path.ForeColor = string.IsNullOrWhiteSpace(_value) ? Palette.Mute : Palette.Fg;
            _open.Enabled = !string.IsNullOrWhiteSpace(_value);
        }
    }

    public PathField(string caption)
    {
        _caption = caption;
        BackColor = Palette.Card;
        Dock = DockStyle.Fill;
        Height = 30;

        TableLayoutPanel grid = new TableLayoutPanel
        {
            ColumnCount = 4,
            RowCount = 1,
            Dock = DockStyle.Fill,
            BackColor = Palette.Card,
            Margin = new Padding(0)
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _path = new Label
        {
            Text = "",
            ForeColor = Palette.Fg,
            BackColor = Palette.Card,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0)
        };

        _browse = MakeButton("浏览…");
        _browse.Click += (_, _) => Browse();

        _open = MakeButton("打开");
        _open.Click += (_, _) => OpenFolder();
        _open.Enabled = false;

        // 清空按钮：让用户能回到"跟随默认"
        Button clear = MakeButton("×");
        clear.Width = 26;
        clear.Click += (_, _) =>
        {
            Value = "";
            PathChanged?.Invoke(this, EventArgs.Empty);
        };

        grid.Controls.Add(_path, 0, 0);
        grid.Controls.Add(clear, 1, 0);
        grid.Controls.Add(_browse, 2, 0);
        grid.Controls.Add(_open, 3, 0);
        Controls.Add(grid);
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
            Padding = new Padding(10, 3, 10, 3),
            Margin = new Padding(4, 0, 0, 0),
            Cursor = Cursors.Hand,
            TabStop = false
        };
        b.FlatAppearance.BorderColor = Palette.Line;
        b.FlatAppearance.BorderSize = 1;
        return b;
    }

    /// <summary>
    /// 打开目录选择器。初始位置选当前值——
    /// 用户接着往下点比从头翻要快得多。
    /// </summary>
    private void Browse()
    {
        try
        {
            using FolderBrowserDialog dlg = new FolderBrowserDialog
            {
                Description = "选择" + _caption,
                ShowNewFolderButton = true,
                UseDescriptionForTitle = true
            };

            if (!string.IsNullOrWhiteSpace(_value) && Directory.Exists(_value))
                dlg.SelectedPath = _value;

            if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
            if (string.IsNullOrWhiteSpace(dlg.SelectedPath)) return;

            Value = dlg.SelectedPath;
            PathChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            MessageBox.Show("选目录失败：" + ex.Message,
                "memctl", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>用资源管理器打开这个目录。目录不存在时先建出来。</summary>
    private void OpenFolder()
    {
        if (string.IsNullOrWhiteSpace(_value)) return;
        try
        {
            Directory.CreateDirectory(_value);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe",
                "\"" + _value + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打不开：" + ex.Message,
                "memctl", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _path.Font?.Dispose();
            _browse.Font?.Dispose();
            _open.Font?.Dispose();
        }
        base.Dispose(disposing);
    }
}
