using System.IO.Compression;

namespace memctl.Core;

/// <summary>
/// 自动更新的完整流程。
///
/// 流程（每一步失败都明确报告，不静默吞掉）：
///
///   1. 查 GitHub Releases 拿最新版本
///   2. 比版本号，没有新版就结束
///   3. 下载 zip 到内存（不落盘——校验不过的东西不该留在用户磁盘上）
///   4. 校验 SHA256
///   5. 解压到暂存目录
///   6. 写替换脚本
///   7. 启动脚本并退出——脚本负责等托盘退出、替换文件、重新启动
///
/// **为什么第 7 步不直接替换**：正在运行的 exe 被系统锁着，
/// 覆盖和删除都会失败，只有同卷重命名能绕过去，而这必须由外部进程做。
/// </summary>
public static class UpdateRunner
{
    /// <summary>更新的最终状态。</summary>
    public sealed class Outcome
    {
        public bool Ok;
        /// <summary>当前版本。</summary>
        public string CurrentVersion = "";
        /// <summary>最新版本（没查到就是空）。</summary>
        public string LatestVersion = "";
        /// <summary>有没有新版。</summary>
        public bool HasUpdate;
        /// <summary>给用户看的一句话结论。</summary>
        public string Message = "";
        /// <summary>更新是否已经装好（脚本已启动）。</summary>
        public bool Staged;
        /// <summary>变更说明。</summary>
        public string ReleaseNotes = "";
        /// <summary>出错时的细节。</summary>
        public string Detail = "";
    }

    /// <summary>GitHub 仓库信息。</summary>
    public sealed class Repo
    {
        public string Owner = "Oxen112774";
        public string Name = "ae-governor";
        public string Full => Owner + "/" + Name;
    }

    /// <summary>只检查，不下载。</summary>
    public static Outcome Check(Config cfg, Repo repo, string currentVersion)
    {
        Outcome o = new Outcome { CurrentVersion = currentVersion };

        ReleaseFeed.Latest latest = ReleaseFeed.Fetch(repo.Owner, repo.Name);
        if (latest == null)
        {
            o.Message = "没查到最新版本（网络不通、仓库改名，或 GitHub 暂时不可用）。";
            return o;
        }

        o.LatestVersion = latest.Version;
        o.ReleaseNotes = latest.Body;

        if (!Updater.IsNewer(latest.Version, currentVersion))
        {
            o.Message = "已经是最新版（" + currentVersion + "）。";
            return o;
        }

        o.HasUpdate = true;
        o.Message = "有新版本：" + currentVersion + " → " + latest.Version;
        return o;
    }

    /// <summary>
    /// 检查并更新。
    ///
    /// <paramref name="progress"/> 回调用来报进度（字节数）。
    /// </summary>
    public static Outcome Run(Config cfg, Repo repo, string currentVersion,
        string installDir, string exeName, Action<string> progress)
    {
        Outcome o = Check(cfg, repo, currentVersion);
        if (!o.HasUpdate) return o;

        ReleaseFeed.Latest latest = ReleaseFeed.Fetch(repo.Owner, repo.Name);
        if (latest == null || string.IsNullOrEmpty(latest.ZipUrl))
        {
            o.Ok = false;
            o.Message = "找到了新版本，但拿不到下载地址。";
            return o;
        }

        // ── 下载 ──
        progress?.Invoke("正在下载 " + o.LatestVersion + "…");
        byte[] zip;
        try
        {
            using HttpClient http = ReleaseFeed.CreateDownloadClient();
            zip = ReleaseFeed.Download(http, latest.ZipUrl, (read, total) =>
            {
                if (total > 0)
                    progress?.Invoke($"正在下载… {read * 100 / total}%（{read / 1048576} / {total / 1048576} MB）");
                else
                    progress?.Invoke($"正在下载… {read / 1048576} MB");
            });
        }
        catch (Exception ex)
        {
            o.Ok = false;
            o.Message = "下载失败：" + Errors.Friendly(ex);
            return o;
        }

        if (zip == null || zip.Length == 0)
        {
            o.Ok = false;
            o.Message = "下载失败：没拿到内容。";
            return o;
        }

        // ── 校验 ──
        // 没有期望的哈希就不能算校验通过。宁可让用户手动下载，也不能
        // 拿一个没法验证的文件去覆盖他的程序。
        if (string.IsNullOrWhiteSpace(latest.Sha256))
        {
            o.Ok = false;
            o.Message = "这个版本没有提供校验值（GitHub 上没有 digest 信息），" +
                        "为了安全不自动安装。请到更新页面手动下载。";
            o.Detail = latest.HtmlUrl;
            return o;
        }

        progress?.Invoke("正在校验…");
        if (!Updater.VerifyHash(zip, latest.Sha256))
        {
            o.Ok = false;
            o.Message = "校验不通过——下载的文件不完整或被改过，已丢弃，没有动你的程序。";
            return o;
        }

        // ── 解压到暂存目录 ──
        progress?.Invoke("正在解压…");
        string stageDir = Path.Combine(Path.GetTempPath(),
            "memctl-update-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            Directory.CreateDirectory(stageDir);
            using MemoryStream ms = new MemoryStream(zip);
            using ZipArchive za = new ZipArchive(ms, ZipArchiveMode.Read);
            za.ExtractToDirectory(stageDir, true);
        }
        catch (Exception ex)
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true); } catch { }
            o.Ok = false;
            o.Message = "解压失败：" + Errors.Friendly(ex);
            return o;
        }

        // ── 写替换脚本 ──
        string logPath = Path.Combine(stageDir, "update.log");
        string scriptPath = Path.Combine(stageDir, "apply-update.cmd");
        try
        {
            string script = Updater.BuildReplaceScript(installDir, stageDir, exeName, logPath);
            File.WriteAllText(scriptPath, script, new System.Text.UTF8Encoding(true));
        }
        catch (Exception ex)
        {
            o.Ok = false;
            o.Message = "写更新脚本失败：" + Errors.Friendly(ex);
            return o;
        }

        // ── 启动脚本并退出 ──
        try
        {
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = scriptPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = stageDir
            };
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex)
        {
            o.Ok = false;
            o.Message = "启动更新程序失败：" + Errors.Friendly(ex);
            return o;
        }

        o.Ok = true;
        o.Staged = true;
        o.Message = "新版本已下载并校验通过。程序会退出，更新完成后自动重新启动。";
        o.Detail = "如果几秒后程序没有自己起来，看一下：" + logPath;
        return o;
    }

    /// <summary>
    /// 当前程序版本。
    ///
    /// 读的是**入口程序集**（memctl.exe 或 memctl-tray.exe）的版本，
    /// 不是 Core 自己的版本。两者现在由同一个 csproj 属性驱动，但入口
    /// 那个才是用户装的程序——版本对不上会让用户以为自己没更新成功。
    ///
    /// 读不到时返回 "0.0.0"：那比任何版本都旧，更新检查会认为有新版，
    /// 提示一次总比漏掉安全更新强。
    /// </summary>
    public static string CurrentVersion()
    {
        try
        {
            System.Reflection.Assembly entry =
                System.Reflection.Assembly.GetEntryAssembly() ??
                System.Reflection.Assembly.GetExecutingAssembly();
            Version v = entry?.GetName()?.Version;
            if (v != null) return v.ToString(3);
        }
        catch { }
        return "0.0.0";
    }
}
