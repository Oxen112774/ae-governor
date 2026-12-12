using System.Text;

namespace memctl.Core;

/// <summary>
/// 手写 JSON 时的唯一转义入口。
///
/// 面板的 /api/state 是拼字符串拼出来的（为了不引入依赖、也为了少一层对象映射），
/// 而里面的值全部来自进程名、文件路径和偏好文本——反斜杠、引号、换行一个都不缺。
/// 只要有一处漏转义，整个响应就不是合法 JSON，页面直接白屏。所以统一走这里。
/// </summary>
public static class JsonText
{
    public static string Escape(string s)
    {
        if (s == null) return "\"\"";

        StringBuilder sb = new StringBuilder(s.Length + 16);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    // 控制字符必须转义，否则浏览器解析到就断
                    if (c < 0x20 || c == '\u007f') sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>数字转 JSON。拒绝 NaN / 无穷：它们不是合法 JSON，写进去页面就解析失败。</summary>
    public static string Num(double v)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return "0";
        return v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string Bool(bool v) => v ? "true" : "false";
}
