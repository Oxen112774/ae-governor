using System.Diagnostics;

namespace memctl.Core;

/// <summary>
/// 开机自启（任务计划）的统一入口。
///
/// 为什么要收拢到一处：以前 CLI 的 apply --autostart 与托盘菜单各写一份
/// schtasks 调用，用的是同一个任务名 memctl 和同一个配置标志位。
/// 结果是：在命令行开了自启，托盘菜单显示"未开启"；在托盘开了自启，
/// 命令行那条记录被覆盖，用户不知道自己到底注册了什么。
///
/// 现在两个入口共用这里，任务名按用途分开，标志位也分开：
/// - memctl-daemon：无界面常驻，供开机自启调用
/// - memctl-tray：托盘常驻
/// </summary>
public static class Autostart
{
    /// <summary>无界面常驻模式的任务名。</summary>
    public const string DaemonTaskName = "memctl-daemon";

    /// <summary>托盘模式的任务名。</summary>
    public const string TrayTaskName = "memctl-tray";

    /// <summary>两种模式。</summary>
    public enum Mode
    {
        Daemon,
        Tray
    }

    /// <summary>任务名。</summary>
    public static string TaskName(Mode mode) => mode == Mode.Tray ? TrayTaskName : DaemonTaskName;

    /// <summary>
    /// 这个模式的自启是不是已注册。
    /// 查的是任务计划里的真实状态，不是配置里的标志位——
    /// 标志位可能和系统实际情况不一致（比如任务被别人删了）。
    /// </summary>
    public static bool IsRegistered(Mode mode)
    {
        try
        {
            var r = ProcessRunner.Run("schtasks.exe", $"/Query /TN {TaskName(mode)}", 10000);
            return r.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// 注册自启。success 为 false 时 error 里带原因。
    /// 托盘模式用 LIMITED 权限：托盘只需要读系统状态，不需要提权。
    /// daemon 模式用 HIGHEST：要动别的账户进程的优先级。
    /// </summary>
    public static bool Apply(Mode mode, string exePath, out string error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            error = "程序路径读不到";
            return false;
        }

        string args = mode == Mode.Tray
            ? $"/Create /TN {TaskName(mode)} /TR \"{exePath}\" /SC ONLOGON /RL LIMITED /F"
            : $"/Create /TN {TaskName(mode)} /TR \"{exePath}\" daemon /SC ONLOGON /RL HIGHEST /F";

        try
        {
            var r = ProcessRunner.Run("schtasks.exe", args, 10000);
            if (r.ExitCode == 0) return true;
            error = r.Output.Trim();
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>注销自启。没注册过也算成功——目标状态就是"没有"。</summary>
    public static bool Remove(Mode mode, out string error)
    {
        error = null;
        try
        {
            var r = ProcessRunner.Run("schtasks.exe", $"/Delete /TN {TaskName(mode)} /F", 10000);
            // 删除不存在的任务返回非零，但那正是我们要的结果
            return r.ExitCode == 0 || !IsRegistered(mode);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
