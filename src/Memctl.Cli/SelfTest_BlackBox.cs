using memctl.Core;
using memctl.Probe;

namespace memctl.Report;

public static partial class SelfTest
{
    static partial void RunBlackBoxTests()
    {
        Console.WriteLine();
        Console.WriteLine("黑匣子与异常退出取证");

        // 1) FormatSample → TryParseSample 往返
        GpuAdapter adapter = new GpuAdapter
        {
            Name = "Test GPU",
            CapacityKnown = true,
            UsageKnown = true,
            DedicatedBytes = 8192UL << 20,
            DedicatedUsed = 3329UL << 20
        };
        Outcome o = new Outcome
        {
            Phase = Phase.Steady,
            AeHung = true,
            Sample = new Sample
            {
                System = new Snapshot
                {
                    TotalPhys = 16UL << 30,
                    AvailPhys = 3210UL << 20,
                    CommitUsed = 19660UL << 20,
                    CommitLimit = 49152UL << 20
                },
                Ae = new AeSignals
                {
                    Exists = true,
                    Name = "AfterFX",
                    CpuPercent = 12.5,
                    PrivateMB = 8123,
                    WorkingSetMB = 2048
                },
                Procs = new List<ProcEntry> { new ProcEntry { Pid = 1234, Name = "AfterFX" } },
                Gpu = new GpuSample
                {
                    Available = true,
                    Source = "DXGI + 性能计数器",
                    Primary = adapter,
                    Adapters = new List<GpuAdapter> { adapter },
                    AeKnown = true,
                    AeDedicatedMB = 512,
                    PageFileUsagePct = 17.2
                }
            }
        };
        o.Readings.Add(new PressureReading { Resource = PressureResource.Commit, Level = PressureLevel.Watch, Known = true });

        DateTime utc = new DateTime(2026, 12, 20, 11, 24, 35, DateTimeKind.Utc);
        string line = BlackBox.FormatSample(o, utc);
        bool parsed = BlackBox.TryParseSample(line, out Dictionary<string, string> f);
        Check("黑匣子 S 行往返解析",
            parsed && f["phase"] == "Steady" && f["pid"] == "1234" && f["priv"] == "8123" &&
            f["vram"] == "3329/8192" && f["gpuAe"] == "512" && f["pf"] == "17.2" &&
            f["commit"] == "19660/49152" && f["hung"] == "1" && f["lvl"] == "Watch" && f["ts"] == "2026-12-20T11:24:35Z",
            line);

        Outcome noGpu = new Outcome
        {
            Sample = new Sample
            {
                System = new Snapshot(),
                Ae = AeSignals.Absent,
                Gpu = new GpuSample { Available = false, Source = "不可用：test" }
            }
        };
        string noGpuLine = BlackBox.FormatSample(noGpu, utc);
        bool parsed2 = BlackBox.TryParseSample(noGpuLine, out Dictionary<string, string> f2);
        Check("显存未知时 vram 写 - 且解析后仍为 -",
            parsed2 && f2.ContainsKey("vram") && f2["vram"] == "-" && f2["gpuAe"] == "-" && f2["pf"] == "-",
            noGpuLine);

        string root = NewSelftestRoot();
        try
        {
            Config cfg = new Config { Root = root };
            Directory.CreateDirectory(cfg.ToolDir);

            // 2) 跨两段取最后 N 行
            File.WriteAllLines(cfg.BlackBoxPrevPath, new[] { "p1", "p2", "p3" });
            File.WriteAllLines(cfg.BlackBoxPath, new[] { "c1", "c2", "c3", "c4", "c5" });
            List<string> tail = BlackBox.Tail(cfg, 7);
            Check("Tail 跨两段取最后 7 行且顺序正确",
                tail.Count == 7 && tail[0] == "p2" && tail[1] == "p3" && tail[2] == "c1" && tail[6] == "c5",
                string.Join(",", tail));

            // 3) 超过 MaxSegmentMB 触发轮转
            File.Delete(cfg.BlackBoxPath);
            File.Delete(cfg.BlackBoxPrevPath);
            cfg.BlackBox.MaxSegmentMB = 0.001;   // ≈ 1 KB
            for (int i = 0; i < 20; i++)
                BlackBox.Event(cfg, "test", "n=" + i + " " + new string('x', 80));
            Check("黑匣子超限后轮转：prev 出现且当前段变短",
                File.Exists(cfg.BlackBoxPrevPath) && File.Exists(cfg.BlackBoxPath) &&
                new FileInfo(cfg.BlackBoxPath).Length < 1200,
                File.Exists(cfg.BlackBoxPrevPath) ? new FileInfo(cfg.BlackBoxPath).Length + " 字节" : "没有 prev");

            // 4) Enabled = false 不产生文件
            string root2 = NewSelftestRoot();
            try
            {
                Config off = new Config { Root = root2 };
                off.BlackBox.Enabled = false;
                BlackBox.SessionStart(off, "test");
                BlackBox.Event(off, "test", "x");
                BlackBox.Record(off, o);
                Check("黑匣子关闭时不产生任何文件", !File.Exists(off.BlackBoxPath) && !File.Exists(off.BlackBoxPrevPath));
            }
            finally { TryDelete(root2); }

            // 5) AeHealthWatcher：异常退出 / 不重复 / 正常退出
            string root3 = NewSelftestRoot();
            try
            {
                Config hcfg = new Config { Root = root3 };
                string prefsRoot = Path.Combine(root3, "prefs");
                Directory.CreateDirectory(prefsRoot);
                hcfg.PrefsDir = prefsRoot;

                Guard.RecordRunning(hcfg, 4242, "Rendering", 8123, 2048);

                AeHealthWatcher w = new AeHealthWatcher(hcfg, packIncident: false);
                Outcome running = new Outcome
                {
                    Phase = Phase.Rendering,
                    Sample = new Sample { Ae = new AeSignals { Exists = true, Name = "AfterFX", PrivateMB = 8123, WorkingSetMB = 2048 } }
                };
                Outcome absent = new Outcome
                {
                    Phase = Phase.Idle,
                    Sample = new Sample { Ae = AeSignals.Absent }
                };

                List<HealthEvent> e1 = w.Feed(running);
                List<HealthEvent> e2 = w.Feed(absent);
                List<HealthEvent> e3 = w.Feed(absent);
                Check("AE 从有到无且偏好未回写 → 产出一条异常退出事件",
                    e1.Exists(x => x.Kind == HealthEventKind.AeStarted) &&
                    e2.Count(x => x.Kind == HealthEventKind.AbnormalExit) == 1 &&
                    e2[0].State != null && e2[0].Text.Contains("取证包："),
                    e2.Count > 0 ? e2[0].Text : "无事件");
                Check("连续喂无 AE 不会重复产出事件", e3.Count == 0);

                // 正常退出：偏好文件在最后观察之后被回写
                File.WriteAllText(hcfg.GuardStatePath, Guard.SerializeState(new GuardState
                {
                    Pid = 4242,
                    Phase = "Steady",
                    PrivateMB = 1000,
                    WorkingSetMB = 500,
                    LastSeenUtc = DateTime.UtcNow.AddMinutes(-10),
                    Graceful = false
                }));
                string vdir = Path.Combine(prefsRoot, "26.0");
                Directory.CreateDirectory(vdir);
                string prefFile = Path.Combine(vdir, "After Effects 26.0 Prefs.txt");
                File.WriteAllText(prefFile, "[\"Auto Save\"]\r\n");
                File.SetLastWriteTimeUtc(prefFile, DateTime.UtcNow);

                AeHealthWatcher w2 = new AeHealthWatcher(hcfg, packIncident: false);
                w2.Feed(running);
                List<HealthEvent> clean = w2.Feed(absent);
                Check("偏好文件在其后被回写 → 判为正常退出",
                    clean.Exists(x => x.Kind == HealthEventKind.CleanExit) &&
                    !clean.Exists(x => x.Kind == HealthEventKind.AbnormalExit),
                    clean.Count > 0 ? clean[0].Kind.ToString() : "无事件");
            }
            finally { TryDelete(root3); }
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static string NewSelftestRoot()
    {
        string baseDir = Environment.GetEnvironmentVariable("MEMCTL_ROOT");
        if (string.IsNullOrWhiteSpace(baseDir)) baseDir = Path.GetTempPath();
        string dir = Path.Combine(baseDir, "selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
