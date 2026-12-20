using memctl.Core;
using memctl.Probe;

namespace memctl.Report;

public static partial class SelfTest
{
    static partial void RunGpuTests()
    {
        Console.WriteLine();
        Console.WriteLine("显存与页文件采样");

        Check("LUID → PDH 实例名",
            GpuProbe.LuidInstance(0xDC33) == "luid_0x00000000_0x0000DC33_phys_0",
            GpuProbe.LuidInstance(0xDC33));
        Check("高 32 位非零的 LUID 也按高位在前拼",
            GpuProbe.LuidInstance(0x000000010000DC33L) == "luid_0x00000001_0x0000DC33_phys_0",
            GpuProbe.LuidInstance(0x000000010000DC33L));
        Check("从进程实例名解析 PID",
            GpuProbe.ParsePid("pid_1076_luid_0x00000000_0x0000DC33_phys_0") == 1076);
        Check("适配器实例名不是进程实例",
            GpuProbe.ParsePid("luid_0x00000000_0x0000DC33_phys_0") == -1);

        GpuAdapter noCap = new GpuAdapter
        {
            DedicatedBytes = 8UL << 30,
            DedicatedUsed = 4UL << 30,
            CapacityKnown = false,
            UsageKnown = true
        };
        Check("容量未知时不算百分比也不可评估", noCap.DedicatedPct == 0 && !noCap.Evaluable);

        GpuAdapter igpu = new GpuAdapter
        {
            DedicatedBytes = 128UL << 20,
            DedicatedUsed = 64UL << 20,
            CapacityKnown = true,
            UsageKnown = true
        };
        Check("128 MB 核显不参与压力判定", !igpu.Evaluable && igpu.DedicatedPct > 0);

        GpuAdapter dgpu = new GpuAdapter
        {
            DedicatedBytes = 8UL << 30,
            DedicatedUsed = 4UL << 30,
            CapacityKnown = true,
            UsageKnown = true
        };
        Check("独立显卡百分比按专用显存计算",
            dgpu.Evaluable && Math.Abs(dgpu.DedicatedPct - 50) < 0.01,
            dgpu.DedicatedPct.ToString("F1"));

        GpuAdapter a = new GpuAdapter
        {
            Name = "A", LuidPrefix = "luid_a",
            CapacityKnown = true, UsageKnown = true,
            DedicatedBytes = 8UL << 30, DedicatedUsed = 1UL << 30
        };
        GpuAdapter b = new GpuAdapter
        {
            Name = "B", LuidPrefix = "luid_b",
            CapacityKnown = true, UsageKnown = true,
            DedicatedBytes = 16UL << 30, DedicatedUsed = 2UL << 30
        };
        List<GpuAdapter> both = new List<GpuAdapter> { a, b };
        Check("PickPrimary：AE 有占用的那块优先",
            GpuProbe.PickPrimary(both, new Dictionary<string, double> { ["luid_a"] = 512 }) == a);
        Check("PickPrimary：否则取专用显存已用最多的那块",
            GpuProbe.PickPrimary(both, new Dictionary<string, double>()) == b);

        GpuAdapter big = new GpuAdapter { Name = "D", CapacityKnown = true, DedicatedBytes = 8UL << 30 };
        Check("PickPrimary：没有用量时取第一块 ≥ 1 GB 的",
            GpuProbe.PickPrimary(new List<GpuAdapter> { igpu, big }, null) == big);
        Check("PickPrimary：只有核显返回 null",
            GpuProbe.PickPrimary(new List<GpuAdapter> { igpu }, null) == null);

        // 软检查：不依赖本机有没有独立显卡、有没有 GPU 计数器，只要求不抛异常且 Source 自洽
        GpuSample soft = GpuProbe.Shared.Sample(new List<ProcEntry>());
        Check("显存探针软检查：不抛异常且 Source 自洽",
            soft != null && (!soft.Available ? soft.Source.StartsWith("不可用") : !soft.Source.StartsWith("不可用")),
            soft?.Source ?? "null");
        Check("显存探针软检查：重复采样不抛异常", GpuProbe.Shared.Sample(null) != null);
    }
}
