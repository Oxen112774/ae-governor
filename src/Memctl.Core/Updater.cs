using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace memctl.Core;

/// <summary>
/// 自动更新的纯逻辑部分。
///
/// **为什么拆成纯函数。** 自动更新是最容易出"平时没事，一出事就毁掉用户安装"
/// 的功能——下载错了、脚本写错了、路径带空格没转义，都会导致用户的程序
/// 变成跑不起来的样子。而这些错误在真机上很难复现（要真的有新版发布才行）。
///
/// 所以把能测的部分全拆成纯函数：
/// - 版本号怎么比
/// - 哈希怎么算怎么校验
/// - 替换脚本怎么生成（这段最容易出转义错）
///
/// 网络那部分（查 Release、下载）薄薄一层，逻辑少，风险也低。
///
/// ── Windows 上自替换的原理 ──
///
/// 正在运行的 exe 被系统锁着，**不能覆盖，也不能删除**。
/// 但同一个卷内的**重命名是允许的**——执行映像抓住的是文件的"实体"，
/// 不是"路径名"。
///
/// 所以用 rename-then-replace：
///   1. 下载新版本到临时目录，解压出来
///   2. 写一个 .cmd 脚本，让它等托盘退出
///   3. 脚本把旧文件改名让位，把新文件搬过来
///   4. 脚本启动新版本
///   5. 脚本删掉自己
///
/// 脚本本身在别处（临时目录），删不掉自己也没关系——
/// 它删的是目标 exe，那个锁在托盘退出后已经释放了。
/// </summary>
public static class Updater
{
    /// <summary>
    /// 比两个版本号，返回 true 表示 <paramref name="a"/> 比 <paramref name="b"/> 新。
    ///
    /// 只比数字段，"1.4.0" 与 "1.4" 视为相同，"1.10.0" 比 "1.9.0" 新。
    /// 前缀 "v" 忽略掉——GitHub 的 tag 有的带 v 有的不带。
    /// </summary>
    public static bool IsNewer(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a)) return false;
        if (string.IsNullOrWhiteSpace(b)) return true;

        int[] va = ParseVersion(a);
        int[] vb = ParseVersion(b);
        int n = Math.Max(va.Length, vb.Length);

        for (int i = 0; i < n; i++)
        {
            int x = i < va.Length ? va[i] : 0;
            int y = i < vb.Length ? vb[i] : 0;
            if (x != y) return x > y;
        }
        return false;
    }

    /// <summary>解析版本号的数字段。</summary>
    public static int[] ParseVersion(string v)
    {
        if (string.IsNullOrWhiteSpace(v)) return new int[0];

        string s = v.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);

        // 去掉预发布后缀（-beta.1、-rc2、+build）
        int cut = s.IndexOfAny(new[] { '-', '+' });
        if (cut > 0) s = s.Substring(0, cut);

        string[] parts = s.Split('.');
        List<int> nums = new List<int>();
        foreach (string p in parts)
        {
            int n;
            if (int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) nums.Add(n);
            else break;      // 遇到非数字就停，后面是构建号之类，不参与比较
        }
        return nums.ToArray();
    }

    /// <summary>算 SHA256（十六进制小写）。</summary>
    public static string Sha256Hex(byte[] data)
    {
        if (data == null) return null;
        using SHA256 sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(data);
        StringBuilder sb = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    /// <summary>
    /// 校验下载下来的文件。
    ///
    /// **这一步不能省。** 下载过程可能被中间人改、被代理改、被杀软改。
    /// 校验不过就说明文件坏了或者被篡改——这时候必须丢掉，绝不能拿它去
    /// 覆盖用户的程序。
    /// </summary>
    public static bool VerifyHash(byte[] data, string expectedSha256)
    {
        if (data == null) return false;
        if (string.IsNullOrWhiteSpace(expectedSha256)) return false;   // 没有期望值就当不通过

        string actual = Sha256Hex(data);
        if (actual == null) return false;

        return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 生成替换用的 cmd 脚本。
    ///
    /// 这段脚本的每一步都要考虑"用户机器上是什么情况"：
    ///
    /// - **路径带空格**：所有路径都用英文双引号包起来。
    /// - **托盘还没退干净**：先等一会儿，再强杀。
    /// - **文件被占用**：MOVE 之前先 attrib 去掉只读属性。
    /// - **脚本自己**：最后一行删掉自己。
    /// - **失败要留痕**：写一个日志文件，出问题用户能看到发生了什么。
    ///
    /// 参数：
    /// - installDir：程序所在目录（新文件要搬到这里）
    /// - stagedDir：解压好的新版本所在目录
    /// - exeName：要重新启动的程序名（相对 installDir）
    /// - logPath：脚本的日志输出位置
    /// </summary>
    public static string BuildReplaceScript(
        string installDir, string stagedDir, string exeName, string logPath)
    {
        StringBuilder sb = new StringBuilder();

        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");
        sb.AppendLine("setlocal");

        // 日志：每一步都记。出错时用户能把这个文件发过来。
        //
        // 注意 set 的引号写法：set "VAR=值" 里，值本身不能再带引号。
        // 写成 set "DST=""C:\Program Files\memctl"" 的话，
        // %DST% 展开后会带着多余的引号，后面 "%DST%\xxx" 就成了三重引号，cmd 解析直接乱。
        sb.AppendLine("set \"LOG=" + (logPath ?? "") + "\"");
        sb.AppendLine("echo [%date% %time%] 开始替换 > \"%LOG%\"");

        // 等托盘退出。它退出时可能要清理托盘图标，最多几秒。
        sb.AppendLine("timeout /t 2 /nobreak >nul");

        // 强杀。正常情况下托盘已经自己退了，这里是兜底。
        // /F 强制结束，/T 连子进程一起。
        sb.AppendLine("taskkill /IM \"" + (exeName ?? "") + "\" /F /T >nul 2>&1");
        sb.AppendLine("timeout /t 1 /nobreak >nul");

        sb.AppendLine("set \"DST=" + (installDir ?? "") + "\"");
        sb.AppendLine("set \"SRC=" + (stagedDir ?? "") + "\"");

        // 去掉只读。解压出来的文件可能带只读属性，直接覆盖会失败。
        sb.AppendLine("attrib -R -S -H \"%SRC%\\*\" /S /D >nul 2>&1");
        sb.AppendLine("attrib -R -S -H \"%DST%\\*\" /S /D >nul 2>&1");

        sb.AppendLine("echo [%date% %time%] 复制新文件 > \"%LOG%\" 2>&1");
        // /Y 覆盖已存在的文件，/E 连子目录，/I 目录不存在就建，/Q 不逐个问
        sb.AppendLine("xcopy /Y /E /I /Q \"%SRC%\\*\" \"%DST%\\\" >> \"%LOG%\" 2>&1");

        sb.AppendLine("echo [%date% %time%] 清理暂存目录 > \"%LOG%\" 2>&1");
        sb.AppendLine("rd /S /Q \"%SRC%\" >nul 2>&1");

        sb.AppendLine("echo [%date% %time%] 启动新版本 > \"%LOG%\" 2>&1");
        // 启动命令用变量拼路径，别在引号里直接接反斜杠。
        //
        // 写成 start "" "%DST%\"memctl-tray.exe" 的话，cmd 会把 \" 当成转义引号
        // （cmd 里其实不认这个转义），路径就断了——表现是"更新完了但程序没起来"。
        // 先把完整路径存进变量，再 start "%EXE%"，就没有这个歧义了。
        //
        // set "EXE=%DST%\memctl-tray.exe" 的值是 %DST%\memctl-tray.exe，
        // 后面 start "" "%EXE%" 展开后路径带空格也照样能用。
        sb.AppendLine("set \"EXE=%DST%\\" + (exeName ?? "") + "\"");
        sb.AppendLine("start \"\" \"%EXE%\"");

        sb.AppendLine("echo [%date% %time%] 完成 > \"%LOG%\"");
        sb.AppendLine("del \"%~f0\"");
        sb.AppendLine("exit /b 0");
        return sb.ToString();
    }

    /// <summary>
    /// 生成"只报告不替换"的检查结果文案。
    ///
    /// 有新版要说清楚**更新了什么**——用户得知道值不值得现在更新。
    /// GitHub Release 的 body 里通常有变更说明，直接引用前几行。
    /// </summary>
    public static string DescribeAvailable(string currentVersion, string latestVersion, string releaseNotes)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("有新版本");
        sb.AppendLine("  当前  " + currentVersion);
        sb.AppendLine("  最新  " + latestVersion);
        sb.AppendLine();

        string notes = (releaseNotes ?? "").Trim();
        if (notes.Length > 0)
        {
            // 只取前 10 行，再长就没法看了
            string[] lines = notes.Split('\n');
            int n = Math.Min(10, lines.Length);
            sb.AppendLine("  变更说明");
            for (int i = 0; i < n; i++)
            {
                string l = lines[i].TrimEnd();
                if (l.Length == 0) continue;
                sb.AppendLine("    " + l.Trim());
            }
            if (lines.Length > n) sb.AppendLine("    …（完整内容见更新页面）");
        }
        return sb.ToString();
    }
}
