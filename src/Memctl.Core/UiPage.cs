namespace memctl.Core;

/// <summary>
/// 面板页面。整页内嵌在这里：不引 CDN、不引外部 CSS/JS，
/// 断网、内网、离线机器上打开也一模一样。
///
/// 页面只做两件事：把 /api/state 的数字画出来，以及在浏览器里重算预算。
/// 预算公式必须与 Core 的 Budget 逐行对应——系数一旦两处不一致，
/// 面板和命令行就会给出不同结论，那比没有面板更糟。
///
/// 视觉上刻意保持朴素：白底、系统字体、低饱和强调色、单一纵向流。
/// 这类面板用户是「扫一眼确认状态」，元素越少越快，不需要装饰。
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
    --bg:#f2f4f7; --card:#ffffff; --line:#e3e6ea; --line2:#eef0f3;
    --fg:#22262b; --dim:#6b7280; --mute:#9aa3ad;
    --blue:#3b82f6; --blue-soft:#eff5ff;
    --green:#18a058; --green-soft:#eefaf3;
    --amber:#c77c12; --amber-soft:#fdf6e9;
    --red:#d94a4a; --red-soft:#fdf0f0;
  }
  *{box-sizing:border-box}
  html,body{margin:0;background:var(--bg);color:var(--fg);
    font-family:-apple-system,BlinkMacSystemFont,"Segoe UI","Microsoft YaHei UI",
      "PingFang SC","Hiragino Sans GB",sans-serif;
    font-size:13.5px;line-height:1.62;-webkit-font-smoothing:antialiased}
  body{padding:0 0 48px}

  header{background:var(--card);border-bottom:1px solid var(--line);
    position:sticky;top:0;z-index:6}
  .hwrap{max-width:880px;margin:0 auto;padding:14px 24px;
    display:flex;align-items:center;gap:14px;flex-wrap:wrap}
  .hwrap h1{margin:0;font-size:15px;font-weight:600;letter-spacing:0}
  .hwrap h1 span{color:var(--mute);font-weight:400;font-size:13.5px;margin-left:6px}
  .hmeta{margin-left:auto;display:flex;align-items:center;gap:14px;
    color:var(--mute);font-size:12.5px}
  .hmeta b{font-weight:400;color:var(--dim)}

  main{max-width:880px;margin:0 auto;padding:20px 24px 0;
    display:flex;flex-direction:column;gap:14px}

  .card{background:var(--card);border:1px solid var(--line);border-radius:10px;
    padding:18px 20px;box-shadow:0 1px 3px rgba(16,24,40,.06)}
  .card > h2{margin:0 0 14px;font-size:13px;font-weight:600;color:var(--fg)}
  .card > h2 .sub{font-weight:400;color:var(--mute);margin-left:8px;font-size:12.5px}

  .barline{margin-bottom:14px}
  .barline:last-of-type{margin-bottom:12px}
  .barline .row{display:flex;justify-content:space-between;align-items:baseline;
    gap:10px;margin-bottom:6px;font-size:13px}
  .barline .row span{color:var(--dim)}
  .barline .row b{font-weight:500;color:var(--fg);font-variant-numeric:tabular-nums}
  .bar{height:6px;background:var(--line2);border-radius:99px;overflow:hidden}
  .bar > i{display:block;height:100%;width:0;background:var(--blue);
    border-radius:99px;transition:width .4s ease}
  .bar.hot > i{background:var(--red)}

  .kv{display:grid;grid-template-columns:88px 1fr;gap:7px 14px;margin:0}
  .kv dt{color:var(--mute);font-size:12.5px}
  .kv dd{margin:0;word-break:break-all;font-variant-numeric:tabular-nums}

  .phaseRow{display:flex;align-items:center;gap:9px;margin-bottom:6px}
  .dot{width:8px;height:8px;border-radius:99px;background:var(--mute);flex:0 0 auto}
  .dot.idle{background:var(--mute)}
  .dot.launching{background:var(--amber)}
  .dot.steady{background:var(--green)}
  .dot.caching{background:var(--blue)}
  .dot.rendering{background:var(--red)}
  .phase{font-size:16px;font-weight:600;letter-spacing:0}
  .why{color:var(--dim);font-size:12.5px}

  ul.list{margin:0;padding:0;list-style:none}
  ul.list li{display:flex;gap:10px;padding:9px 0;border-bottom:1px solid var(--line2)}
  ul.list li:last-child{border-bottom:none;padding-bottom:0}
  ul.list li:first-child{padding-top:0}
  ul.list li .txt{flex:1;min-width:0}
  ul.list li .txt em{display:block;color:var(--dim);font-style:normal;font-size:12.5px;margin-top:2px}

  .badge{flex:0 0 auto;font-size:12px;padding:1px 8px;height:20px;line-height:18px;
    border-radius:99px;background:var(--line2);color:var(--dim);margin-top:1px}
  .badge.Fatal{background:var(--red-soft);color:var(--red)}
  .badge.Warn{background:var(--amber-soft);color:var(--amber)}
  .badge.Info{background:var(--blue-soft);color:var(--blue)}
  .badge.Ok{background:var(--green-soft);color:var(--green)}

  .calc{display:flex;flex-wrap:wrap;gap:14px 18px;margin-bottom:16px}
  .calc label{display:flex;flex-direction:column;gap:6px;font-size:12.5px;color:var(--dim)}
  .calc select,.calc input{background:#fff;color:var(--fg);border:1px solid #dcdfe3;
    border-radius:7px;padding:6px 10px;font-family:inherit;font-size:13px;min-width:132px}
  .calc input{min-width:96px}
  .calc select:focus,.calc input:focus{outline:none;border-color:var(--blue);
    box-shadow:0 0 0 3px rgba(59,130,246,.12)}

  .bout{display:grid;grid-template-columns:repeat(2,1fr);gap:10px 22px;font-size:13px}
  .bout div{display:flex;justify-content:space-between;gap:10px;
    padding-bottom:8px;border-bottom:1px solid var(--line2)}
  .bout div span{color:var(--mute)}
  .bout div b{font-weight:500;font-variant-numeric:tabular-nums;text-align:right}
  .bout .wide{grid-column:1 / -1;display:block;border-bottom:none;padding-bottom:0;
    color:var(--dim);font-size:12.5px}
  .verdict{font-weight:600}
  .verdict.bad{color:var(--red)}
  .verdict.tight{color:var(--amber)}
  .verdict.ok{color:var(--green)}
  .verdict.good{color:var(--blue)}

  .srcnote{margin-top:14px;padding-top:12px;border-top:1px solid var(--line2);
    color:var(--mute);font-size:12px;display:flex;justify-content:space-between;
    gap:10px;flex-wrap:wrap}

  ol.advice{margin:0;padding-left:18px;color:var(--fg)}
  ol.advice li{padding:4px 0}
  ol.advice li::marker{color:var(--mute)}

  .hint{background:#fbfbfc;border:1px solid var(--line);border-radius:8px;
    padding:12px 14px;color:var(--dim);font-size:12.5px;margin-top:4px}
  .hint code{background:var(--line2);color:var(--fg);padding:1px 6px;border-radius:5px;
    font-family:ui-monospace,Consolas,monospace;font-size:12px}
  .muted{color:var(--mute)}

  #down{position:fixed;inset:0;display:none;align-items:center;justify-content:center;
    background:rgba(246,247,249,.94);z-index:20;flex-direction:column;gap:8px;
    text-align:center;padding:24px}
  #down strong{color:var(--fg);font-size:16px;font-weight:600}
  #down span{color:var(--dim);font-size:12.5px;max-width:520px;line-height:1.7}
  body.offline main{opacity:.35}

  @media (max-width:640px){
    .hwrap,main{padding-left:16px;padding-right:16px}
    .bout{grid-template-columns:1fr}
    .kv{grid-template-columns:80px 1fr}
  }
