using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using memctl.Core;
using memctl.Probe;
using memctl.Report;

namespace memctl;

internal static class Program
{
    private static Config _cfg;
    private static volatile bool _stop;

    private static int Main(string[] rawArgs)
    {
        try
        {
            Native.SetConsoleOutputCP(65001);
            Console.OutputEncoding = new UTF8Encoding(false);
        }
        catch { }

        _cfg = Config.Load();
        Native.EnablePrivileges();

        string cmd = rawArgs.Length > 0 ? rawArgs[0].ToLowerInvariant() : "status";
        HashSet<string> flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string a in rawArgs.Skip(1))
            if (a.StartsWith("-")) flags.Add(a.TrimStart('-').ToLowerInvariant());

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            _stop = true;
        };

        try
        {
            switch (cmd)
            {
                case "status":
                case "st":
                    return CmdStatus();
                case "watch":
                    return CmdWatch(flags.Contains("verbose"));
                case "daemon":
                    return CmdDaemon();
                case "trim":
                    return CmdTrim(flags.Contains("with-editor"));
                case "ae":
                    return CmdAe(flags);
                case "preflight":
                    return CmdPreflight();
                case "guard":
                    return CmdGuard(flags.Contains("fix"));
                case "tune":
                    return CmdTune(flags, rawArgs.Skip(1).ToArray());
                case "bench":
                    return CmdBench(rawArgs.Skip(1).ToArray());
                case "report":
                    return CmdReport(rawArgs.Skip(1).ToArray());
                case "update":
                    return CmdUpdate(rawArgs.Skip(1).ToArray());
                case "blackbox":
                    return CmdBlackbox(flags);
                case "budget":
                    return CmdBudget(flags);
                case "plan":
                    return CmdPlan(flags);
                case "intent":
                    return CmdIntent(rawArgs.Length > 1 ? rawArgs[1] : null);
                case "cache":
                    return CmdCache(flags.Contains("clean"), flags.Contains("yes"));
                case "apply":
                    return CmdApply(flags);
                case "undo":
                    return CmdUndo(flags);
                case "throttle":
                    return CmdThrottle();
                case "detect":
                    return CmdDetect();
                case "config":
                    return CmdConfig(rawArgs.Skip(1).ToArray());
                case "diag":
                    return CmdDiag();
                case "selftest":
                    return SelfTest.Run();
                case "version":
                case "--version":
                case "-v":
                    return CmdVersion();
                case "help":
                case "-h":
                case "--help":
                    return CmdHelp();
                default:
                    Console.WriteLine("未知命令：" + cmd);
                    return CmdHelp();
            }
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("执行失败：" + ex.Message);
            Console.ResetColor();
            return 1;
        }
    }

    private static int CmdVersion()
    {
        string v = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0";
        Console.WriteLine();
        Console.WriteLine("memctl " + v + "  ·  Windows x64  ·  .NET " + Environment.Version);
        Console.WriteLine("仓库  https://github.com/Oxen112774/ae-governor");
        Console.WriteLine("命令列表：memctl help");
        Console.WriteLine();
        return 0;
    }

    private static int CmdHelp()
    {
        Console.WriteLine();
        Console.WriteLine("memctl · AE 全过程内存调度器");
        if (!string.IsNullOrWhiteSpace(_cfg?.RootNote))
            Console.WriteLine("注意  " + _cfg.RootNote);
        Console.WriteLine();
        Console.WriteLine("  memctl version                显示版本与运行时信息");
        Console.WriteLine("  memctl status                 看一次当前状态、所处阶段和判定");
        Console.WriteLine("  memctl watch [--verbose]      常驻盯守：自动判阶段、自动介入");
        Console.WriteLine("  memctl daemon                 无界面常驻（供开机自启调用）");
        Console.WriteLine("  memctl trim [--with-editor]   立刻回收一轮");
        Console.WriteLine("  memctl preflight              渲染前预检，有阻断项返回非零");
        Console.WriteLine("  memctl guard [--fix]          AE 崩溃风险体检；--fix 只修可安全回退的项");
        Console.WriteLine("  memctl tune                   性能调优：查干扰项，可改后台录制 / 预读取 / 电源计划");
        Console.WriteLine("     --gamedvr / --sysmain      关掉后台录制 / 停掉预读取");
        Console.WriteLine("     --power <high|balanced|saver>  切电源计划");
        Console.WriteLine("     --undo                     全部还原");
        Console.WriteLine("  memctl report                 崩溃现场摘要（已脱敏，可直接分享）");
        Console.WriteLine("     --json                     结构化格式，将来入库检索用");
        Console.WriteLine("     --save                     存成文件");
        Console.WriteLine("  memctl bench                  性能基线：量一次当前机器的余量");
        Console.WriteLine("     --save [名称]               存为基线（改设置之前跑）");
        Console.WriteLine("     --compare [名称]            和基线对比（改设置之后跑）");
        Console.WriteLine("  memctl blackbox [--tail=N] [--pack] [--open]");
        Console.WriteLine("                                黑匣子滚动日志与异常退出取证包");
        Console.WriteLine("  memctl budget [--w= --h= --depth= --fps= --layers=]");
        Console.WriteLine("                                按当前内存评估这套工程规格能不能跑");
        Console.WriteLine("  memctl plan                   预渲染清单（需先 --emit 并在 AE 里跑过）");
        Console.WriteLine("    --emit                      生成 AE 脚本，跑完得到逐合成权重");
        Console.WriteLine("    --scan=工程.aep             不打开 AE 的粗略体检");
        Console.WriteLine("  memctl ae [--mfr=N] [--reserve=N]   AE 配置体检与限流");
        Console.WriteLine("  memctl intent smooth|render   切换意图（默认 smooth）");
        Console.WriteLine("  memctl cache [--clean --yes]  查看/清理缓存");
        Console.WriteLine("  memctl apply [选项]           写入系统级调整");
        Console.WriteLine("     --temp / --pagefile / --priority / --autostart / --all");
        Console.WriteLine("  memctl undo  [选项]           撤销上面的调整");
        Console.WriteLine("  memctl-tray --panel          直接打开桌面面板（不带参数则只驻留托盘）");
        Console.WriteLine("  memctl detect                 扫固定磁盘找 AfterFX.exe 与偏好目录候选");
        Console.WriteLine("  memctl config                 打印当前安装/偏好路径与来源");
        Console.WriteLine("     --ae-root <路径>           追加 AE 安装根目录（特殊版本装在别处时用）");
        Console.WriteLine("     --prefs-dir <路径>         覆盖偏好根目录（偏好被重定向时用）");
        Console.WriteLine("     --clear                    清除偏好目录覆盖，回到默认探测");
        Console.WriteLine("  memctl diag                   导出诊断报告（纯文本，可转发）");
        Console.WriteLine("  memctl selftest               跑内置自检");
        Console.WriteLine();
        Console.WriteLine("  配置  " + _cfg.ConfigPath);
        Console.WriteLine("  日志  " + _cfg.LogPath);
        Console.WriteLine();
        return 0;
    }

    private static int CmdStatus()
    {
        Governor gov = new Governor(_cfg);
        Outcome o = gov.Peek();
        Report.Report.Status(_cfg, o);
        return 0;
    }

    private static int CmdTrim(bool withEditor)
    {
        Sampler sampler = new Sampler();
        Sample s = sampler.Collect(_cfg);

        Console.WriteLine();
        Console.WriteLine($"回收前：可用 {s.System.AvailGB:F2} GB / 提交 {s.System.CommitPct:F1}%");
        ActionResult r = new Executor().TrimAll(s, _cfg, withEditor);
        foreach (var g in r.Actions
                             .GroupBy(a => a.Target)
                             .Select(g => (name: g.Key, mb: g.Sum(x => x.MB), n: g.Count()))
                             .OrderByDescending(x => x.mb))
        {
            Console.WriteLine($"  {g.name,-24} {g.mb,7:F0} MB" + (g.n > 1 ? $"   ({g.n} 个进程)" : ""));
        }
        Sample after = sampler.Collect(_cfg);
        Console.WriteLine($"回收后：可用 {s.System.AvailGB:F2} → {after.System.AvailGB:F2} GB   （回收 {r.TrimmedCount} 个进程）");
        Console.WriteLine("提示：回收只是把闲置进程的物理页让出来，提交内存本身不会因此下降。");
        Log.Write(_cfg.LogPath, $"trim {r.TrimmedCount} procs {r.TrimmedMB:F0}MB");
        Console.WriteLine();
        return 0;
    }

    private static int CmdWatch(bool verbose)
    {
        bool plain = Console.IsOutputRedirected;
        if (!plain)
        {
            try { Console.Clear(); } catch { }
            try { Console.CursorVisible = false; } catch { }
        }

        Governor gov = new Governor(_cfg, monitor: true, host: "memctl-watch");
        Stopwatch sw = Stopwatch.StartNew();
        long ticks = 0;
        Outcome last = null;

        while (!_stop)
        {
            long begin = sw.ElapsedMilliseconds;
            Outcome o = gov.Tick();
            last = o;
            Explain(o);
            Report.Report.Watch(_cfg, o, ++ticks, sw.Elapsed, verbose, plain);

            int wait = _cfg.IntervalMs - (int)(sw.ElapsedMilliseconds - begin);
            for (int k = 0; k < Math.Max(0, wait) / 50; k++)
            {
                if (_stop) break;
                Thread.Sleep(50);
            }
        }

        if (!plain)
        {
            try { Console.CursorVisible = true; } catch { }
        }
        Console.WriteLine();
        Console.WriteLine("已退出盯守。");
        return 0;
    }

    private static int CmdDaemon()
    {
        Governor gov = new Governor(_cfg, monitor: true, host: "memctl-daemon");
        Log.Write(_cfg.LogPath, "daemon 启动");

        // 启动时跑一次环境预检，把值得处理的项写进日志（无界面宿主只能靠日志看）
        try
        {
            GuardReport rep = Guard.Run(_cfg);
            foreach (GuardItem it in rep.Items)
            {
                if (it.Level != GuardLevel.Warn && it.Level != GuardLevel.Fatal) continue;
                Log.Write(_cfg.LogPath, $"[环境预检] {it.LevelText} {it.Title}：{it.Actual}");
            }
        }
        catch (Exception ex) { Log.Write(_cfg.LogPath, "daemon 启动预检异常：" + ex.Message); }

        while (!_stop)
        {
            Outcome o = gov.Tick();
            Explain(o);
            int remaining = Math.Max(500, _cfg.IntervalMs);
            for (int i = 0; i < remaining / 50 && !_stop; i++) Thread.Sleep(50);
        }
        Log.Write(_cfg.LogPath, "daemon 已退出");
        return 0;
    }

    /// <summary>把所有干预写成"为什么"，这是可解释性的唯一落地点。</summary>
    private static void Explain(Outcome o)
    {
        if (o.PhaseChanged) Log.Write(_cfg.LogPath, $"phase -> {o.Phase}");
        foreach (ActionRecord a in o.Result.Actions)
        {
            if (a.Kind == ActionKind.MemoryPriority) continue;
            Log.Write(_cfg.LogPath, $"[{o.Phase}] {a.Tag} {a.Target}#{a.Pid} {a.MB:F0}MB — {a.Reason}");
        }
        foreach (ActionRecord n in o.Notices)
            Log.Write(_cfg.LogPath, $"[{o.Phase}] 预检 {n.Reason}");
        if (o.HealthEvents != null)
            foreach (HealthEvent e in o.HealthEvents)
                Log.Write(_cfg.LogPath, $"[health] {e.Kind} {e.Text}");
        if (o.Advice != null)
            foreach (ProtectAdvice a in o.Advice)
                Log.Write(_cfg.LogPath, "[保护] " + a.Text);
    }

    private static string FlagValue(HashSet<string> flags, string name)
    {
        foreach (string f in flags)
            if (f.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return f[(name.Length + 1)..];
        return null;
    }

    private static int CmdPreflight()
    {
        Sampler sampler = new Sampler();
        Sample s = sampler.Collect(_cfg);
        AEPrefs prefs = AEPrefs.Find(_cfg);

        Console.WriteLine();
        Report.Report.Head("渲染前预检");
        Report.Report.Rule();
        List<ActionRecord> list = Preflight.Check(_cfg, s, s.AfterFX, prefs);

        bool blocking = false;
        foreach (ActionRecord a in list)
        {
            if (a.Blocking)
            {
                blocking = true;
                Console.ForegroundColor = ConsoleColor.Red;
                Console.Write("  [阻断] ");
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.Write("  [提示] ");
            }
            Console.ResetColor();
            Console.WriteLine(Wrap(a.Reason, 66, "         "));
        }
        Report.Report.Rule();
        Console.WriteLine(blocking
            ? "  结论：有阻断项，现在开渲有较大概率失败。"
            : "  结论：可以开渲。");
        Console.WriteLine();
        Log.Write(_cfg.LogPath, $"preflight blocking={blocking} items={list.Count}");
        return blocking ? 1 : 0;
    }

    /// <summary>
    /// 崩溃风险体检。等级与建议都由 Guard 给出，这一层只负责排版——
    /// 判断放在 Core 里，CLI 与托盘才不会各说一套。
    /// </summary>
    /// <summary>
    /// 性能调优命令。
    ///
    /// 分三种动作：
    ///   --list        只看现状与建议，不改任何东西
    ///   --gamedvr     关掉 Windows 后台录制
    ///   --sysmain     停掉 SysMain 预读取
    ///   --power <high|balanced|saver>  切电源计划
    ///   --undo        全部还原
    ///
    /// 每项改动都记下原值在 Saved 里，可以原样还原。
    /// 这是这个项目一贯的做法：改系统之前先存快照，改完能退回去。
    /// </summary>
    private static int CmdTune(HashSet<string> flags, string[] args)
    {
        bool undo = flags.Contains("undo");
        bool list = flags.Contains("list") || (!undo && flags.Count == 0);

        Console.WriteLine();
        Report.Report.Head("性能调优");
        Report.Report.Rule();

        AEPrefs prefs = null;
        try { prefs = AEPrefs.Find(_cfg); } catch { }

        if (undo)
        {
            UndoTune();
            return 0;
        }

        // 显示现状
        Console.WriteLine("  当前状态");
        foreach (GuardItem it in Interference.Run(_cfg, prefs))
        {
            Console.Write("  [");
            Console.ForegroundColor = GuardColor(it.Level);
            Console.Write(it.LevelText);
            Console.ResetColor();
            Console.WriteLine("] " + it.Title);
            Console.WriteLine(Wrap("   实测  " + it.Actual, 66, "         "));
            if (!string.IsNullOrEmpty(it.Advice))
                Console.WriteLine(Wrap("   建议  " + it.Advice, 66, "         "));
            Console.WriteLine();
        }

        if (list)
        {
            Console.WriteLine("  可执行的调整");
            Report.Report.Rule();
            Console.WriteLine("     --gamedvr            关掉 Windows 后台录制（剪片子用不到）");
            Console.WriteLine("     --sysmain            停掉 SysMain 预读取（固态盘上更划算）");
            Console.WriteLine("     --power <方案>       切电源计划：high / balanced / saver");
            Console.WriteLine("     --undo               全部还原");
            Console.WriteLine();
            Console.WriteLine("  这些改动都可逆。执行后用 memctl tune --undo 还原。");
            Console.WriteLine();
            return 0;
        }

        // ── 执行具体调整 ──
        bool any = false;

        if (flags.Contains("gamedvr")) { any = true; ApplyGameDvr(); }
        if (flags.Contains("sysmain")) { any = true; ApplySysMain(); }

        string power = ArgValue(args, "power");
        if (power != null) { any = true; ApplyPowerPlan(power); }

        if (!any)
        {
            Console.WriteLine("  没有指定要调整的项：--gamedvr / --sysmain / --power <方案> / --undo");
            Console.WriteLine();
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine("  提示：想知道这些调整有没有用，跑一次性能基线对比：");
        Console.WriteLine("     memctl bench --save 优化前");
        Console.WriteLine("     memctl bench --compare 优化后");
        Console.WriteLine();
        return 0;
    }

    /// <summary>
    /// 关掉后台录制。
    ///
    /// 改的是 HKCU（当前用户），不需要管理员权限。
    /// 原值先记进 Saved——分不清"原本就没有这个值"和"原本是 1"，
    /// 还原时就还原不对。
    /// </summary>
    /// <summary>
    /// 关掉后台录制。真正的实现在 Core 的 Tuner 里，
    /// 托盘菜单走的是同一份——两边不会给出不同答案。
    /// </summary>
    private static void ApplyGameDvr()
    {
        Tuner.Result r = Tuner.DisableGameDvr(_cfg);
        PrintTuneResult(r);
        if (r.Ok) _cfg.SaveOrThrow();
    }

    /// <summary>停掉 SysMain 预读取。</summary>
    private static void ApplySysMain()
    {
        Tuner.Result r = Tuner.DisableSysMain(_cfg);
        PrintTuneResult(r);
        if (r.Ok) _cfg.SaveOrThrow();
    }

    /// <summary>切电源计划。</summary>
    private static void ApplyPowerPlan(string which)
    {
        Tuner.Result r = Tuner.SetPowerPlan(_cfg, which);
        PrintTuneResult(r);
        if (r.Ok) _cfg.SaveOrThrow();
    }

    /// <summary>还原所有 tune 改过的东西。</summary>
    private static void UndoTune()
    {
        foreach (Tuner.Result r in Tuner.Undo(_cfg))
            PrintTuneResult(r);
        _cfg.SaveOrThrow();
    }

    /// <summary>打印一条调整结果。</summary>
    private static void PrintTuneResult(Tuner.Result r)
    {
        Console.ForegroundColor = r.Ok ? ConsoleColor.Green : ConsoleColor.Yellow;
        Console.WriteLine((r.Ok ? "  [完成] " : "  [未完成] ") + r.Title);
        Console.ResetColor();
        if (!string.IsNullOrEmpty(r.Message))
            Console.WriteLine(Wrap("         " + r.Message, 66, "         "));
    }

    /// <summary>
    /// 性能基线命令。
    ///
    ///   memctl bench            跑一次，打印结果
    ///   memctl bench --save 名称   跑一次并存下来（作为"优化前"的基线）
    ///   memctl bench --compare 名称  跑一次，和存的那份对比
    ///
    /// 对比时只有差异超过 5% 才给结论，否则说"看不出差别"。
    /// 这是这个项目的底线：宁可说没测出来，也不给用户看噪声。
    /// </summary>
    /// <summary>
    /// 自动更新。
    ///
    ///   memctl update --check     只看有没有新版
    ///   memctl update             下载、校验、替换、重新启动
    ///
    /// 替换的机制：正在运行的 exe 被系统锁着，覆盖不了也删不掉。
    /// 所以下载完写一个 cmd 脚本，让它等程序退出后做替换——脚本靠
    /// 同卷重命名绕开文件锁。
    ///
    /// **只读公开的 GitHub Releases API，一个字节都不往回传。**
    /// </summary>
    private static int CmdUpdate(string[] args)
    {
        bool checkOnly = false;
        foreach (string a in args)
            if (a.TrimStart('-').Equals("check", StringComparison.OrdinalIgnoreCase)) checkOnly = true;

        string current = UpdateRunner.CurrentVersion();
        UpdateRunner.Repo repo = new UpdateRunner.Repo();

        Console.WriteLine();
        Report.Report.Head("检查更新");
        Report.Report.Rule();
        Console.WriteLine("  当前版本  " + current);
        Console.WriteLine("  更新来源  " + repo.Full + "（GitHub Releases，只读取）");
        Console.WriteLine();

        if (checkOnly)
        {
            UpdateRunner.Outcome o = UpdateRunner.Check(_cfg, repo, current);
            Console.WriteLine("  " + o.Message);
            if (o.HasUpdate && !string.IsNullOrEmpty(o.ReleaseNotes))
            {
                Console.WriteLine();
                Console.WriteLine(Updater.DescribeAvailable(current, o.LatestVersion, o.ReleaseNotes));
            }
            Console.WriteLine();
            return 0;
        }

        // 找程序目录与要替换的可执行文件。
        // CLI 自己就是被替换的对象之一，但 CLI 通常是一次性运行的——
        // 真正需要重启的是托盘。所以这里替换的是「程序目录里的全部文件」，
        // 由脚本统一处理，托盘那边会自己重启。
        string installDir = AppContext.BaseDirectory;
        string exeName = "memctl-tray.exe";

        UpdateRunner.Outcome res = UpdateRunner.Run(_cfg, repo, current, installDir, exeName,
            msg => Console.WriteLine("  " + msg));

        Console.WriteLine();
        if (!res.Ok)
        {
            Console.WriteLine("  [未完成] " + res.Message);
            if (!string.IsNullOrEmpty(res.Detail))
                Console.WriteLine("  " + res.Detail);
            Console.WriteLine();
            return 1;
        }

        Console.WriteLine("  [完成] " + res.Message);
        if (!string.IsNullOrEmpty(res.Detail))
            Console.WriteLine("  " + res.Detail);
        Console.WriteLine();
        return 0;
    }

    /// <summary>
    /// 生成可分享的崩溃现场摘要。
    ///
    ///   memctl report              打印文本版（能直接贴论坛）
    ///   memctl report --json       输出 JSON（将来入库检索用）
    ///   memctl report --save       存成文件
    ///
    /// 跟 blackbox --pack 的区别：那个是完整取证包，含路径和日志，
    /// 适合给需要深挖的人；这个是脱敏摘要，适合公开分享。
    /// 两者定位不同，不是替代关系。
    /// </summary>
    private static int CmdReport(string[] args)
    {
        bool json = false, save = false;
        foreach (string a in args)
        {
            string t = a.TrimStart('-');
            if (t.Equals("json", StringComparison.OrdinalIgnoreCase)) json = true;
            if (t.Equals("save", StringComparison.OrdinalIgnoreCase)) save = true;
        }

        GuardState last = null;
        try { last = Guard.ReadState(_cfg); } catch { }

        ShareReport.Snapshot s = ShareCollector.Collect(_cfg, last);

        string body = json ? ShareReport.BuildJson(s) : ShareReport.BuildText(s);

        if (save)
        {
            try
            {
                Directory.CreateDirectory(_cfg.ToolDir);
                string path = Path.Combine(_cfg.ToolDir,
                    "report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + (json ? ".json" : ".txt"));
                File.WriteAllText(path, body, new UTF8Encoding(true));
                Console.WriteLine("已保存：" + path);
                Console.WriteLine();
                Console.WriteLine(body);
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("保存失败：" + Errors.Friendly(ex));
                return 1;
            }
        }

        Console.WriteLine();
        Console.WriteLine(body);
        Console.WriteLine();
        return 0;
    }

    private static int CmdBench(string[] args)
    {
        bool save = false;
        string label = null;
        bool compare = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].TrimStart('-');
            if (a.Equals("save", StringComparison.OrdinalIgnoreCase)) { save = true; continue; }
            if (a.Equals("compare", StringComparison.OrdinalIgnoreCase)) { compare = true; continue; }
            if (a.StartsWith("save=", StringComparison.OrdinalIgnoreCase)) { save = true; label = a.Substring(5); continue; }
            if (a.StartsWith("compare=", StringComparison.OrdinalIgnoreCase)) { compare = true; label = a.Substring(8); continue; }
        }

        Console.WriteLine();
        Report.Report.Head("性能基线");
        Report.Report.Rule();
        Console.WriteLine("  正在准备测试数据（这会读写约 192 MB 临时文件）...");

        Bench.Result res = Bench.Run(_cfg);
        if (!res.Valid)
        {
            Console.WriteLine("  [失败] " + res.Note);
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine($"  数据总量    {res.TotalBytes / 1048576.0:F0} MB");
        Console.WriteLine($"  写盘耗时    {res.WriteMs:F1} ms   （{res.WriteMBps:F1} MB/s）");
        Console.WriteLine($"  读回耗时    {res.ReadMs:F1} ms   （{res.ReadMBps:F1} MB/s）");
        Console.WriteLine($"  缺页次数    {res.ReadFaults}");
        Console.WriteLine($"  最低可用内存 {res.MinAvailMB:F0} MB");
        Console.WriteLine($"  提交峰值    {res.PeakCommitMB:F0} MB");
        if (!string.IsNullOrEmpty(res.Note))
            Console.WriteLine("  注意  " + res.Note);

        string path = BenchPath(label);
        if (save)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, Bench.Serialize(res));
                Console.WriteLine();
                Console.WriteLine("  [已保存] " + path);
            }
            catch (Exception ex)
            {
                Console.WriteLine("  [失败] 保存不了：" + ex.Message);
            }
        }
        else if (compare)
        {
            Bench.Result before = Bench.Deserialize(path);
            if (before == null)
            {
                Console.WriteLine();
                Console.WriteLine("  [失败] 读不到基线：" + path);
                Console.WriteLine("         先跑 memctl bench --save <名称> 存一份，再改设置，然后跑 --compare。");
                return 1;
            }
            Console.WriteLine();
            Console.WriteLine(Bench.Compare(before, res));
        }

        Console.WriteLine();
        return 0;
    }

    /// <summary>基线文件路径。给定名称时用名称，不给就用"默认"。</summary>
    private static string BenchPath(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) label = "默认";
        // 文件名里去掉路径分隔符，防止 label 里带路径把文件写到别处
        foreach (char c in new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' })
            label = label.Replace(c, '_');
        return Path.Combine(_cfg.ToolDir, "bench-" + label + ".txt");
    }

    private static int CmdGuard(bool fix)
    {
        GuardReport rep = Guard.Run(_cfg);

        Console.WriteLine();
        Report.Report.Head("AE 崩溃风险体检");
        Report.Report.Rule();
        Console.WriteLine(rep.AeVersion == null
            ? "  AE 版本   未找到偏好目录"
            : $"  AE {rep.AeVersion}   {(rep.AeRunning ? "正在运行" : "未运行")}");
        Console.WriteLine("  偏好       " + (rep.PrefsPath ?? "未找到"));
        Report.Report.Rule();

        foreach (GuardItem it in rep.Items)
        {
            Console.Write("  [");
            Console.ForegroundColor = GuardColor(it.Level);
            Console.Write(it.LevelText);
            Console.ResetColor();
            Console.WriteLine("] " + it.Title);

            Console.WriteLine(Wrap("   实测  " + it.Actual, 66, "         "));
            if (!string.IsNullOrEmpty(it.Advice))
                Console.WriteLine(Wrap("   建议  " + it.Advice, 66, "         "));
            if (it.FixId != null)
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine("   修复  可自动修复（memctl guard --fix）");
                Console.ResetColor();
            }
            Console.WriteLine();
        }

        Report.Report.Rule();
        Console.WriteLine("  结论：" + rep.Conclusion);

        if (!fix)
        {
            Console.WriteLine();
            Console.WriteLine("  --fix 只处理上面标了「可自动修复」的项：AE 必须已退出，改前一律备份。");
            Console.WriteLine();
            Log.Write(_cfg.LogPath, $"guard fatal={rep.Count(GuardLevel.Fatal)} warn={rep.Count(GuardLevel.Warn)}");
            return rep.Count(GuardLevel.Fatal) > 0 ? 1 : 0;
        }

        Report.Report.Rule();
        Console.WriteLine("  自动修复");
        foreach (GuardFix f in Guard.Fix(_cfg, rep))
        {
            Console.ForegroundColor = f.Ok ? ConsoleColor.Green : ConsoleColor.Yellow;
            Console.Write(f.Ok ? "  [完成] " : "  [跳过] ");
            Console.ResetColor();
            Console.WriteLine(f.Title + "   " + f.Message);
            if (!string.IsNullOrEmpty(f.Backup))
                Console.WriteLine("         备份  " + f.Backup);
        }
        Console.WriteLine();

        Log.Write(_cfg.LogPath, $"guard fix fatal={rep.Count(GuardLevel.Fatal)} warn={rep.Count(GuardLevel.Warn)}");
        return rep.Count(GuardLevel.Fatal) > 0 ? 1 : 0;
    }

    private static ConsoleColor GuardColor(GuardLevel level) => level switch
    {
        GuardLevel.Fatal => ConsoleColor.Red,
        GuardLevel.Warn => ConsoleColor.Yellow,
        GuardLevel.Info => ConsoleColor.Cyan,
        _ => ConsoleColor.Green
    };

    /// <summary>黑匣子：查看滚动状态日志、手工打取证包、打开取证包目录。</summary>
    private static int CmdBlackbox(HashSet<string> flags)
    {
        if (flags.Contains("open"))
        {
            try
            {
                Directory.CreateDirectory(_cfg.IncidentsDir);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + _cfg.IncidentsDir + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Console.WriteLine("  打不开目录：" + ex.Message);
                return 1;
            }
            return 0;
        }

        if (flags.Contains("pack"))
        {
            Console.WriteLine();
            Report.Report.Head("立即生成取证包");
            Report.Report.Rule();
            GuardState st = Guard.ReadState(_cfg);
            string zip = BlackBox.PackIncident(_cfg, st, "手动打包（memctl blackbox --pack）");
            if (zip == null)
            {
                Console.WriteLine("  打包失败，详见 " + _cfg.LogPath);
                Console.WriteLine();
                return 1;
            }
            Console.WriteLine("  已生成   " + zip);
            Console.WriteLine("  大小     " + new FileInfo(zip).Length + " 字节");
            Console.WriteLine("  说明     除 ae-log-tail.txt 外只含路径与数值；转发前请检查 manifest.txt。");
            Console.WriteLine();
            Log.Write(_cfg.LogPath, "blackbox pack " + zip);
            return 0;
        }

        int tail = 20;
        string tv = FlagValue(flags, "tail");
        if (tv != null && int.TryParse(tv, out int n) && n > 0) tail = n;

        Console.WriteLine();
        Report.Report.Head("黑匣子");
        Report.Report.Rule();
        List<string> lines = BlackBox.Tail(_cfg, tail);
        if (lines.Count == 0)
        {
            Console.WriteLine("  还没有记录。运行 memctl watch / daemon 或托盘常驻后会持续写入。");
        }
        else
        {
            foreach (string l in lines) Console.WriteLine("  " + l);
        }
        Report.Report.Rule();

        string sizeText = "未生成";
        try
        {
            if (File.Exists(_cfg.BlackBoxPath)) sizeText = new FileInfo(_cfg.BlackBoxPath).Length + " 字节";
        }
        catch { }
        Console.WriteLine("  滚动日志  " + _cfg.BlackBoxPath + "（" + sizeText + "）");

        List<string> incidents = BlackBox.ListIncidents(_cfg);
        Console.WriteLine("  取证包    " + _cfg.IncidentsDir + "（" + incidents.Count + " 个）");
        int shown = 0;
        foreach (string f in incidents)
        {
            if (shown++ >= 8) { Console.WriteLine("    … 另有 " + (incidents.Count - 8) + " 个"); break; }
            string len = "";
            try { len = "  " + new FileInfo(f).Length + " 字节"; } catch { }
            Console.WriteLine("    " + Path.GetFileName(f) + len);
        }
        Console.WriteLine();
        Console.WriteLine("  用法  memctl blackbox --tail=50 | --pack | --open");
        Console.WriteLine();
        return 0;
    }

    private static int CmdBudget(HashSet<string> flags)
    {
        BudgetRequest req = new BudgetRequest();

        int IV(string key, int fallback)
        {
            string v = FlagValue(flags, key);
            return v != null && int.TryParse(v, out int n) ? n : fallback;
        }
        double DV(string key, double fallback)
        {
            string v = FlagValue(flags, key);
            return v != null && double.TryParse(v, out double n) ? n : fallback;
        }

        req.Width = Math.Max(64, IV("w", req.Width));
        req.Height = Math.Max(64, IV("h", req.Height));
        req.Depth = IV("depth", req.Depth) switch { 16 => 16, 32 => 32, _ => 8 };
        req.Layers = Math.Max(1, IV("layers", req.Layers));
        req.Fps = Math.Max(1, DV("fps", req.Fps));

        BudgetReport r = Budget.Evaluate(_cfg, Snapshot.Sample(), req);
        Report.Report.Budget(_cfg, r, req);
        Log.Write(_cfg.LogPath,
            $"budget {req.Width}x{req.Height}@{req.Depth}bpc layers={req.Layers} verdict={r.Verdict}");
        return 0;
    }

    private static int CmdPlan(HashSet<string> flags)
    {
        string scanTarget = FlagValue(flags, "scan");

        if (scanTarget != null)
        {
            if (!File.Exists(scanTarget))
            {
                Console.WriteLine("找不到文件：" + scanTarget);
                return 1;
            }
            var (hits, compressed, bytes) = Plan.Scan(scanTarget);
            Report.Report.PlanScan(scanTarget, compressed, bytes, hits);
            return 0;
        }

        if (flags.Contains("emit"))
        {
            Directory.CreateDirectory(_cfg.ToolDir);
            string script = Plan.BuildScript(_cfg);
            string path = Plan.ScriptPath(_cfg);
            File.WriteAllText(path, script, new UTF8Encoding(true));
            Console.WriteLine();
            Console.WriteLine("  已生成 " + path);
            Console.WriteLine();
            Console.WriteLine("  在 AE 里：文件 → 脚本 → 运行脚本文件，选中它。");
            Console.WriteLine("  跑完再执行 memctl plan，就会输出预渲染清单。");
            Console.WriteLine();
            Log.Write(_cfg.LogPath, "plan emit " + path);
            return 0;
        }

        PlanReport r = Plan.Read(_cfg);
        if (r == null)
        {
            Console.WriteLine();
            Console.WriteLine("  还没有分析结果（" + Plan.ReportPath(_cfg) + "）。");
            Console.WriteLine();
            Console.WriteLine("  两种做法：");
            Console.WriteLine("    memctl plan --emit           在 AE 里跑一次脚本，得到逐合成清单（准确）");
            Console.WriteLine("    memctl plan --scan=工程.aep  不打开 AE 的粗略体检（只有特征命中次数）");
            Console.WriteLine();
            return 0;
        }

        Report.Report.Plan(_cfg, r);
        return 0;
    }

    private static int CmdIntent(string value)
    {
        Console.WriteLine();
        if (string.IsNullOrWhiteSpace(value))
        {
            Console.WriteLine("  当前意图：" + (_cfg.Intent == Intent.Render ? "render（尽快渲完）" : "smooth（流畅地剪）"));
            Console.WriteLine("  切换：memctl intent smooth | render");
            Console.WriteLine();
            return 0;
        }

        Intent next = value.ToLowerInvariant() switch
        {
            "render" or "fast" or "渲染" => Intent.Render,
            "smooth" or "流畅" => Intent.Smooth,
            _ => (Intent)(-1)
        };
        if ((int)next < 0)
        {
            Console.WriteLine("  只接受 smooth 或 render。");
            return 1;
        }

        _cfg.Intent = next;
        _cfg.Save();
        Console.WriteLine("  已切换意图：" + (next == Intent.Render ? "render" : "smooth"));
        Console.WriteLine("  影响：渲染阶段给 AE 多一档 CPU 优先级，后台回收更激进。");
        Console.WriteLine();
        return 0;
    }

    private static int CmdAe(HashSet<string> flags)
    {
        AEPrefs prefs = AEPrefs.Find(_cfg);
        if (prefs == null)
        {
            Console.WriteLine("没有找到 AE 偏好设置目录。");
            return 1;
        }

        bool running = Guard.IsAeRunning();

        Console.WriteLine();
        Report.Report.Head("After Effects");
        Report.Report.Rule();
        Report.Report.AePanel(_cfg, new Sampler().Collect(_cfg).Procs, true);
        Report.Report.Rule();

        string mfr = FlagValue(flags, "mfr");
        string reserve = FlagValue(flags, "reserve");
        if (mfr == null && reserve == null)
        {
            Console.WriteLine("  可调项");
            Console.WriteLine("    --mfr=N       并发帧渲染路数上限（默认建议 " + Preflight.RecommendFrames(_cfg) + "）");
            Console.WriteLine("    --reserve=N   为其他程序保留的 CPU 百分比");
            Console.WriteLine();
            return 0;
        }

        if (running && !flags.Contains("force"))
        {
            Console.WriteLine("  [拒绝] AE 正在运行。它退出时会把偏好设置整份写回，现在的改动会被覆盖。");
            Console.WriteLine("         请先完全退出 After Effects，或加 --force 强制写入。");
            Console.WriteLine();
            return 2;
        }

        bool changed = false;
        if (mfr != null && int.TryParse(mfr, out int n) && n >= 1 && n <= 64)
            changed |= prefs.Set("Concurrent Frame Rendering", "Number of Concurrent Frame Renders", n.ToString());
        if (reserve != null && int.TryParse(reserve, out int r) && r >= 5 && r <= 90)
            changed |= prefs.Set("Concurrent Frame Rendering", "Reserved CPU Power", r.ToString());

        if (!changed)
        {
            Console.WriteLine("  没有产生变化。");
            Console.WriteLine();
            return 0;
        }

        string bak = prefs.Commit(flags.Contains("force"));
        Console.WriteLine($"  已写入 {prefs.FilePath}");
        Console.WriteLine($"  原文件备份 {bak}");
        Console.WriteLine("  下次启动 AE 生效。");
        Log.Write(_cfg.LogPath, $"ae prefs mfr={mfr} reserve={reserve}");
        Console.WriteLine();
        return 0;
    }

    private static int CmdCache(bool clean, bool confirm)
    {
        var targets = new (string label, string path)[]
        {
            ("系统临时目录", Path.GetTempPath()),
            ("Windows 临时目录", @"C:\Windows\Temp"),
            ("memctl 临时区", _cfg.TempDir),
            ("剪映 Cache", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JianyingPro", "User Data", "Cache")),
            ("剪映 LVOPTmp", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JianyingPro", "User Data", "LVOPTmp")),
            ("剪映 Log", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JianyingPro", "User Data", "Log")),
            ("Adobe 媒体缓存", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Adobe", "Common", "Media Cache")),
            ("Adobe 媒体缓存文件", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Adobe", "Common", "Media Cache Files"))
        };

        Console.WriteLine();
        Console.WriteLine("缓存占用");
        Report.Report.Rule();
        double total = 0;
        List<string> hits = new List<string>();
        foreach (var t in targets)
        {
            if (!Directory.Exists(t.path)) continue;
            double gb = DirSize(t.path) / 1073741824.0;
            total += gb;
            hits.Add(t.path);
            Console.WriteLine($"  {t.label,-20} {gb,7:F2} GB   {t.path}");
        }
        if (hits.Count == 0) { Console.WriteLine("  没有发现可清理的缓存目录"); return 0; }
        Report.Report.Rule();
        Console.WriteLine($"  合计 {total:F2} GB");

        if (!clean)
        {
            Console.WriteLine();
            Console.WriteLine("  加 --clean --yes 执行清理（只删缓存文件，不动工程和草稿）");
            return 0;
        }
        if (!confirm)
        {
            Console.WriteLine();
            Console.WriteLine("  清理会删除上述目录里的文件，需要同时加 --yes 确认。");
            return 0;
        }

        Console.WriteLine();
        int removed = 0, failed = 0;
        double freed = 0;
        foreach (string dir in hits)
        {
            foreach (string f in SafeEnumerate(dir))
            {
                try
                {
                    long len = new FileInfo(f).Length;
                    File.Delete(f);
                    freed += len;
                    removed++;
                }
                catch { failed++; }
            }
        }
        Console.WriteLine($"  删除 {removed} 个文件，释放 {freed / 1073741824.0:F2} GB，{failed} 个被占用跳过");
        Log.Write(_cfg.LogPath, $"cache clean removed={removed} freed={freed / 1048576.0:F0}MB");
        Console.WriteLine();
        return 0;
    }

    private static int CmdApply(HashSet<string> flags)
    {
        bool all = flags.Contains("all");
        Console.WriteLine();
        if (!all && flags.Count == 0)
        {
            Console.WriteLine("没有指定要应用的项：--temp --pagefile --priority --autostart --all");
            Console.WriteLine();
            return 0;
        }

        // 整个"重新读取状态 → 采集快照 → 落盘 → 改系统"必须在同一把锁里，
        // 否则两个 memctl 同时 apply 会把对方改过的值当成原值存下来。
        using FileStream adjustmentLock = AcquireAdjustmentLock();
        ReloadConfig();

        if (all || flags.Contains("temp")) ApplyTemp();
        if (all || flags.Contains("priority")) ApplyPriority();
        if (all || flags.Contains("pagefile")) ApplyPagefile();
        if (all || flags.Contains("autostart")) ApplyAutostart();
        Console.WriteLine();
        return 0;
    }

    /// <summary>只读查看水位分档联动的规则与上次档位，不采样、不改系统状态。</summary>
    private static int CmdThrottle()
    {
        ThrottleSettings t = _cfg.Throttle;
        Console.WriteLine();
        Console.WriteLine("水位分档联动");
        Console.WriteLine("────────────────────────────────────────");
        Console.WriteLine($"  开关        {(t.Enabled ? "开启" : "关闭")}");
        Console.WriteLine($"  上次档位    {ThrottleExecutor.ReadLastTier(_cfg)}");
        Console.WriteLine($"  轻制动      ≥ {t.LightPercent:F0}%  → 闲置后台效率模式 + 磁盘 VeryLow + {t.LightCapMB} MB 上限");
        Console.WriteLine($"  强制让路    ≥ {t.HeavyPercent:F0}%  → 再加后台 CPU Idle + {t.HeavyCapMB} MB 上限");
        Console.WriteLine($"  降档条件    低于升档线 {t.ExitMarginPercent:F0}% 且稳住 {t.HoldSeconds} 秒，一次退一档");
        Console.WriteLine($"  I/O 调度    {(t.IoPriorityEnabled ? "开启" : "关闭")}（线程级，按原值还原）");
        Console.WriteLine($"  手动上限    {(_cfg.BackgroundWorkingSetCapMB > 0 ? _cfg.BackgroundWorkingSetCapMB + " MB" : "未设")}");
        Console.WriteLine();
        Console.WriteLine("  改参数：memctl config --set throttle.light=78 --set throttle.heavy=88");
        Console.WriteLine("  全还原：memctl undo --priority（只还原本工具改过的线程与优先级）");
        Console.WriteLine();
        return 0;
    }

    private static int CmdUndo(HashSet<string> flags)
    {
        bool all = flags.Contains("all");
        Console.WriteLine();
        if (!all && flags.Count == 0)
        {
            Console.WriteLine("没有指定要撤销的项：--temp --pagefile --priority --autostart --all");
            Console.WriteLine();
            return 0;
        }

        using FileStream adjustmentLock = AcquireAdjustmentLock();
        ReloadConfig();

        if (all || flags.Contains("temp")) UndoTemp();
        if (all || flags.Contains("priority"))
        {
            UndoPriority();
            int io = IoPriorityScheduler.RestoreFromDisk(_cfg);
            int cpu = ThrottleExecutor.RestoreFromDisk(_cfg);
            if (io + cpu > 0)
                Console.WriteLine($"  [还原] 分档联动记账 {io + cpu} 项已恢复（磁盘 I/O {io}，CPU 优先级 {cpu}）。");
        }
        if (all || flags.Contains("pagefile")) UndoPagefile();
        if (all || flags.Contains("autostart")) UndoAutostart();
        Console.WriteLine();
        return 0;
    }

    private static FileStream AcquireAdjustmentLock()
    {
        Directory.CreateDirectory(_cfg.ToolDir);
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                return new FileStream(Path.Combine(_cfg.ToolDir, "system-adjustments.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("另一个 memctl 正在修改或恢复系统设置，等待 10 秒后仍未取得锁。", ex);
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// 取得锁之后必须重读配置：进程启动到现在可能已有别人改过，
    /// 拿启动时的旧对象去采快照就会把已经被改过的系统状态存成"原值"。
    /// </summary>
    private static void ReloadConfig()
    {
        Config fresh = Config.Parse(File.ReadAllText(_cfg.ConfigPath))
                       ?? throw new InvalidOperationException("配置文件无法解析，已停止系统修改并保留原文件。");
        fresh.Root = _cfg.Root;
        string rootOverride = Environment.GetEnvironmentVariable("MEMCTL_ROOT");
        if (!string.IsNullOrWhiteSpace(rootOverride)) fresh.Root = rootOverride;
        _cfg = fresh;
    }

    // ── 路径 / 诊断 ──────────────────────────────────────────────

    private static int CmdDetect()
    {
        Console.WriteLine();
        Report.Report.Head("AE 安装与偏好探测");
        Report.Report.Rule();

        PathChoice cur = _cfg.ResolvePrefsRoot();
        Console.WriteLine("  当前偏好根   " + cur.Path + "   [" + cur.Source + "]");
        if (!string.IsNullOrEmpty(cur.Warning))
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("  警告         " + cur.Warning);
            Console.ResetColor();
        }
        Console.WriteLine("  正在定点扫描固定磁盘的常见安装目录（每个盘再下探两层、最多 " +
                          AePaths.MaxScanDirs + " 个目录 / " +
                          AePaths.MaxScanSeconds.ToString("F0") + " 秒上限）…");

        AeScanResult scan = AePaths.Scan(_cfg);

        Report.Report.Rule();
        Console.WriteLine("  安装（" + scan.Found.Count + " 处）");
        int i = 1;
        foreach (AeLocation loc in scan.Found)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.Write("   " + i++ + ". ");
            Console.ResetColor();
            Console.WriteLine("AfterFX.exe  " + loc.Exe);
            Console.WriteLine("      安装目录   " + loc.InstallDir);
            Console.WriteLine("      文件版本   " + (loc.Version ?? "读不到") + "   线索  " + loc.Source);
        }
        if (scan.Found.Count == 0)
            Console.WriteLine("   没有找到 AfterFX.exe —— 可能是装在移动盘/U盘，或者目录层级比扫描深度更深。");

        List<PrefsCandidate> candidates = AePaths.PrefsCandidates(_cfg, scan);
        Console.WriteLine();
        Console.WriteLine("  偏好目录候选（" + candidates.Count + " 个）");
        i = 1;
        foreach (PrefsCandidate c in candidates)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.Write("   " + i++ + ". ");
            Console.ResetColor();
            Console.WriteLine(c.Dir);
            Console.WriteLine("      主偏好文件 " + Path.GetFileName(c.MainFile));
            Console.WriteLine("      版本目录   " + c.Version + "   来源 " + c.Source +
                              "   " + (c.Writable ? "可写" : "不可写"));
        }
        if (candidates.Count == 0)
            Console.WriteLine("   没有找到任何带主偏好文件的目录。");

        Report.Report.Rule();
        Console.WriteLine("  说明  扫了 " + scan.DirsVisited + " 个目录，用时 " + scan.Seconds.ToString("F1") + " 秒。");
        Console.WriteLine("        只扫常见层级（*\\Adobe\\*\\Support Files、*\\After Effects *\\Support Files 等），");
        Console.WriteLine("        未做全盘深度遍历，非常规目录可能漏掉。漏了就手动指定，例如：");
        if (scan.Found.Count > 0)
            Console.WriteLine("          memctl config --ae-root \"" + (scan.Found[0].InstallDir ?? scan.Found[0].SupportFiles) + "\"");
        if (candidates.Count > 0)
            Console.WriteLine("          memctl config --prefs-dir \"" + candidates[0].Dir + "\"");
        if (scan.Truncated)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("  [注意] 本次撞到扫描上限提前收工，结果可能不全。");
            Console.ResetColor();
        }
        foreach (string skipped in scan.Skipped)
            Console.WriteLine("  跳过  " + skipped);
        Console.WriteLine();

        Log.Write(_cfg.LogPath, $"detect found={scan.Found.Count} prefs={candidates.Count} dirs={scan.DirsVisited}");
        return 0;
    }

    /// <summary>
    /// 路径配置。只写配置文件，不改注册表、不改 AE 安装目录里的任何东西——
    /// 特殊版本的存在本身就不该被工具"修正"，工具只负责知道它在哪。
    /// </summary>
    private static int CmdConfig(string[] args)
    {
        string aeRoot = ArgValue(args, "ae-root");
        string prefsDir = ArgValue(args, "prefs-dir");
        bool clear = false;
        foreach (string a in args)
            if (string.Equals(a.TrimStart('-'), "clear", StringComparison.OrdinalIgnoreCase)) clear = true;

        bool touched = false;

        // ── 阈值设置：--set key=value，可重复 ──
        // 走 Settings 那一套校验，和高级设置界面是同一份逻辑、同一份约束。
        List<(string key, string raw)> setArgs = new List<(string, string)>();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].TrimStart('-');
            string val = null;
            if (string.Equals(a, "set", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                val = args[i + 1];
                i++;
            }
            else if (a.StartsWith("set=", StringComparison.OrdinalIgnoreCase))
            {
                val = a[4..];
            }
            if (val == null) continue;

            int eq = val.IndexOf('=');
            if (eq <= 0)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("  --set 的格式是 key=value，收到：" + val);
                Console.ResetColor();
                Console.WriteLine();
                return 1;
            }
            setArgs.Add((val[..eq].Trim(), val[(eq + 1)..].Trim()));
        }

        if (setArgs.Count > 0)
        {
            Dictionary<string, double> values = new Dictionary<string, double>();
            foreach (var (key, raw) in setArgs)
            {
                SettingDef def = Settings.Find(key);
                if (def == null)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine("  不认识的参数：" + key);
                    Console.ResetColor();
                    Console.WriteLine("  用 memctl config --list 看全部可调项。");
                    Console.WriteLine();
                    return 1;
                }
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine("  " + def.Label + " 的值不是数字：" + raw);
                    Console.ResetColor();
                    Console.WriteLine();
                    return 1;
                }
                values[def.Key] = num;
            }

            string problem = Settings.Apply(_cfg, values);
            if (problem != null)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("  没有写入：" + problem);
                Console.ResetColor();
                Console.WriteLine("  没有任何参数被改动。");
                Console.WriteLine();
                return 1;
            }

            touched = true;
            foreach (var (key, raw) in setArgs)
            {
                SettingDef def = Settings.Find(key);
                Console.WriteLine("  已设置 " + def.Label + " = " + raw +
                                  (string.IsNullOrEmpty(def.Unit) ? "" : " " + def.Unit));
            }
            Console.WriteLine();
        }

        if (aeRoot != null)
        {
            string p = aeRoot.Trim().TrimEnd('\\', '/');
            if (!Directory.Exists(p))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("  安装根目录不存在或不可读：" + p);
                Console.ResetColor();
                Console.WriteLine("  没有写入配置。用 memctl detect 找到真实路径再来，或先确认盘符/权限。");
                Console.WriteLine();
                return 1;
            }

            List<string> roots = new List<string>(_cfg.AeRoots ?? Array.Empty<string>());
            bool exists = false;
            foreach (string r in roots)
                if (string.Equals(r.Trim().TrimEnd('\\', '/'), p, StringComparison.OrdinalIgnoreCase)) exists = true;

            if (exists)
            {
                Console.WriteLine("  这个安装根目录已经在列表里：" + p);
            }
            else
            {
                roots.Add(p);
                _cfg.AeRoots = roots.ToArray();
                _cfg.Save();
                touched = true;
                Console.WriteLine("  已追加安装根目录：" + p);
            }
        }

        if (prefsDir != null)
        {
            string p = prefsDir.Trim().TrimEnd('\\', '/');

            // 用户很可能直接给「…\After Effects\26.0」这种版本目录，自动退一层，省一次来回
            if (Directory.Exists(p) && System.Version.TryParse(Path.GetFileName(p), out _))
            {
                string parent = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    Console.WriteLine("  你给的是版本目录，已自动改成它的父目录：" + parent);
                    p = parent;
                }
            }

            if (!Directory.Exists(p))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("  偏好目录不存在或不可读：" + p);
                Console.ResetColor();
                Console.WriteLine("  没有写入配置。用 memctl detect 列出候选，再挑一个填进来。");
                Console.WriteLine();
                return 1;
            }

            _cfg.PrefsDir = p;
            _cfg.Save();
            touched = true;
            Console.WriteLine("  已设置偏好目录覆盖：" + p);
        }

        if (clear)
        {
            if (string.IsNullOrWhiteSpace(_cfg.PrefsDir))
            {
                Console.WriteLine("  当前没有偏好目录覆盖，无需清除。");
            }
            else
            {
                _cfg.PrefsDir = null;
                _cfg.Save();
                touched = true;
                Console.WriteLine("  已清除偏好目录覆盖，回到默认探测。");
            }
        }

        // ── 数据目录：日志 / 黑匣子 / 取证包 ──
        // 这三个只是"往哪写"，不含配置本身，所以改动很轻。
        string logsDir = ArgValue(args, "logs-dir");
        string blackBoxDir = ArgValue(args, "blackbox-dir");
        string incidentsDir = ArgValue(args, "incidents-dir");
        string rootDir = ArgValue(args, "root");

        if (logsDir != null)
        {
            string problem = PathSettings.ChangeDataDir(_cfg.LogsDir, logsDir);
            if (problem != null)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("  没有写入：日志目录 " + problem);
                Console.ResetColor();
                Console.WriteLine();
                return 1;
            }
            _cfg.LogsDir = logsDir.Trim().TrimEnd('\\', '/');
            _cfg.Save();
            touched = true;
            Console.WriteLine("  日志目录 → " + (string.IsNullOrWhiteSpace(_cfg.LogsDir) ? "跟随默认" : _cfg.LogsDir));
            Console.WriteLine("             日志文件 " + _cfg.LogPath);
        }

        if (blackBoxDir != null)
        {
            string problem = PathSettings.ChangeDataDir(_cfg.BlackBoxDir, blackBoxDir);
            if (problem != null)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("  没有写入：黑匣子目录 " + problem);
                Console.ResetColor();
                Console.WriteLine();
                return 1;
            }
            _cfg.BlackBoxDir = blackBoxDir.Trim().TrimEnd('\\', '/');
            _cfg.Save();
            touched = true;
            Console.WriteLine("  黑匣子目录 → " + (string.IsNullOrWhiteSpace(_cfg.BlackBoxDir) ? "跟随默认" : _cfg.BlackBoxDir));
            Console.WriteLine("               黑匣子文件 " + _cfg.BlackBoxPath);
        }

        if (incidentsDir != null)
        {
            string problem = PathSettings.ChangeDataDir(_cfg.IncidentsDirOverride, incidentsDir);
            if (problem != null)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("  没有写入：取证包目录 " + problem);
                Console.ResetColor();
                Console.WriteLine();
                return 1;
            }
            _cfg.IncidentsDirOverride = incidentsDir.Trim().TrimEnd('\\', '/');
            _cfg.Save();
            touched = true;
            Console.WriteLine("  取证包目录 → " + (string.IsNullOrWhiteSpace(_cfg.IncidentsDirOverride) ? "跟随默认" : _cfg.IncidentsDirOverride));
        }

        // ── 工作根目录：唯一有副作用的一项，配置文件会跟着搬 ──
        if (rootDir != null)
        {
            string moveNote;
            string problem = PathSettings.ChangeRoot(_cfg, rootDir, out moveNote);
            if (problem != null)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("  没有写入：工作根目录 " + problem);
                Console.ResetColor();
                Console.WriteLine("  没有任何改动。");
                Console.WriteLine();
                return 1;
            }
            touched = true;
            Console.WriteLine("  " + (moveNote ?? ("工作根 → " + _cfg.Root)));
        }

        // --list 放在最后执行：这样 "--set x=1 --list" 能看到刚改完的值，
        // 而不是被 --list 抢先返回、把设置跳过去。
        bool list = false;
        foreach (string a in args)
            if (string.Equals(a.TrimStart('-'), "list", StringComparison.OrdinalIgnoreCase)) list = true;

        if (list)
        {
            Console.WriteLine();
            Console.WriteLine("可调阈值（memctl config --set key=value 改，面板「高级设置」里也能改）");
            Console.WriteLine(new string('─', 74));
            foreach (SettingDef def in Settings.All())
            {
                string unit = string.IsNullOrEmpty(def.Unit) ? "" : " " + def.Unit;
                Console.WriteLine("  " + def.Key.PadRight(18) +
                                  def.Get(_cfg).ToString("0.##").PadLeft(8) + unit +
                                  "   " + def.Label);
                Console.WriteLine("  " + new string(' ', 18) + new string(' ', 8) + "   " + def.Hint);
            }
            Console.WriteLine(new string('─', 74));
            Console.WriteLine("  改一个：memctl config --set commit.warn=75");
            Console.WriteLine("  改多个：memctl config --set commit.warn=75 --set trim.idle=30");
            Console.WriteLine();
            return 0;
        }

        return PrintConfig(touched);
    }

    private static int PrintConfig(bool afterChange)
    {
        Console.WriteLine();
        Report.Report.Head(afterChange ? "配置已更新 · 当前生效" : "当前配置");
        Report.Report.Rule();
        Console.WriteLine("  配置文件      " + _cfg.ConfigPath);
        Console.WriteLine("  工作根        " + _cfg.Root);
        Console.WriteLine("  日志目录      " + (_cfg.LogsDir ?? "（跟随默认）") + "   → " + _cfg.LogPath);
        Console.WriteLine("  黑匣子目录    " + (_cfg.BlackBoxDir ?? "（跟随默认）") + "   → " + _cfg.BlackBoxPath);
        Console.WriteLine("  取证包目录    " + (_cfg.IncidentsDirOverride ?? "（跟随默认）") + "   → " + _cfg.IncidentsDir);
        Console.WriteLine();

        Console.WriteLine("  AE 安装根目录");
        foreach (PathChoice c in _cfg.ResolveAeRoots())
        {
            Console.Write("    " + c.Path);
            Console.ForegroundColor = c.Usable ? ConsoleColor.DarkGray : ConsoleColor.Yellow;
            Console.WriteLine("   [" + c.Source + "]" + (c.Usable ? "" : "   " + c.Warning + "，已跳过"));
            Console.ResetColor();
        }

        PathChoice root = _cfg.ResolvePrefsRoot();
        Console.WriteLine("  偏好目录覆盖  " + (string.IsNullOrWhiteSpace(_cfg.PrefsDir) ? "未设置（走默认探测）" : _cfg.PrefsDir));
        Console.WriteLine("  生效的偏好根  " + root.Path + "   [" + root.Source + "]");
        if (!string.IsNullOrEmpty(root.Warning))
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("  警告          " + root.Warning);
            Console.ResetColor();
        }

        AEPrefs prefs = AEPrefs.Find(_cfg);
        Console.WriteLine("  主偏好文件    " + (prefs?.FilePath ?? "未找到（AE 还没启动过，或偏好目录不对）"));

        string sf = AePaths.KnownSupportFiles(_cfg);
        Console.WriteLine("  Support Files " + (sf ?? "未找到（用 memctl detect，再 --ae-root 指定）"));

        Report.Report.Rule();
        Console.WriteLine("  改路径  memctl config --ae-root <安装根目录> | --prefs-dir <偏好根> | --clear");
        Console.WriteLine("          memctl config --logs-dir <目录> | --blackbox-dir <目录> | --incidents-dir <目录>");
        Console.WriteLine("          memctl config --root <工作根>          （配置文件会一起搬过去）");
        Console.WriteLine("  找路径  memctl detect");
        Console.WriteLine();
        return 0;
    }

    private static string ArgValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].TrimStart('-');
            if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase))
                return i + 1 < args.Length ? args[i + 1] : null;
            if (a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return a[(name.Length + 1)..];
        }
        return null;
    }

    private static int CmdDiag()
    {
        string text = Diag.Build(_cfg);

        Directory.CreateDirectory(_cfg.ToolDir);
        string path = Path.Combine(_cfg.ToolDir, "diag-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
        File.WriteAllText(path, text, new UTF8Encoding(true));

        Console.WriteLine();
        Report.Report.Head("诊断报告");
        Report.Report.Rule();
        Console.WriteLine("  已生成   " + path);
        Console.WriteLine("  大小     " + new FileInfo(path).Length + " 字节");
        Report.Report.Rule();
        Console.WriteLine("  " + Diag.Preamble);
        Console.WriteLine();

        // 兜底自查：报告全是固定字段拼出来的，命中凭据字样基本只会是路径名，
        // 但宁可多提示一句，也不能让"可以放心转发"变成一句空话
        List<string> hits = text.Split('\n').Where(Diag.LooksSensitive).ToList();
        if (hits.Count > 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("  [注意] 有 " + hits.Count + " 行命中凭据类字样，转发前请先看一眼：");
            foreach (string h in hits.Take(3)) Console.WriteLine("         " + h.Trim());
            Console.ResetColor();
            Console.WriteLine();
        }

        Log.Write(_cfg.LogPath, "diag " + path);
        return 0;
    }

    // ── TEMP 重定向 ────────────────────────────────────────────────

    /// <summary>一个环境变量的原状：是否存在、值、注册表类型。三者齐全才算可安全回退。</summary>
    internal sealed class EnvironmentValueState
    {
        public string Name;
        public bool Known;
        public bool Exists;
        public string Value;
        public string Type;
    }

    private static void ApplyTemp()
    {
        Directory.CreateDirectory(_cfg.TempDir);

        EnvironmentValueState curTemp = null;
        EnvironmentValueState curTmp = null;
        bool hasLegacyEvidence = _cfg.Saved.TempApplied ||
                                 _cfg.Saved.TempOriginal != null ||
                                 _cfg.Saved.TmpOriginal != null;

        if (!_cfg.Saved.TempSnapshotComplete && hasLegacyEvidence)
        {
            if (_cfg.Saved.TempApplied)
            {
                Console.WriteLine("  [拒绝] 旧版回退记录缺原值存在状态或 REG 类型，不会再次 apply 覆盖线索。请按环境预检提示人工核对。");
                return;
            }

            curTemp = RegQuery("TEMP");
            curTmp = RegQuery("TMP");
            if (!CanMigrateLegacyTemp(_cfg.Saved, curTemp, curTmp))
            {
                Console.WriteLine("  [拒绝] 旧版原值与当前 TEMP/TMP 不一致（可能上次 undo 失败或被另行修改）。原记录保持不变，未再次 apply。");
                return;
            }
            Console.WriteLine("  [迁移] 当前 TEMP/TMP 与旧记录完全一致，补全存在状态与 REG 类型后再修改。");
        }

        if (!_cfg.Saved.TempSnapshotComplete)
        {
            curTemp ??= RegQuery("TEMP");
            curTmp ??= RegQuery("TMP");
            _cfg.Saved.TempOriginal = curTemp.Value;
            _cfg.Saved.TmpOriginal = curTmp.Value;
            _cfg.Saved.TempOriginalExists = curTemp.Exists;
            _cfg.Saved.TmpOriginalExists = curTmp.Exists;
            _cfg.Saved.TempOriginalType = curTemp.Type;
            _cfg.Saved.TmpOriginalType = curTmp.Type;
            _cfg.Saved.TempSnapshotComplete = true;
        }

        _cfg.Saved.TempApplied = true;
        _cfg.SaveOrThrow();

        bool ok = RegSet("TEMP", _cfg.TempDir) & RegSet("TMP", _cfg.TempDir);
        Broadcast();
        Console.WriteLine(ok
            ? $"  [完成] TEMP/TMP → {_cfg.TempDir}（新开的程序生效）"
            : "  [失败] 至少一项注册表写入失败；可执行 memctl undo --temp 按快照恢复");

        List<EnvironmentValueState> originals = BuildTempRestorePlan(_cfg.Saved);
        Console.WriteLine($"         原 TEMP：{Describe(originals[0])}");
        Console.WriteLine($"         原 TMP ：{Describe(originals[1])}");
    }

    /// <summary>
    /// 旧记录只有在"当前值 == 旧记录值"时才允许补全成完整快照。
    /// 值不一致说明上次 undo 没成功或用户自己改过，此时采当前值就等于把已改过的值当原值，直接拒绝。
    /// </summary>
    internal static bool CanMigrateLegacyTemp(SavedState saved, EnvironmentValueState temp, EnvironmentValueState tmp)
    {
        return !saved.TempApplied &&
               saved.TempOriginal != null && saved.TmpOriginal != null &&
               temp != null && tmp != null &&
               temp.Exists && tmp.Exists &&
               temp.Value == saved.TempOriginal && tmp.Value == saved.TmpOriginal;
    }

    /// <summary>TEMP 与 TMP 各自按自己的原值恢复，不再把两者混成同一个目录。</summary>
    internal static List<EnvironmentValueState> BuildTempRestorePlan(SavedState saved)
    {
        bool complete = saved.TempSnapshotComplete;
        return new List<EnvironmentValueState>
        {
            new EnvironmentValueState
            {
                Name = "TEMP",
                Known = complete,
                Exists = complete && saved.TempOriginalExists,
                Value = saved.TempOriginal,
                Type = complete ? saved.TempOriginalType : null
            },
            new EnvironmentValueState
            {
                Name = "TMP",
                Known = complete,
                Exists = complete && saved.TmpOriginalExists,
                Value = saved.TmpOriginal,
                Type = complete ? saved.TmpOriginalType : null
            }
        };
    }

    private static void UndoTemp()
    {
        if (!_cfg.Saved.TempApplied)
        {
            Console.WriteLine("  [跳过] 未记录到 TEMP 改动");
            return;
        }

        bool allOk = true;
        foreach (EnvironmentValueState item in BuildTempRestorePlan(_cfg.Saved))
        {
            try
            {
                if (!item.Known)
                {
                    allOk = false;
                    Console.WriteLine($"  [无法判定] 旧记录缺 {item.Name} 的存在状态或 REG 类型，不猜着恢复；已记录的字符串：{item.Value ?? "无"}。请人工核对。");
                    continue;
                }

                bool ok;
                if (item.Exists)
                {
                    ok = RegSet(item.Name, item.Value ?? "", item.Type);
                }
                else
                {
                    EnvironmentValueState current = RegQuery(item.Name);
                    ok = !current.Exists || RegDelete(item.Name);
                }

                allOk &= ok;
                Console.WriteLine(ok
                    ? $"  [还原] {item.Name} → {(item.Exists ? item.Value : "原本不存在，已删除当前值")}"
                    : $"  [失败] {item.Name} 注册表恢复失败");
            }
            catch (Exception ex)
            {
                allOk = false;
                Console.WriteLine($"  [失败] {item.Name}：{ex.Message}");
            }
        }

        Broadcast();
        if (!allOk)
        {
            Console.WriteLine("  [未完成] 回退记录继续保留；解决上面几项后再执行 memctl undo --temp。");
            return;
        }

        _cfg.Saved.TempApplied = false;
        _cfg.Saved.TempSnapshotComplete = false;
        _cfg.Saved.TempOriginal = null;
        _cfg.Saved.TmpOriginal = null;
        _cfg.Saved.TempOriginalExists = false;
        _cfg.Saved.TmpOriginalExists = false;
        _cfg.Saved.TempOriginalType = null;
        _cfg.Saved.TmpOriginalType = null;
        _cfg.SaveOrThrow();
    }

    private static string Describe(EnvironmentValueState value)
    {
        if (!value.Known)
            return value.Value == null ? "旧记录不完整（需人工核对）" : $"旧记录字符串 {value.Value}，存在状态/类型未知";
        return value.Exists ? $"{value.Value}（{value.Type}）" : "不存在";
    }

    private static EnvironmentValueState RegQuery(string name)
    {
        var r = Run("reg.exe", $"query \"HKCU\\Environment\" /v {name}");
        return ParseEnvironmentValue(name, r.code, r.output);
    }

    /// <summary>解析 reg.exe 的输出。带空格的路径必须原样保留，缺失与空字符串要分开。</summary>
    internal static EnvironmentValueState ParseEnvironmentValue(string name, int exitCode, string output)
    {
        EnvironmentValueState state = new EnvironmentValueState { Name = name };
        if (exitCode != 0)
        {
            bool missing = output.IndexOf("unable to find", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           output.IndexOf("cannot find", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           output.Contains("找不到") || output.Contains("没有找到");
            if (!missing) throw new InvalidOperationException($"读取 {name} 失败，未修改环境变量：{output.Trim()}");
            state.Known = true;
            return state;
        }

        foreach (string line in output.Split('\n'))
        {
            string s = line.Trim();
            if (!s.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;

            string rest = s[name.Length..].Trim();
            int typeEnd = rest.IndexOfAny(new[] { ' ', '\t' });
            string type = typeEnd < 0 ? rest : rest[..typeEnd];
            if (!type.StartsWith("REG_", StringComparison.OrdinalIgnoreCase)) continue;

            if (!string.Equals(type, "REG_SZ", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(type, "REG_EXPAND_SZ", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{name} 的类型是 {type}，不在可安全回退范围内，未修改。");

            state.Known = true;
            state.Exists = true;
            state.Type = type;
            state.Value = typeEnd < 0 ? "" : rest[(typeEnd + 1)..].Trim();
            return state;
        }

        throw new InvalidOperationException($"reg.exe 输出了无法识别的 {name} 记录，未修改环境变量。");
    }

    private static bool RegSet(string name, string value, string type = "REG_EXPAND_SZ")
    {
        var r = Run("reg.exe", $"add \"HKCU\\Environment\" /v {name} /t {type} /d \"{value}\" /f");
        return r.code == 0;
    }

    private static bool RegDelete(string name)
    {
        var r = Run("reg.exe", $"delete \"HKCU\\Environment\" /v {name} /f");
        return r.code == 0;
    }

    private static void Broadcast()
    {
        try
        {
            Native.SendMessageTimeout(new IntPtr(0xffff), 0x001A, IntPtr.Zero, "Environment",
                0x0002, 3000, out _);
        }
        catch { }
    }

    // ── 策略对齐 / 撤销 ────────────────────────────────────────────

    private static void ApplyPriority()
    {
        Governor gov = new Governor(_cfg);
        Outcome o = gov.Tick(force: true);
        int n = 0;
        foreach (ActionRecord a in o.Result.Actions)
        {
            Console.WriteLine($"  [{a.Tag}] {a.Target,-20} {a.Reason}");
            n++;
        }
        _cfg.Saved.PriorityApplied = true;
        _cfg.SaveOrThrow();
        Console.WriteLine($"  [完成] 当前阶段 {o.Phase}，共 {n} 项动作。");
        if (n == 0) Console.WriteLine("         没有可动作的对象（可能权限不足）。");
    }

    private static void UndoPriority()
    {
        int n = 0;
        foreach (Process p in Process.GetProcesses())
        {
            try
            {
                if (_cfg.IsProtected(p.ProcessName, null)) continue;
                if (Native.SetMemoryPriority(p.Id, Native.MEMORY_PRIORITY_NORMAL, out _)) n++;
                Native.SetPriority(p.Id, Native.NORMAL_PRIORITY_CLASS, out _);
            }
            catch { }
            finally { p.Dispose(); }
        }
        _cfg.Saved.PriorityApplied = false;
        _cfg.SaveOrThrow();
        Console.WriteLine($"  [还原] {n} 个进程的内存优先级恢复正常。");
    }

    // ── 页文件 ────────────────────────────────────────────────────

    private static string PickPagefileVolume()
    {
        string best = null;
        long bestScore = -1;
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                if (!string.Equals(d.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) continue;
                long free = d.AvailableFreeSpace / 1073741824;
                if (free < 20) continue;
                bool hdd = Native.IsSeekPenaltyDevice(d.Name[0]);
                long score = hdd ? free / 4 : free;
                if (score > bestScore) { bestScore = score; best = d.Name[..2]; }
            }
            catch { }
        }
        return best;
    }

    private static void ApplyPagefile()
    {
        if (_cfg.Saved.PagefileRestorePending)
        {
            Console.WriteLine("  [拒绝] 上次页文件 undo 没确认完成，系统可能处于半恢复状态。先重试 memctl undo --pagefile，不要再叠加修改。");
            return;
        }
        if ((_cfg.Saved.PagefileApplied || _cfg.Saved.PagefileOriginal != null) && _cfg.Saved.PagefileBackup == null)
        {
            Console.WriteLine("  [拒绝] 旧版页文件回退记录不完整，不能再次修改并覆盖线索。请先在 系统属性 → 虚拟内存 里核对，或按环境预检提示处理。");
            return;
        }

        PagefileBackup backup = _cfg.Saved.PagefileBackup;
        if (backup != null && !backup.IsValid())
        {
            Console.WriteLine("  [拒绝] 页文件回退快照已损坏，未修改系统。请保留配置文件并人工核对虚拟内存设置。");
            return;
        }
        if (backup == null)
        {
            backup = CapturePagefile();
            if (backup == null)
            {
                Console.WriteLine("  [拒绝] 没能取到完整页文件快照（需要管理员权限与可用的 CIM/WMI），未修改系统。");
                return;
            }
            _cfg.Saved.PagefileBackup = backup;
            _cfg.Saved.PagefileOriginal = null;
            _cfg.Saved.PagefileRestorePending = false;
            _cfg.SaveOrThrow();
        }

        string vol = PickPagefileVolume();
        if (vol == null)
        {
            Console.WriteLine("  [失败] 找不到可用空间足够的 NTFS 盘；原始快照已保留。");
            return;
        }

        Snapshot s = Snapshot.Sample();
        long size = Math.Max(32768, (long)Math.Ceiling(s.CommitUsedGB / 1024) * 1024 + 8192);
        string path = vol + @"\pagefile.sys";

        string script = $@"
$ErrorActionPreference = 'Stop'
$cs = Get-CimInstance Win32_ComputerSystem
if ($cs.AutomaticManagedPagefile) {{ $cs | Set-CimInstance -Property @{{AutomaticManagedPagefile=$false}} | Out-Null }}
$name = '{path}'
$ex = Get-CimInstance Win32_PageFileSetting | Where-Object {{ $_.Name -eq $name }}
if ($ex) {{ $ex | Set-CimInstance -Property @{{InitialSize={size};MaximumSize={size}}} | Out-Null }}
else {{ New-CimInstance -ClassName Win32_PageFileSetting -Property @{{Name=$name;InitialSize={size};MaximumSize={size}}} | Out-Null }}
Write-Output 'OK'
";
        var r = RunPowerShell(script);
        if (r.code == 0 && r.output.Contains("OK"))
        {
            _cfg.Saved.PagefileApplied = true;
            _cfg.SaveOrThrow();
            Console.WriteLine($"  [完成] 页文件 → {path}  固定 {size / 1024} GB，下次重启生效。");
            Console.WriteLine("         自动管理开关与全部固定项都已快照；undo 会逐项恢复。");
        }
        else
        {
            Console.WriteLine("  [失败] " + r.output.Trim());
            Console.WriteLine("         配置可能已被部分改动；原始快照已保留，执行 memctl undo --pagefile 可恢复。");
        }
    }

    /// <summary>把自动管理开关与全部固定页文件项读成一份快照。任何一项读不到就返回 null，绝不猜。</summary>
    private static PagefileBackup CapturePagefile()
    {
        const string script = @"
$ErrorActionPreference = 'Stop'
$snapshot = [ordered]@{
    AutomaticManaged = [bool](Get-CimInstance Win32_ComputerSystem).AutomaticManagedPagefile
    Settings = @(
        Get-CimInstance Win32_PageFileSetting | ForEach-Object {
            [ordered]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
        }
    )
}
Write-Output ('MEMCTL-SNAPSHOT:' + (ConvertTo-Json -InputObject $snapshot -Compress -Depth 4))
";
        var r = RunPowerShell(script);
        return ParsePagefileBackup(r.output);
    }

    internal static PagefileBackup ParsePagefileBackup(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        string[] lines = output.Split('\n');
        const string marker = "MEMCTL-SNAPSHOT:";
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string line = lines[i].Trim();
            if (!line.StartsWith(marker, StringComparison.Ordinal)) continue;
            try
            {
                PagefileBackup backup = JsonSerializer.Deserialize<PagefileBackup>(line[marker.Length..],
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                return backup != null && backup.IsValid() ? backup : null;
            }
            catch { return null; }
        }
        return null;
    }

    /// <summary>按快照逐项重建：先摘掉当前所有固定项，再照原样建回去，最后把自动管理开关放回原值。</summary>
    internal static string BuildPagefileRestoreScript(PagefileBackup backup)
    {
        if (backup == null || !backup.IsValid())
            throw new InvalidOperationException("页文件回退快照不完整，已拒绝恢复。");

        StringBuilder script = new StringBuilder();
        script.AppendLine("$ErrorActionPreference = 'Stop'");
        script.AppendLine("$cs = Get-CimInstance Win32_ComputerSystem");
        script.AppendLine("$cs | Set-CimInstance -Property @{AutomaticManagedPagefile=$false} | Out-Null");
        script.AppendLine("Get-CimInstance Win32_PageFileSetting | Remove-CimInstance");
        foreach (PagefileSettingBackup setting in backup.Settings)
        {
            script.AppendLine("New-CimInstance -ClassName Win32_PageFileSetting -Property @{Name=" +
                              PsLiteral(setting.Name) + ";InitialSize=" + setting.InitialSize +
                              ";MaximumSize=" + setting.MaximumSize + "} | Out-Null");
        }
        script.AppendLine("$cs | Set-CimInstance -Property @{AutomaticManagedPagefile=$" +
                          (backup.AutomaticManaged.Value ? "true" : "false") + "} | Out-Null");
        script.AppendLine("Write-Output 'OK'");
        return script.ToString();
    }

    private static string PsLiteral(string value) => "'" + (value ?? "").Replace("'", "''") + "'";

    private static void UndoPagefile()
    {
        PagefileBackup backup = _cfg.Saved.PagefileBackup;
        if (backup == null || !backup.IsValid())
        {
            if (!_cfg.Saved.PagefileApplied && _cfg.Saved.PagefileOriginal == null)
            {
                Console.WriteLine("  [跳过] 未记录到页文件改动");
                return;
            }
            Console.WriteLine("  [拒绝] 旧版只记录了页文件路径，缺自动管理开关、固定项及大小，不能安全自动撤销。");
            Console.WriteLine("         工具不会删除全部页文件或擅自切回自动管理；请在 系统属性 → 高级 → 性能设置 → 高级 → 虚拟内存 里按修改前的记录人工恢复。");
            return;
        }

        // 先把"未完成"落盘，再动系统：中途失败或断电时，下一次体检仍能看到这份待恢复状态。
        _cfg.Saved.PagefileRestorePending = true;
        _cfg.SaveOrThrow();

        var r = RunPowerShell(BuildPagefileRestoreScript(backup));
        if (r.code == 0 && r.output.Contains("OK"))
        {
            _cfg.Saved.PagefileApplied = false;
            _cfg.Saved.PagefileBackup = null;
            _cfg.Saved.PagefileOriginal = null;
            _cfg.Saved.PagefileRestorePending = false;
            _cfg.SaveOrThrow();
            Console.WriteLine("  [还原] 已按快照恢复自动管理开关与全部固定页文件项，重启后完全生效。");
        }
        else
        {
            Console.WriteLine("  [失败] " + r.output.Trim());
            Console.WriteLine("         快照仍保留且标记为未完成恢复；解决权限 / CIM 问题后重试 memctl undo --pagefile。");
        }
    }

    // ── 自启 ──────────────────────────────────────────────────────

    private static string ExePath
    {
        get
        {
            try { return Process.GetCurrentProcess().MainModule.FileName; }
            catch { return Path.Combine(_cfg.ToolDir, "memctl.exe"); }
        }
    }

    private static void ApplyAutostart()
    {
        // 走统一入口：任务名与托盘那条分开，两边不会互相覆盖。
        if (!Autostart.Apply(Autostart.Mode.Daemon, ExePath, out string error))
        {
            Console.WriteLine("  [失败] 注册自启失败：" + (error ?? "未知原因"));
            Console.WriteLine("         注册任务计划里的登录任务需要管理员权限。");
            return;
        }

        _cfg.Saved.AutostartApplied = true;
        _cfg.SaveOrThrow();
        Console.WriteLine("  [完成] 已注册登录自启：任务计划程序 → " + Autostart.DaemonTaskName);
        Console.WriteLine("         跑的是 memctl daemon（无界面常驻）。");
    }

    private static void UndoAutostart()
    {
        bool ok = Autostart.Remove(Autostart.Mode.Daemon, out string error);
        _cfg.Saved.AutostartApplied = false;
        _cfg.SaveOrThrow();
        Console.WriteLine(ok
            ? "  [还原] 已移除自启任务 " + Autostart.DaemonTaskName
            : "  [跳过] 没有找到自启任务" + (error == null ? "" : "（" + error + "）"));
    }

    // ── 工具 ──────────────────────────────────────────────────────

    private static string Wrap(string text, int width, string indent)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= width) return text ?? "";
        StringBuilder sb = new StringBuilder();
        int pos = 0;
        bool first = true;
        while (pos < text.Length)
        {
            int take = Math.Min(width, text.Length - pos);
            if (!first) sb.Append("\n" + indent);
            sb.Append(text.Substring(pos, take));
            pos += take;
            first = false;
        }
        return sb.ToString();
    }

    private static (int code, string output) Run(string exe, string args)
    {
        try
        {
            var r = ProcessRunner.Run(exe, args, 60000);
            return (r.ExitCode, r.Output);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    private static (int code, string output) RunPowerShell(string script)
    {
        string file = Path.Combine(_cfg.ToolDir, "_op-" + Guid.NewGuid().ToString("N") + ".ps1");
        try
        {
            Directory.CreateDirectory(_cfg.ToolDir);
            File.WriteAllText(file, script, new UTF8Encoding(true));
        }
        catch (Exception ex) { return (-1, ex.Message); }
        try
        {
            return Run("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{file}\"");
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    private static long DirSize(string dir)
    {
        long sum = 0;
        foreach (string f in SafeEnumerate(dir))
        {
            try { sum += new FileInfo(f).Length; } catch { }
        }
        return sum;
    }

    private static IEnumerable<string> SafeEnumerate(string dir) => SafeFileEnumerator.Files(dir);
}
