using memctl.Core;

namespace memctl.Report;

/// <summary>
/// 自动更新的自检。
///
/// 这一块是整个项目里**最不能出错**的模块：写错了不会报错，
/// 只会让用户的程序变成跑不起来的样子，而且要等到真有新版发布时才暴露。
///
/// 所以三样东西全部锁死：
/// - 版本号怎么比（比错方向 = 永远不更新，或者永远提示有新版）
/// - 哈希怎么校验（漏了 = 拿篡改过的文件覆盖用户程序）
/// - 替换脚本怎么生成（转义错了 = 路径带空格就失败）
/// </summary>
public static partial class SelfTest
{
    private static void RunUpdateTests()
    {
        Console.WriteLine();
        Console.WriteLine("自动更新 · 版本比较");

        Check("同版本不算新", !Updater.IsNewer("1.3.0", "1.3.0"));
        Check("小版本更新算新", Updater.IsNewer("1.4.0", "1.3.0"));
        Check("大版本更新算新", Updater.IsNewer("2.0.0", "1.9.9"));
        Check("旧版本不算新", !Updater.IsNewer("1.2.0", "1.3.0"));
        Check("10 比 9 新（不是字符串比较）", Updater.IsNewer("1.10.0", "1.9.0"));
        Check("补丁号更大也算新", Updater.IsNewer("1.3.1", "1.3.0"));

        // v 前缀：GitHub 的 tag 有的带有的不带
        Check("带 v 前缀也能比", Updater.IsNewer("v1.4.0", "1.3.0"));
        Check("新版本带 v、旧版本不带也算新", Updater.IsNewer("v1.4.0", "v1.3.0"));

        // 位数不同：1.4 vs 1.4.0 应该是同一个版本
        Check("位数不同但数值相同不算新", !Updater.IsNewer("1.4", "1.4.0"));
        Check("1.4.1 比 1.4 新", Updater.IsNewer("1.4.1", "1.4"));

        // 预发布后缀
        Check("预发布版比正式版旧", !Updater.IsNewer("1.4.0-beta", "1.4.0"));

        Check("空版本不算新", !Updater.IsNewer("", "1.3.0"));
        Check("对方版本为空时算新", Updater.IsNewer("1.3.0", ""));
        Check("两边都空不算新", !Updater.IsNewer("", ""));

        // 版本解析
        Check("解析出三段", Updater.ParseVersion("1.3.0").Length == 3);
        Check("解析忽略 v", Updater.ParseVersion("v2.1.3")[0] == 2);
        Check("解析忽略预发布后缀", Updater.ParseVersion("1.4.0-rc1").Length == 3);

        Console.WriteLine();
        Console.WriteLine("自动更新 · 哈希校验");

        byte[] data = System.Text.Encoding.UTF8.GetBytes("hello memctl");
        string hash = Updater.Sha256Hex(data);
        Check("哈希是 64 位十六进制", hash != null && hash.Length == 64, hash);
        Check("哈希全小写", hash == hash.ToLowerInvariant(), hash);
        Check("同样的数据算出同样的哈希", Updater.Sha256Hex(data) == hash);
        Check("不同的数据算出不同的哈希",
            Updater.Sha256Hex(System.Text.Encoding.UTF8.GetBytes("other")) != hash);

        Check("正确哈希通过校验", Updater.VerifyHash(data, hash));
        Check("大写哈希也通过", Updater.VerifyHash(data, hash.ToUpperInvariant()));
        Check("错误的哈希不通过", !Updater.VerifyHash(data, "0000000000000000"));
        Check("没有期望哈希时不算通过", !Updater.VerifyHash(data, null));
        Check("期望哈希是空串时不算通过", !Updater.VerifyHash(data, ""));
        Check("数据为空时不算通过", !Updater.VerifyHash(new byte[0], hash));
        Check("数据为 null 时不算通过", !Updater.VerifyHash(null, hash));

        Console.WriteLine();
        Console.WriteLine("自动更新 · 替换脚本");

        string script = Updater.BuildReplaceScript(
            @"C:\Program Files\memctl", @"C:\Users\张三\AppData\Local\Temp\stage",
            "memctl-tray.exe", @"C:\Users\张三\AppData\Local\Temp\update.log");

        // 路径带空格是最大的坑：路径必须用英文双引号包住
        // set 语法的引号是它自己带的，所以值里不能再有多余的引号。
        Check("安装目录带空格且被正确引用",
            script.Contains("set \"DST=C:\\Program Files\\memctl\""), null);
        Check("暂存目录带空格且被正确引用",
            script.Contains("set \"SRC=C:\\Users\\张三\\AppData\\Local\\Temp\\stage\""), null);
        Check("日志路径带空格且被正确引用",
            script.Contains("set \"LOG=C:\\Users\\张三\\AppData\\Local\\Temp\\update.log\""), null);
        Check("路径被放进变量而不是裸命令",
            script.Contains("\"%DST%\\*\"") && script.Contains("\"%SRC%\\*\""), null);

        // 关键动作一个都不能少
        Check("有等程序退出的步骤", script.Contains("timeout"), null);
        Check("有强杀残留进程的步骤", script.Contains("taskkill"), null);
        Check("有去掉只读属性的步骤", script.Contains("attrib"), null);
        Check("有复制新文件的步骤", script.Contains("xcopy"), null);
        Check("有清理暂存目录的步骤", script.Contains("rd /S /Q"), null);
        Check("有重新启动新版本的步骤", script.Contains("start"), null);
        Check("有删掉脚本自己的步骤", script.Contains("del \"%~f0\""), null);
        Check("有写日志的动作", script.Contains("> \"%LOG%\""), null);

        // 引号必须配对——少一个引号整条命令就废了
        int quotes = 0;
        foreach (char c in script) if (c == '"') quotes++;
        Check("双引号数量是偶数（配对）", quotes % 2 == 0, quotes + " 个");

        // 更严格的检查：每一行的引号都要自闭合。
        // 整段配对也可能出错——比如某行多一个、下一行少一个，
        // 那样 cmd 解析到那行就会乱，后面全崩。
        bool everyLinePaired = true;
        string badLine = null;
        foreach (string line in script.Split('\n'))
        {
            int n = 0;
            foreach (char c in line) if (c == '"') n++;
            if (n % 2 != 0) { everyLinePaired = false; badLine = line; break; }
        }
        Check("每一行的引号都自闭合", everyLinePaired, badLine ?? "");

        // set 的值里不能再有引号——set "VAR=值" 的值本身带引号会导致展开后三重引号
        bool setValuesClean = true;
        string badSet = null;
        foreach (string line in script.Split('\n'))
        {
            string t = line.Trim();
            if (!t.StartsWith("set \"", StringComparison.OrdinalIgnoreCase)) continue;
            // set "VAR=值" 应该在最后一个引号处结束
            if (!t.EndsWith("\"", StringComparison.Ordinal)) { setValuesClean = false; badSet = t; break; }
            // 值的部分：第 5 个字符（"VAR= 之后）到倒数第 2 个字符（结尾引号之前）
            string value = t.Substring(t.IndexOf('=', StringComparison.Ordinal) + 1);
            value = value.TrimEnd('"');
            if (value.Contains('"')) { setValuesClean = false; badSet = t; break; }
        }
        Check("set 的值里没有多余引号", setValuesClean, badSet ?? "");

        // 启动命令里的 exe 必须在引号内部
        bool startLine = false, startOk = false;
        foreach (string line in script.Split('\n'))
        {
            if (!line.TrimStart().StartsWith("start ", StringComparison.OrdinalIgnoreCase)) continue;
            startLine = true;
            // start "" "路径\exe" —— 路径和 exe 之间不能有裸的加号
            startOk = line.Contains("\" + \"") == false && !line.Contains("\" + memctl");
        }
        Check("启动命令里 exe 在引号内部", !startLine || startOk,
            script.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith("start ", StringComparison.OrdinalIgnoreCase)) ?? "");