</style>
</head>
<body>
<header>
  <div class="hwrap">
    <h1>memctl<span>本机面板</span></h1>
    <div class="hmeta">
      <b id="clock">…</b>
      <b id="host"></b>
      <span>每秒刷新</span>
    </div>
  </div>
</header>

<main>
  <section class="card" id="card-mem">
    <h2>内存 <span class="sub" id="memIntent"></span></h2>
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
    </dl>
  </section>

  <section class="card" id="card-phase">
    <h2>当前阶段</h2>
    <div class="phaseRow">
      <span class="dot idle" id="phaseDot"></span>
      <span class="phase" id="phaseText">读取中…</span>
    </div>
    <div class="why" id="phaseWhy">—</div>
  </section>

  <section class="card" id="card-ae">
    <h2>After Effects</h2>
    <div id="aeBody">
      <dl class="kv">
        <dt>版本</dt><dd id="aeVersion">—</dd>
        <dt>进程</dt><dd id="aeProcs">—</dd>
        <dt>常驻内存</dt><dd id="aeWs">—</dd>
        <dt>私有内存</dt><dd id="aePriv">—</dd>
        <dt>并发渲染</dt><dd id="aeMfr">—</dd>
        <dt>磁盘缓存</dt><dd id="aeCache">—</dd>
        <dt>安装目录</dt><dd id="aeInstall">—</dd>
      </dl>
    </div>
    <div class="hint" id="aeHint" style="display:none">
      未检测到 AE。如果它装在非默认目录（绿色版或特殊版本），先运行
      <code>memctl detect</code> 扫描，再用 <code>memctl config --ae-root &lt;路径&gt;</code> 指定安装根目录。
    </div>
  </section>

  <section class="card" id="card-guard">
    <h2>崩溃与稳定性体检 <span class="sub" id="guardCounts"></span></h2>
    <div class="why" id="guardConc" style="margin-bottom:12px">—</div>
    <ul class="list" id="guardList"></ul>
  </section>

  <section class="card" id="card-budget">
    <h2>内存预算</h2>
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
      <div><span>单帧体积</span><b id="bFrame">—</b></div>
      <div><span>可缓存</span><b id="bSecs">—</b></div>
      <div><span>可用内存</span><b id="bAvail">—</b></div>
      <div><span>建议预览</span><b id="bDiv">—</b></div>
      <div><span>建议并发</span><b id="bFrames">—</b></div>
      <div><span>评估</span><b class="verdict" id="bVerdict">—</b></div>
      <div class="wide" id="bNote"></div>
    </div>
    <div class="srcnote">
      <span>单帧 = 宽 × 高 × 位深字节数（精确）；可缓存秒数是量级估算</span>
      <span>与 memctl budget 同源</span>
    </div>
  </section>

  <section class="card" id="card-advice">
    <h2>建议</h2>
    <ol class="advice" id="adviceList"><li class="muted">—</li></ol>
  </section>
