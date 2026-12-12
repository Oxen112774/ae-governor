namespace memctl.Core;

/// <summary>
/// 面板页面。整页内嵌在这里：不引 CDN、不引外部 CSS/JS，
/// 断网、内网、离线机器上打开也一模一样。
///
/// 页面只做两件事：把 /api/state 的数字画出来，以及在浏览器里重算预算。
/// 预算公式必须与 Core 的 Budget 逐行对应——系数一旦两处不一致，
/// 面板和命令行就会给出不同结论，那比没有面板更糟。
/// </summary>
public static class UiPage
{
    public const string Html = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>memctl · 本机面板</title>
<style>
  :root{
    --bg:#06080b; --panel:#0b0f14; --line:#1b2330; --line2:#243040;
    --dim:#66788c; --fg:#c6d4e2; --cyan:#2fd6c3; --green:#5cd97a;
    --amber:#e2a53c; --red:#ef5b5b; --violet:#9a8cff;
  }
  *{box-sizing:border-box}
  html,body{margin:0;background:var(--bg);color:var(--fg);
    font-family:"Cascadia Mono","JetBrains Mono",Consolas,"Microsoft YaHei UI",monospace;
    font-size:13px;line-height:1.55;-webkit-font-smoothing:antialiased}
  header{display:flex;flex-wrap:wrap;align-items:baseline;gap:12px;
    padding:13px 18px;border-bottom:1px solid var(--line);background:#070a0e;
    position:sticky;top:0;z-index:6}
  header h1{margin:0;font-size:13px;letter-spacing:.18em;color:var(--cyan);font-weight:600}
  header .meta{color:var(--dim);font-size:11.5px}
  header .src{margin-left:auto;color:var(--dim);font-size:11px;
    border:1px solid var(--line2);padding:1px 8px;border-radius:2px;white-space:nowrap}
  main{display:grid;grid-template-columns:1fr;gap:12px;padding:14px 18px 40px}
  @media (min-width:1060px){
    main{grid-template-columns:1fr 1fr}
    .span2{grid-column:1 / -1}
  }
  .card{border:1px solid var(--line);background:var(--panel);border-radius:3px;padding:12px 14px}
  .card > h2{margin:0 0 10px;font-size:11px;letter-spacing:.2em;color:var(--dim);
    font-weight:600;text-transform:uppercase}
  .bar{height:8px;background:#111821;border:1px solid #1a222d;border-radius:1px;overflow:hidden}
  .bar > i{display:block;height:100%;width:0;background:var(--cyan);transition:width .35s ease}
  .bar.hot > i{background:var(--red)}
  .barline{margin-bottom:10px}
  .barline .row{display:flex;justify-content:space-between;gap:8px;color:var(--dim);font-size:11.5px;margin-bottom:3px}
  .barline .row b{color:var(--fg);font-weight:500}
  .phase{font-size:20px;letter-spacing:.06em;margin:2px 0 6px;font-weight:600}
  .phase.idle{color:#8a99a8}
  .phase.launching{color:var(--amber)}
  .phase.steady{color:var(--green)}
  .phase.caching{color:var(--cyan)}
  .phase.rendering{color:var(--red)}
  .why{color:var(--dim);font-size:12px}
  dl.kv{display:grid;grid-template-columns:96px 1fr;gap:3px 10px;margin:0}
  dl.kv dt{color:var(--dim);font-size:12px}
  dl.kv dd{margin:0;word-break:break-all;font-size:12.5px}
  .muted{color:var(--dim)}
  .hint{border:1px dashed var(--line2);padding:10px 12px;color:var(--dim);font-size:12px}
  .hint code{color:var(--cyan);background:#0d141b;padding:1px 5px;border-radius:2px}
  ul.list{margin:0;padding:0;list-style:none}
  ul.list li{display:flex;gap:8px;padding:6px 0;border-bottom:1px solid #131a23;font-size:12.5px}
  ul.list li:last-child{border-bottom:none}
  ul.list li .txt{flex:1}
  ul.list li .txt em{display:block;color:var(--dim);font-style:normal;font-size:11.5px}
  .badge{flex:0 0 auto;font-size:10.5px;letter-spacing:.06em;padding:1px 6px;height:16px;
    border-radius:2px;border:1px solid var(--line2);color:var(--dim);margin-top:2px}
  .badge.Fatal{color:var(--red);border-color:#5a2626;background:#1a0d0d}
  .badge.Warn{color:var(--amber);border-color:#54411c;background:#161006}
  .badge.Info{color:var(--cyan);border-color:#1c4742;background:#081514}
  .badge.Ok{color:var(--green);border-color:#1f4730;background:#08150d}
  .calc{display:flex;flex-wrap:wrap;gap:10px 16px;margin-bottom:12px}
  .calc label{display:flex;flex-direction:column;gap:4px;font-size:11.5px;color:var(--dim)}
  .calc select,.calc input{background:#0e141c;color:var(--fg);border:1px solid var(--line2);
    border-radius:2px;padding:4px 6px;font-family:inherit;font-size:12.5px;min-width:120px}
  .calc input{min-width:88px}
  .calc select:focus,.calc input:focus{outline:none;border-color:var(--cyan)}
  .bout{display:grid;grid-template-columns:1fr 1fr;gap:6px 14px;font-size:12.5px}
  .bout div span{color:var(--dim)}
  .bout .wide{grid-column:1 / -1}
  .verdict{font-size:15px;font-weight:600;letter-spacing:.05em}
  .verdict.bad{color:var(--red)}
  .verdict.tight{color:var(--amber)}
  .verdict.ok{color:var(--green)}
  .verdict.good{color:var(--cyan)}
  .srcnote{margin-top:12px;padding-top:8px;border-top:1px solid #131a23;
    color:var(--dim);font-size:11px;display:flex;justify-content:space-between;gap:8px}
  ol.advice{margin:0;padding-left:20px}
  ol.advice li{padding:3px 0;font-size:12.5px}
  ol.advice li::marker{color:var(--cyan)}
  #down{position:fixed;inset:0;display:none;align-items:center;justify-content:center;
    background:rgba(4,6,9,.88);z-index:20;flex-direction:column;gap:10px;text-align:center;padding:24px}
  #down strong{color:var(--red);font-size:20px;letter-spacing:.14em}
  #down span{color:var(--dim);font-size:12px;max-width:520px}
  body.offline main{filter:grayscale(1) opacity(.35)}
</style>
</head>
<body>
<header>
  <h1>MEMCTL · 本机监控</h1>
  <span class="meta" id="clock">…</span>
  <span class="meta" id="host"></span>
  <span class="src">与 memctl budget 同源 · 每秒刷新</span>
</header>

<main>
  <section class="card" id="card-mem">
    <h2>内存</h2>
    <div class="barline">
      <div class="row"><span>物理内存</span><b id="physTxt">—</b></div>
      <div class="bar" id="physBar"><i></i></div>
    </div>
    <div class="barline">
      <div class="row"><span>提交内存</span><b id="commitTxt">—</b></div>
      <div class="bar" id="commitBar"><i></i></div>
    </div>
    <dl class="kv">
      <dt>可用物理</dt><dd id="memAvail">—</dd>
      <dt>提交余量</dt><dd id="memFree">—</dd>
      <dt>意图</dt><dd id="memIntent">—</dd>
    </dl>
  </section>

  <section class="card" id="card-phase">
    <h2>阶段</h2>
    <div class="phase idle" id="phaseText">读取中…</div>
    <div class="why" id="phaseWhy">—</div>
  </section>

  <section class="card" id="card-ae">
    <h2>After Effects</h2>
    <div id="aeBody">
      <dl class="kv">
        <dt>版本</dt><dd id="aeVersion">—</dd>
        <dt>进程</dt><dd id="aeProcs">—</dd>
        <dt>常驻</dt><dd id="aeWs">—</dd>
        <dt>私有</dt><dd id="aePriv">—</dd>
        <dt>并发渲染</dt><dd id="aeMfr">—</dd>
        <dt>磁盘缓存</dt><dd id="aeCache">—</dd>
        <dt>安装目录</dt><dd id="aeInstall">—</dd>
      </dl>
    </div>
    <div class="hint" id="aeHint" style="display:none">
      未检测到 AE。<br>
      如果它装在非默认目录（绿色版/特殊版本），请用 <code>memctl detect</code> 扫描一遍，
      再用 <code>memctl config --ae-root &lt;路径&gt;</code> 指定安装根目录。
    </div>
  </section>

  <section class="card" id="card-guard">
    <h2>体检</h2>
    <dl class="kv" style="margin-bottom:10px">
      <dt>结论</dt><dd id="guardConc">—</dd>
      <dt>等级</dt><dd id="guardCounts" class="muted">—</dd>
    </dl>
    <ul class="list" id="guardList"></ul>
  </section>

  <section class="card span2" id="card-budget">
    <h2>预算计算器</h2>
    <div class="calc">
      <label>分辨率
        <select id="res"></select>
      </label>
      <label>位深
        <select id="depth">
          <option value="8">8 bpc（默认，最省）</option>
          <option value="16">16 bpc（每像素翻倍）</option>
          <option value="32">32 bpc（再翻倍）</option>
        </select>
      </label>
      <label>图层数
        <input id="layers" type="number" min="1" max="500" step="1" value="40">
      </label>
    </div>
    <div class="bout" id="bout">
      <div><span>单帧体积</span> <b id="bFrame">—</b></div>
      <div><span>可缓存</span> <b id="bSecs">—</b></div>
      <div><span>可用内存</span> <b id="bAvail">—</b></div>
      <div><span>建议预览</span> <b id="bDiv">—</b></div>
      <div><span>建议并发</span> <b id="bFrames">—</b></div>
      <div><span>评估</span> <b class="verdict" id="bVerdict">—</b></div>
      <div class="wide muted" id="bNote"></div>
    </div>
    <div class="srcnote">
      <span>单帧 = 宽 × 高 × 位深字节数（精确）；可缓存秒数是量级估算。</span>
      <span>与 memctl budget 同源</span>
    </div>
  </section>

  <section class="card span2" id="card-advice">
    <h2>建议（按收益排序）</h2>
    <ol class="advice" id="adviceList"><li class="muted">—</li></ol>
  </section>
</main>

<div id="down">
  <strong>服务已停止</strong>
  <span id="err">面板后台没有响应。重新在终端执行 <code>memctl ui</code> 即可恢复。</span>
</div>

<script>
(function(){
  var RES = [
    { w:1920, h:1080, label:"1080p 横屏 1920×1080" },
    { w:2560, h:1440, label:"2.5K 横屏 2560×1440" },
    { w:3840, h:2160, label:"4K 横屏 3840×2160" },
    { w:1080, h:1920, label:"1080p 竖屏 1080×1920" }
  ];

  var $ = function(id){ return document.getElementById(id); };
  var last = null;
  var down = false;
  var timer = null;

  function txt(id, v){ var e = $(id); if (e) e.textContent = v; }

  function loadRes(){
    var sel = $("res");
    for (var i = 0; i < RES.length; i++){
      var o = document.createElement("option");
      o.value = String(i);
      o.textContent = RES[i].label;
      sel.appendChild(o);
    }
    sel.value = "0";
  }

  function setBar(barId, pct, hot, text){
    var bar = $(barId);
    var fill = bar.querySelector("i");
    var v = Math.max(0, Math.min(100, pct));
    fill.style.width = v.toFixed(1) + "%";
    if (hot) bar.classList.add("hot"); else bar.classList.remove("hot");
    txt(barId.replace("Bar", "Txt"), text);
  }

  function setDown(v, msg){
    down = v;
    $("down").style.display = v ? "flex" : "none";
    document.body.classList.toggle("offline", v);
    if (v && msg) txt("err", msg);
  }

  function renderGuard(g){
    txt("guardConc", g.conclusion);
    txt("guardCounts", "致命 " + g.fatal + " · 警告 " + g.warn + " · 参考 " + g.info + " · 正常 " + g.ok);
    var ul = $("guardList");
    ul.innerHTML = "";
    for (var i = 0; i < g.items.length; i++){
      var it = g.items[i];
      var li = document.createElement("li");

      var b = document.createElement("span");
      b.className = "badge " + it.level;
      b.textContent = it.levelText;
      li.appendChild(b);

      var box = document.createElement("span");
      box.className = "txt";
      var t = document.createElement("span");
      t.textContent = it.title + (it.fix ? "  · 可自动修复" : "");
      box.appendChild(t);
      var a = document.createElement("em");
      a.textContent = it.actual;
      box.appendChild(a);
      if (it.advice){
        var ad = document.createElement("em");
        ad.textContent = "建议　" + it.advice;
        box.appendChild(ad);
      }
      li.appendChild(box);
      ul.appendChild(li);
    }
    if (g.items.length === 0){
      var li0 = document.createElement("li");
      li0.className = "muted";
      li0.textContent = "还没有体检结果。";
      ul.appendChild(li0);
    }
  }

  function renderAdvice(list){
    var ol = $("adviceList");
    ol.innerHTML = "";
    for (var i = 0; i < list.length; i++){
      var li = document.createElement("li");
      li.textContent = list[i];
      ol.appendChild(li);
    }
    if (!list.length){
      var li0 = document.createElement("li");
      li0.className = "muted";
      li0.textContent = "目前没有需要处理的事项。";
      ol.appendChild(li0);
    }
  }

  // 与 Core/Budget.cs 逐行对应。availableGB 也在这里重算，
  // 这样内存总量变化时页面不会拿一份过期的"可用内存"去算。
  function budget(w, h, depth, layers, k){
    var bpp = 4 * (depth / 8);
    var total = k.totalGB;
    var reserve = Math.max(k.reserveFloorGB, total * 0.18);
    var avail = Math.max(2.0, Math.min(total - reserve, total * 0.70));
    var frameMB = w * h * bpp / 1048576;
    var ratio = Math.min(0.78, Math.max(0.30, 0.78 - layers * 0.004));
    var frames = avail * 1024 * ratio / frameMB;
    var secs = frames / (k.fps > 0 ? k.fps : 30);

    var px = w * h;
    var div = 1;
    if (px >= 7464960) div = avail < 12 ? 4 : 2;
    else if (px >= 1866240) div = avail < 8 ? 2 : 1;
    else if (px >= 829440) div = avail < 6 ? 2 : 1;

    var f = Math.max(2, Math.floor(k.cpu / 4));
    if (avail < 8) f = Math.min(f, 4);
    if (avail < 6) f = Math.min(f, 3);
    f = Math.min(f, Math.max(2, k.maxConcurrentFrames));

    var verdict = secs < 8 ? "严重超预算" : secs < 25 ? "吃紧" : secs < 90 ? "可用" : "宽裕";
    if (verdict === "严重超预算") f = Math.min(f, 2);
    else if (verdict === "吃紧") f = Math.min(f, 3);

    return { bpp:bpp, reserve:reserve, avail:avail, frameMB:frameMB, ratio:ratio,
             frames:frames, secs:secs, div:div, f:f, verdict:verdict };
  }

  function renderBudget(){
    if (!last) return;
    var k = last.budget;
    var idx = parseInt($("res").value || "0", 10);
    var r = RES[idx] || RES[0];
    var depth = parseInt($("depth").value, 10);
    var layers = parseInt($("layers").value, 10);
    if (!(layers > 0)) layers = 40;

    var b = budget(r.w, r.h, depth, layers, k);

    txt("bFrame", b.frameMB.toFixed(1) + " MB");
    txt("bSecs", Math.round(b.frames) + " 帧 / " + Math.round(b.secs) + " 秒");
    txt("bAvail", b.avail.toFixed(1) + " GB（系统留 " + b.reserve.toFixed(1) + " GB）");
    txt("bDiv", "1/" + b.div + " 分辨率");
    txt("bFrames", b.f + " 路");

    var v = $("bVerdict");
    v.textContent = b.verdict;
    v.className = "verdict " + (b.verdict === "严重超预算" ? "bad" : b.verdict === "吃紧" ? "tight" : b.verdict === "可用" ? "ok" : "good");

    var over = b.secs < 8;
    $("bFrame").style.color = over ? "#ef5b5b" : "";
    $("bSecs").style.color = over ? "#ef5b5b" : "";

    txt("bNote", over
      ? "这一档连 8 秒预览缓存都放不下。至少把并发压到 " + b.f + " 路，并考虑改成 1/" + Math.max(b.div, 2) + " 预览分辨率或降回 8bpc。"
      : "按 " + layers + " 层估算，单帧 " + b.frameMB.toFixed(1) + " MB，1 秒约需 " + (b.frameMB * k.fps).toFixed(0) + " MB。");
  }

  function render(d){
    last = d;
    setDown(false);
    txt("clock", d.time);
    txt("host", d.host);

    var m = d.mem;
    setBar("physBar", m.physPct, m.physPct >= 90,
      m.usedGB.toFixed(1) + " / " + m.totalGB.toFixed(1) + " GB · " + m.physPct.toFixed(1) + "%");
    setBar("commitBar", m.commitPct, m.commitPct >= 90,
      m.commitUsedGB.toFixed(1) + " / " + m.commitLimitGB.toFixed(1) + " GB · " + m.commitPct.toFixed(1) + "%");
    txt("memAvail", m.availGB.toFixed(2) + " GB");
    txt("memFree", m.commitFreeGB.toFixed(2) + " GB" + (m.commitPct >= 90 ? "　提交已过 90%，随时可能杀进程" : ""));
    txt("memIntent", d.phase.intent);

    var p = d.phase;
    var pe = $("phaseText");
    pe.textContent = p.text;
    pe.className = "phase " + p.key;
    txt("phaseWhy", p.editor ? ("对象 " + p.editor + " · " + p.why) : p.why);

    var ae = d.ae;
    txt("aeVersion", ae.found ? ("AE " + (ae.version || "版本未知")) : "未检测到");
    txt("aeProcs", ae.found ? (ae.procs + " 个 AfterFX 进程") : "—");
    txt("aeWs", ae.procs > 0 ? ae.wsMB.toFixed(0) + " MB" : "—");
    txt("aePriv", ae.procs > 0 ? ae.privMB.toFixed(0) + " MB" : "—");
    txt("aeMfr", ae.mfrOn ? ("开启 · " + ae.mfr + " · 预留 CPU " + ae.reserveCpu) : ("关闭 · 预留 CPU " + ae.reserveCpu));
    txt("aeCache", ae.cacheDir
      ? (ae.cacheDir + (ae.cacheMaxGB ? "（上限 " + ae.cacheMaxGB + " GB）" : "") +
         (ae.cacheFreeGB >= 0 ? " · 盘剩 " + ae.cacheFreeGB.toFixed(1) + " GB" : ""))
      : "偏好里没有磁盘缓存项");
    txt("aeInstall", ae.install || "未知（用 memctl detect 扫一遍）");
    $("aeHint").style.display = ae.found ? "none" : "block";

    renderGuard(d.guard);
    renderBudget();
    renderAdvice(d.advice || []);
  }

  async function tick(){
    try {
      var r = await fetch("/api/state", { cache: "no-store" });
      if (!r.ok) throw new Error("HTTP " + r.status);
      var d = await r.json();
      if (d.error) throw new Error(d.error);
      render(d);
    } catch (e) {
      // 后台没了就明说，别留一个停住的页面让人以为数据还在更新
      setDown(true, "面板后台没有响应（" + (e && e.message ? e.message : e) + "）。重新在终端执行 memctl ui 即可恢复。");
    } finally {
      clearTimeout(timer);
      timer = setTimeout(tick, 1000);
    }
  }

  loadRes();
  $("res").addEventListener("change", renderBudget);
  $("depth").addEventListener("change", renderBudget);
  $("layers").addEventListener("input", renderBudget);
  tick();
})();
</script>
</body>
</html>
""";
}
