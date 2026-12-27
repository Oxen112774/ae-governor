using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using memctl.Core;
using memctl.Probe;

namespace memctl.tray;

/// <summary>
/// 首次运行引导。
///
/// **为什么要有这个。** 这个软件是托盘程序——启动后只有一个右下角的小图标，
/// 没有窗口、没有文字。不会用的人根本不知道它在那儿、能干什么。
///
/// 之前靠文件夹里的说明文档解决，但那有个问题：**文档是给「已经决定要读」的人准备的**。
/// 真正需要引导的人，恰恰是不知道有这份文档的人。
///
/// 所以第一次启动时弹一次，按**实际检测到的环境**给出针对性的说法：
/// - AE 装了没、版本是多少
/// - 这机器内存多大、够不够
/// - 磁盘缓存在哪
/// - 现在有什么需要注意的
///
/// **可以跳过。** 用户点「跳过」或关掉窗口就记住，以后不再弹——
/// 但托盘菜单里永远保留「使用引导」这一项，想看随时能再看。
/// </summary>
internal sealed class FirstRunForm : Form
{
    private readonly Config _cfg;
    private readonly Action _onOpenPanel;

    private readonly TableLayoutPanel _steps;
    private readonly Label _envLine;
    private readonly Button _skip;

    /// <summary>是否已经看过引导。看过就不自动弹了。</summary>
    public static bool ShouldShow(Config cfg)
    {
        try { return !cfg.Saved.OnboardingDone; }
        catch { return false; }
    }

    /// <summary>记下"用户看过引导了"。</summary>
    public static void MarkDone(Config cfg)
    {
        try
        {
            cfg.UpdateSavedState(s => s.OnboardingDone = true);
        }
        catch { }
    }

    public FirstRunForm(Config cfg, Action onOpenPanel)
    {
        _cfg = cfg;
        _onOpenPanel = onOpenPanel;

        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Palette.Card;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = true;
        Text = "AE 内存管家 · 第一次使用";

        int pad = UiKit.Px(20);

        TableLayoutPanel root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Palette.Card,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(pad)
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 标题
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 说明
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 环境
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // 步骤
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 按钮

        // ── 标题 ──
        Label title = new Label
        {
            Text = "它在你看不见的地方工作",
            Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold),
            ForeColor = Palette.Fg,
            BackColor = Palette.Card,
            AutoSize = false,
            Height = UiKit.Px(34),
            TextAlign = ContentAlignment.MiddleLeft
        };
        root.Controls.Add(title, 0, 0);

        Label lead = new Label
        {
            Text = "这个程序不会弹窗口打扰你。它在右下角托盘里默默盯着 After Effects，"
                 + "该让内存时让内存，该在渲染前拦住你的时候拦住你。",
            Font = UiKit.Base,
            ForeColor = Palette.Dim,
            BackColor = Palette.Card,
            AutoSize = false,
            Height = UiKit.Px(42)
        };
        root.Controls.Add(lead, 0, 1);

        // ── 环境摘要：按实际检测到的说，不说通用话 ──
        _envLine = new Label
        {
            Text = DescribeEnvironment(),
            Font = UiKit.Base,
            ForeColor = Palette.Dim,
            BackColor = Palette.Track,
            AutoSize = false,
            Height = UiKit.Px(58),
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(UiKit.Px(12), 0, 0, 0)
        };
        root.Controls.Add(_envLine, 0, 2);

