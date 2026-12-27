using System.Runtime.InteropServices;

namespace memctl.Core;

/// <summary>
/// 异常信息翻译。
///
/// .NET 里有些异常自带一大段"排查建议"，对普通用户毫无意义：
///
///   DllNotFoundException 会附带 "Unable to load shared library 'kernel32.dll'
///   or one of its dependencies. In order to help diagnose loading problems,
///   consider using a tool like strace..." —— 这一整段是给写 .NET 的人看的，
///   不是给剪片子的人看的。
///
/// 这个项目要面对的是后者。所以统一在这里把异常翻译成一句话，
/// 需要细节时再去看日志。
/// </summary>
public static class Errors
{
    /// <summary>把异常翻译成人能看懂的一句话。</summary>
    public static string Friendly(Exception ex)
    {
        if (ex == null) return "未知错误";

        if (ex is DllNotFoundException)
            return "这个功能只能在 Windows 上跑（缺少系统接口库）。";

        if (ex is EntryPointNotFoundException)
            return "系统版本太老，缺少需要的系统接口。";

        if (ex is UnauthorizedAccessException)
            return "权限不足。";

        if (ex is PlatformNotSupportedException)
            return "当前系统不支持这个功能。";

        if (ex is IOException)
            return "磁盘读写失败：" + ex.Message;

        if (ex is TimeoutException)
            return "操作超时。";

        // 别的异常就取 Message，但太长的话截断——
        // 界面上放不下几百字的堆栈信息。
        string msg = ex.Message ?? "";
        if (msg.Length > 160) msg = msg.Substring(0, 160) + "…";
        return msg;
    }
}
