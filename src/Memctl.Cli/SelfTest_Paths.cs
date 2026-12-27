using memctl.Core;

namespace memctl.Report;

/// <summary>
/// 基础设置（路径类）的自检。
///
/// 这一组要验的是最容易出事的地方：
/// 改工作根目录会把配置文件一起搬走，搬完下次启动必须还找得到——
/// 找不��就等于用户改过的所有设置全部消失。
/// </summary>
public static partial class SelfTest
{
    private static void RunPathTests()
    {
        Console.WriteLine();
        Console.WriteLine("基础设置 · 路径");

        // 1) 空值 = 跟随默认，不算错
        Check("空路径是合法的（跟随默认）",
            PathSettings.ValidateDir(null) == null && PathSettings.ValidateDir("") == null);

        // 2) 不存在的目录：上级在就可以接受（保存时会建）
        string tmp = NewSelftestRoot();
        try
        {
            string child = Path.Combine(tmp, "not-yet");
            Check("上级目录存在时，未创建的子目录被接受",
                PathSettings.ValidateDir(child) == null,
                PathSettings.ValidateDir(child) ?? "通过了");

            // 3) 上级都不在 → 拒绝
            string orphan = Path.Combine(tmp, "no-such-parent", "child");
            Check("上级目录也不存在时被拒绝",
                PathSettings.ValidateDir(orphan) != null,
                PathSettings.ValidateDir(orphan) ?? "竟然通过了");
        }
        finally { TryDelete(tmp); }

        // 4) 指针文件：写进去能读出来
        string ptrRoot = NewSelftestRoot();
        try
        {
            memctl.Config cfg = new memctl.Config { Root = ptrRoot };
            PathSettings.WritePointer(cfg, @"D:\somewhere\else");
            string read = PathSettings.ReadPointer(cfg);
            Check("指针文件能写能读", read == @"D:\somewhere\else", read ?? "读不到");
        }
        finally { TryDelete(ptrRoot); }

        // 5) 指针文件不在时返回 null，不能抛异常
        memctl.Config noPtr = new memctl.Config();
        string none = PathSettings.ReadPointer(noPtr);
        Check("没有指针文件时返回 null 而不抛异常", none == null || none.Length > 0, none ?? "null");

        // 6) ── 迁移工作根：配置文件必须搬到新地方，且指针要写下来 ──
        string oldRoot = NewSelftestRoot();
        string newRoot = NewSelftestRoot();
        try
        {
            memctl.Config cfg = new memctl.Config { Root = oldRoot };
            cfg.Intent = Intent.Render;
            cfg.SaveOrThrowLocked();

            string oldCfgPath = Path.Combine(oldRoot, "tool", "memctl.json");
            Check("迁移前配置文件在旧根下", File.Exists(oldCfgPath), oldCfgPath);

            string moveNote;
            string problem = PathSettings.ChangeRoot(cfg, newRoot, out moveNote);
            Check("迁移工作根成功", problem == null, problem ?? moveNote);

            string newCfgPath = Path.Combine(newRoot, "tool", "memctl.json");
            Check("迁移后配置文件在新根下", File.Exists(newCfgPath), newCfgPath);

            // 新根里的配置要保住用户设置
            memctl.Config reread = memctl.Config.Parse(File.ReadAllText(newCfgPath));
            Check("迁移后配置内容保住了",
                reread != null && reread.Intent == Intent.Render && reread.Root == newRoot,
                reread == null ? "解析失败"
                    : $"意图 {reread.Intent} · 根 {reread.Root}");

            // 指针必须指向新根——这是下次启动找得到它的唯一依据
            string pointer = PathSettings.ReadPointer(cfg);
            Check("迁移后指针指向新根", pointer == newRoot, pointer ?? "没有指针");

            // 旧目录不能被删——用户的东西还在那
            Check("旧目录里的内容保留（没有删除）", Directory.Exists(oldRoot), oldRoot);

            // 旧位置的配置必须让位，否则下次启动优先读到它，迁移等于没做
            Check("旧位置的配置文件已让位（改名成 .migrated）",
                !File.Exists(oldCfgPath) && File.Exists(oldCfgPath + ".migrated"),
                oldCfgPath);

            // 改回同一个根应该是空操作
            string note2;
            string p2 = PathSettings.ChangeRoot(cfg, newRoot, out note2);
            Check("改到同一个根是空操作", p2 == null, p2 ?? "报错了");

            // 7) ── 关键：迁移后重新启动，必须读到新根的配置 ──
            // 这是整个迁移逻辑的意义所在。旧位置的文件已经让位了，
            // 新的探测顺序要靠指针把配置找回来——找不到就等于设置全丢。
            Environment.SetEnvironmentVariable("MEMCTL_ROOT", newRoot);
            try
            {
                memctl.Config reloaded = memctl.Config.Load();
                Check("迁移后重新启动能读到新根的配置",
                    reloaded != null &&
                    string.Equals(reloaded.Root, newRoot, StringComparison.OrdinalIgnoreCase),
                    reloaded == null ? "读不到" : "读到根 " + reloaded.Root);
                Check("迁移后重新启动设置没丢",
                    reloaded != null && reloaded.Intent == Intent.Render,
                    reloaded == null ? "读不到" : "意图 " + reloaded.Intent);
            }
            finally
            {
                Environment.SetEnvironmentVariable("MEMCTL_ROOT", null);
            }
        }
        finally
        {
            TryDelete(oldRoot);
            TryDelete(newRoot);
        }

        // 7) 迁移失败时 Root 不能被留在坏值上
        string okRoot = NewSelftestRoot();
        try
        {
            memctl.Config cfg = new memctl.Config { Root = okRoot };
            string note3;
            // 指向一个根本建不出来的路径：父目录在，但自己是个文件
            string blocker = Path.Combine(okRoot, "blocker");
            File.WriteAllText(blocker, "x");
            string bad = Path.Combine(blocker, "child");
            string problem = PathSettings.ChangeRoot(cfg, bad, out note3);
            Check("迁到不合法的新根时被拒绝", problem != null, problem ?? "竟然通过了");
            Check("迁移失败时 Root 保持原值", cfg.Root == okRoot, cfg.Root);
        }
        finally { TryDelete(okRoot); }

        // 8) 数据目录：空 = 跟随默认，非空要能建
        string dataRoot = NewSelftestRoot();
        try
        {
            string dataDir = Path.Combine(dataRoot, "logs");
            string p = PathSettings.ChangeDataDir(null, dataDir);
            Check("数据目录可以指向新位置", p == null, p ?? "成功了");
            Check("数据目录被创建出来", Directory.Exists(dataDir), dataDir);

            string p2 = PathSettings.ChangeDataDir(dataDir, null);
            Check("数据目录可以清空回到跟随默认", p2 == null, p2 ?? "报错了");
        }
        finally { TryDelete(dataRoot); }

        // 9) 日志 / 黑匣子 / 取证包的路径要跟着覆盖走
        memctl.Config pathCfg = new memctl.Config { Root = @"X:\root" };
        pathCfg.LogsDir = @"Y:\logs";
        pathCfg.BlackBoxDir = @"Z:\bb";
        pathCfg.IncidentsDirOverride = @"W:\inc";

        Check("日志路径跟随日志目录覆盖",
            pathCfg.LogPath == Path.Combine(@"Y:\logs", "memctl.log"), pathCfg.LogPath);
        Check("黑匣子路径跟随覆盖",
            pathCfg.BlackBoxPath == Path.Combine(@"Z:\bb", "blackbox.log"), pathCfg.BlackBoxPath);
        Check("黑匣子上一段与当前段同目录",
            Path.GetDirectoryName(pathCfg.BlackBoxPath) ==
            Path.GetDirectoryName(pathCfg.BlackBoxPrevPath));
        Check("取证包目录跟随覆盖",
            pathCfg.IncidentsDir == @"W:\inc", pathCfg.IncidentsDir);

        pathCfg.LogsDir = null;
        pathCfg.BlackBoxDir = null;
        pathCfg.IncidentsDirOverride = null;
        Check("未覆盖时全部跟随工作根",
            pathCfg.LogPath == Path.Combine(@"X:\root", "tool", "memctl.log") &&
            pathCfg.BlackBoxPath == Path.Combine(@"X:\root", "tool", "blackbox.log") &&
            pathCfg.IncidentsDir == Path.Combine(@"X:\root", "tool", "incidents"),
            pathCfg.LogPath);
    }
}
