using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using memctl.Probe;

namespace memctl.Core;

/// <summary>
/// 下发到页面预算计算器的初值。
///
/// 这是「前后端同源」的落点：这里调的就是 Budget.Evaluate，页面拿到的数字必须是这一份；
/// 页面里的 budget() 只在用户改下拉/输入时用同一组公式重算，不自己发明系数。
/// 改公式时必须同时改 UiPage 里的 budget()，自检会用任务书里的原始公式交叉验证这里的输出。
/// </summary>
public sealed class UiBudget
{
    public int Width, Height, Depth, Layers, Cpu, MaxConcurrentFrames, MaxFrames, PreviewDivisor;
    public double Fps, ReserveFloorGB, TotalGB, ReserveGB, AvailableGB;
    public double BytesPerPixel, FrameMB, CacheRatio, CacheFrames, CacheSeconds;
    public string Verdict = "";

    public static UiBudget From(Config cfg, double totalGB, BudgetRequest req = null)
    {
        req ??= new BudgetRequest();
        BudgetReport r = Budget.Evaluate(cfg, totalGB, req);
        return new UiBudget
        {
            Width = req.Width,
            Height = req.Height,
            Depth = req.Depth,
            Layers = req.Layers,
            Fps = req.Fps,
            Cpu = Environment.ProcessorCount,
            ReserveFloorGB = cfg.ReserveFloorGB,
            MaxConcurrentFrames = cfg.MaxConcurrentFrames,
            TotalGB = r.TotalGB,
            ReserveGB = r.ReserveGB,
            AvailableGB = r.AvailableGB,
            BytesPerPixel = Budget.BytesPerPixel(req.Depth),
            FrameMB = r.FrameMB,
            CacheRatio = r.CacheRatio,
            CacheFrames = r.CacheFrames,
            CacheSeconds = r.CacheSeconds,
            MaxFrames = r.MaxFrames,
            PreviewDivisor = r.PreviewDivisor,
            Verdict = r.Verdict
        };
    }

    public string ToJson() => UiState.Obj(
        UiState.Int("width", Width),
        UiState.Int("height", Height),
        UiState.Int("depth", Depth),
        UiState.Int("layers", Layers),
        UiState.Num("fps", Fps),
        UiState.Int("cpu", Cpu),
        UiState.Num("reserveFloorGB", ReserveFloorGB),
        UiState.Int("maxConcurrentFrames", MaxConcurrentFrames),
        UiState.Num("totalGB", TotalGB),
        UiState.Num("reserveGB", ReserveGB),
        UiState.Num("availableGB", AvailableGB),
        UiState.Num("bytesPerPixel", BytesPerPixel),
        UiState.Num("frameMB", FrameMB),
        UiState.Num("cacheRatio", CacheRatio),
        UiState.Num("cacheFrames", CacheFrames),
        UiState.Num("cacheSeconds", CacheSeconds),
        UiState.Num("previewDivisor", PreviewDivisor),
        UiState.Num("maxFrames", MaxFrames),
        UiState.Str("verdict", Verdict));
}

/// <summary>
/// /api/state 的组装。只拼字符串不建对象图：这里要下发的东西是"人看的一屏读数"，
/// 建一层 DTO 只会让字段对不上页面。所有字符串都过 JsonText.Escape。
/// </summary>
public static class UiState
{
    public static string Obj(params string[] fields) => "{" + string.Join(",", fields) + "}";

    public static string Field(string name, string raw) => JsonText.Escape(name) + ":" + raw;

    public static string Str(string name, string value) => Field(name, JsonText.Escape(value ?? ""));

    public static string Num(string name, double v) => Field(name, JsonText.Num(v));

    public static string Int(string name, int v) => Field(name, v.ToString(CultureInfo.InvariantCulture));

    public static string Bool(string name, bool v) => Field(name, v ? "true" : "false");

    public static string Arr(string name, IEnumerable<string> items) =>
        Field(name, "[" + string.Join(",", items.Select(JsonText.Escape)) + "]");

