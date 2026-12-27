using System.Diagnostics;
using System.Text;
using System.Text.Json;
using memctl.Core;
using memctl.Probe;

namespace memctl.Drill;

/// <summary>
/// AE 治理验证插件。
///
/// 这个东西为什么存在：
/// 项目做得再漂亮，如果没法回答「它到底有没有用」，就只是自我感觉。
/// 而 AE 本身又很重，不是每台机器、每个场合都方便装一遍、开一个 4K 工程压一遍。
///
/// 所以它提供两种测法：
///
///   1. --verify（默认，任何系统都能跑）
///      拿一组压力曲线，喂给 memctl 生产代码里真正的决策函数——
///      PhaseMachine、Budget、BubblePolicy、PerfPolicy。
///      看的是「该出手的时候有没有出手、不该打扰的时候有没有闭嘴」。
///      这是逻辑闭环验证，不冒充真机帧率测试。
///
///   2. --load（仅 Windows）
///      自己真的按曲线分配并提交内存，让 memctl watch 在旁边看着，
///      去看黑匣子里记下来的真实介入。因为进程名叫 AfterFX，
///      memctl 会把它当成 AE 来对待，整条链路都是真的。
///
/// 两种测法都只读场景 JSON，不改系统设置、不碰真实 AE 的偏好文件。
/// </summary>
internal static class Program
{
    private static volatile bool _stop;

    // ── 场景文件的数据结构 ─────────────────────────────────────────

