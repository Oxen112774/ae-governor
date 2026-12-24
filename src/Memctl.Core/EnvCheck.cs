using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// 环境预检：页文件、磁盘缓存空间、AE 版本、字体阻断、插件冲突、显卡环境。
/// 一处实现四处生效：guard 命令、面板体检卡片、diag 报告、CI 冒烟。
/// 全部只读；找不到 AE 时如实输出"未找到 AE，跳过"，不报错、不卡住。
/// </summary>
public static class EnvCheck
{
    /// <summary>页文件上限低于物理内存的 25% 视为过小。经验值，不是 Adobe 或微软的官方数字。</summary>
    public const double PagefileWarnRatio = 0.25;

    /// <summary>页文件绝对下限 4 GB。同样是经验值：再小连一次大工程的峰值提交都兜不住。</summary>
    public const double PagefileWarnFloorGB = 4;

    private const string MmKey = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
    private const double GB = 1073741824.0;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // 页文件注册表配置缓存 60 秒：面板体检 30 秒一次，每次都起 reg.exe 会卡顿
    private static readonly object RegGate = new();
    private static DateTime _regAt = DateTime.MinValue;
    private static string[] _paging = Array.Empty<string>();
    private static bool _tempPageFile;

    public static List<GuardItem> Run(Config cfg, Snapshot s, GpuSample gpu, AEPrefs prefs, GuardReport rep)
    {
        List<GuardItem> items = new List<GuardItem>();
        if (s == null) return items;

        // 1) 页文件
        try { items.Add(CheckPagefile(s)); }
        catch (Exception ex) { items.Add(Item(GuardLevel.Info, "页文件", "无法判定：" + ex.Message, "读取失败不影响其它检查。")); }

        // 2) 系统调整的回退记录：信息不足时明确说出来，绝不猜原值
        try { items.AddRange(CheckRollbackRecords(cfg)); }
        catch (Exception ex) { items.Add(Item(GuardLevel.Info, "回退记录", "无法判定：" + ex.Message, null)); }

        // 3) 磁盘缓存空间
        try
        {
            string cacheDir = prefs?.Get("Disk Cache Controls", "Folder 7");
            string cacheMax = prefs?.Get("Disk Cache Controls", "Max Size 3");
            if (!string.IsNullOrWhiteSpace(cacheDir))
            {
                double? free = null;
                try
                {
                    string root = Path.GetPathRoot(cacheDir);
                    if (!string.IsNullOrEmpty(root)) free = new DriveInfo(root).AvailableFreeSpace / GB;
                    if (rep != null) rep.CacheFreeGB = free ?? -1;
                }
                catch { }

                var (level, actual, advice) = JudgeCacheDisk(cacheDir, cacheMax, free, cfg.MinDiskFreeGB);
                if (!string.IsNullOrEmpty(actual)) items.Add(Item(level, "磁盘缓存空间", actual, advice));
            }
        }
        catch (Exception ex) { items.Add(Item(GuardLevel.Info, "磁盘缓存空间", "无法判定：" + ex.Message, null)); }

        // AE 版本（偏好目录 / AfterFX.exe 文件版本）
        string prefsVersion = prefs?.AeVersion ?? rep?.AeVersion;
        string exeVersion = null;
        string supportFiles = null;
        try
        {
            supportFiles = AePaths.KnownSupportFiles(cfg);
            if (rep != null) rep.SupportFiles = supportFiles;
            if (!string.IsNullOrEmpty(supportFiles))
            {
                string exe = Path.Combine(supportFiles, "AfterFX.exe");
                if (File.Exists(exe)) exeVersion = FileVersionInfo.GetVersionInfo(exe).FileVersion;
            }
        }
        catch { }

        string version = !string.IsNullOrWhiteSpace(prefsVersion) ? prefsVersion : exeVersion;
        if (string.IsNullOrWhiteSpace(version))
        {
            items.Add(Item(GuardLevel.Info, "AE 版本", "未找到 AE，跳过", "装在非默认目录时用 memctl detect 扫一遍，再用 memctl config --ae-root 指定。"));
            items.Add(Item(GuardLevel.Info, "AE 版本 · 字体阻断", "未找到 AE，跳过", null));
        }
        else
        {
            // 3) AE 版本
            List<string> notes = new List<string>();
            if (!string.IsNullOrWhiteSpace(prefsVersion) && !string.IsNullOrWhiteSpace(exeVersion) &&
                !SameVersion(prefsVersion, exeVersion))
                notes.Add($"偏好目录版本 {prefsVersion} 与 AfterFX.exe 文件版本 {exeVersion} 不一致，体检按 {version} 算");
            try
            {
                List<string> dirs = AEPrefs.VersionDirs(cfg);
                if (dirs.Count > 1)
                    notes.Add($"本机有 {dirs.Count} 个偏好版本目录，体检按 {version} 算");
            }
            catch { }

            string source = !string.IsNullOrWhiteSpace(prefsVersion) ? "偏好目录" : "AfterFX.exe 文件版本";
            string actual = $"AE {version}（来源：{source}）" + (notes.Count > 0 ? "；" + string.Join("；", notes) : "");
            string advice = Guard.IsCompressedCacheRisk(version)
                ? "该版本已收录「压缩磁盘缓存」检查，见对应体检项。"
                : "仅作参考；崩溃风险以 Adobe 官方已知问题页为准。";
            items.Add(Item(GuardLevel.Info, "AE 版本", actual, advice));

            // 4) AE 版本 · 字体阻断（单独成项：等级不同，混在一起没法按项兜底）
            items.Add(CheckFontBlock(version));
        }

        // 5) 插件冲突
        try { items.Add(CheckPlugins(cfg, prefs, supportFiles)); }
        catch (Exception ex) { items.Add(Item(GuardLevel.Info, "插件冲突", "无法判定：" + ex.Message, null)); }

        // 6) 显卡环境
        try { items.Add(CheckGpuEnv(gpu)); }
        catch (Exception ex) { items.Add(Item(GuardLevel.Info, "显卡环境", "无法判定：" + ex.Message, null)); }

        return items;
    }

