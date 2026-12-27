using System.Text.Json;

namespace memctl.Core;

/// <summary>
/// 从 GitHub Releases 查最新版本。
///
/// **这个类只读公开数据，一个字节都不往回传。**
/// GitHub 的 Releases API 不需要 token 就能读公开仓库，
/// 这正好符合这个项目的隐私立场：只取，不传。
///
/// 断网、限流、仓库改名、API 变更——任何一种都不该影响用户正常使用，
/// 所以这里所有的失败都返回 null，调用方就当"没查到新版本"。
/// 更新检查是锦上添花，不能因为它把主程序搞挂。
/// </summary>
public static class ReleaseFeed
{
    /// <summary>一次查询的结果。</summary>
    public sealed class Latest
    {
        /// <summary>版本号（tag 名，可能带 v 前缀）。</summary>
        public string Tag = "";
        /// <summary>去掉 v 前缀的纯版本号。</summary>
        public string Version = "";
        /// <summary>zip 包的下载地址。</summary>
        public string ZipUrl = "";
        /// <summary>zip 包的 SHA256（从 Release 里读，读不到就是空）。</summary>
        public string Sha256 = "";
        /// <summary>变更说明。</summary>
        public string Body = "";
        /// <summary>发布页地址。</summary>
        public string HtmlUrl = "";
    }

    /// <summary>查最新版本。失败返回 null。</summary>
    public static Latest Fetch(string owner, string repo, int timeoutSeconds = 15)
    {
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo)) return null;

        try
        {
            string url = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";
            using HttpClient http = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(Math.Max(3, timeoutSeconds))
            };
            // GitHub API 要求带 UA，不带会返回 403
            http.DefaultRequestHeaders.Add("User-Agent", "memctl-updater");
            http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");

            using HttpResponseMessage resp = http.GetAsync(url).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode) return null;

            string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return Parse(body);
        }
        catch { return null; }
    }

    /// <summary>
    /// 解析 GitHub 返回的 JSON。
    ///
    /// 单独拆出来是为了能自检——真去调一次 API 不现实，但解析写错了
    /// 现场很难发现（字段名变了、类型变了都不报错，只是取到空值）。
    /// </summary>
    public static Latest Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            Latest r = new Latest();
            r.Tag = Str(root, "tag_name");
            r.Version = NormalizeVersion(r.Tag);
            r.Body = Str(root, "body");
            r.HtmlUrl = Str(root, "html_url");

            // 找 zip 附件
            if (root.TryGetProperty("assets", out JsonElement assets) &&
                assets.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement a in assets.EnumerateArray())
                {
                    string an = Str(a, "name");
                    if (an.Length == 0) continue;
                    if (!an.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;

                    r.ZipUrl = Str(a, "browser_download_url");

                    // 哈希可能放在 digest 字段（GitHub 2025 年加的），格式是 "sha256:xxxx"
                    string digest = Str(a, "digest");
                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        r.Sha256 = digest.Substring(7).Trim();
                    break;
                }
            }

            // 一个可用地址都没有就当没查到
            if (r.Version.Length == 0 && r.ZipUrl.Length == 0) return null;
            return r;
        }
        catch { return null; }
    }

    private static string Str(JsonElement e, string name)
    {
        try
        {
            if (e.TryGetProperty(name, out JsonElement v))
            {
                if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
                if (v.ValueKind == JsonValueKind.Null) return "";
                return v.ToString();
            }
        }
        catch { }
        return "";
    }

    /// <summary>把 tag 名规整成纯版本号：去掉 v 前缀和后缀。</summary>
    public static string NormalizeVersion(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return "";
        string s = tag.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);

        int cut = s.IndexOfAny(new[] { '-', '+' });
        if (cut > 0) s = s.Substring(0, cut);
        return s;
    }

    /// <summary>
    /// 构造下载用的客户端。
    ///
    /// 单独拎出来是为了让「下载时带进度回调」和「测试时不下载」都能用。
    /// </summary>
    public static HttpClient CreateDownloadClient(int timeoutMinutes = 10)
    {
        HttpClient http = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(Math.Max(1, timeoutMinutes))
        };
        http.DefaultRequestHeaders.Add("User-Agent", "memctl-updater");
        return http;
    }

    /// <summary>
    /// 下载文件到内存，带进度回调。
    ///
    /// **为什么下载到内存而不是直接落盘**：因为落盘的文件在校验通过之前
    /// 是"来路不明"的。放在内存里，校验不过就什么都不留——
    /// 用户目录里不会多出一个可疑的 exe。
    /// 代价是整个包要在内存里待着（这个包大约 70~150 MB），对 64 位程序没问题。
    /// </summary>
    public static byte[] Download(HttpClient http, string url, Action<long, long> onProgress)
    {
        if (http == null || string.IsNullOrWhiteSpace(url)) return null;

        using HttpResponseMessage resp = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
            .GetAwaiter().GetResult();
        if (!resp.IsSuccessStatusCode) return null;

        long total = resp.Content.Headers.ContentLength ?? -1;
        using Stream src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
        using MemoryStream ms = new MemoryStream();

        byte[] buf = new byte[128 * 1024];
        long read = 0;
        int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0)
        {
            ms.Write(buf, 0, n);
            read += n;
            try { onProgress?.Invoke(read, total); } catch { }
        }
        return ms.ToArray();
    }
}
