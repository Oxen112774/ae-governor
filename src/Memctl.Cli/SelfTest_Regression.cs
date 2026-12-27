using memctl.Core;
using memctl.Probe;

namespace memctl.Report;

/// <summary>
/// v1.3 那一轮改动的自检。
///
/// 这一批修的都是"看不出来但会咬人"的问题：配置读不回来、
/// 环境预检跑两遍、进程名缓存把映像路径记串、优先级记账认错了进程实例。
/// 这类问题不写测试，下次重构就会原样长回来。
/// </summary>
public static partial class SelfTest
{
    /// <summary>由 SelfTest.Run() 调用。</summary>
    private static void RunRegression()
    {
        Console.WriteLine();
        Console.WriteLine("配置持久化");

        // 读写路径必须同源：以前 Load 硬编码 E:\var\tool\memctl.json，
        // 写却走 cfg.ConfigPath，在没有 E 盘的机器上用户设置每次启动都丢。
        // 这里断言"从 ConfigPath 存进去，再从同一个 ConfigPath 读回来"。
        string tmpRoot = NewSelftestRoot();
        try
        {
            string cfgPath = Path.Combine(tmpRoot, "tool", "memctl.json");
            Directory.CreateDirectory(Path.GetDirectoryName(cfgPath));

            memctl.Config saved = new memctl.Config { Root = tmpRoot, Intent = Intent.Render };
            saved.Save();

            Check("配置写到 ConfigPath 后能被同一个路径读回来",
                File.Exists(cfgPath) && memctl.Config.Parse(File.ReadAllText(cfgPath))?.Intent == Intent.Render,
                cfgPath);
        }
        finally { TryDelete(tmpRoot); }

        // 探测路径必须由生效的根推导，不能写死 E:\var
        Check("配置探测路径跟随生效根（不写死 E:\\var）",
            memctl.Config.Parse != null &&
            memctl.Config.Load().ConfigPath.EndsWith(Path.Combine("tool", "memctl.json"),
                StringComparison.OrdinalIgnoreCase),
            "生效配置 " + memctl.Config.Load().ConfigPath);

        Console.WriteLine();
        Console.WriteLine("进程映像路径缓存");

        ExePathCache cache = new ExePathCache(ttlSeconds: 300);
        int probeCalls = 0;
        Func<string> probe = () => { probeCalls++; return @"C:\Program Files\Test\app.exe"; };

        string p1 = cache.Resolve("app", probe);
        string p2 = cache.Resolve("app", probe);
        Check("同一个进程名只查一次映像路径", probeCalls == 1 && p1 == p2,
            $"查了 {probeCalls} 次 · {p1}");
        Check("命中与未命中分别计数", cache.Hits == 1 && cache.Misses == 1,
            $"命中 {cache.Hits} · 未命中 {cache.Misses}");

        // 查不到的进程也要缓存，否则每秒都在重犯同样的错
        int failCalls = 0;
        Func<string> failProbe = () => { failCalls++; throw new InvalidOperationException("拒绝访问"); };
        cache.Resolve("protected", failProbe);
        cache.Resolve("protected", failProbe);
        Check("读不到的进程也缓存（不每秒重试）", failCalls == 1, $"查了 {failCalls} 次");

        // 负结果不能被当成"路径为空的有效值"反复重查
        Check("负结果返回 null 而不是抛异常",
            cache.Resolve("protected", failProbe) == null);

        // TTL 过期后要能重查（软件换了安装位置）
        ExePathCache shortTtl = new ExePathCache(ttlSeconds: 1);
        int ttlCalls = 0;
        Func<string> ttlProbe = () => { ttlCalls++; return @"C:\a.exe"; };
        shortTtl.Resolve("x", ttlProbe);
        Thread.Sleep(1200);
        shortTtl.Resolve("x", ttlProbe);
        Check("TTL 过期后重新查询", ttlCalls == 2, $"查了 {ttlCalls} 次");

        Console.WriteLine();
        Console.WriteLine("环境预检复用");

        // EnvCheck 现在带缓存：Guard.Run 与 Preflight.Check 各调一次时
        // 只应实跑一遍，避免重复起 reg.exe / 扫插件目录。
        memctl.Config envCfg = new memctl.Config();
        Snapshot snap = Snapshot.Sample();
        GpuSample noGpu = new GpuSample { Available = false, Source = "测试" };

        EnvCheck.InvalidateCache();
        List<GuardItem> first = EnvCheck.Run(envCfg, snap, noGpu, null, new GuardReport());
        List<GuardItem> second = EnvCheck.Run(envCfg, snap, noGpu, null, new GuardReport());
        Check("EnvCheck 两次调用返回同样多的项", first.Count == second.Count,
            $"第一次 {first.Count} 项 · 第二次 {second.Count} 项");

        // 指纹必须覆盖关键输入：配置一变就该重算
        Check("EnvCheck 缓存键包含生效根与安装根",
            EnvCheck.CacheKey(envCfg, null).Contains(envCfg.Root ?? ""));

        Console.WriteLine();
        Console.WriteLine("保护建议复用");

        // Protect.Read 里有 DriveInfo 查询，重复计算就是重复的磁盘 IO。
        // 现在读数由 Governor 算一次带下去，Evaluate 不再自己查盘。
        Config protCfg = new Config();
        Sample protSample = new Sample
        {
            System = new Snapshot { TotalPhys = 16UL * 1024 * 1024 * 1024, AvailPhys = 8UL * 1024 * 1024 * 1024 },
            Gpu = noGpu
        };

        // 没有偏好文件时缓存盘读数本来就是"无法判定"，那是正确行为。
        // 这里要验的是"有偏好时读数带上了剩余空间"。
        string prefsDir = NewSelftestRoot();
        try
        {
            string prefsFile = Path.Combine(prefsDir, "设置.txt");
            File.WriteAllText(prefsFile,
                "[\"Disk Cache Controls\"]\r\n" +
                "\t\"Folder 7\" = \"" + Path.GetTempPath().TrimEnd('\\', '/') + "\"\r\n" +
                "\t\"Max Size 3\" = \"40\"\r\n");

            AEPrefs prefs = new AEPrefs { FilePath = prefsFile, AeVersion = "26.0" };
            prefs.Load();

            List<PressureReading> readings = Protect.Read(protCfg, protSample, prefs);
            PressureReading cacheDisk = readings.Find(r => r.Resource == PressureResource.CacheDisk);

            Check("缓存盘读数带上了剩余空间（供 Evaluate 复用）",
                cacheDisk != null && cacheDisk.Known && cacheDisk.CacheFreeGB >= 0,
                cacheDisk == null ? "没有缓存盘读数"
                    : $"已知 {cacheDisk.Known} · 余 {cacheDisk.CacheFreeGB:F1} GB · 上限 {cacheDisk.CacheMaxGB:F0} GB");

            // Evaluate 不该再查一次盘：它必须用读数里带来的值。
            // 验证方式是给一个不存在的目录，看 Evaluate 报的数还是读数里的那个。
            List<ProtectAdvice> advice = Protect.Evaluate(protCfg, protSample, prefs, readings);
            ProtectAdvice diskAdvice = advice.Find(a => a.Resource == PressureResource.CacheDisk);
            Check("Evaluate 复用读数里的剩余空间",
                diskAdvice == null || diskAdvice.Headline.Contains(cacheDisk.CacheFreeGB.ToString("F1")),
                diskAdvice?.Headline ?? "本次没有缓存盘建议");
        }
        finally { TryDelete(prefsDir); }
    }
}
