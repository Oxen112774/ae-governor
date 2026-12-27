namespace memctl.Core;

/// <summary>
/// 路径类设置（基础设置）的定义与写入。
///
/// 和 <see cref="Settings"/> 那套数值阈值分开，是因为路径的处理方式完全不同：
/// 数值只要校验范围，路径要处理"能不能写"、"改了以后旧文件怎么办"、
/// "配置自己会不会被改丢"这三件事。
///
/// 一条铁律：**配置文件本身的位置必须永远找得到。**
/// 工作根目录可以搬，但搬完要留一个指针，否则下次启动读不到配置，
/// 用户改过的所有设置会全部消失——这正是 v1.3 修掉的第一个 bug 的翻版。
/// </summary>
public static class PathSettings
{
    /// <summary>
    /// 指针文件：记着"上次用的工作根在哪"。
    ///
    /// 它必须放在**永远不变**的位置——默认工作根下的 tool 目录。
    /// 默认根由环境变量或默认值决定，不随用户改工作根而变，
    /// 所以这个指针永远找得到。
    /// </summary>
    public const string PointerFileName = "last-root.txt";

    /// <summary>
    /// 指针文件所在的目录。默认根的 tool 目录。
    ///
    /// 注意这跟 <see cref="Config.Root"/> 无关——默认根是"程序家的地址"，
    /// 用户的工作根是"数据放哪"。两者可以不同，指针才能一直找得到。
    /// </summary>
    public static string PointerDir(Config cfg)
    {
        string env = Environment.GetEnvironmentVariable("MEMCTL_ROOT");
        string baseRoot = !string.IsNullOrWhiteSpace(env) ? env : DefaultRoot();
        return Path.Combine(baseRoot, "tool");
    }

    public static string PointerPath(Config cfg) => Path.Combine(PointerDir(cfg), PointerFileName);