    public static string Build(Config cfg, Sample s, Phase phase, GuardReport guard,
        List<ActionRecord> notices, AEPrefs prefs)
    {
        Snapshot sys = s.System;
        PhasePolicy pol = PolicyTable.For(cfg.Intent, phase);
        double physPct = sys.TotalGB <= 0 ? 0 : sys.UsedGB / sys.TotalGB * 100;

        string mem = Obj(
            Num("totalGB", sys.TotalGB),
            Num("availGB", sys.AvailGB),
            Num("usedGB", sys.UsedGB),
            Num("physPct", physPct),
            Num("commitUsedGB", sys.CommitUsedGB),
            Num("commitLimitGB", sys.CommitLimitGB),
            Num("commitPct", sys.CommitPct),
            Num("commitFreeGB", sys.CommitFreeGB));

        string phaseJson = Obj(
            Str("key", PhaseNames.Key(phase)),
            Str("text", PhaseNames.Text(phase)),
            Str("why", pol.Rationale),
            Str("editor", s.Ae?.Name),
            Str("intent", cfg.Intent == Intent.Render ? "尽快渲完" : "流畅地剪"));

        // AE：进程数/内存从这一轮采样里取，配置项从偏好里取，不额外枚举进程
        int count = 0;
        double ws = 0, priv = 0;
        string exe = null;
        foreach (ProcEntry p in s.Procs)
        {
            if (!string.Equals(p.Name, "AfterFX", StringComparison.OrdinalIgnoreCase)) continue;
            count++;
            ws += p.WorkingSetMB;
            priv += p.PrivateMB;
            if (exe == null && !string.IsNullOrEmpty(p.Exe)) exe = p.Exe;
        }

        string aeVersion = prefs?.AeVersion ?? guard?.AeVersion;
        string cacheDir = prefs?.Get("Disk Cache Controls", "Folder 7");
        string cacheMax = prefs?.Get("Disk Cache Controls", "Max Size 3");
        string mfrOn = prefs?.Get("Concurrent Frame Rendering", "Enable Concurrent Frame Renders");
        string mfrN = prefs?.Get("Concurrent Frame Rendering", "Number of Concurrent Frame Renders");
        string mfrReserve = prefs?.Get("Concurrent Frame Rendering", "Reserved CPU Power");

        double cacheFree = -1;
        if (!string.IsNullOrEmpty(cacheDir))
        {
            try
            {
                string root = Path.GetPathRoot(cacheDir);
                if (!string.IsNullOrEmpty(root))
                    cacheFree = new DriveInfo(root).AvailableFreeSpace / 1073741824.0;
            }
            catch { }
        }

        string install = null;
        if (!string.IsNullOrEmpty(exe))
        {
            try
            {
                string sf = Path.GetDirectoryName(exe);
                install = string.IsNullOrEmpty(sf) ? null : Path.GetDirectoryName(sf);
            }
            catch { }
        }

        string ae = Obj(
            Bool("found", count > 0 || !string.IsNullOrEmpty(aeVersion)),
            Str("version", aeVersion),
            Int("procs", count),
            Num("wsMB", ws),
            Num("privMB", priv),
            Str("exe", exe),
            Str("install", install),
            Bool("prefsFound", prefs != null),
            Bool("mfrOn", mfrOn == "01" || mfrOn == "1"),
            Str("mfr", string.IsNullOrEmpty(mfrN) ? "未设置" : (mfrN == "-1" ? "自动（按线程开）" : mfrN + " 路")),
            Str("reserveCpu", string.IsNullOrEmpty(mfrReserve) ? "未设置" : mfrReserve + "%"),
            Str("cacheDir", cacheDir),
            Str("cacheMaxGB", cacheMax),
            Num("cacheFreeGB", cacheFree));

        // 致命项置顶：面板第一眼应该看到会崩的那条
        List<GuardItem> ordered = (guard?.Items ?? new List<GuardItem>())
            .OrderByDescending(i => (int)i.Level).ToList();
        string itemsJson = "[" + string.Join(",", ordered.Select(i => Obj(
            Str("level", i.Level.ToString()),
            Str("levelText", i.LevelText),
            Str("title", i.Title),
            Str("actual", i.Actual),
            Str("advice", i.Advice),
            Bool("fix", i.FixId != null)))) + "]";

        string guardJson = Obj(
            Bool("ready", guard != null),
            Str("conclusion", guard?.Conclusion ?? "正在体检…"),
            Int("fatal", guard?.Count(GuardLevel.Fatal) ?? 0),
            Int("warn", guard?.Count(GuardLevel.Warn) ?? 0),
            Int("info", guard?.Count(GuardLevel.Info) ?? 0),
            Int("ok", guard?.Count(GuardLevel.Ok) ?? 0),
            Str("prefsPath", guard?.PrefsPath),
            Field("items", itemsJson));

        BudgetRequest breq = new BudgetRequest();
        BudgetReport b = Budget.Evaluate(cfg, sys.TotalGB, breq);

        // 建议按收益排序：阻断项 → 致命/警告体检项 → 预算动作（Budget.Actions 本身就是收益序）
        List<string> advice = new List<string>();
        if (notices != null)
            foreach (ActionRecord n in notices.OrderByDescending(x => x.Blocking))
                advice.Add((n.Blocking ? "[阻断] " : "") + n.Reason);
        foreach (GuardItem i in ordered)
        {
            if (i.Level != GuardLevel.Fatal && i.Level != GuardLevel.Warn) continue;
            if (string.IsNullOrEmpty(i.Advice)) continue;
            advice.Add("[" + i.LevelText + "] " + i.Title + "：" + i.Advice);
        }
        advice.AddRange(b.Actions);

        return Obj(
            Str("time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")),
            Str("host", Environment.MachineName),
            Field("mem", mem),
            Field("phase", phaseJson),
            Field("ae", ae),
            Field("guard", guardJson),
            Field("budget", UiBudget.From(cfg, sys.TotalGB, breq).ToJson()),
            Arr("advice", advice),
            Arr("notes", b.Notes));
    }
}

