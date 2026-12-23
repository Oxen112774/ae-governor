using System.Text;

namespace memctl.Core;

/// <summary>同目录临时文件 + 原子替换，避免读者看到截断内容。</summary>
internal static class AtomicFiles
{
    public static void WriteAllText(string path, string contents)
    {
        WriteAllBytes(path, new UTF8Encoding(false).GetBytes(contents ?? ""));
    }

    public static void WriteAllBytes(string path, byte[] contents)
    {
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(contents, 0, contents.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
