using memctl.Core;

namespace memctl.Report;

/// <summary>
/// 分享报告的自检。
///
/// 这一块的核心是**脱敏**：脱敏漏了就把用户信息发到公开的地方了，
/// 那比功能没做好严重得多。所以脱敏的每一条规则都要有断言。
///
/// 签名是另一半：它必须稳定（同样输入算出同样输出）、
/// 必须可聚合（不同机器同类崩溃算出同样签名）、
/// 必须不含隐私（路径、用户名都不进签名）。
/// </summary>
public static partial class SelfTest
{
    private static void RunShareTests()
    {
        Console.WriteLine();
        Console.WriteLine("分享报告 · 路径脱敏");

        // 路径里的用户名和项目名必须消失
        string red = ShareReport.RedactPath(@"D:\Users\张三\项目A\Ae Cache");
        Check("用户名不出现在脱敏结果里", !red.Contains("张三"), red);
        Check("项目名不出现在脱敏结果里", !red.Contains("项目A"), red);
        Check("盘符保留（是定位线索）", red.StartsWith("D:"), red);
        Check("文件名保留（AE 偏好文件名是固定的，不泄露）", red.Contains("Ae Cache"), red);

        // 目录层数要保留——层数本身是有用信息
        string deep = ShareReport.RedactPath(@"C:\Users\Someone\Documents\Projects\Client\Cache");
        Check("深层路径也脱敏干净",
            !deep.Contains("Someone") && !deep.Contains("Client"), deep);

        // 英文路径同样要处理
        string en = ShareReport.RedactPath(@"C:\Users\john\Videos\Client Project\Ae Cache");
        Check("英文路径里的用户名和项目名也脱掉",
            !en.Contains("john") && !en.Contains("Client Project"), en);

        // 没有盘符的路径
        string rel = ShareReport.RedactPath(@"Users\Someone\Prefs");
        Check("无盘符路径也会脱敏", !rel.Contains("Someone"), rel);

        // 边界
        Check("空路径原样返回", ShareReport.RedactPath("") == "");
        Check("null 不炸", ShareReport.RedactPath(null) == null);
        Check("只有盘符也不炸", ShareReport.RedactPath("D:") != null);

        Console.WriteLine();
        Console.WriteLine("分享报告 · 自由文本脱敏");

        string text = "AE 崩溃于 D:\\Users\\张三\\项目A\\Ae Cache，进程 xyz123";
        string redText = ShareReport.RedactText(text, "张三");
        Check("文本里的路径被脱敏", !redText.Contains("张三"), redText);
        Check("文本里的项目名被脱敏", !redText.Contains("项目A"), redText);
        Check("文本里无关的内容保留", redText.Contains("AE 崩溃于"), redText);

        // 用户名出现在路径外的地方也要脱
        string text2 = "登录用户 张三 启动失败";
        string redText2 = ShareReport.RedactText(text2, "张三");
        Check("路径外的用户名也脱敏", !redText2.Contains("张三"), redText2);

        Check("空文本不炸", ShareReport.RedactText("", "张三") == "");
        Check("null 文本不炸", ShareReport.RedactText(null, "张三") == null);
        Check("用户名为 null 不炸", ShareReport.RedactText("普通文本", null) == "普通文本");

        Console.WriteLine();
        Console.WriteLine("分享报告 · 特征签名");

        // 签名必须稳定
        ShareReport.Snapshot a = new ShareReport.Snapshot
        {
            ExitCode = unchecked((int)0xC0000005),
            AeVersion = "25.6.1",
            TotalGB = 32,
            WasRendering = true,
            MfrCount = 4
        };
        string sig1 = ShareReport.ComputeSignature(a);
        string sig2 = ShareReport.ComputeSignature(a);
        Check("同样输入算出同样签名", sig1 == sig2, sig1);

        // 不同机器的同类崩溃要算出同样签名——这是能聚合的前提。
        // 内存和路数是「维度」不是「类别」，所以不同就该不同签名。
        ShareReport.Snapshot b = new ShareReport.Snapshot
        {
            ExitCode = unchecked((int)0xC0000005),
            AeVersion = "25.6.3",      // 补丁号不同，不影响
            TotalGB = 64,              // 内存不同，是维度不是类别
            WasRendering = true,
            MfrCount = 8               // 路数不同，也是维度
        };
        Check("不同机器的同类崩溃算出同样签名（可聚合）",
            ShareReport.ComputeSignature(b) == sig1,
            ShareReport.ComputeSignature(b) + " vs " + sig1);

        // 维度必须记录下来——入库后靠它做相关性分析
        string dim1 = ShareReport.ComputeDimensions(a);
        string dim2 = ShareReport.ComputeDimensions(b);
        Check("维度里记了内存档位", dim1.Contains("ram="), dim1);
        Check("维度里记了并发档位", dim1.Contains("mfr="), dim1);
        Check("维度能区分不同机器", dim1 != dim2, dim1 + " vs " + dim2);

        // 渲染中和预览中必须区分开——这是两类完全不同的问题
        ShareReport.Snapshot c = new ShareReport.Snapshot
        {
            ExitCode = unchecked((int)0xC0000005),
            AeVersion = "25.6.1",
            TotalGB = 32,
            WasRendering = false,
            MfrCount = 4
        };
        Check("渲染中与预览中的崩溃签名不同",
            ShareReport.ComputeSignature(c) != sig1,
            ShareReport.ComputeSignature(c));

        // 签名里绝不能有隐私
        string sigText = ShareReport.ComputeSignature(a);
        Check("签名里不含路径分隔符", !sigText.Contains("\\") && !sigText.Contains("/"), sigText);
        Check("签名里不含盘符", !sigText.Contains(":"), sigText);

        // 退出码分类
        Check("访问冲突归为 access-violation",
            ShareReport.ExitClass(unchecked((int)0xC0000005)) == "access-violation");
        Check("堆损坏归为 heap-corruption",
            ShareReport.ExitClass(unchecked((int)0xC0000374)) == "heap-corruption");
        Check("内存耗尽归为 out-of-memory",
            ShareReport.ExitClass(unchecked((int)0xC0000017)) == "out-of-memory");
        Check("正常退出归为 clean",
            ShareReport.ExitClass(0) == "clean");
        Check("拿不到退出码归为 unknown",
            ShareReport.ExitClass(null) == "unknown");

        // 内存与路数分档
        Check("4GB 归为 <8G", ShareReport.MemoryBucket(4) == "<8G");
        Check("8GB 归为 8-16G（下界包含）", ShareReport.MemoryBucket(8) == "8-16G");
        Check("16GB 归为 16-32G（下界包含，16 是 AE 的关键分界线）",
            ShareReport.MemoryBucket(16) == "16-32G");
        Check("32GB 归为 32G+（下界包含）", ShareReport.MemoryBucket(32) == "32G+");
        Check("64GB 归为 32G+", ShareReport.MemoryBucket(64) == "32G+");
        Check("读不到内存归为 unknown", ShareReport.MemoryBucket(0) == "unknown");

        Console.WriteLine();
        Console.WriteLine("分享报告 · 输出格式");

        // 文本版要包含检索用的签名
        a.Signature = ShareReport.ComputeSignature(a);
        a.Dimensions = ShareReport.ComputeDimensions(a);
        string txt = ShareReport.BuildText(a);
        Check("文本版里有签名", txt.Contains(a.Signature), a.Signature);
        Check("文本版里有发生条件", txt.Contains(a.Dimensions), a.Dimensions);
        Check("文本版说明了这是检索钥匙", txt.Contains("检索"), null);
        Check("文本版声明了路径已脱敏", txt.Contains("脱敏"), null);

        // JSON 版必须是合法 JSON
        string js = ShareReport.BuildJson(a);
        Check("JSON 有开始和结束括号", js.TrimStart().StartsWith("{") && js.TrimEnd().EndsWith("}"), null);
        Check("JSON 里有签名字段", js.Contains("\"signature\""), null);
        Check("JSON 里有退出码分类字段", js.Contains("\"exit_class\""), null);

        // JSON 字符串转义
        Check("引号被转义",
            ShareReport.JsonStr("他说\"好\"") == "\"他说\\\"好\\\"\"",
            ShareReport.JsonStr("他说\"好\""));
        Check("换行被转义", ShareReport.JsonStr("a\nb") == "\"a\\nb\"", ShareReport.JsonStr("a\nb"));
        Check("反斜杠被转义", ShareReport.JsonStr("a\\b") == "\"a\\\\b\"", ShareReport.JsonStr("a\\b"));
        Check("null 变空串", ShareReport.JsonStr(null) == "\"\"");

        // 空快照不该崩
        Check("null 快照的文本版有兜底", ShareReport.BuildText(null).Length > 0);
        Check("null 快照的 JSON 版有兜底", ShareReport.BuildJson(null) == "{}");
    }
}
