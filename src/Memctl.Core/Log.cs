using System.Text;

namespace memctl.Core;

/// <summary>追加日志，超过 2 MB 自动截断。</summary>
public static class Log
{
    private static readonly object Gate = new();

    public static void Write(string path, string message)
    {
        try
        {
            lock (Gate)
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                FileInfo fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024) fi.Delete();
                File.AppendAllText(path,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + Environment.NewLine,
                    Encoding.UTF8);
            }
        }
        catch { }
    }
}