/// <summary>
/// 本机可视化面板。
///
/// 为什么手写 TcpListener 而不是 HttpListener：HttpListener 绑 URL 前缀要先注册命名空间，
/// 非管理员身份直接抛 AccessDenied。为了看一眼面板去提权是不可接受的代价。
/// 这里只监听 127.0.0.1，只认 GET / 和 GET /api/state 两个路由，其余一律 404。
/// </summary>
public sealed class UiServer : IDisposable
{
    public const int DefaultPort = 17800;

    /// <summary>从 17800 起最多顺延 20 个端口。再多就是在和别的常驻服务撞号了。</summary>
    public const int PortTries = 20;

    private readonly Config _cfg;
    private readonly Sampler _sampler = new Sampler();
    private PhaseMachine _machine;

    private TcpListener _listener;
    private Thread _accept;
    private Thread _worker;
    private volatile bool _running;
    private volatile string _state = "{}";

    public int Port { get; private set; }

    public string Url => "http://127.0.0.1:" + Port + "/";

    /// <summary>
    /// 端口顺延的纯逻辑：把"这个端口能不能绑"交给调用方注入，
    /// 自检才能在不依赖本机端口占用情况的前提下验证顺延行为。
    /// </summary>
    public static int ChoosePort(int start, int tries, Func<int, bool> available)
    {
        if (available == null || tries <= 0) return -1;
        for (int i = 0; i < tries; i++)
        {
            int p = start + i;
            if (p < 1 || p > 65535) break;
            if (available(p)) return p;
        }
        return -1;
    }

    public static UiServer TryStart(Config cfg, out string error)
    {
        error = null;

        // 探测即绑定：选完端口再绑会有被别的进程抢走的窗口
        TcpListener bound = null;
        int port = ChoosePort(DefaultPort, PortTries, p =>
        {
            try
            {
                TcpListener l = new TcpListener(IPAddress.Loopback, p);
                l.Start();
                bound = l;
                return true;
            }
            catch { return false; }
        });

        if (port < 0 || bound == null)
        {
            error = $"{DefaultPort} 起的 {PortTries} 个端口都绑不上，面板没能启动。";
            return null;
        }

        UiServer server = new UiServer(cfg)
        {
            _listener = bound,
            Port = port,
            _running = true,
            _machine = new PhaseMachine(cfg.Phase)
        };

        server._accept = new Thread(server.AcceptLoop) { IsBackground = true, Name = "memctl-ui-http" };
        server._accept.Start();
        server._worker = new Thread(server.RefreshLoop) { IsBackground = true, Name = "memctl-ui-state" };
        server._worker.Start();
        return server;
    }

    public static bool OpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    private UiServer(Config cfg) => _cfg = cfg;

