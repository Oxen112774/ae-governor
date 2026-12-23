using System.Diagnostics;
using memctl.Core;
using memctl.Probe;

namespace memctl.Report;

/// <summary>
/// 内置自检。不依赖任何测试框架，`memctl selftest` 即可跑，
/// 这样开源后别人 clone 下来不用装 xunit 也能验证核心逻辑。
/// </summary>
public static partial class SelfTest
{
    private static int _pass;
    private static int _fail;

    static partial void RunGpuTests();
    static partial void RunEnvCheckTests();
    static partial void RunBlackBoxTests();
    static partial void RunProtectTests();

    private static void Check(string name, bool ok, string detail = null)
    {
        if (ok)
        {
            _pass++;
            Console.ForegroundColor = ConsoleColor.Green;
            Console.Write("  PASS  ");
        }
        else
        {
            _fail++;
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Write("  FAIL  ");
        }
        Console.ResetColor();
        Console.WriteLine(name + (detail == null ? "" : "   → " + detail));
    }

    private static AeSignals Ae(int count, double cpu, double slope,
        bool fg = false, double uptime = 60) => new AeSignals
        {
            Exists = true,
            ProcessCount = count,
            CpuPercent = cpu,
            PrivateSlopeMBps = slope,
            Foreground = fg,
            UptimeSeconds = uptime,
            PrivateMB = 1000,
            WorkingSetMB = 500
        };