    internal sealed class Scenario
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Note { get; set; } = "";
        public double TotalGB { get; set; } = 16;
        public double AvailPhysMB { get; set; } = 1000;
        public double CommitPct { get; set; } = 70;
        public AePart Ae { get; set; } = new AePart();
        public ProjectPart Project { get; set; } = new ProjectPart();
        public int MfrCurrent { get; set; } = 2;
        public int MfrSuggested { get; set; } = 2;
        public bool InterferenceWarn { get; set; }
        public List<BgPart> Background { get; set; } = new();
        public LoadPart Load { get; set; } = new LoadPart();
    }

    internal sealed class AePart
    {
        public double UptimeSeconds { get; set; } = 180;
        public int ProcessCount { get; set; } = 1;
        public double CpuPercent { get; set; } = 25;
        public double PrivateMB { get; set; } = 4000;
        public double WorkingSetMB { get; set; } = 3000;
        public bool Foreground { get; set; } = true;
        public double PrivateSlopeMBps { get; set; } = 10;
    }

    internal sealed class ProjectPart
    {
        public int Width { get; set; } = 1920;
        public int Height { get; set; } = 1080;
        public int Depth { get; set; } = 8;
        public double Fps { get; set; } = 30;
        public int Layers { get; set; } = 30;
    }

    internal sealed class BgPart
    {
        public string Name { get; set; } = "";
        public double WorkingSetMB { get; set; }
        public double CommittedMB { get; set; }
        public double IdleSeconds { get; set; }
        public bool IsForeground { get; set; }
        public bool IsProtected { get; set; }
        public bool IsEditor { get; set; }
    }

    internal sealed class LoadPart
    {
        public int TargetMB { get; set; } = 1200;
        public int StepMB { get; set; } = 200;
        public int StepSeconds { get; set; } = 2;
        public int HoldSeconds { get; set; } = 15;
        public int Children { get; set; }
        public int WriteMBPerStep { get; set; }
    }

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; _stop = true; };

        // 子进程分支要在解析普通参数之前拦下来：它只是个陪跑的渲染子进程，
        // 不该去读场景、也不该跑决策推演。
        foreach (string raw in args)
            if (raw.StartsWith("--child=", StringComparison.OrdinalIgnoreCase))
                return RunChild(int.Parse(raw["--child=".Length..]));

        var options = Parse(args);

        if (options.Help || args.Length == 0)
        {
            PrintHelp();
            return 0;
        }

        List<Scenario> scenarios = LoadScenarios(ScenarioDir());
        if (scenarios.Count == 0)
        {
            Console.WriteLine("没有找到场景文件。请在 plugins/scenarios/ 下放至少一个 .json。");
            return 1;
        }

        if (options.List)
        {
            Console.WriteLine();
            Console.WriteLine("可用场景（plugins/scenarios/*.json）");
            Console.WriteLine(new string('─', 70));
            foreach (Scenario s in scenarios)
                Console.WriteLine($"  {s.Id,-16} {s.Name}");
            Console.WriteLine();
            return 0;
        }

        List<Scenario> picked = Pick(scenarios, options.Scenario);
        if (picked.Count == 0)
        {
            Console.WriteLine("找不到场景：" + options.Scenario);
            Console.WriteLine("用 --list 看全部场景。");
            return 1;
        }

        if (options.Load)
            return RunLoad(picked[0]);

        return RunVerify(picked, options.Output);
    }

    private sealed class Options
    {
        public bool Help;
        public bool List;
        public bool Load;
        public string Scenario;
        public string Output;
    }

    private static Options Parse(string[] args)
    {
        Options o = new Options();
        foreach (string raw in args)
        {
            string a = raw.TrimStart('-');
            int eq = a.IndexOf('=');
            string key = eq < 0 ? a : a[..eq];
            string val = eq < 0 ? null : a[(eq + 1)..];

            switch (key.ToLowerInvariant())
            {
                case "h":
                case "help": o.Help = true; break;
                case "list": o.List = true; break;
                case "load": o.Load = true; break;
                case "verify": o.Load = false; break;
                case "scenario":
                case "s": o.Scenario = val; break;
                case "output":
                case "o": o.Output = val; break;
            }
        }
        return o;
    }

    /// <summary>Parse 里遇到 --child 会直接跑子进程分支；这里只是满足编译器的返回路径。</summary>
    private static int RunChild(int parentPid)
    {
        List<byte[]> blocks = new();
        try
        {
            byte[] block = new byte[64 * 1024 * 1024];
            for (int i = 0; i < block.Length; i += 4096) block[i] = 1;
            blocks.Add(block);
            Console.WriteLine($"[child {Environment.ProcessId}] 模拟渲染子进程已起，等待父进程 {parentPid} 退出…");

            while (!_stop)
            {
                try
                {
                    using Process p = Process.GetProcessById(parentPid);
                    if (p.HasExited) break;
                }
                catch { break; }
                Thread.Sleep(500);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("[child] " + ex.Message);
        }
        finally { blocks.Clear(); }
        Console.WriteLine($"[child {Environment.ProcessId}] 退出，内存已释放。");
        return 0;
    }

    private static void PrintHelp()
    {
        Console.WriteLine();
        Console.WriteLine("aedrill · memctl 验证插件（编译产物名为 AfterFX.exe）");
        Console.WriteLine();
        Console.WriteLine("  AfterFX.exe --verify                闭环推演：用真正的决策函数跑全部场景");
        Console.WriteLine("  AfterFX.exe --verify --scenario=4k-quarter   只跑一个场景");
        Console.WriteLine("  AfterFX.exe --verify --output=演练记录.md    顺便存成 Markdown");
        Console.WriteLine("  AfterFX.exe --list                  列出全部场景");
        Console.WriteLine("  AfterFX.exe --load --scenario=4k-quarter");
        Console.WriteLine("                                      Windows 真机：真的按曲线吃内存，");
        Console.WriteLine("                                      配合 memctl watch 看真实介入");
        Console.WriteLine();
        Console.WriteLine("  场景在 plugins/scenarios/*.json，可自己改数字或加新场景。");
        Console.WriteLine("  演练时请先退出真正的 After Effects，跑完关掉本窗口即可。");
        Console.WriteLine();
    }

    private static string ScenarioDir()
    {
        // 优先用输出目录旁边的 scenarios（csproj 会拷过去），
        // 找不到再回退到源码树里的 plugins/scenarios，方便直接 dotnet run。
        string beside = Path.Combine(AppContext.BaseDirectory, "scenarios");
        if (Directory.Exists(beside)) return beside;

        DirectoryInfo dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "plugins", "scenarios");
            if (Directory.Exists(candidate)) return candidate;
        }
        return beside;
    }

    private static List<Scenario> LoadScenarios(string dir)
    {
        List<Scenario> list = new();
        if (!Directory.Exists(dir)) return list;
        foreach (string file in Directory.GetFiles(dir, "*.json").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                string text = File.ReadAllText(file, Encoding.UTF8);
                Scenario s = JsonSerializer.Deserialize<Scenario>(text,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (s != null && !string.IsNullOrWhiteSpace(s.Id)) list.Add(s);
            }
            catch (Exception ex)
            {
                Console.WriteLine("  [跳过] " + Path.GetFileName(file) + "：" + ex.Message);
            }
        }
        return list;
    }

    private static List<Scenario> Pick(List<Scenario> all, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return all;
        return all.Where(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    // ── 模式一：闭环推演 ────────────────────────────────────────────

    /// <summary>
    /// 用生产代码里的决策函数逐场景跑一遍。
    ///
    /// 这里没有一份"假装 memctl 会怎么做"的复制逻辑：
    /// 阶段走 PhaseMachine，预算走 Budget，气泡走 BubblePolicy，
    /// 后台限额和 EcoQoS 走 PerfPolicy，前后对比走 PerfPolicy.Compare。
    /// 改了 Core 里的任何判断，这里的输出会跟着变——这才是能用来回归的验证。
    /// </summary>
    private static int RunVerify(List<Scenario> scenarios, string outputPath)
    {
        Config cfg = Config.Load();
        StringBuilder md = new StringBuilder();
        md.AppendLine("# memctl 决策闭环验证记录");
        md.AppendLine();
        md.AppendLine("由 `plugins/AeDrill` 生成。所有判断均调用 `Memctl.Core` 里的生产代码，不是另行编写的模拟规则。");
        md.AppendLine();
        md.AppendLine("> 边界：这是**决策逻辑**验证，回答「该出手时有没有出手、不该打扰时有没有闭嘴」；");
        md.AppendLine("> 不是 AE 真机帧率/崩溃率测试。真机资源变化请用 `--load` 或实际 AE 工程。");
        md.AppendLine();

        Console.WriteLine();
        Console.WriteLine("memctl 决策闭环验证（读的是 Core 里的真实判断）");
        Console.WriteLine(new string('═', 70));

        int totalBubble = 0, totalCap = 0, totalEco = 0;
        double totalFreedMB = 0;

        foreach (Scenario s in scenarios)
        {
            Console.WriteLine();
            Console.WriteLine($"场景  {s.Name}");
            Console.WriteLine($"      {s.Note}");
            Console.WriteLine(new string('─', 70));

            md.AppendLine($"## {s.Name}");
            md.AppendLine();
            md.AppendLine(s.Note);
            md.AppendLine();

            // 1) 阶段判定：把场景里的 AE 信号装进 AeSignals，交给 PhaseMachine
            AeSignals ae = new AeSignals
            {
                Name = "AfterFX",
                Exists = true,
                ProcessCount = s.Ae.ProcessCount,
                CpuPercent = s.Ae.CpuPercent,
                PrivateMB = s.Ae.PrivateMB,
                WorkingSetMB = s.Ae.WorkingSetMB,
                Foreground = s.Ae.Foreground,
                UptimeSeconds = s.Ae.UptimeSeconds,
                PrivateSlopeMBps = s.Ae.PrivateSlopeMBps
            };
            Phase phase = new PhaseMachine(new PhaseThresholds()).Classify(ae);
            Console.WriteLine($"  阶段判定    {PhaseNames.Text(phase)}");
            md.AppendLine($"- 阶段判定：**{PhaseNames.Text(phase)}**");

            // 2) 预算评估：单帧体积是精确计算，其余是带系数说明的量级估算
            BudgetRequest req = new BudgetRequest
            {
                Width = s.Project.Width, Height = s.Project.Height,
                Depth = s.Project.Depth, Fps = s.Project.Fps, Layers = s.Project.Layers
            };
            BudgetReport budget = Budget.Evaluate(cfg, s.TotalGB, req);
            Console.WriteLine($"  工程预算    {req.Width}×{req.Height} @{req.Depth}bpc  单帧 {budget.FrameMB:F1} MB");
            Console.WriteLine($"              结论 {budget.Verdict} · 可缓存 {budget.CacheFrames:F0} 帧 / {budget.CacheSeconds:F0} 秒");
            Console.WriteLine($"              建议 预览 1/{budget.PreviewDivisor} · 并发锁 {budget.MaxFrames} 路");
            md.AppendLine($"- 工程预算：单帧 {budget.FrameMB:F1} MB，{budget.Verdict}，可缓存约 {budget.CacheFrames:F0} 帧 / {budget.CacheSeconds:F0} 秒，建议预览 1/{budget.PreviewDivisor}、并发 {budget.MaxFrames} 路。");
            if (budget.Actions.Count > 0)
            {
                Console.WriteLine("              动作  " + budget.Actions[0]);
                md.AppendLine("- 预算首条建议：" + budget.Actions[0]);
            }

            // 3) 气泡决策：双条件（斜率 >= 30 且提交 >= 70），宁可漏报不误报
            BubbleTracker tracker = new BubbleTracker();
            // 传一个不落盘的虚拟偏好对象，只是为了让 Actions.MemoryPressure
            // 能构造出「并发路数 N → M」这个按钮（它要求 prefs != null）。
            // 演练绝不调用按钮的 Run，不会写任何偏好文件或系统设置。
            AEPrefs virtualPrefs = new AEPrefs { FilePath = "(演练虚拟偏好，不落盘)" };
            Actions.Suggestion bubble = BubblePolicy.Decide(
                cfg, virtualPrefs, s.Ae.PrivateSlopeMBps, s.CommitPct,
                s.MfrCurrent, s.MfrSuggested, s.InterferenceWarn,
                DateTime.UtcNow, tracker);

            if (bubble != null)
            {
                totalBubble++;
                Console.WriteLine($"  气泡触发    [是] {bubble.Title}");
                Console.WriteLine($"              斜率 {s.Ae.PrivateSlopeMBps:F0} MB/s · 提交 {s.CommitPct:F0}%");
                Console.WriteLine("              按钮  " + string.Join(" | ", bubble.Actions.Select(a => a.Label)));
                md.AppendLine($"- 气泡触发：**是** — {bubble.Title}（斜率 {s.Ae.PrivateSlopeMBps:F0} MB/s，提交 {s.CommitPct:F0}%）");
                md.AppendLine("- 气泡按钮：" + string.Join(" / ", bubble.Actions.Select(a => $"`{a.Label}`")));
            }
            else
            {
                Console.WriteLine($"  气泡触发    [否] 斜率 {s.Ae.PrivateSlopeMBps:F0} MB/s · 提交 {s.CommitPct:F0}%");
                md.AppendLine($"- 气泡触发：否（斜率 {s.Ae.PrivateSlopeMBps:F0} MB/s，提交 {s.CommitPct:F0}%，没达到双条件，不打扰）");
            }

            // 4) 后台进程决策
            //
            // 注意默认配置里 BackgroundWorkingSetCapMB = 0、UseEcoQos = false，
            // 也就是说这两项默认是关的。这里用 512 MB 作为"用户开了限额之后"的
            // 示例上限，并把默认状态一并写清楚，不把可选功能说成默认生效。
            double capMB = cfg.BackgroundWorkingSetCapMB > 0 ? cfg.BackgroundWorkingSetCapMB : 512;
            int limitHits = 0, ecoHits = 0;
            double freedMB = 0, bgBefore = 0, bgAfter = 0;
            StringBuilder lines = new StringBuilder();

            foreach (BgPart b in s.Background)
            {
                bgBefore += b.WorkingSetMB;
                bgAfter += b.WorkingSetMB;

                PerfPolicy.Decision lim = PerfPolicy.DecideForLimit(
                    b.IsEditor, b.IsProtected, b.IsForeground,
                    b.WorkingSetMB, b.IdleSeconds, b.CommittedMB,
                    s.AvailPhysMB, capMB, cfg.IdleSeconds, cfg.MinTrimMB);

                PerfPolicy.Decision eco = PerfPolicy.DecideForEcoQos(
                    b.IsEditor, b.IsProtected, b.IsForeground,
                    b.WorkingSetMB, b.IdleSeconds, cfg.IdleSeconds, cfg.MinTrimMB);

                if (lim.Apply)
                {
                    limitHits++;
                    double save = Math.Max(0, b.WorkingSetMB - lim.CapMB);
                    freedMB += save;
                    bgAfter -= save;
                    lines.AppendLine($"    [限额] {b.Name,-12} {b.WorkingSetMB:F0} → {lim.CapMB:F0} MB（预计让出 {save:F0} MB）  {lim.Reason}");
                }
                if (eco.Apply)
                {
                    ecoHits++;
                    lines.AppendLine($"    [效率] {b.Name,-12} {eco.Reason}");
                }
            }

            bool limitEnabled = cfg.BackgroundWorkingSetCapMB > 0;
            bool ecoEnabled = cfg.UseEcoQos;
            Console.WriteLine($"  后台治理    限额命中 {limitHits} 项（当前配置{(limitEnabled ? "已开" : "未开")}） · EcoQoS 命中 {ecoHits} 项（当前配置{(ecoEnabled ? "已开" : "未开")}）");
            Console.WriteLine($"              若启用：预计让出 {freedMB:F0} MB，测算上限 {capMB:F0} MB");
            if (lines.Length > 0) Console.Write(lines.ToString());
            else Console.WriteLine("              这一档后台进程一项都不动。");

            totalCap += limitHits;
            totalEco += ecoHits;
            totalFreedMB += freedMB;

            // 4.5) 分档联动与磁盘 I/O 优先级：水位决定档位，档位决定对后台动多少
            ThrottleTier tier = ThrottlePolicy.DecideTier(s.CommitPct, cfg.Throttle, ThrottleTier.Normal, 999);
            int ioHits = 0, cpuIdleHits = 0, planCapMB = 0;
            int idx = 100;
            foreach (BgPart b in s.Background)
            {
                ProcEntry pe = new ProcEntry
                {
                    Name = b.Name, Pid = idx++,
                    WorkingSet = (long)(b.WorkingSetMB * 1048576),
                    IdleSeconds = b.IdleSeconds,
                    IsForeground = b.IsForeground,
                    IsProtected = b.IsProtected,
                    IsEditor = b.IsEditor
                };
                ThrottlePlan plan = ThrottlePolicy.Plan(tier, cfg, pe, s.CommitPct, s.AvailPhysMB);
                if (plan.IoVeryLow) ioHits++;
                if (plan.CpuIdle) cpuIdleHits++;
                if (plan.CapMB > planCapMB) planCapMB = plan.CapMB;
            }
            Console.WriteLine($"  分档联动    {ThrottlePolicy.Describe(tier)}（提交 {s.CommitPct:F0}%）· 磁盘降权 {ioHits} 项 · CPU Idle {cpuIdleHits} 项 · 有效上限 {planCapMB} MB");
            md.AppendLine($"- 分档联动：**{ThrottlePolicy.Describe(tier)}**（提交 {s.CommitPct:F0}%），磁盘 I/O VeryLow 命中 {ioHits} 项、CPU Idle 命中 {cpuIdleHits} 项，联动上限 {planCapMB} MB。AE、受保护与前台进程一律豁免。");

            // 5) 前后对比。
            // Compare.Diff 的方向是「数值变小 = 改善」，所以喂给它的是后台工作集总量，
            // 不能喂「可用内存」（可用内存变大才是好事，方向正好相反）。
            PerfPolicy.Compare.Result cmp = PerfPolicy.Compare.Diff(bgBefore, bgAfter);
            Console.WriteLine($"  后台占用    {cmp.Before:F0} → {cmp.After:F0} MB   {cmp.Verdict}");
            Console.WriteLine($"  系统可用    {s.AvailPhysMB:F0} → {s.AvailPhysMB + freedMB:F0} MB（推演）");
            md.AppendLine($"- 后台治理：限额命中 {limitHits} 项、EcoQoS 命中 {ecoHits} 项（当前配置限额={(limitEnabled ? "开" : "关")}、EcoQoS={(ecoEnabled ? "开" : "关")}）；按 {capMB:F0} MB 上限推演，后台工作集 {cmp.Before:F0} → {cmp.After:F0} MB，**{cmp.Verdict}**，预计让出 {freedMB:F0} MB。");
            md.AppendLine($"- 系统可用内存（推演）：{s.AvailPhysMB:F0} → {s.AvailPhysMB + freedMB:F0} MB。");
            md.AppendLine();
        }

        Console.WriteLine();
        Console.WriteLine(new string('═', 70));
        Console.WriteLine($"汇总  {scenarios.Count} 个场景 · 气泡命中 {totalBubble} · 限额命中 {totalCap} · EcoQoS 命中 {totalEco} · 预计让出 {totalFreedMB:F0} MB");
        Console.WriteLine($"当前配置默认：限额上限 {cfg.BackgroundWorkingSetCapMB:F0} MB（关）、EcoQoS={(cfg.UseEcoQos ? "开" : "关")}；上面两项命中数按「已启用」测算。");
        Console.WriteLine();
        Console.WriteLine("怎么看这个结果：");
        Console.WriteLine("  - 4K 压力档应该命中气泡，并给出「并发路数降档 / 缓存上限」这类能直接点的动作；");
        Console.WriteLine("  - 1080p 对照组应该一项都不弹、一项都不限——不打扰也是有效性的一部分；");
        Console.WriteLine("  - 上面是决策逻辑的验证；要看操作系统里的真实内存变化，在 Windows 上跑 --load。");
        Console.WriteLine();

        md.AppendLine("## 汇总");
        md.AppendLine();
        md.AppendLine($"| 指标 | 结果 |");
        md.AppendLine($"|---|---|");
        md.AppendLine($"| 场景数 | {scenarios.Count} |");
        md.AppendLine($"| 气泡命中 | {totalBubble} |");
        md.AppendLine($"| 限额命中 | {totalCap} |");
        md.AppendLine($"| EcoQoS 命中 | {totalEco} |");
        md.AppendLine($"| 推演可让出工作集 | {totalFreedMB:F0} MB |");
        md.AppendLine();
        md.AppendLine("怎么看：4K 压力档应命中气泡并给出可执行动作；1080p 对照组应完全不打扰。");

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
                Directory.CreateDirectory(dir);
                File.WriteAllText(outputPath, md.ToString(), new UTF8Encoding(false));
                Console.WriteLine("已保存：" + outputPath);
            }
            catch (Exception ex)
            {
                Console.WriteLine("保存失败：" + ex.Message);
                return 1;
            }
        }
        return 0;
    }

    // ── 模式二：Windows 真机负载靶子 ────────────────────────────────

    /// <summary>
    /// 真正分配并提交内存，制造一条可控的 AE 式内存上升曲线。
    ///
    /// 安全边界写死在这里，不靠用户自觉：
    ///   - 只在 Windows 上允许（memctl 的治理动作本来就是 Win32）
    ///   - 单次最多吃到物理内存的 1/3，且不超过场景给定值
    ///   - 每步之间留间隔，Ctrl+C 随时退，退出时全部释放
    ///
    /// 分配后逐页写 1 个字节是必要的：Windows 的 VirtualAlloc/托管分配
    /// 可以先只「保留」不「提交」，不碰页的话工作集根本不会涨，测不出东西。
    /// </summary>
    private static int RunLoad(Scenario s)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("--load 需要 Windows（memctl 的限额 / EcoQoS 走的是 Win32）。");
            Console.WriteLine("当前系统请用 --verify 跑决策闭环验证。");
            return 1;
        }

        LoadPart p = s.Load;
        int physicalMB = (int)(s.TotalGB * 1024);
        int ceiling = Math.Max(128, Math.Min(p.TargetMB, physicalMB / 3));
        int step = Math.Max(16, Math.Min(p.StepMB, 1024));

        Console.WriteLine();
        Console.WriteLine("aedrill 真机负载靶子");
        Console.WriteLine(new string('═', 70));
        Console.WriteLine($"  场景      {s.Name}");
        Console.WriteLine($"  目标      {p.TargetMB} MB（安全上限 {ceiling} MB = 物理内存 1/3）");
        Console.WriteLine($"  节奏      每 {p.StepSeconds} 秒 +{step} MB，到顶保持 {p.HoldSeconds} 秒");
        Console.WriteLine($"  进程名    AfterFX（memctl 会把它认成 AE，走完整条链路）");
        Console.WriteLine();
        Console.WriteLine("  开始前请确认：真正的 After Effects 已完全退出。");
        Console.WriteLine("  另开一个窗口跑 memctl watch；结束后用 memctl blackbox --tail=30 看介入记录。");
        Console.WriteLine();

        List<byte[]> blocks = new();
        List<Process> children = new();
        int held = 0;

        try
        {
            for (int i = 0; i < p.Children; i++)
            {
                try
                {
                    string self = Environment.ProcessPath;
                    if (self != null)
                        children.Add(Process.Start(new ProcessStartInfo(self, $"--child={Environment.ProcessId}")
                        { UseShellExecute = false }) );
                }
                catch { }
            }

            while (held < ceiling && !_stop)
            {
                int want = Math.Min(step, ceiling - held);
                byte[] block = new byte[want * 1024 * 1024];
                // 每 4 KB 碰一下，确保这些页真的进入工作集与提交量
                for (int k = 0; k < block.Length; k += 4096) block[k] = 1;
                blocks.Add(block);
                held += want;

                if (p.WriteMBPerStep > 0)
                {
                    try
                    {
                        string tmp = Path.Combine(Path.GetTempPath(), "aedrill-cache.bin");
                        using FileStream fs = new FileStream(tmp, FileMode.Append, FileAccess.Write);
                        byte[] buf = new byte[p.WriteMBPerStep * 1024 * 1024];
                        fs.Write(buf, 0, buf.Length);
                    }
                    catch { }
                }

                Console.WriteLine($"  [{DateTime.Now:HH:mm:ss}] 已提交 {held,5} MB   （目标 {ceiling} MB）");
                for (int t = 0; t < p.StepSeconds * 10 && !_stop; t++) Thread.Sleep(100);
            }

            if (!_stop)
            {
                Console.WriteLine($"  [{DateTime.Now:HH:mm:ss}] 到顶，保持 {p.HoldSeconds} 秒…");
                for (int t = 0; t < p.HoldSeconds * 10 && !_stop; t++) Thread.Sleep(100);
            }
        }
        finally
        {
            // 释放顺序无所谓，但要确保 Ctrl+C 也走到这里
            blocks.Clear();
            foreach (Process c in children)
            {
                try { if (!c.HasExited) c.Kill(); } catch { }
                finally { c.Dispose(); }
            }
            Console.WriteLine($"  [{DateTime.Now:HH:mm:ss}] 内存与子进程已释放，演练结束。");
            Console.WriteLine("  现在可以看：memctl status   /   memctl blackbox --tail=30");
        }
        return 0;
    }
}