</main>

<div id="down">
  <strong>面板后台已停止</strong>
  <span id="err">没有收到响应。重新在终端执行 memctl ui 即可恢复。</span>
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
      t.textContent = it.title + (it.fix ? "（可自动修复）" : "");
      box.appendChild(t);
      var a = document.createElement("em");
      a.textContent = it.actual;
      box.appendChild(a);
      if (it.advice){
        var ad = document.createElement("em");
        ad.textContent = "建议 " + it.advice;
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
    $("bFrame").style.color = over ? "#d94a4a" : "";
    $("bSecs").style.color = over ? "#d94a4a" : "";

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
      m.usedGB.toFixed(1) + " / " + m.totalGB.toFixed(1) + " GB · " + m.physPct.toFixed(0) + "%");
    setBar("commitBar", m.commitPct, m.commitPct >= 90,
      m.commitUsedGB.toFixed(1) + " / " + m.commitLimitGB.toFixed(1) + " GB · " + m.commitPct.toFixed(0) + "%");
    txt("memAvail", m.availGB.toFixed(2) + " GB");
    txt("memFree", m.commitFreeGB.toFixed(2) + " GB" + (m.commitPct >= 90 ? "　提交已过 90%，随时可能杀进程" : ""));
    txt("memIntent", d.phase.intent);

    var p = d.phase;
    var pe = $("phaseText");
    // 阶段是按内存行为判的，可能落在别的剪辑软件上（比如剪映在渲染）。
    // 不是 AfterFX 时把对象写进标题，否则用户会以为是 AE 在渲染。
    var isAe = p.editor && p.editor.toLowerCase() === "afterfx";
    pe.textContent = (p.editor && !isAe) ? (p.text + "（" + p.editor + "）") : p.text;
    $("phaseDot").className = "dot " + p.key;
    txt("phaseWhy", (isAe ? "对象 AfterFX · " : "") + p.why);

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
      setDown(true, "没有收到响应（" + (e && e.message ? e.message : e) + "）。重新在终端执行 memctl ui 即可恢复。");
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
