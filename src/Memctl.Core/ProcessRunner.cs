using System.Diagnostics;
using System.Text;

namespace memctl.Core;

/// <summary>限时运行外部命令，并发排空两个输出管道，超时后终止整棵子进程树。</summary>
public static class ProcessRunner
{
    public static (int ExitCode, string Output, bool TimedOut) Run(
        string exe, string args, int timeoutMs, Encoding encoding = null)
    {
        ProcessStartInfo psi = new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = encoding ?? Encoding.UTF8,
            StandardErrorEncoding = encoding ?? Encoding.UTF8
        };

        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("进程未能启动：" + exe);
        Task<string> stdout = p.StandardOutput.ReadToEndAsync();
        Task<string> stderr = p.StandardError.ReadToEndAsync();

        bool exited = p.WaitForExit(Math.Max(1, timeoutMs));
        bool timedOut = !exited;
        if (timedOut)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { if (!p.HasExited) p.WaitForExit(5000); } catch { }
        }

        bool readsCompleted;
        try { readsCompleted = Task.WaitAll(new Task[] { stdout, stderr }, 5000); }
        catch { readsCompleted = stdout.IsCompleted && stderr.IsCompleted; }
        if (!readsCompleted) timedOut = true;

        string output = Read(stdout) + Read(stderr);
        if (timedOut) output += Environment.NewLine + "命令或其输出读取超过时限，已终止可终止的进程。";
        int code = !timedOut && p.HasExited ? p.ExitCode : -1;
        return (code, output, timedOut);
    }

    private static string Read(Task<string> task)
    {
        try { return task.Status == TaskStatus.RanToCompletion ? task.Result : ""; }
        catch { return ""; }
        finally { _ = task.Exception; }
    }
}