    public static int Run()
    {
        _pass = 0;
        _fail = 0;

        PhaseThresholds t = new PhaseThresholds();
        PhaseMachine m = new PhaseMachine(t);

        Console.WriteLine();
        Console.WriteLine("阶段判定");
        Check("AE 不存在 → 空闲", m.Classify(null) == Phase.Idle);
        Check("AE 未运行 → 空闲", m.Classify(AeSignals.Absent) == Phase.Idle);
        Check("启动 10 秒内 → 启动中",
            m.Classify(Ae(1, 10, 0, uptime: 10)) == Phase.Launching,
            "uptime=10");
        Check("出现两个 AfterFX → 渲染",
            m.Classify(Ae(2, 5, 0)) == Phase.Rendering,
            "并发帧渲染会派生子进程");
        Check("CPU 65% → 渲染",
            m.Classify(Ae(1, 65, 0)) == Phase.Rendering);
        Check("CPU 低但私有提交暴涨 → 渲染",
            m.Classify(Ae(1, 5, 50)) == Phase.Rendering,
            "斜率 50 MB/s");
        Check("前台 + CPU 30% → 预览缓存",
            m.Classify(Ae(1, 30, 0, fg: true)) == Phase.Caching);
        Check("CPU 5% → 编辑", m.Classify(Ae(1, 5, 0)) == Phase.Steady);

        Console.WriteLine();
        Console.WriteLine("策略表不变量");
        foreach (Intent intent in new[] { Intent.Smooth, Intent.Render })
        {
            foreach (Phase p in Enum.GetValues<Phase>())
            {
                PhasePolicy pol = PolicyTable.For(intent, p);
                Check($"{intent}/{p} 不回收剪辑软件", pol.AllowTrimEditor == false);
            }
        }
        Check("渲染阶段必带预检", PolicyTable.For(Intent.Smooth, Phase.Rendering).RunPreflight);
        Check("空闲阶段不做预检", !PolicyTable.For(Intent.Smooth, Phase.Idle).RunPreflight);

        foreach (Phase p in Enum.GetValues<Phase>())
        {
            PhasePolicy pol = PolicyTable.For(Intent.Smooth, p);
            bool ok = pol.BackgroundMemoryPriority < pol.EditorMemoryPriority;
            Check($"{p} 后台优先级低于剪辑软件", ok,
                $"{pol.BackgroundMemoryPriority} < {pol.EditorMemoryPriority}");
        }

        foreach (Phase p in Enum.GetValues<Phase>())
        {
            PhasePolicy pol = PolicyTable.For(Intent.Smooth, p);
            Check($"{p} 有可解释的理由", !string.IsNullOrWhiteSpace(pol.Rationale));
        }

        Console.WriteLine();
        Console.WriteLine("预渲染排序");
        PlanReport rep = new PlanReport
        {
            comps = new List<PlanComp>
            {
                new PlanComp { name = "root", used = 0, weight = 999 },
                new PlanComp { name = "a", used = 2, weight = 50 },
                new PlanComp { name = "b", used = 1, weight = 90 }
            }
        };
        List<PlanComp> ranked = Plan.Rank(rep, 5);
        Check("排除没有被引用的根合成", ranked.Count == 2 && !ranked.Exists(c => c.used == 0));
        Check("按权重从高到低", ranked[0].name == "b" && ranked[1].name == "a");
        Check("全是根合成时不再过滤", Plan.Rank(new PlanReport
        {
            comps = new List<PlanComp> { new PlanComp { name = "x", used = 0, weight = 1 } }
        }, 5).Count == 1);

        string reliabilityRoot = NewSelftestRoot();
        try
        {
            string prefsPath = Path.Combine(reliabilityRoot, "After Effects 26.0 Prefs.txt");
            File.WriteAllText(prefsPath, "[\"Concurrent Frame Rendering\"]\r\n\t\"Enabled\" = \"01\"\r\n");
            AEPrefs first = new AEPrefs { FilePath = prefsPath };
            AEPrefs stale = new AEPrefs { FilePath = prefsPath };
            first.Load();
            stale.Load();
            first.Set("Concurrent Frame Rendering", "First", "\"1\"");
            first.Commit();
            stale.Set("Concurrent Frame Rendering", "Second", "\"2\"");
            stale.Commit();
            AEPrefs merged = new AEPrefs { FilePath = prefsPath };
            merged.Load();
            Check("偏好提交重读并重放改动，不用旧快照覆盖其它写入",
                merged.Get("Concurrent Frame Rendering", "First") == "1" &&
                merged.Get("Concurrent Frame Rendering", "Second") == "2");

            string noOpPath = Path.Combine(reliabilityRoot, "NoOp Prefs.txt");
            File.WriteAllText(noOpPath, "[\"Concurrent Frame Rendering\"]\r\n\t\"Mfr\" = \"4\"\r\n\t\"Reserve\" = \"20\"\r\n");
            AEPrefs changedFirst = new AEPrefs { FilePath = noOpPath };
            AEPrefs explicitNoOp = new AEPrefs { FilePath = noOpPath };
            changedFirst.Load();
            explicitNoOp.Load();
            changedFirst.Set("Concurrent Frame Rendering", "Mfr", "\"6\"");
            changedFirst.Commit();
            explicitNoOp.Set("Concurrent Frame Rendering", "Mfr", "\"4\"");
            explicitNoOp.Set("Concurrent Frame Rendering", "Reserve", "\"30\"");
            explicitNoOp.Commit();
            AEPrefs noOpMerged = new AEPrefs { FilePath = noOpPath };
            noOpMerged.Load();
            Check("旧快照里的 no-op 显式设置也进入锁内重放",
                noOpMerged.Get("Concurrent Frame Rendering", "Mfr") == "4" &&
                noOpMerged.Get("Concurrent Frame Rendering", "Reserve") == "30");

            string concurrentPath = Path.Combine(reliabilityRoot, "Concurrent Prefs.txt");
            File.WriteAllText(concurrentPath, "[\"Concurrent Frame Rendering\"]\r\n");
            List<AEPrefs> writers = new List<AEPrefs>();
            for (int i = 0; i < 6; i++)
            {
                AEPrefs writer = new AEPrefs { FilePath = concurrentPath };
                writer.Load();
                writers.Add(writer);
            }
            string concurrentError = null;
            using (ManualResetEventSlim start = new ManualResetEventSlim(false))
            {
                Task[] tasks = writers.Select((writer, index) => Task.Run(() =>
                {
                    start.Wait();
                    writer.Set("Concurrent Frame Rendering", "Parallel" + index, "\"1\"");
                    writer.Commit();
                })).ToArray();
                try { start.Set(); Task.WaitAll(tasks); }
                catch (Exception ex) { concurrentError = ex.GetBaseException().Message; }
            }
            AEPrefs concurrent = new AEPrefs { FilePath = concurrentPath };
            concurrent.Load();
            Check("多个并行偏好提交互不丢改动",
                concurrentError == null && Enumerable.Range(0, 6).All(i =>
                    concurrent.Get("Concurrent Frame Rendering", "Parallel" + i) == "1"), concurrentError);

            string aep = Path.Combine(reliabilityRoot, "expanded-too-large.aep");
            byte[] expanded = System.Text.Encoding.ASCII.GetBytes(new string('x', 128 * 1024));
            using (FileStream output = File.Create(aep))
            using (System.IO.Compression.GZipStream gzip = new System.IO.Compression.GZipStream(
                output, System.IO.Compression.CompressionMode.Compress))
                gzip.Write(expanded, 0, expanded.Length);
            bool bounded = false;
            try { Plan.Scan(aep, 64 * 1024); }
            catch (InvalidDataException) { bounded = true; }
            Check("AEP 解压后超过上限会拒绝扫描", bounded);
        }
        finally { TryDelete(reliabilityRoot); }

        Console.WriteLine();
        Console.WriteLine("其它");
        Config cfg = new Config();
        int rec = Preflight.RecommendFrames(cfg);
        Check("推荐并发路数在合理区间", rec >= 2 && rec <= Math.Max(2, cfg.MaxConcurrentFrames),
            $"{Environment.ProcessorCount} 线程 → {rec} 路");
        Check("意图默认是流畅", new Config().Intent == Intent.Smooth);
        Check("保护名单包含系统进程", cfg.IsProtected("csrss", null) && cfg.IsProtected("svchost", null));
        Check("保护名单不含剪辑软件", !cfg.IsProtected("AfterFX", null));

        Console.WriteLine();
        Console.WriteLine("崩溃防护");
        Check("26.0 / 26.2 判为受压缩磁盘缓存影响",
            Guard.IsCompressedCacheRisk("26.0") && Guard.IsCompressedCacheRisk("26.2"));
        Check("25.6 不受压缩磁盘缓存影响", !Guard.IsCompressedCacheRisk("25.6"));

        string fatalVerdict = Guard.Verdict(new[] { GuardLevel.Ok, GuardLevel.Fatal });
        string warnVerdict = Guard.Verdict(new[] { GuardLevel.Warn, GuardLevel.Info });
        Check("等级聚合结论跟着最高等级走",
            fatalVerdict.Contains("崩溃") && warnVerdict.Contains("值得处理") &&
            Guard.Verdict(new[] { GuardLevel.Ok }) == "没有发现已知的崩溃风险。",
            fatalVerdict);

        Check("缓存阈值边界：刚好等于阈值不算超",
            !Guard.IsCacheOver(Guard.CacheWarnBytes) && Guard.IsCacheOver(Guard.CacheWarnBytes + 1));

        Check("崩溃特征行识别",
            Guard.LooksLikeCrashLine("CRASH: GPF at 0x1234") &&
            Guard.LooksLikeCrashLine("\tat AEGP_PluginEntry+0x20") &&
            Guard.LooksLikeCrashLine("Unhandled exception in render") &&
            !Guard.LooksLikeCrashLine("Plugin Loading ok") &&
            !Guard.LooksLikeCrashLine(""));

        GuardState st = new GuardState
        {
            Pid = 4242,
            Phase = "Rendering",
            PrivateMB = 8123.5,
            WorkingSetMB = 2048.25,
            LastSeenUtc = new DateTime(2026, 12, 12, 9, 30, 0, DateTimeKind.Utc),
            Graceful = false
        };
        GuardState back = Guard.ParseState(Guard.SerializeState(st));
        Check("上次退出状态序列化往返",
            back != null && back.Pid == 4242 && back.Phase == "Rendering" &&
            Math.Abs(back.PrivateMB - 8123.5) < 0.001 &&
            Math.Abs((back.LastSeenUtc - st.LastSeenUtc).TotalSeconds) < 1,
            back == null ? "反序列化失败" : "PID " + back.Pid);

        Check("没有退出证据时不因偏好未回写就断言异常退出",
            Guard.ClassifyExit(st, false, st.LastSeenUtc.AddMinutes(-1)) != ExitVerdict.Suspect);
        Check("仅凭偏好回写时间戳不断言正常退出",
            Guard.ClassifyExit(st, false, st.LastSeenUtc.AddMinutes(1)) != ExitVerdict.Clean);
        Check("进程退出码 0 可直接确认正常收尾",
            Guard.ClassifyExit(st, false, null, 0) == ExitVerdict.Clean);
        Check("非零退出码优先于偏好时间戳且只判疑似异常",
            Guard.ClassifyExit(st, false, st.LastSeenUtc.AddMinutes(1), unchecked((int)0xC0000005)) == ExitVerdict.Suspect);
        GuardState sessionState = new GuardState
        {
            Pid = 4243,
            LastSeenUtc = st.LastSeenUtc,
            ExitCode = 0,
            SessionHadAbnormalExit = true
        };
        Check("较早进程异常不会被最后进程退出码 0 改写为正常",
            Guard.ClassifyExit(sessionState, false, null) == ExitVerdict.Suspect);
        sessionState.SessionHadAbnormalExit = false;
        sessionState.SessionHadUncertainExit = true;
        Check("较早进程证据不足时整次会话不确认正常",
            Guard.ClassifyExit(sessionState, false, null) == ExitVerdict.Uncertain);

        DateTime alertStart = DateTime.UtcNow;
        GuardAlertTracker alerts = new GuardAlertTracker();
        List<GuardItem> fatalItems = new List<GuardItem>
        {
            new GuardItem { Level = GuardLevel.Fatal, Title = "旧版 Intel OpenCL", Actual = "坏版本" }
        };
        Check("致命体检首次提示、冷却内不重复、到 30 分钟再提示",
            alerts.ShouldAlert(fatalItems, alertStart) &&
            !alerts.ShouldAlert(fatalItems, alertStart.AddMinutes(29)) &&
            alerts.ShouldAlert(fatalItems, alertStart.AddMinutes(30)));
        Check("致命项消失会复位，再次出现时立即提示",
            !alerts.ShouldAlert(Array.Empty<GuardItem>(), alertStart.AddMinutes(31)) &&
            alerts.ShouldAlert(fatalItems, alertStart.AddMinutes(32)) &&
            !alerts.ShouldAlert(new List<GuardItem>
            {
                new GuardItem { Level = GuardLevel.Warn, Title = "普通警告" }
            }, alertStart.AddMinutes(33)));
        GuardAlertTracker stableAlerts = new GuardAlertTracker();
        GuardItem changing = new GuardItem { Level = GuardLevel.Fatal, Title = "压缩磁盘缓存", Actual = "命中 1 处" };
        GuardItem secondFatal = new GuardItem { Level = GuardLevel.Fatal, Title = "旧版 Intel OpenCL", Actual = "坏版本" };
        bool stableFirst = stableAlerts.ShouldAlert(new[] { changing }, alertStart);
        changing.Actual = "命中 2 处，路径变化";
        bool textChanged = stableAlerts.ShouldAlert(new[] { changing }, alertStart.AddMinutes(10));
        bool added = stableAlerts.ShouldAlert(new[] { changing, secondFatal }, alertStart.AddMinutes(20));
        bool oneResolved = stableAlerts.ShouldAlert(new[] { secondFatal }, alertStart.AddMinutes(30));
        Check("致命实测文本变化和部分修复都不绕过各项 30 分钟冷却",
            stableFirst && !textChanged && added && !oneResolved &&
            stableAlerts.ShouldAlert(new[] { secondFatal }, alertStart.AddMinutes(50)));

        Check("自动保存间隔风险判定",
            Guard.IsAutoSaveRisky(0) && Guard.IsAutoSaveRisky(30) && !Guard.IsAutoSaveRisky(10));

        Console.WriteLine();
        Console.WriteLine("面板 · 窗口尺寸");
        Check("小于最小尺寸时抬到下限",
            PanelLayout.ClampSize(200, 200, 1920, 1080) == (PanelLayout.MinWidth, PanelLayout.MinHeight),
            $"{PanelLayout.MinWidth}×{PanelLayout.MinHeight}");
        Check("超过屏幕可用区域时夹进屏幕",
            PanelLayout.ClampSize(4000, 4000, 1600, 900) == (1600, 900));
        Check("默认尺寸在常见屏幕上原样保留",
            PanelLayout.ClampSize(PanelLayout.DefaultWidth, PanelLayout.DefaultHeight, 1920, 1080)
                == (PanelLayout.DefaultWidth, PanelLayout.DefaultHeight));

        Console.WriteLine();
        Console.WriteLine("面板 · 预算同源");
        Config bc = new Config();
        BudgetRequest req4k = new BudgetRequest { Width = 3840, Height = 2160, Depth = 16, Layers = 120, Fps = 25 };
        UiBudget ub = UiBudget.From(bc, 32, req4k);

        // 独立按任务书里的原始公式重算，不复用被测实现
        double expectFrame = 3840.0 * 2160.0 * (16 / 8.0 * 4) / 1048576.0;
        Check("单帧体积 = 宽 × 高 × 位深字节数",
            Math.Abs(ub.FrameMB - expectFrame) < 0.001, $"{ub.FrameMB:F1} MB");

        double expectReserve = Math.Max(bc.ReserveFloorGB, 32 * 0.18);
        double expectAvail = Math.Max(2.0, Math.Min(32 - expectReserve, 32 * 0.70));
        Check("可用内存 = 总量减去留给系统的部分",
            Math.Abs(ub.AvailableGB - expectAvail) < 0.001, $"{ub.AvailableGB:F2} GB");

        double expectRatio = Math.Clamp(0.78 - 120 * 0.004, 0.30, 0.78);
        double expectSecs = expectAvail * 1024 * expectRatio / expectFrame / 25;
        Check("可缓存秒数 = 可用内存 × 缓存比例 ÷ 单帧 ÷ 帧率",
            Math.Abs(ub.CacheSeconds - expectSecs) < 0.01, $"{ub.CacheSeconds:F1} 秒");

        BudgetReport ev = Budget.Evaluate(bc, 32, req4k);
        Check("面板初值与 memctl budget 同源",
            Math.Abs(ub.FrameMB - ev.FrameMB) < 1e-9 && ub.MaxFrames == ev.MaxFrames && ub.Verdict == ev.Verdict,
            ev.Verdict + " / 并发 " + ev.MaxFrames);

        List<(string Label, string Value)> rows = ub.Rows();
        Check("预算键值行齐全且数字对得上",
            rows.Count == 6 &&
            rows.Contains(("单帧体积", $"{ub.FrameMB:F1} MB")) &&
            rows.Contains(("建议并发", $"{ub.MaxFrames} 路")) &&
            rows.Contains(("评估", ev.Verdict)),
            rows.Count + " 行");
        Check("可缓存行同时给出帧数与秒数",
            rows.Exists(r => r.Label == "可缓存" && r.Value.EndsWith(" 秒") && r.Value.Contains(" 帧 / ")),
            rows.Find(r => r.Label == "可缓存").Value);

        Check("4K 16bpc 120 层判为超预算，结论文案带降载动作",
            ub.OverBudget && ub.Note.Contains("至少把并发压到"), ub.Note);

        UiBudget light = UiBudget.From(bc, 32, new BudgetRequest { Width = 1920, Height = 1080, Depth = 8, Layers = 40 });
        Check("小工程不超预算，结论改成每秒占用估算",
            !light.OverBudget && light.Note.Contains("1 秒约需"), light.Note);

        Check("提交内存只有到 90% 才算危险",
            !new UiMem { CommitPct = 89.9 }.CommitHot && new UiMem { CommitPct = 90 }.CommitHot);

        Console.WriteLine();
        Console.WriteLine("面板 · 数据拼装");
        GuardReport fakeGuard = new GuardReport { AeVersion = "26.0" };
        fakeGuard.Items.Add(new GuardItem
        {
            Level = GuardLevel.Ok,
            Title = "媒体缓存",
            Actual = "12 GB / 340 个文件",
            Advice = "总量正常。"
        });
        fakeGuard.Items.Add(new GuardItem
        {
            Level = GuardLevel.Fatal,
            Title = "压缩磁盘缓存",
            Actual = "已开启",
            Advice = "关掉它",
            FixId = "compress"
        });

        List<ActionRecord> fakeNotices = new List<ActionRecord>
        {
            new ActionRecord { Kind = ActionKind.Trim, Reason = "提交余量只剩 1.2 GB", Blocking = true }
        };

        Sample fakeSample = new Sample
        {
            System = Snapshot.Sample(),
            Procs = new List<ProcEntry>(),
            Ae = AeSignals.Absent
        };

        UiState ui = UiState.Build(new Config(), fakeSample, Phase.Idle, fakeGuard, fakeNotices, null);
        Check("致命体检项置顶，可自动修复标记跟着 FixId 走",
            ui.Guard.Items.Count == 2 &&
            ui.Guard.Items[0].Level == GuardLevel.Fatal &&
            ui.Guard.Items[0].CanFix &&
            ui.Guard.Items[0].TitleText.EndsWith("（可自动修复）") &&
            !ui.Guard.Items[1].CanFix,
            ui.Guard.CountsText);
        Check("没有建议的体检项不占建议行",
            ui.Guard.Items[1].AdviceText == "建议 总量正常。" &&
            new UiGuardItem { Advice = "" }.AdviceText == null);
        Check("阻断项排在最前，其后才是预算动作",
            ui.Advice.Count > 0 && ui.Advice[0].StartsWith("[阻断] ") &&
            ui.Advice.Count > fakeNotices.Count,
            ui.Advice.Count + " 条");
        Check("偏好里读到版本时算\"已安装但没在跑\"，不编进程数",
            ui.Ae.Found && ui.Ae.Procs == 0 && ui.Ae.WsMB == 0 && ui.Ae.Version == "26.0");

        UiState noAe = UiState.Build(new Config(), fakeSample, Phase.Idle, new GuardReport(), null, null);
        Check("完全没有 AE 痕迹时如实显示未检测到",
            !noAe.Ae.Found && noAe.Phase.Key == "idle" && noAe.Phase.Intent == "流畅地剪");

        Console.WriteLine();
        Console.WriteLine("配置向后兼容 / 路径回退");
        Config legacy = Config.Parse(@"{ ""Root"": ""E:\\var"", ""Intent"": ""Render"" }");
        Check("旧配置文件缺新键照常解析",
            legacy != null && legacy.PrefsDir == null && legacy.AeRoots != null && legacy.AeRoots.Length == 2);
        Check("缺键时解析出默认值",
            legacy != null && legacy.Phase != null && legacy.Saved != null &&
            legacy.MaxConcurrentFrames == 6 && legacy.Editors.Length > 0);

        Config missing = new Config { PrefsDir = Path.Combine(Path.GetTempPath(), "memctl-不存在-" + Guid.NewGuid().ToString("N")) };
        PathChoice fallback = missing.ResolvePrefsRoot();
        Check("偏好覆盖无效时回退默认并说明原因",
            fallback.Path == Config.DefaultPrefsRoot && !string.IsNullOrEmpty(fallback.Warning),
            fallback.Warning);

        Config overrideCfg = new Config { PrefsDir = Path.GetTempPath() };
        PathChoice chosen = overrideCfg.ResolvePrefsRoot();
        Check("偏好覆盖有效时优先采用",
            chosen.Usable && string.Equals(chosen.Path, Path.GetTempPath().TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase), chosen.Source);

        Console.WriteLine();
        Console.WriteLine("诊断导出");
        DiagData fake = new DiagData
        {
            Os = "Windows 测试版",
            Cpu = "8 个逻辑处理器",
            Memory = "16 GB",
            Pagefile = @"C:\pagefile.sys   2.00 GB   固态盘",
            Ae = "AE 26.0 · 正在运行",
            AePath = @"D:\AE\Adobe After Effects 2026\Support Files",
            Prefs = @"C:\Users\tester\AppData\Roaming\Adobe\After Effects\26.0",
            PrefsVariants = "Adobe After Effects 26.0 设置.txt",
            Plugins = "42 个 .aex",
            Budget = "可用",
            LogTail = new List<string> { "2026-12-12 10:00:00  daemon 启动" }
        };
        fake.Items.Add(new GuardItem
        {
            Level = GuardLevel.Fatal,
            Title = "压缩磁盘缓存",
            Actual = "已开启",
            Advice = "关掉它"
        });
        string report = Diag.Render(fake, new DateTime(2026, 12, 12, 10, 0, 0));
        Check("诊断报告带用途说明且不含凭据类字段",
            report.Contains("不含任何文件内容") && !Diag.LooksSensitive(report));
        Check("凭据识别能命中 password / 密钥，不误报普通数值",
            Diag.LooksSensitive("password = 123") && Diag.LooksSensitive("密钥：abc") &&
            !Diag.LooksSensitive("单帧 12.3 MB"));

        RunGpuTests();
        RunEnvCheckTests();
        RunBlackBoxTests();
        RunProtectTests();
        RunProcessTests();

        // 版本与默认工作根
        string asmVer = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3);
        Check("版本号可读取（version / diag 用）", !string.IsNullOrWhiteSpace(asmVer), "实际 " + asmVer);
        var cfgRoot = new memctl.Config();
        bool rootOk = memctl.Core.AePaths.CanWrite(cfgRoot.Root);
        Check("默认工作根存在且可写，或已自动回退", rootOk,
            rootOk ? "实际 " + cfgRoot.Root : "不可写：" + cfgRoot.Root + " · " + cfgRoot.RootNote);
        Check("回退说明与实际根一致（在默认根则无说明，已回退则有说明）",
            (cfgRoot.Root == @"E:\var") == string.IsNullOrWhiteSpace(cfgRoot.RootNote),
            "根 " + cfgRoot.Root + " · 说明 " + (cfgRoot.RootNote ?? "无"));