    // ── 纯函数 ────────────────────────────────────────────────────

    public static (GuardLevel Level, string Actual, string Advice) JudgePagefile(
        string[] pagingFiles, bool tempPageFile, ulong totalPhys, ulong commitLimit,
        double? pagefileDriveFreeGB, bool pagefileOnHdd)
    {
        double totalGB = totalPhys / GB;
        double limitGB = commitLimit / GB;

        List<string> entries = new List<string>();
        if (pagingFiles != null)
            foreach (string raw in pagingFiles)
                if (!string.IsNullOrWhiteSpace(raw)) entries.Add(raw.Trim());

        if (tempPageFile)
            return (GuardLevel.Warn,
                "系统正在使用临时页文件（TempPageFile）",
                "临时页文件重启后不保留，容量也不受控。到 系统属性 → 高级 → 性能设置 → 高级 → 虚拟内存 里改成固定大小。");

        if (entries.Count == 0)
        {
            if (commitLimit <= totalPhys + 256UL * 1024 * 1024)
                return (GuardLevel.Warn,
                    $"未发现页文件，提交上限 ≈ 物理内存 {totalGB.ToString("F1", Inv)} GB",
                    "页文件已关闭。提交内存没有扩展余地，AE 一开并发渲染就可能直接分配失败。建议开启并设为固定大小（memctl apply --pagefile）。");
            return (GuardLevel.Info,
                $"未配置固定页文件（由 Windows 自动管理），当前提交上限 {limitGB.ToString("F1", Inv)} GB",
                "无需处理；系统会按需要扩展页文件。");
        }

        string first = entries[0];
        string file = first;
        long initMB = 0, maxMB = 0;
        bool hasSizes = false;
        int sp = first.IndexOf(' ');
        if (sp > 0)
        {
            file = first[..sp].Trim();
            string[] parts = first[(sp + 1)..].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && long.TryParse(parts[0], out long i0) && long.TryParse(parts[1], out long m0))
            {
                initMB = i0;
                maxMB = m0;
                hasSizes = true;
            }
        }

        bool auto = file.StartsWith("?", StringComparison.Ordinal) || (hasSizes && initMB == 0 && maxMB == 0);
        if (auto)
            return (GuardLevel.Info,
                $"由 Windows 自动管理，当前提交上限 {limitGB.ToString("F1", Inv)} GB",
                "无需处理；系统会按需要扩展页文件。");

        double initGB = initMB / 1024.0;
        double maxGB = maxMB / 1024.0;
        if (hasSizes && (maxGB < PagefileWarnFloorGB || maxGB < totalGB * PagefileWarnRatio))
            return (GuardLevel.Warn,
                $"{file} 初始 {GbText(initMB)} / 最大 {GbText(maxMB)}，相对物理内存 {totalGB.ToString("F1", Inv)} GB 过小",
                $"把初始与最大值调到物理内存的 1~1.5 倍（约 {Math.Max(PagefileWarnFloorGB, Math.Ceiling(totalGB * 1.0)):F0} GB）并固定下来，避免边剪边扩或直接分配失败。");

