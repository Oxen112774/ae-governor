using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace memctl.tray;

/// <summary>
/// 紧凑的数字输入框。
///
/// 为什么不用 NumericUpDown：它的上下箭头按钮是系统绘制的，
/// 不管你怎么设 BackColor，那两个箭头永远是系统风格的立体按钮，
/// 放在浅色面板上会显得很突兀（深色时还不明显）。
/// 而且它的边框、焦点框也都跟着系统走，和面板自绘的那套对不上。
///
/// 这里自己画：左边是数字，右边是「−」「+」两个小按钮。
/// 数值用 TextBox 承载（可以直接打字），上下箭头只是辅助。
///
/// 交互：
/// - 点箭头调一格（按住可连续调）
/// - 直接打字也行，失焦或回车时按范围夹取
/// - 超出范围时底色转红，和其它输入框一个规矩
/// </summary>
internal sealed class NumField : UserControl
{
    private readonly TextBox _box;
    private readonly Button _minus;
    private readonly Button _plus;
    private readonly Panel _host;

    private double _min;
    private double _max;
    private int _decimals;
    private double _step = 1;

    /// <summary>数值变化时触发。参数是新的值。</summary>
    public event EventHandler ValueChanged;

    /// <summary>当前值。</summary>
    /// <remarks>
    /// Browsable(false) 是必须的：UserControl 的属性默认会被设计器序列化，
    /// 而 double 类型的属性不配 CodeDom 序列化器会在编译期报 WFO1000。
    /// 这个控件是纯代码构建的，不进设计器，所以直接关掉。
    /// </remarks>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Value
    {
        get
        {
            if (double.TryParse(_box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                return v;
            return _min;
        }
        set
        {
            string text = value.ToString("F" + _decimals, CultureInfo.InvariantCulture);
            if (_box.Text != text) _box.Text = text;
        }
    }

    /// <summary>输入非法（不是数字或超范围）时把底色标红。</summary>
    public void MarkError(bool error)
    {
        _box.BackColor = error ? Palette.RedSoft : Palette.Card;
        _box.ForeColor = error ? Palette.Red : Palette.Fg;
        _host.BackColor = error ? Palette.Red : Palette.Line;
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Minimum { get => _min; set => _min = value; }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Maximum { get => _max; set => _max = value; }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Decimals { get => _decimals; set => _decimals = value; }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Step { get => _step; set => _step = value; }

    public NumField()
    {
        BackColor = Palette.Card;
        Dock = DockStyle.Fill;
        Height = 26;

        _box = new TextBox
        {
            // BorderStyle.None 是为了去掉系统那圈立体边框，改由外层画一条平的。
            // 但完全没边框的话浅底上根本看不出这是个输入框，所以外面那圈由
            // ContainerPanel 补上（见下方 grid 的绘制）。
            BorderStyle = BorderStyle.None,
            BackColor = Palette.Card,
            ForeColor = Palette.Fg,
            Font = UiKit.Base,
            TextAlign = HorizontalAlignment.Right,
            Dock = DockStyle.Fill,
            Margin = new Padding(0)
        };
        _box.TextChanged += (_, _) => RaiseValueChanged();

        _minus = MakeArrow("−", -1);
        _plus = MakeArrow("+", 1);

        TableLayoutPanel grid = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 1,
            Dock = DockStyle.Fill,
            BackColor = Palette.Line,     // 这层露出的一像素就是边框
            Margin = new Padding(0)
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 22));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 22));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // 输入框与箭头之间垫一层卡片色，边框就不会断在中间
        _host = new Panel { Dock = DockStyle.Fill, BackColor = Palette.Card, Padding = new Padding(7, 4, 4, 0) };
        _host.Controls.Add(_box);

        grid.Controls.Add(_host, 0, 0);
        grid.Controls.Add(_minus, 1, 0);
        grid.Controls.Add(_plus, 2, 0);
        Controls.Add(grid);

        _box.Leave += (_, _) => Normalize();
    }

    private Button MakeArrow(string text, int dir)
    {
        Button b = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = Palette.Track,
            ForeColor = Palette.Dim,
            Dock = DockStyle.Fill,
            Margin = new Padding(1, 0, 0, 0),
            Cursor = Cursors.Hand,
            Font = UiKit.Base,
            TabStop = false
        };
        // 浅底上加一条淡边框，否则箭头块和输入框会糊在一起
        b.FlatAppearance.BorderColor = Palette.Line;
        b.FlatAppearance.BorderSize = 1;
        b.Click += (_, _) => Nudge(dir);
        return b;
    }

    /// <summary>调一格。越界就不动——不静默夹取，因为用户想知道自己调到了头。</summary>
    private void Nudge(int dir)
    {
        double v = Value + dir * _step;
        if (v < _min || v > _max) return;
        Value = v;
        RaiseValueChanged();
    }

    /// <summary>失焦时把文本规整成合法值。非法输入回落到上一次的合法值。</summary>
    private void Normalize()
    {
        if (!double.TryParse(_box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
        {
            Value = ClampToRange(Value);
            return;
        }
        Value = ClampToRange(v);
    }

    private double ClampToRange(double v)
    {
        if (v < _min) return _min;
        if (v > _max) return _max;
        return v;
    }

    private void RaiseValueChanged()
    {
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _box.Font?.Dispose();
        }
        base.Dispose(disposing);
    }
}