    /// <summary>
    /// 默认工作根。和 <see cref="Config"/> 里那份保持一致——
    /// 两处必须算出同一个目录，否则指针会写到别的地方去。
    /// </summary>
    public static string DefaultRoot()
    {
        const string preferred = @"E:\var";
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(preferred);
                if (AePaths.CanWrite(preferred)) return preferred;
            }
        }
        catch { }
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "memctl");
    }

    /// <summary>读指针文件。读不到返回 null。</summary>
    public static string ReadPointer(Config cfg)
    {
        try
        {
            string p = PointerPath(cfg);
            if (!File.Exists(p)) return null;
            string v = File.ReadAllText(p).Trim();
            return string.IsNullOrWhiteSpace(v) ? null : v;
        }
        catch { return null; }
    }

    /// <summary>写指针文件。失败不抛——指针只是加速手段，找不到还能靠扫盘找回。</summary>
    public static void WritePointer(Config cfg, string root)
    {
        try
        {
            string dir = PointerDir(cfg);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, PointerFileName), root ?? "");
        }
        catch { }
    }

    /// <summary>
    /// 校验一个目录能不能当数据目录用。
    ///
    /// 判据不是"目录存在"——挂载点掉了、权限被回收、盘符还在但没挂载，
    /// 这些情况下目录都"存在"但写不进去。必须真的写一次再删掉。
    ///
    /// 返回 null 表示可用，否则是拒绝理由。
    /// </summary>
    public static string ValidateDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;   // 空 = 跟随默认，不算错

        try
        {
            string full = Path.GetFullPath(dir.Trim().TrimEnd('\\', '/'));
            if (!Directory.Exists(full))
            {
                // 不存在但父目录在、且自己能建：可以接受，保存时会建
                string parent = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                    return "目录不存在，且它的上级目录也不在：" + full;
                return null;
            }
            return AePaths.CanWrite(full) ? null : "目录不可写：" + full;
        }
        catch (Exception ex)
        {
            return "无法访问：" + ex.Message;
        }
    }

    /// <summary>
    /// 改工作根目录。
    ///
    /// 这里必须做三件事，缺一件都会出事：
    /// 1) 把配置文件搬到新根——否则下次启动读不到；
    /// 2) 把指针写下来——否则下次启动还是找不到新根；
    /// 3) 旧根里的东西怎么处理要明说，不能悄悄删。
    ///
    /// 返回 null 表示成功，否则是失败原因。
    /// </summary>
    public static string ChangeRoot(Config cfg, string newRoot, out string moveNote)
    {
        moveNote = null;

        if (string.IsNullOrWhiteSpace(newRoot))
            return "新目录不能为空";

        string problem = ValidateDir(newRoot);
        if (problem != null) return problem;

        string target;
        try { target = Path.GetFullPath(newRoot.Trim().TrimEnd('\\', '/')); }
        catch (Exception ex) { return "路径无效：" + ex.Message; }

        string oldRoot = cfg.Root;
        if (string.Equals(oldRoot, target, StringComparison.OrdinalIgnoreCase))
            return null;   // 没变，不用动

        string oldTool = Path.Combine(oldRoot, "tool");
        string newTool = Path.Combine(target, "tool");

        try { Directory.CreateDirectory(newTool); }
        catch (Exception ex) { return "建不了新目录：" + ex.Message; }

        // 配置文件必须搬过去。搬之前先确认新位置能写。
        if (!AePaths.CanWrite(newTool)) return "新目录不可写：" + newTool;

        try
        {
            string cfgPath = Path.Combine(newTool, "memctl.json");
            string oldCfg = Path.Combine(oldTool, "memctl.json");

            // 顺序很要紧：
            // 1) 先把旧文件复制过去——它带着完整的旧配置（含 Saved 回退记录）。
            // 2) 再把内存里改过 Root 的版本写上去。
            // 反过来的话，第二步会把旧文件里的旧 Root 覆盖回去，
            // 配置文件里的根和实际所在目录就对不上了。
            if (File.Exists(oldCfg) && !string.Equals(Path.GetDirectoryName(oldCfg),
                    Path.GetDirectoryName(cfgPath), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(oldCfg, cfgPath, overwrite: true);

                // 旧位置的配置必须让位，否则下次启动会优先读到它，
                // 迁移等于没做——用户会看到"改了工作根却还是老地方"。
                // 改名成 .migrated 而不是直接删：万一新位置有问题，用户还能捡回来。
                try { File.Move(oldCfg, oldCfg + ".migrated", overwrite: true); }
                catch { }
            }

            cfg.Root = target;
            cfg.SaveOrThrow();

            // 指针必须在配置写完之后立刻落盘：它指向的是新根，
            // 下次启动靠它找到新根里的配置。
            WritePointer(cfg, target);

            moveNote = "工作根已改为 " + target + "。旧目录里的内容保留在 " + oldRoot +
                       "，没有删除——确认新根正常工作后可以自己清掉。";
            return null;
        }
        catch (Exception ex)
        {
            // 失败要把 Root 还原，不能让内存里的配置指向一个写不进去的目录
            cfg.Root = oldRoot;
            return "迁移失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 改一个数据目录（日志 / 黑匣子 / 取证包）。
    ///
    /// 这些目录只是"往哪写"，不含配置本身，所以搬家很简单：
    /// 建目录、能写就行。旧文件不搬——日志类的旧文件用户通常不关心，
    /// 硬搬反而可能覆盖掉新写的。
    /// </summary>
    public static string ChangeDataDir(string current, string newDir)
    {
        string problem = ValidateDir(newDir);
        if (problem != null) return problem;

        if (string.IsNullOrWhiteSpace(newDir)) return null;   // 清空 = 跟随默认

        try
        {
            Directory.CreateDirectory(newDir.Trim().TrimEnd('\\', '/'));
            return null;
        }
        catch (Exception ex)
        {
            return "建不了目录：" + ex.Message;
        }
    }
}