        if (pagefileDriveFreeGB.HasValue && pagefileDriveFreeGB.Value < 10)
            return (GuardLevel.Warn,
                $"{file} 所在盘剩 {pagefileDriveFreeGB.Value.ToString("F1", Inv)} GB，页文件没法再长",
                "清出所在盘空间，或把页文件移到空间充足的固态盘。");

        if (pagefileOnHdd)
            return (GuardLevel.Info,
                $"{file} 在机械盘上，初始 {GbText(initMB)} / 最大 {GbText(maxMB)}",
                "换页会变成寻道等待；有条件就移到固态盘。");

        return (GuardLevel.Ok,
            $"{file} 初始 {GbText(initMB)} / 最大 {GbText(maxMB)} · 当前页文件约 {Math.Max(0, limitGB - totalGB).ToString("F1", Inv)} GB",
            "保持。");
    }

    public static (GuardLevel Level, string Actual, string Advice) JudgeCacheDisk(
        string cacheDir, string cacheMaxRaw, double? freeGB, double floorGB)
    {
        if (string.IsNullOrWhiteSpace(cacheDir)) return (GuardLevel.Ok, "", null);

        double maxGB = ParseGB(cacheMaxRaw);
        string root = "";
        try { root = Path.GetPathRoot(cacheDir) ?? ""; } catch { }

        if (!freeGB.HasValue)
            return (GuardLevel.Info, $"{cacheDir} · 读不到盘剩余空间", "可手动确认这个盘还剩多少。");

        double free = freeGB.Value;
        if (free < floorGB)
            return (GuardLevel.Warn,
                $"{root} 盘只剩 {free.ToString("F1", Inv)} GB",
                "缓存和输出都落在这个盘上，盘写满会让渲染中途失败。清理该盘或把 AE 磁盘缓存目录换到空间充足的盘。");

        if (maxGB > 0 && free < maxGB + floorGB)
            return (GuardLevel.Warn,
                $"{root} 盘剩 {free.ToString("F1", Inv)} GB，缓存上限 {maxGB.ToString("F0", Inv)} GB，会把盘写满",
                "在 AE 里调低磁盘缓存上限，或把缓存目录换到更大的盘；清理缓存用 memctl cache --clean --yes。");

        return (GuardLevel.Ok,
            $"{cacheDir} · 上限 {(maxGB > 0 ? maxGB.ToString("F0", Inv) : cacheMaxRaw ?? "未设置")} GB · 盘剩 {free.ToString("F1", Inv)} GB",
            "空间充足。");
    }

    /// <summary>同一文件名（不分大小写）出现在 Plug-ins 下多个目录即为重复。</summary>
    public static List<(string Name, List<string> Paths)> FindDuplicatePlugins(IEnumerable<string> pluginFiles)
    {
        List<(string, List<string>)> result = new List<(string, List<string>)>();
        if (pluginFiles == null) return result;

        Dictionary<string, List<string>> map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string f in pluginFiles)
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            string name = Path.GetFileName(f);
            if (!map.TryGetValue(name, out List<string> list))
            {
                list = new List<string>();
                map[name] = list;
            }
            list.Add(f);
        }

        foreach (var kv in map)
            if (kv.Value.Count > 1) result.Add((kv.Key, kv.Value));
        result.Sort((a, b) => string.Compare(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    /// <summary>Adobe 官方已知问题只列了 25.x 的字体阻断启动失败。</summary>
    public static bool IsFontBlockRisk(string aeVersion)
    {
        if (string.IsNullOrWhiteSpace(aeVersion)) return false;
        return System.Version.TryParse(aeVersion.Trim(), out System.Version v) && v.Major == 25;
    }

    /// <summary>同时有 Intel 核显（0x8086）与 NVIDIA 独显（0x10DE）。</summary>
    public static bool IsDualGpuIntelNvidia(IEnumerable<GpuAdapter> adapters)
    {
        if (adapters == null) return false;
        bool intel = false, nvidia = false;
        foreach (GpuAdapter a in adapters)
        {
            if (a == null) continue;
            if (a.VendorId == 0x8086) intel = true;
            else if (a.VendorId == 0x10DE) nvidia = true;
        }
        return intel && nvidia;
    }

    /// <summary>解析 Get-ProcessMitigation 的输出。true = 已开启阻断，false = 有配置但没开，null = 没有相关配置。</summary>
    public static bool? ParseFontBlockMitigation(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        string trimmed = output.Trim();
        if (string.Equals(trimmed, "NONE", StringComparison.OrdinalIgnoreCase)) return null;

        bool saw = false;
        foreach (string raw in output.Split('\n'))
        {
            string t = raw.Trim();
            if (t.Length == 0) continue;
            if (t.IndexOf("font", StringComparison.OrdinalIgnoreCase) < 0) continue;
            saw = true;

            int sep = t.IndexOfAny(new[] { ':', '=' });
            string val = sep >= 0 ? t[(sep + 1)..].Trim().ToLowerInvariant() : t.ToLowerInvariant();
            if (val.StartsWith("on") || val == "true" || val == "1" || val.StartsWith("enabled")) return true;
            if (val.StartsWith("off") || val == "false" || val == "0") return false;
            if (Regex.IsMatch(val, @"\bon\b") && !Regex.IsMatch(val, @"\boff\b")) return true;
        }
        return saw ? false : null;
    }

    // ── 各项实现 ──────────────────────────────────────────────────

    private static GuardItem CheckPagefile(Snapshot s)
    {
        LoadPagefileConfig(out string[] paging, out bool temp);

        string pfPath = null;
        foreach (string raw in paging)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string t = raw.Trim();
            int sp = t.IndexOf(' ');
            pfPath = sp > 0 ? t[..sp] : t;
            break;
        }
        if (string.IsNullOrEmpty(pfPath) || pfPath.StartsWith("?", StringComparison.Ordinal))
        {
            string[] found = AEPrefs.FindPagefiles();
            if (found.Length > 0) pfPath = found[0];
        }

        double? freeGB = null;
        bool hdd = false;
        if (!string.IsNullOrEmpty(pfPath))
        {
            string p = pfPath.StartsWith(@"\??\", StringComparison.Ordinal) ? pfPath[4..] : pfPath;
            if (p.Length >= 2 && p[1] == ':')
            {
                try
                {
                    DriveInfo d = new DriveInfo(Path.GetPathRoot(p));
                    freeGB = d.AvailableFreeSpace / GB;
                }
                catch { }
                try { hdd = Native.IsSeekPenaltyDevice(p[0]); } catch { }
            }
        }

        var (level, actual, advice) = JudgePagefile(paging, temp, s.TotalPhys, s.CommitLimit, freeGB, hdd);
        return Item(level, "页文件", actual, advice);
    }

    private static void LoadPagefileConfig(out string[] paging, out bool temp)
    {
        lock (RegGate)
        {
            if ((DateTime.UtcNow - _regAt).TotalSeconds >= 60)
            {
                _regAt = DateTime.UtcNow;
                try
                {
                    List<string> list = Reg.MultiString(MmKey, "PagingFiles");
                    _paging = list.ToArray();
                }
                catch { _paging = Array.Empty<string>(); }
                try { _tempPageFile = Reg.Value(MmKey, "TempPageFile") != null; }
                catch { _tempPageFile = false; }
            }
            paging = _paging;
            temp = _tempPageFile;
        }
    }

    private static GuardItem CheckFontBlock(string version)
    {
        const string title = "AE 版本 · 字体阻断";
        if (!IsFontBlockRisk(version))
            return Item(GuardLevel.Info, title,
                $"AE {version} 不在官方条目范围（官方只列了 25.x）",
                "无需处理。");

        var (blocked, _) = ProbeFontMitigation();
        if (!blocked.HasValue)
            return Item(GuardLevel.Info, title,
                $"AE {version} 命中官方条目范围，但 Get-ProcessMitigation 没有为 AfterFX.exe 返回配置（未单独配置）",
                "未配置即默认不阻断。若启动失败并报 Unable to create AGM Font (\"Adobe Clean - Bold\")，按官方步骤处理：Windows 安全中心 → 应用和浏览器控制 → 漏洞防护 → 程序设置 → 添加 AfterFX.exe → 关闭「阻止不受信任的字体」。");

        if (blocked.Value)
            return Item(GuardLevel.Warn, title,
                $"AE {version} 命中官方已知问题：系统「阻止不受信任的字体」已对 AfterFX.exe 开启",
                "Adobe 官方：Windows 安全中心 → 应用和浏览器控制 → 漏洞防护 → 程序设置 → 添加 AfterFX.exe → 关闭「阻止不受信任的字体」。");

        return Item(GuardLevel.Ok, title,
            $"AE {version}：系统为 AfterFX.exe 配置了漏洞防护，但 BlockUntrustedFonts 未开启",
            "不会触发该启动失败条目。");
    }

    private static (bool? Blocked, string Raw) ProbeFontMitigation()
    {
        try
        {
            string script = "$m = Get-ProcessMitigation -Name AfterFX.exe -ErrorAction SilentlyContinue; " +
                            "if ($null -eq $m) { 'NONE' } else { $m | Format-List * }";
            var r = ProcessRunner.Run("powershell.exe",
                "-NoProfile -NonInteractive -Command \"" + script + "\"", 8000);
            return r.TimedOut ? (null, r.Output) : (ParseFontBlockMitigation(r.Output), r.Output);
        }
        catch { return (null, null); }
    }

    private static GuardItem CheckPlugins(Config cfg, AEPrefs prefs, string supportFiles)
    {
        const string title = "插件冲突";
        List<string> files = AEPrefs.PluginFiles(supportFiles);
        if (files == null)
            return Item(GuardLevel.Info, title, "未找到 Plug-ins 目录，跳过",
                "装在非默认目录时用 memctl detect 扫一遍，再用 memctl config --ae-root 指定。");

        int total = files.Count;
        List<(string Name, List<string> Paths)> dups = FindDuplicatePlugins(files);

        List<string> actual = new List<string>();
        List<string> advice = new List<string>();
        actual.Add($"共 {total} 个 .aex/.plugin");

        bool warn = false;
        if (dups.Count > 0)
        {
            warn = true;
            int shown = 0;
            foreach (var d in dups)
            {
                if (shown++ >= 3) { actual.Add($"另有 {dups.Count - 3} 组重复"); break; }
                actual.Add($"{d.Name} 出现在 {d.Paths.Count} 处：{string.Join("、", d.Paths)}");
            }
            advice.Add("同一插件装了多份，容易加载到旧版本或互相冲突，保留一份即可。");
        }

        if (total >= cfg.PluginWarnCount)
        {
            warn = true;
            advice.Add($"插件数量达到 {total}（阈值 {cfg.PluginWarnCount}）：插件不是线性叠加的，每多一路并发就多一份缓冲，考虑精简不常用的插件。");
        }

        List<string> ruleHits = new List<string>();
        PluginRule[] rules = cfg.PluginRules ?? Array.Empty<PluginRule>();
        foreach (string f in files)
        {
            string name = Path.GetFileName(f);
            foreach (PluginRule rule in rules)
            {
                if (rule == null || string.IsNullOrWhiteSpace(rule.File)) continue;
                if (!string.Equals(name, rule.File.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                string hit = $"{name} 命中规则：{rule.Note}（出处 {rule.Source}）";
                if (!ruleHits.Contains(hit)) ruleHits.Add(hit);
            }
        }
        foreach (string h in ruleHits) actual.Add(h);
        if (ruleHits.Count > 0) advice.Add("规则命中只作参考：保持插件与 AE 为最新版本，显存吃紧时降低设置或场景复杂度。");

        bool mfrOn = prefs != null && Guard.IsPrefOn(prefs.Get("Concurrent Frame Rendering", "Enable Concurrent Frame Renders"));
        if (mfrOn)
            advice.Add("并发渲染已开启：不支持多帧渲染的效果 AE 会在效果控件里标黄色警告图标，工具不替 AE 判断插件兼容性。");

        GuardLevel level = warn ? GuardLevel.Warn
            : (ruleHits.Count > 0 || mfrOn ? GuardLevel.Info : GuardLevel.Ok);
        if (advice.Count == 0) advice.Add("未发现重复插件，也没有命中规则表。");

        return Item(level, title, string.Join("；", actual), string.Join(" ", advice));
    }

    private static GuardItem CheckGpuEnv(GpuSample gpu)
    {
        const string title = "显卡环境";
        if (gpu == null || !gpu.Available || gpu.Adapters == null || gpu.Adapters.Count == 0)
            return Item(GuardLevel.Info, title, "无法判定：" + (gpu?.Source ?? "没有显存数据"), null);

        List<string> parts = new List<string>();
        foreach (GpuAdapter a in gpu.Adapters)
        {
            string cap = a.CapacityKnown ? $"专用显存 {a.TotalGB.ToString("F1", Inv)} GB" : "专用显存未知";
            string vendor = a.VendorId != 0 ? $"，厂商 0x{a.VendorId:X4}" : "";
            parts.Add($"{a.Name}（{cap}{vendor}）");
        }

        if (IsDualGpuIntelNvidia(gpu.Adapters))
            return Item(GuardLevel.Info, title,
                "Intel 核显 + NVIDIA 独显：" + string.Join("；", parts),
                "Adobe 官方已知问题：同时有 Intel 核显和 NVIDIA 独显的 Windows 设备上合成面板可能不渲染。临时办法：把 Intel 核显换成 Microsoft 基本显示适配器。");

        return Item(GuardLevel.Info, title, string.Join("；", parts), "数据来源：" + gpu.Source);
    }

    // ── 小工具 ────────────────────────────────────────────────────

    /// <summary>
    /// 检查系统调整留下的回退记录。这里只判断"记录够不够还原"，
    /// 不碰注册表也不跑 CIM：体检必须是只读的，改系统只走 apply / undo。
    /// </summary>
    public static List<GuardItem> CheckRollbackRecords(Config cfg)
    {
        List<GuardItem> items = new List<GuardItem>();
        SavedState saved = cfg?.Saved;
        if (saved == null) return items;

        bool hasLegacyTemp = !saved.TempSnapshotComplete &&
                             (saved.TempApplied || saved.TempOriginal != null || saved.TmpOriginal != null);
        if (hasLegacyTemp)
        {
            bool bothValues = saved.TempOriginal != null && saved.TmpOriginal != null;
            items.Add(Item(GuardLevel.Warn, "TEMP/TMP 回退记录",
                (saved.TempApplied
                    ? "旧版调整仍标记为已应用；"
                    : "旧版记录仍留着，可能上次 undo 失败或改完后残留；") +
                (bothValues ? "只有两个字符串，没有记录值是否存在及 REG 类型" : "还缺 TEMP 或 TMP 的原值"),
                "旧记录类型未知，undo 不再猜成 REG_EXPAND_SZ。请先在 系统属性 → 环境变量 里人工核对；再次 apply 只有在当前值与旧记录完全一致时才会补全快照，否则直接拒绝并保留线索。"));
        }

        if (saved.PagefileBackup != null && !saved.PagefileBackup.IsValid())
        {
            items.Add(Item(GuardLevel.Warn, "页文件回退记录", "快照缺少自动管理开关或固定项内容",
                "不要再 apply，也不要手动删除这份配置；请在 系统属性 → 虚拟内存 里人工核对。"));
        }
        else if (saved.PagefileRestorePending && saved.PagefileBackup != null)
        {
            items.Add(Item(GuardLevel.Warn, "页文件回退记录", "上次 undo 已开始但没确认完成，系统可能只恢复了一部分固定项",
                "不要再次 apply。重试 memctl undo --pagefile；快照会一直保留到完整恢复成功。"));
        }
        else if ((saved.PagefileApplied || saved.PagefileOriginal != null) && saved.PagefileBackup == null)
        {
            items.Add(Item(GuardLevel.Warn, "页文件回退记录", "旧版只有路径记录，缺自动管理开关、全部固定项及其大小",
                "无法安全自动撤销，也不会再 apply 覆盖线索。工具不会删除全部页文件或擅自切回自动管理；请按修改前的记录人工恢复。"));
        }
        else if (!saved.PagefileApplied && saved.PagefileBackup != null)
        {
            items.Add(Item(GuardLevel.Warn, "页文件回退记录", "存在快照但操作没标记完成，上次 apply 可能失败或中断",
                "若上次输出是失败，执行 memctl undo --pagefile 按快照恢复；恢复成功才会清掉这份记录。"));
        }
        return items;
    }

    private static GuardItem Item(GuardLevel level, string title, string actual, string advice) =>
        new GuardItem { Level = level, Title = title, Actual = actual, Advice = advice };

    private static string GbText(long mb)
    {
        if (mb >= 1024) return (mb / 1024.0).ToString("0.##", Inv) + " GB";
        return mb + " MB";
    }

    private static double ParseGB(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        string t = raw.Trim().Trim('"');
        return double.TryParse(t, NumberStyles.Float, Inv, out double v) && v > 0 ? v : 0;
    }

    private static bool SameVersion(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        string na = Normalize(a), nb = Normalize(b);
        return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string v)
    {
        string t = v.Trim();
        int sp = t.IndexOf(' ');
        if (sp > 0) t = t[..sp];
        if (System.Version.TryParse(t, out System.Version pv)) return pv.Major + "." + pv.Minor;
        return t;
    }
}
