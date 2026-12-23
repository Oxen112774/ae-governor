namespace memctl.Core;

/// <summary>递归枚举文件但不穿越子目录联接/符号链接；删除场景默认也拒绝联接根。</summary>
public static class SafeFileEnumerator
{
    public static IEnumerable<string> Files(string root, bool allowReparseRoot = false)
    {
        if (string.IsNullOrEmpty(root) || (!allowReparseRoot && IsReparsePoint(root))) yield break;
        Stack<string> stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            string[] files = Array.Empty<string>();
            string[] subs = Array.Empty<string>();
            try { files = Directory.GetFiles(cur); } catch { }
            try { subs = Directory.GetDirectories(cur); } catch { }
            foreach (string file in files) yield return file;
            foreach (string sub in subs)
            {
                if (!IsReparsePoint(sub)) stack.Push(sub);
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }
}