        // ── 步骤 ──
        _steps = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Palette.Card,
            ColumnCount = 1,
            AutoScroll = true,
            Padding = new Padding(0, UiKit.Px(12), 0, UiKit.Px(8))
        };
        root.Controls.Add(_steps, 0, 3);

        // ── 按钮 ──
        TableLayoutPanel foot = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            BackColor = Palette.Card,
            ColumnCount = 2,
            Height = UiKit.Px(42),
            Padding = new Padding(0)
        };
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _skip = MakeButton("跳过", false);
        _skip.Click += (_, _) => { Close(); };

        Button open = MakeButton("打开完整面板", true);
        open.Click += (_, _) =>
        {
            _onOpenPanel?.Invoke();
            Close();
        };

        foot.Controls.Add(_skip, 0, 0);
        foot.Controls.Add(open, 1, 0);
        root.Controls.Add(foot, 0, 4);

        Controls.Add(root);

        BuildSteps();
        UpdateRegion();
    }

    /// <summary>
    /// 按实际检测到的环境写摘要。
    ///
    /// 通用话（「你的电脑配置可能不够」）对这个用户没用——
    /// 他要的是「你这台机器 16 GB，AE 25.6 已装，缓存在 D 盘，
    /// 4K 素材会吃力，记住开渲前先体检」。
    /// </summary>
    private string DescribeEnvironment()
    {
        try
        {
            Snapshot s = Snapshot.Sample();
            string mem = $"{s.TotalGB:F0} GB 内存";
            if (s.TotalGB > 0 && s.TotalGB <= 8) mem += "（偏低，4K 素材会吃力）";
            else if (s.TotalGB > 0 && s.TotalGB < 16) mem += "（够用，4K 素材要留意）";

            string ae = "没检测到 After Effects";
            try
            {
                AEPrefs prefs = AEPrefs.Find(_cfg);
                if (prefs != null && !string.IsNullOrEmpty(prefs.AeVersion))
                {
                    ae = "已安装 After Effects " + prefs.AeVersion;
                    string cache = prefs.Get("Disk Cache Controls", "Folder 7");
                    if (!string.IsNullOrWhiteSpace(cache))
                    {
                        try
                        {
                            string root = Path.GetPathRoot(cache);
                            if (!string.IsNullOrEmpty(root) && char.IsLetter(root[0]))
                                ae += "，磁盘缓存在 " + char.ToUpperInvariant(root[0]) + " 盘";
                        }
                        catch { }
                    }
                }
            }
            catch { }

            return "这台电脑：" + mem + "　·　" + ae;
        }
        catch
        {
            return "检测不到系统信息，不影响使用——下面几步照做就行。";
        }
    }

    /// <summary>步骤列表。挑真正要动手的几件事，不写成说明书。</summary>
    private void BuildSteps()
    {
        int i = 0;
        AddStep(ref i, "先认识它",
            "程序已经跑起来了，图标在屏幕右下角托盘里（可能藏在 ^ 箭头后面）。"
            + "左键点图标 → 打开面板；右键 → 菜单。");

        AddStep(ref i, "开渲之前，先体检",
            "每次准备点渲染，双击文件夹里的「2-开渲前体检.cmd」。"
            + "显示绿色「可以开渲」就放心渲；显示红色阻断项就先按提示处理——"
            + "不处理直接渲，大概率渲到一半失败。");

        AddStep(ref i, "AE 崩了，用体检修复",
            "双击「3-崩溃体检修复.cmd」。它会列出常见崩溃原因，"
            + "问你要不要自动修（只修标着「可自动修复」的项，改前自动备份）。");

        AddStep(ref i, "想看细节就开面板",
            "面板里有完整读数、能改的设置、性能基线对比。"
            + "拿不准的时候开面板看，比猜准。");

        AddStep(ref i, "不知道从哪看？翻文件夹里的文档",
            "同一个文件夹里的「使用说明.md」写得更细，"
            + "包括图标颜色代表什么、遇到问题怎么办、怎么卸载。");
    }

    private void AddStep(ref int index, string head, string body)
    {
        TableLayoutPanel row = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            BackColor = Palette.Card,
            Margin = new Padding(0, 0, 0, UiKit.Px(10))
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UiKit.Px(26)));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        Label num = new Label
        {
            Text = (index + 1).ToString(),
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
            ForeColor = Color.White,
            BackColor = Palette.Blue,
            TextAlign = ContentAlignment.MiddleCenter,
            Size = new Size(UiKit.Px(20), UiKit.Px(20)),
            Margin = new Padding(0, UiKit.Px(2), 0, 0)
        };
        row.Controls.Add(num, 0, 0);

        TableLayoutPanel text = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Palette.Card,
            Margin = new Padding(0)
        };
        text.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        text.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        text.Controls.Add(new Label
        {
            Text = head,
            Font = UiKit.Strong,
            ForeColor = Palette.Fg,
            BackColor = Palette.Card,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, UiKit.Px(3))
        }, 0, 0);

        text.Controls.Add(new Label
        {
            Text = body,
            Font = UiKit.Base,
            ForeColor = Palette.Dim,
            BackColor = Palette.Card,
            AutoSize = true,
            MaximumSize = new Size(UiKit.Px(520), 0)
        }, 0, 1);

        row.Controls.Add(text, 1, 0);
        _steps.Controls.Add(row);
        index++;
    }

    private static Button MakeButton(string text, bool primary)
    {
        Button b = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Palette.Blue : Palette.Track,
            ForeColor = primary ? Color.White : Palette.Fg,
            AutoSize = true,
            Cursor = Cursors.Hand,
            Font = UiKit.Base,
            Padding = new Padding(UiKit.Px(16), UiKit.Px(6), UiKit.Px(16), UiKit.Px(6)),
            Margin = new Padding(UiKit.Px(6), 0, 0, 0)
        };
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.BorderColor = primary ? Palette.Blue : Palette.Line;
        return b;
    }

    private void UpdateRegion()
    {
        // 圆角：WinForms 没有原生圆角窗体，靠 Region 裁
        try
        {
            using GraphicsPath path = UiKit.Round(new RectangleF(0, 0, Width, Height), UiKit.Px(10));
            Region = new Region(path);
        }
        catch { }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        // 尺寸按内容定
        try
        {
            int h = UiKit.Px(520);
            Size = new Size(UiKit.Px(580), h);
            UpdateRegion();
        }
        catch { }
    }
}
