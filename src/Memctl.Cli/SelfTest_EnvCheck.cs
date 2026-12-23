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

        SavedState tempSaved = new SavedState
        {
            TempSnapshotComplete = true,
            TempOriginal = @"C:\Users\A B\Temp",
            TempOriginalExists = true,
            TempOriginalType = "REG_SZ",
            TmpOriginalExists = false
        };
        var tempPlan = memctl.Program.BuildTempRestorePlan(tempSaved);
        Check("TEMP/TMP 分别按各自原值恢复，保留带空格路径与类型",
            tempPlan[0].Value == tempSaved.TempOriginal && tempPlan[0].Type == "REG_SZ" &&
            tempPlan[1].Name == "TMP" && tempPlan[1].Known && !tempPlan[1].Exists);
        var legacyTempPlan = memctl.Program.BuildTempRestorePlan(new SavedState { TempOriginal = @"C:\Temp" });
        Check("旧记录缺失 TMP 时标为未知，不猜默认路径",
            legacyTempPlan[0].Known && !legacyTempPlan[1].Known);
        var parsedTemp = memctl.Program.ParseEnvironmentValue("TEMP", 0,
            "\r\nHKEY_CURRENT_USER\\Environment\r\n    TEMP    REG_SZ    C:\\Users\\A B\\Temp\r\n");
        var missingTmp = memctl.Program.ParseEnvironmentValue("TMP", 1,
            "ERROR: The system was unable to find the specified registry key or value.");
        var emptyTemp = memctl.Program.ParseEnvironmentValue("TEMP", 0, "    TEMP    REG_SZ");
        Check("注册表原值解析保留空格路径，并区分缺失与空字符串",
            parsedTemp.Exists && parsedTemp.Value == @"C:\Users\A B\Temp" && parsedTemp.Type == "REG_SZ" &&
            missingTmp.Known && !missingTmp.Exists && emptyTemp.Exists && emptyTemp.Value == "");

        PagefileBackup pf = new PagefileBackup
        {
            AutomaticManaged = false,
            Settings = new List<PagefileSettingBackup>
            {
                new PagefileSettingBackup { Name = @"C:\pagefile.sys", InitialSize = 1024, MaximumSize = 2048 },
                new PagefileSettingBackup { Name = @"D:\pagefile.sys", InitialSize = 4096, MaximumSize = 4096 }
            }
        };
        string pfRestore = memctl.Program.BuildPagefileRestoreScript(pf);
        Check("页文件恢复脚本逐项重建并恢复原来的手动管理模式",
            pfRestore.Contains(@"Name='C:\pagefile.sys';InitialSize=1024;MaximumSize=2048") &&
            pfRestore.Contains(@"Name='D:\pagefile.sys';InitialSize=4096;MaximumSize=4096") &&
            pfRestore.Contains("AutomaticManagedPagefile=$false"));
        string autoRestore = memctl.Program.BuildPagefileRestoreScript(new PagefileBackup
        {
            AutomaticManaged = true,
            Settings = new List<PagefileSettingBackup>()
        });
        Check("原本自动管理时才在恢复末尾切回自动管理",
            autoRestore.Contains("AutomaticManagedPagefile=$true") && pf.IsValid() &&
            !new PagefileBackup { Settings = null }.IsValid());
        PagefileBackup parsedPf = memctl.Program.ParsePagefileBackup(
            "noise\r\nMEMCTL-SNAPSHOT:{\"AutomaticManaged\":false,\"Settings\":[{\"Name\":\"D:\\\\pagefile.sys\",\"InitialSize\":123,\"MaximumSize\":456}]}\r\n");
        Check("页文件 CIM 快照只接受完整标记与字段",
            parsedPf != null && parsedPf.AutomaticManaged == false && parsedPf.Settings.Count == 1 &&
            parsedPf.Settings[0].InitialSize == 123 && parsedPf.Settings[0].MaximumSize == 456 &&
            memctl.Program.ParsePagefileBackup("MEMCTL-SNAPSHOT:{}") == null);

        var legacyRollback = EnvCheck.CheckRollbackRecords(new Config
        {
            Saved = new SavedState { TempApplied = true, PagefileApplied = true, PagefileOriginal = @"C:\pagefile.sys" }
        });
        Check("旧版不完整回退记录进入环境预检并明确拒绝猜测",
            legacyRollback.Count == 2 && legacyRollback.All(x => x.Level == GuardLevel.Warn) &&
            legacyRollback.Any(x => x.Title.Contains("TEMP")) && legacyRollback.Any(x => x.Title.Contains("页文件")));
        var interruptedRollback = EnvCheck.CheckRollbackRecords(new Config
        {
            Saved = new SavedState { PagefileBackup = pf, PagefileApplied = false }
        });
        Check("页文件中断快照会在环境预检提示完成恢复",
            interruptedRollback.Count == 1 && interruptedRollback[0].Actual.Contains("中断"));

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