    private void AcceptLoop()
    {
        while (_running)
        {
            TcpClient client = null;
            try { client = _listener.AcceptTcpClient(); }
            catch { break; }

            try { Handle(client); }
            catch { }
            finally
            {
                try { client.Close(); } catch { }
            }
        }
    }

    /// <summary>
    /// 状态由后台线程每秒算一次，请求只读缓存：浏览器的刷新频率和采样开销必须解耦，
    /// 否则开着面板就等于每秒跑一次全量进程枚举。
    /// </summary>
    private void RefreshLoop()
    {
        GuardReport guard = null;
        List<ActionRecord> notices = null;
        AEPrefs prefs = null;
        DateTime guardAt = DateTime.MinValue;

        while (_running)
        {
            try
            {
                Sample s = _sampler.Collect(_cfg);
                _machine.Update(s.Ae, out _);

                // 体检要扫目录（媒体缓存可能几十 GB），30 秒一次足够，也避免面板本身变成负载
                if (guard == null || (DateTime.UtcNow - guardAt).TotalSeconds >= 30)
                {
                    guard = Guard.Run(_cfg);
                    prefs = SafePrefs();
                    notices = SafePreflight(s, prefs);
                    guardAt = DateTime.UtcNow;
                }

                _state = UiState.Build(_cfg, s, _machine.Current, guard, notices, prefs);
            }
            catch (Exception ex)
            {
                _state = "{" + UiState.Str("error", ex.Message) + "}";
            }

            for (int i = 0; i < 10 && _running; i++) Thread.Sleep(100);
        }
    }

    private AEPrefs SafePrefs()
    {
        try { return AEPrefs.Find(_cfg); }
        catch { return null; }
    }

    private List<ActionRecord> SafePreflight(Sample s, AEPrefs prefs)
    {
        try { return Preflight.Check(_cfg, s.System, s.Ae, prefs); }
        catch { return new List<ActionRecord>(); }
    }

    private void Handle(TcpClient client)
    {
        client.ReceiveTimeout = 3000;
        client.SendTimeout = 5000;

        using NetworkStream ns = client.GetStream();
        string head = ReadHead(ns);
        string path = head == null ? null : RequestPath(head);

        string status = "200 OK";
        string type;
        string body;

        if (path == "/")
        {
            type = "text/html";
            body = UiPage.Html;
        }
        else if (path == "/api/state")
        {
            type = "application/json";
            body = _state;
        }
        else
        {
            // favicon.ico 之类的浏览器自发请求也走这里，不需要为它们开路由
            status = "404 Not Found";
            type = "text/plain";
            body = "404  只提供 / 与 /api/state";
        }

        Respond(ns, status, type, body);
    }

    private static string ReadHead(NetworkStream ns)
    {
        byte[] buf = new byte[2048];
        StringBuilder sb = new StringBuilder();
        while (sb.Length < 8192)
        {
            int n = ns.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            if (sb.ToString().Contains("\r\n\r\n")) break;
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    private static string RequestPath(string head)
    {
        int eol = head.IndexOf("\r\n", StringComparison.Ordinal);
        string line = eol > 0 ? head[..eol] : head;

        string[] parts = line.Split(' ');
        if (parts.Length < 2) return null;
        if (!string.Equals(parts[0], "GET", StringComparison.OrdinalIgnoreCase)) return null;

        string url = parts[1];
        int q = url.IndexOf('?');
        return q >= 0 ? url[..q] : url;
    }

    private static void Respond(NetworkStream ns, string status, string type, string body)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body ?? "");
        StringBuilder head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(status).Append("\r\n");
        head.Append("Content-Type: ").Append(type).Append("; charset=utf-8\r\n");
        head.Append("Content-Length: ").Append(payload.Length).Append("\r\n");
        head.Append("Cache-Control: no-store\r\n");
        head.Append("Connection: close\r\n\r\n");

        byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
        ns.Write(headBytes, 0, headBytes.Length);
        ns.Write(payload, 0, payload.Length);
        ns.Flush();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;

        // 先关监听，AcceptTcpClient 会立刻抛出来结束循环
        try { _listener?.Stop(); } catch { }
        try { _accept?.Join(1500); } catch { }
        try { _worker?.Join(1500); } catch { }
    }

    public void Dispose() => Stop();
}