        Console.WriteLine();
        Console.WriteLine($"通过 {_pass}，失败 {_fail}");
        Console.WriteLine();
        return _fail == 0 ? 0 : 1;
    }

    private static void RunProcessTests()
    {
        Console.WriteLine();
        Console.WriteLine("外部命令超时与管道");

        string normalExe = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        string normalArgs = OperatingSystem.IsWindows() ? "/c echo memctl-ok" : "-c \"printf memctl-ok\"";
        var normal = ProcessRunner.Run(normalExe, normalArgs, 5000);
        Check("外部命令正常退出且读回标准输出",
            normal.ExitCode == 0 && !normal.TimedOut && normal.Output.Contains("memctl-ok"), normal.Output.Trim());

        string exe = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh";
        string args = OperatingSystem.IsWindows()
            ? "-NoProfile -NonInteractive -Command \"1..5000 | ForEach-Object { [Console]::Error.WriteLine('xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx') }; Start-Sleep -Seconds 30\""
            : "-c \"i=0; while [ $i -lt 5000 ]; do echo xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx >&2; i=$((i+1)); done; sleep 30\"";
        Stopwatch sw = Stopwatch.StartNew();
        var stuck = ProcessRunner.Run(exe, args, 300);
        sw.Stop();
        Check("标准错误洪泛且不退出的命令会限时终止",
            stuck.TimedOut && stuck.ExitCode == -1 && sw.Elapsed.TotalSeconds < 12,
            $"退出码 {stuck.ExitCode} · {sw.Elapsed.TotalSeconds:F1} 秒");

        string orphanArgs = OperatingSystem.IsWindows()
            ? "/c \"start /b ping -n 8 127.0.0.1 >nul & exit /b 0\""
            : "-c \"sleep 8 & exit 0\"";
        Stopwatch orphanWatch = Stopwatch.StartNew();
        var orphanPipe = ProcessRunner.Run(normalExe, orphanArgs, 300);
        orphanWatch.Stop();
        Check("父进程退出后继承管道的子进程也不造成无限等待",
            orphanPipe.TimedOut && orphanPipe.ExitCode == -1 && orphanWatch.Elapsed.TotalSeconds < 12,
            $"退出码 {orphanPipe.ExitCode} · {orphanWatch.Elapsed.TotalSeconds:F1} 秒");

        Check("空原生句柄不产生伪造的退出码 0",
            !Native.TryGetExitedProcessCode(IntPtr.Zero, out int emptyCode, out bool emptyRunning) &&
            emptyCode == 0 && !emptyRunning);

        if (OperatingSystem.IsWindows())
        {
            using Process probe = Process.Start(new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -Command \"Start-Sleep -Milliseconds 800; exit 42\"")
            { UseShellExecute = false });
            IntPtr held = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION | Native.SYNCHRONIZE,
                false, probe.Id);
            bool exited = probe.WaitForExit(10000);
            bool read = Native.TryGetExitedProcessCode(held, out int actualExit, out bool stillRunning);
            if (held != IntPtr.Zero) Native.CloseHandle(held);
            Check("存活时持有的原生句柄在退出后读回真实非零退出码",
                exited && read && actualExit == 42 && !stillRunning, $"退出码 {actualExit}");
        }
        else
        {
            Check("原生句柄退出码集成用例仅 Windows 执行", true, "当前平台跳过");
        }

        string root = NewSelftestRoot();
        string outside = NewSelftestRoot();
        string link = Path.Combine(root, "linked");
        string sentinel = Path.Combine(outside, "do-not-scan.txt");
        File.WriteAllText(Path.Combine(root, "local.txt"), "local");
        File.WriteAllText(sentinel, "outside");
        bool linked = false;
        try
        {
            try { Directory.CreateSymbolicLink(link, outside); linked = true; }
            catch
            {
                if (OperatingSystem.IsWindows())
                {
                    var mklink = ProcessRunner.Run("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"", 5000);
                    linked = mklink.ExitCode == 0;
                }
            }
            if (linked)
            {
                List<string> files = SafeFileEnumerator.Files(root).ToList();
                Check("递归扫描不穿越目录联接或符号链接",
                    files.Contains(Path.Combine(root, "local.txt")) && !files.Contains(sentinel));
                Check("只读可显式跟随根联接，删除场景默认拒绝根联接",
                    !SafeFileEnumerator.Files(link).Any() &&
                    SafeFileEnumerator.Files(link, allowReparseRoot: true)
                        .Any(f => Path.GetFileName(f) == "do-not-scan.txt"));
            }
            else
            {
                Console.WriteLine("  SKIP  当前环境不能创建目录联接，跳过越界扫描测试");
            }
        }
        finally
        {
            try { if (linked && Directory.Exists(link)) Directory.Delete(link); } catch { }
            TryDelete(root);
            TryDelete(outside);
        }

        string probeRoot = NewSelftestRoot();
        try
        {
            string oldProbe = Path.Combine(probeRoot, ".memctl-write-test");
            File.WriteAllText(oldProbe, "keep");
            bool writable = AePaths.CanWrite(probeRoot);
            Check("写权限探测不覆盖或删除既有同名文件",
                writable && File.Exists(oldProbe) && File.ReadAllText(oldProbe) == "keep");
        }
        finally { TryDelete(probeRoot); }
    }
}
