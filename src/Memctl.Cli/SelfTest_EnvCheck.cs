using memctl.Core;
using memctl.Probe;

namespace memctl.Report;

public static partial class SelfTest
{
    static partial void RunEnvCheckTests()
    {
        Console.WriteLine();
        Console.WriteLine("环境预检");
        const ulong GB = 1073741824UL;
        ulong total = 16 * GB;

        var auto = EnvCheck.JudgePagefile(new[] { @"?:\pagefile.sys" }, false, total, 48 * GB, 100, false);
        Check("页文件自动管理 → 参考", auto.Level == GuardLevel.Info && auto.Actual.Contains("自动管理"), auto.Actual);

        var ok = EnvCheck.JudgePagefile(new[] { @"C:\pagefile.sys 32768 65536" }, false, total, 48 * GB, 100, false);
        Check("页文件 32/64 GB → 正常", ok.Level == GuardLevel.Ok && ok.Actual.Contains("32 GB") && ok.Actual.Contains("64 GB"), ok.Actual);

        var small = EnvCheck.JudgePagefile(new[] { @"D:\pagefile.sys 2048 2048" }, false, total, 18 * GB, 100, false);
        Check("页文件 2 GB → 警告且含过小", small.Level == GuardLevel.Warn && small.Actual.Contains("过小"), small.Actual);

        var closed = EnvCheck.JudgePagefile(Array.Empty<string>(), false, total, total, 100, false);
        Check("页文件关闭 → 警告且含关闭", closed.Level == GuardLevel.Warn && (closed.Actual + closed.Advice).Contains("关闭"), closed.Actual);

        var temp = EnvCheck.JudgePagefile(new[] { @"C:\pagefile.sys 32768 65536" }, true, total, 48 * GB, 100, false);
        Check("临时页文件 → 警告", temp.Level == GuardLevel.Warn && temp.Actual.Contains("临时页文件"), temp.Actual);

        var lowDisk = EnvCheck.JudgePagefile(new[] { @"C:\pagefile.sys 32768 65536" }, false, total, 48 * GB, 5, false);
        Check("页文件所在盘剩 5 GB → 警告", lowDisk.Level == GuardLevel.Warn && lowDisk.Actual.Contains("没法再长"), lowDisk.Actual);

        var noDir = EnvCheck.JudgeCacheDisk("", "40", 100, 5);
        Check("缓存盘：偏好里没有目录 → 不出项", noDir.Level == GuardLevel.Ok && string.IsNullOrEmpty(noDir.Actual));

        var cacheLow = EnvCheck.JudgeCacheDisk(@"E:\cache", "40", 3, 5);
        Check("缓存盘剩 3 GB → 警告", cacheLow.Level == GuardLevel.Warn && cacheLow.Actual.Contains("只剩"), cacheLow.Actual);

        var cacheFill = EnvCheck.JudgeCacheDisk(@"E:\cache", "40", 30, 5);
        Check("缓存上限 40 GB 而盘剩 30 GB → 警告且含写满",
            cacheFill.Level == GuardLevel.Warn && cacheFill.Actual.Contains("写满"), cacheFill.Actual);

        var cacheOk = EnvCheck.JudgeCacheDisk(@"E:\cache", "40", 100, 5);
        Check("缓存盘剩 100 GB → 正常", cacheOk.Level == GuardLevel.Ok, cacheOk.Actual);

        var dups = EnvCheck.FindDuplicatePlugins(new[]
        {
            Path.Combine("root", "a", "X.aex"),
            Path.Combine("root", "b", "x.AEX"),
            Path.Combine("root", "a", "Y.aex")
        });
        Check("重复插件：同名不分大小写命中一组", dups.Count == 1 && dups[0].Paths.Count == 2, dups.Count + " 组");

        Check("字体阻断只认 25.x",
            EnvCheck.IsFontBlockRisk("25.6") && !EnvCheck.IsFontBlockRisk("26.0") &&
            !EnvCheck.IsFontBlockRisk("26.2") && !EnvCheck.IsFontBlockRisk(null));

        GpuAdapter intel = new GpuAdapter { VendorId = 0x8086 };
        GpuAdapter nv = new GpuAdapter { VendorId = 0x10DE };
        GpuAdapter amd = new GpuAdapter { VendorId = 0x1002 };
        Check("双显卡判定：Intel + NVIDIA 真，AMD + NVIDIA 假",
            EnvCheck.IsDualGpuIntelNvidia(new[] { intel, nv }) && !EnvCheck.IsDualGpuIntelNvidia(new[] { amd, nv }));

        Check("字体阻断输出解析：开启 / 关闭 / 未配置",
            EnvCheck.ParseFontBlockMitigation("BlockUntrustedFonts : ON") == true &&
            EnvCheck.ParseFontBlockMitigation("FontDisable: OFF") == false &&
            EnvCheck.ParseFontBlockMitigation("NONE") == null &&
            EnvCheck.ParseFontBlockMitigation("") == null);

        Config legacy = Config.Parse(@"{ ""Root"": ""E:\\var"", ""Intent"": ""Render"" }");
        Check("旧配置缺新键：保护阈值 / 黑匣子 / 插件规则都回填默认值",
            legacy != null && legacy.ProtectCfg != null && legacy.ProtectCfg.CommitWarnPct == 82 &&
            legacy.BlackBox != null && legacy.BlackBox.IntervalSeconds == 5 &&
            legacy.PluginRules != null && legacy.PluginRules.Length == 1);
    }
}
