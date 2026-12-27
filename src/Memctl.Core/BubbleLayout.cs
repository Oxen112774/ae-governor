namespace memctl.Core;

/// <summary>
/// 气泡的按钮排布。
///
/// **为什么要抽出来。** 气泡是自绘窗体，在非 Windows 环境跑不起来，
/// 所以它的排版逻辑没法直接测。但排版恰恰是最容易错的地方——
/// 按钮重叠、溢出窗口、文字被切掉，这些在真机上很难发现，
/// 而且是"看起来很 unprofessional"的那种错。
///
/// 所以把「给一排按钮，在宽度 W 内怎么摆」这件事变成纯函数：
/// 输入是按钮的文本和宽度，输出是每个按钮的坐标。窗口那边只负责把
/// 算出来的坐标套到控件上。
/// </summary>
public static class BubbleLayout
{
    /// <summary>一个按钮摆在哪。</summary>
    public sealed class Placed
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    /// <summary>
    /// 排布按钮。
    ///
    /// 规则：按钮从左到右排，一行放不下就换行。
    /// 换行时下一行的第一个按钮回到左边距——不能接着上一行的尾巴排，
    /// 那样右边会参差不齐。
    ///
    /// 参数：
    /// - widths：每个按钮的宽度（已含内边距）
    /// - contentWidth：可用宽度（窗口宽度减去左右边距）
    /// - leftPad：左边距
    /// - topY：第一行的 y
    /// - buttonHeight：按钮高度
    /// - rowGap：行间距
    /// - buttonGap：按钮之间的横向间距
    /// </summary>
    public static List<Placed> Arrange(
        List<int> widths, int contentWidth, int leftPad, int topY,
        int buttonHeight, int rowGap, int buttonGap)
    {
        List<Placed> placed = new List<Placed>();
        if (widths == null) return placed;

        int curX = leftPad;
        int curY = topY;

        foreach (int raw in widths)
        {
            int w = raw;
            // 一个按钮比整行还宽时，压到整行宽度——不然它会溢出窗口。
            if (w > contentWidth) w = contentWidth;

            // 放不下就换行。换行的第一个按钮回到左边距。
            //
            // 判断条件是「当前这一行的右边缘超了」：curX + w 超过行宽就换。
            // 用 curX > leftPad 排除的是"这一行还没放过东西"的情况——
            // 那样即使超宽也只该压宽，不该再换行（否则会死循环）。
            int rowRight = leftPad + contentWidth;
            if (curX > leftPad && curX + w > rowRight)
            {
                curX = leftPad;
                curY += buttonHeight + rowGap;
            }

            placed.Add(new Placed { X = curX, Y = curY, Width = w, Height = buttonHeight });
            curX += w + buttonGap;
        }

        return placed;
    }

    /// <summary>
    /// 算完布局之后，气泡总共需要多高。
    ///
    /// 要把最后一行按钮的底部算进去——只看最后那个按钮的 y 会漏掉它的高度。
    /// </summary>
    public static int TotalHeight(List<Placed> placed, int topY, int buttonHeight, int bottomPad)
    {
        if (placed == null || placed.Count == 0) return topY + bottomPad;
        Placed last = placed[placed.Count - 1];
        return last.Y + last.Height + bottomPad;
    }
}
