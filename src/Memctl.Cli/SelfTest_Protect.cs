using memctl.Core;
using memctl.Probe;

namespace memctl.Report;

public static partial class SelfTest
{
    static partial void RunProtectTests()
    {
        Console.WriteLine();
        Console.WriteLine("保护 / 建议模式");

        Check("Classify 边界：81.9 正常 / 82 警告 / 90 危险",
            Protect.Classify(81.9, 82, 90) == PressureLevel.Normal &&
            Protect.Classify(82, 82, 90) == PressureLevel.Watch &&
            Protect.Classify(90, 82, 90) == PressureLevel.Critical);

        Config cfg = new Config();
        Sample noGpu = new Sample
        {
            System = new Snapshot { TotalPhys = 16UL << 30, AvailPhys = 8UL << 30, CommitUsed = 50, CommitLimit = 100 },
            Ae = AeSignals.Absent,
            Gpu = new GpuSample { Available = false, Source = "不可用：test" },
            Procs = new List<ProcEntry>()
        };
        List<PressureReading> r1 = Protect.Read(cfg, noGpu, null);
        PressureReading vram1 = r1.Find(x => x.Resource == PressureResource.Vram);
        Check("显存不可用时该轴 Known = false",
            vram1 != null && !vram1.Known && vram1.Level == PressureLevel.Normal, vram1?.Actual);

        GpuAdapter igpu = new GpuAdapter
        {
            Name = "Intel UHD", CapacityKnown = true, UsageKnown = true,
            DedicatedBytes = 128UL << 20, DedicatedUsed = 64UL << 20
        };
        Sample igpuSample = new Sample
        {
            System = noGpu.System,
            Ae = AeSignals.Absent,
            Gpu = new GpuSample { Available = true, Primary = igpu, Adapters = new List<GpuAdapter> { igpu } },
            Procs = new List<ProcEntry>()
        };
        PressureReading vram2 = Protect.Read(cfg, igpuSample, null).Find(x => x.Resource == PressureResource.Vram);
        Check("128 MB 核显不参与阈值判定（Known = false）", vram2 != null && !vram2.Known, vram2?.Actual);

        // 提交 91% 且 AE 在跑 → 危险建议带真实数字与可执行动作
        Sample hot = new Sample
        {
            System = new Snapshot { TotalPhys = 16UL << 30, AvailPhys = 8UL << 30, CommitUsed = 91, CommitLimit = 100 },
            Ae = new AeSignals { Exists = true, Name = "AfterFX", PrivateMB = 10000, WorkingSetMB = 5000 },
            AfterFX = new AeSignals { Exists = true, Name = "AfterFX", PrivateMB = 10000, WorkingSetMB = 5000 },
            Gpu = new GpuSample { Available = false, Source = "不可用：test" },
            Procs = new List<ProcEntry>
            {
                new ProcEntry { Pid = 1, Name = "AfterFX", PrivateBytes = 10000L << 20, IsEditor = true },
                new ProcEntry { Pid = 2, Name = "chrome", PrivateBytes = (long)(3.2 * 1073741824) }
            }
        };
        List<PressureReading> readings = Protect.Read(cfg, hot, null);
        List<ProtectAdvice> advices = Protect.Evaluate(cfg, hot, null, readings);
        ProtectAdvice commitAdvice = advices.Find(a => a.Resource == PressureResource.Commit);
        Check("提交 91% + AE 在跑 → 头条含 91% 与 AE 私有，步骤含 memctl ae --mfr=",
            commitAdvice != null && commitAdvice.Level == PressureLevel.Critical &&
            commitAdvice.Headline.Contains("91%") && commitAdvice.Headline.Contains("AE 私有") &&
            commitAdvice.Steps.Exists(s => s.Contains("memctl ae --mfr=")),
            commitAdvice?.Headline);

        Sample otherEditorHot = new Sample
        {
            System = hot.System,
            Ae = new AeSignals { Exists = true, Name = "JianyingPro", PrivateMB = 20000 },
            AfterFX = AeSignals.Absent,
            Gpu = noGpu.Gpu,
            Procs = new List<ProcEntry>()
        };
        ProtectAdvice otherAdvice = Protect.Evaluate(cfg, otherEditorHot, null, readings)
            .Find(a => a.Resource == PressureResource.Commit);
        Check("其它编辑器占用较大时保护建议不冒充 AE 私有内存",
            otherAdvice != null && otherAdvice.Headline.Contains("AE 未运行") &&
            !otherAdvice.Headline.Contains("AE 私有"), otherAdvice?.Headline);

        // AE 没在跑：提交警告不出建议，提交危险仍然出
        Sample idleWatch = new Sample
        {
            System = new Snapshot { TotalPhys = 16UL << 30, AvailPhys = 8UL << 30, CommitUsed = 85, CommitLimit = 100 },
            Ae = AeSignals.Absent,
            Gpu = noGpu.Gpu,
            Procs = new List<ProcEntry>()
        };
        List<PressureReading> rw = Protect.Read(cfg, idleWatch, null);
        Check("AE 未运行：提交警告不产出建议",
            !Protect.Evaluate(cfg, idleWatch, null, rw).Exists(a => a.Resource == PressureResource.Commit));

        Sample idleCrit = new Sample
        {
            System = hot.System,
            Ae = AeSignals.Absent,
            Gpu = noGpu.Gpu,
            Procs = new List<ProcEntry>()
        };
        List<PressureReading> rc = Protect.Read(cfg, idleCrit, null);
        Check("AE 未运行：提交危险仍然产出整机风险建议",
            Protect.Evaluate(cfg, idleCrit, null, rc).Exists(a => a.Resource == PressureResource.Commit && a.Level == PressureLevel.Critical));

        // ProtectTracker：边沿触发 + 冷却 + 回差
        Config tc = new Config();
        ProtectTracker tracker = new ProtectTracker(tc);
        DateTime t0 = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

        ProtectAdvice WatchAdvice() => new ProtectAdvice
        {
            Resource = PressureResource.Commit,
            Level = PressureLevel.Watch,
            Headline = "提交内存 85%",
            Steps = new List<string> { "a", "b" }
        };
        List<PressureReading> Reading(double pct) => new List<PressureReading>
        {
            new PressureReading { Resource = PressureResource.Commit, Pct = pct, Known = true, Level = Protect.Classify(pct, 82, 90) }
        };

        int first = tracker.Feed(new List<ProtectAdvice> { WatchAdvice() }, Reading(85), t0).Count;
        int same = tracker.Feed(new List<ProtectAdvice> { WatchAdvice() }, Reading(85), t0.AddMinutes(1)).Count;
        int repeat = tracker.Feed(new List<ProtectAdvice> { WatchAdvice() }, Reading(85), t0.AddMinutes(10)).Count;
        Check("边沿触发：首次越线产出，同样本不产出，过 RepeatMinutes 再产出",
            first == 1 && same == 0 && repeat == 1, $"{first}/{same}/{repeat}");

        // 回落到警告线以下 3 个百分点（79）：不产出、也不复位
        int band = tracker.Feed(new List<ProtectAdvice>(), Reading(79), t0.AddMinutes(11)).Count;
        int reWatchInBand = tracker.Feed(new List<ProtectAdvice> { WatchAdvice() }, Reading(83), t0.AddMinutes(12)).Count;
        Check("回差带内（警告线 − 3）不复位：再次越线仍不重复提示", band == 0 && reWatchInBand == 0, $"{band}/{reWatchInBand}");

        // 回落到警告线 − 5 以下（76）：复位
        int below = tracker.Feed(new List<ProtectAdvice>(), Reading(76), t0.AddMinutes(13)).Count;
        int again = tracker.Feed(new List<ProtectAdvice> { WatchAdvice() }, Reading(83), t0.AddMinutes(14)).Count;
        Check("回落到警告线 − Hysteresis 以下复位：再次越线重新产出", below == 0 && again == 1, $"{below}/{again}");
    }
}