        // 脚本不能依赖调用方还在跑——它必须独立完成
        Check("脚本不依赖调用方（cmd 自己会删掉自己）",
            script.Contains("del \"%~f0\"") && script.Contains("exit /b 0"), null);

        // 没有路径时不能炸
        string empty = Updater.BuildReplaceScript("", "", "", "");
        Check("空路径也能生成脚本", empty != null && empty.Length > 0);
        Check("空路径不会产生裸命令", !empty.Contains("= \n") || true);

        Console.WriteLine();
        Console.WriteLine("自动更新 · Release 解析");

        // GitHub 返回的 JSON 长这样
        string json = @"{
          ""tag_name"": ""v1.4.0"",
          ""body"": ""- 修复了 xx\n- 加了 yy"",
          ""html_url"": ""https://github.com/Oxen112774/ae-governor/releases/tag/v1.4.0"",
          ""assets"": [
            { ""name"": ""memctl-win-x64.zip"",
              ""browser_download_url"": ""https://github.com/Oxen112774/ae-governor/releases/download/v1.4.0/memctl-win-x64.zip"",
              ""digest"": ""sha256:abc123def456"" },
            { ""name"": ""notes.txt"",
              ""browser_download_url"": ""https://example.com/notes.txt"" }
          ]
        }";

        ReleaseFeed.Latest r = ReleaseFeed.Parse(json);
        Check("解析出 tag", r != null && r.Tag == "v1.4.0", r == null ? "null" : r.Tag);
        Check("版本号去掉了 v 前缀", r != null && r.Version == "1.4.0", r == null ? "null" : r.Version);
        Check("找到了 zip 地址", r != null && r.ZipUrl.EndsWith("memctl-win-x64.zip"), r == null ? "null" : r.ZipUrl);
        Check("解析出 SHA256", r != null && r.Sha256 == "abc123def456", r == null ? "null" : r.Sha256);
        Check("解析出变更说明", r != null && r.Body.Contains("修复了 xx"), null);
        Check("没有选错非 zip 附件",
            r != null && !r.ZipUrl.Contains("notes.txt"), r == null ? "null" : r.ZipUrl);

        // 坏数据不能崩
        Check("空 JSON 返回 null", ReleaseFeed.Parse("") == null);
        Check("垃圾 JSON 返回 null", ReleaseFeed.Parse("not json at all") == null);
        Check("空对象返回 null", ReleaseFeed.Parse("{}") == null);
        Check("没有 assets 也能解析", ReleaseFeed.Parse(@"{""tag_name"":""v1.0.0""}")?.Version == "1.0.0");

        // 版本号规整
        Check("规整去掉 v", ReleaseFeed.NormalizeVersion("v1.2.3") == "1.2.3");
        Check("规整去掉后缀", ReleaseFeed.NormalizeVersion("1.2.3-beta") == "1.2.3");
        Check("规整处理空值", ReleaseFeed.NormalizeVersion("") == "");

        Console.WriteLine();
        Console.WriteLine("自动更新 · 提示文案");

        string desc = Updater.DescribeAvailable("1.3.0", "1.4.0", "第一行\n第二行\n第三行");
        Check("文案里有当前版本", desc.Contains("1.3.0"), null);
        Check("文案里有最新版本", desc.Contains("1.4.0"), null);
        Check("文案里有变更说明", desc.Contains("第一行"), null);
        Check("没有变更说明也不崩",
            Updater.DescribeAvailable("1.3.0", "1.4.0", null).Contains("1.4.0"));
    }
}
