namespace WebOverlay.GameTest
{
    /// <summary>
    /// SPT 5.0 only. The pages of the in-game engine test. Plain HTML without
    /// external resources, so that what a run shows depends on the library and
    /// the game's browser alone.
    /// </summary>
    internal static class InGameTestPage
    {
        /// <summary>The interactive page of the panels and the detached overlay.</summary>
        internal static string Test() => TestMarkup + "<script>" + LogScript + TestScript + "</script>\n<script>"
            + SelftestScript + "</script>\n";

        /// <summary>A page whose policy allows inline scripts and forbids eval, for the csp command.</summary>
        internal static string Csp() => CspMarkup + "<script>" + CspScript + "</script>\n";

        /// <summary>The see-through page of the full-screen HUD.</summary>
        internal static string Hud() => HudMarkup + "<script>" + LogScript + HudScript + "</script>\n<script>"
            + SelftestScript + "</script>\n";

        // No HTML comment in any of these texts: the large page test counts the
        // characters of all comments the page sees and expects only its own.
        private const string TestMarkup = @"<!doctype html>
<meta charset='utf-8'>
<title>in-game test</title>
<style>
  * { box-sizing:border-box; }
  html, body { margin:0; padding:0; width:100%; height:100%; overflow:hidden; }
  body { background:#171816; color:#e4e1d2; font:16px 'Segoe UI',system-ui,sans-serif;
         display:flex; flex-direction:column; padding:14px; }
  h1 { color:#c2ad6d; font-size:20px; margin:0 0 10px; }
  .cols { display:flex; gap:12px; flex:1; min-height:0; }
  .col { flex:1; min-width:0; min-height:0; border:1px solid #5b543c; border-radius:8px; padding:10px; overflow:hidden; }
  .row { margin:0 0 6px; white-space:nowrap; }
  .row b { color:#8fd19c; }
  input, button { font:inherit; color:#e4e1d2; background:#262824; border:1px solid #8a7d55; border-radius:6px; }
  input[type=text] { width:100%; padding:6px 8px; }
  input[type=range] { width:100%; }
  button { padding:8px 18px; margin:6px 8px 6px 0; cursor:pointer; }
  button:hover { background:#3a3d35; }
  #list { overflow-y:scroll; }
  #list div { padding:5px 4px; border-bottom:1px solid #33352e; }
  #host, #answer { color:#8fd19c; word-break:break-all; }
</style>
<body>
<h1>WebOverlay in-game test</h1>
<div class='cols'>
  <div class='col'>
    <div class='row'>clicks <b id='clicks'>0</b></div>
    <div class='row'>mouse down <b id='downs'>0</b></div>
    <div class='row'>mouse up <b id='ups'>0</b></div>
    <div class='row'>pointer <b id='pointer'>-</b></div>
    <div class='row'>wheel <b id='wheel'>0</b></div>
    <div class='row'>key down <b id='keys'>0</b></div>
    <div class='row'>key up <b id='keyups'>0</b></div>
    <div class='row'>visibility <b id='visibility'>-</b></div>
    <div class='row'>frames per second <b id='rate'>-</b></div>
  </div>
  <div class='col'>
    <input type='text' id='field' placeholder='type here'>
    <div class='row'>slider <b id='slidervalue'>50</b></div>
    <input type='range' id='slider' min='0' max='100' value='50'>
    <div><button id='post'>post</button><button id='request'>request</button></div>
    <div>answer: <span id='answer'>-</span></div>
    <div>last host message: <span id='host'>-</span></div>
  </div>
  <div class='col' id='list'></div>
</div>
";

        private const string HudMarkup = @"<!doctype html>
<meta charset='utf-8'>
<title>in-game test hud</title>
<style>
  html, body { margin:0; padding:0; width:100%; height:100%; overflow:hidden; background:transparent; }
  body { font:16px 'Segoe UI',system-ui,sans-serif; color:#e4e1d2; }
  .corner { position:fixed; width:40px; height:40px; background:rgba(194,173,109,0.85); color:#10110d;
            font-weight:bold; text-align:center; line-height:40px; }
  #info { position:fixed; top:56px; left:50%; transform:translateX(-50%); padding:8px 16px; white-space:nowrap;
          background:rgba(16,17,13,0.74); border:1px solid rgba(194,173,109,0.35); border-radius:8px; }
  #info b { color:#8fd19c; }
</style>
<body>
<div class='corner' style='top:0;left:0'>TL</div>
<div class='corner' style='top:0;right:0'>TR</div>
<div class='corner' style='bottom:0;left:0'>BL</div>
<div class='corner' style='bottom:0;right:0'>BR</div>
<div id='info'>host frame <b id='frame'>-</b> | page frames per second <b id='rate'>-</b> | received <b id='count'>0</b></div>
";

        private const string CspMarkup = @"<!doctype html>
<meta charset='utf-8'>
<meta http-equiv='Content-Security-Policy' content=""script-src 'unsafe-inline'"">
<title>in-game test csp</title>
<style>
  html, body { margin:0; padding:14px; background:#171816; color:#e4e1d2; font:16px 'Segoe UI',system-ui,sans-serif; }
</style>
<body>
<h1>WebOverlay in-game test: a page without eval</h1>
";

        // The counter that the scripts of the csp command increment, and its
        // report: the tag asked with, the count, and what eval does here.
        private const string CspScript = @"
var igtCount = 0, igtEval = 'allowed';
try { eval('1'); } catch (e) { igtEval = 'refused'; }
if (window.overlay) window.overlay.on('st.csp-count', function (tag) {
  window.overlay.send('st.csp-count', tag + '|' + window.igtCount + '|' + igtEval);
});
";

        // Lines for the BepInEx log, at most about ten a second, and the frame
        // counter both pages show.
        private const string LogScript = @"
var logWindow = 0, logUsed = 0, logDropped = 0;
function send(channel, payload) { if (window.overlay) window.overlay.send(channel, payload); }
function note(text) {
  var now = Date.now();
  if (now - logWindow >= 1000) {
    logWindow = now;
    logUsed = 0;
    if (logDropped) { logUsed = 1; send('log', logDropped + ' lines were held back'); logDropped = 0; }
  }
  if (logUsed >= 10) { logDropped++; return; }
  logUsed++;
  send('log', text);
}
function el(id) { return document.getElementById(id); }
var rate = 0, rafCount = 0, rateSince = 0, rafHandle = 0, rateTimer = null;
function countFrame() { rafCount++; rafHandle = requestAnimationFrame(countFrame); }
function showRate() {
  var now = performance.now();
  rate = Math.round(rafCount * 1000 / (now - rateSince));
  rafCount = 0;
  rateSince = now;
  el('rate').textContent = rate;
}
function startRate() {
  if (rateTimer !== null) return;
  rafCount = 0;
  rateSince = performance.now();
  rafHandle = requestAnimationFrame(countFrame);
  rateTimer = setInterval(showRate, 1000);
}
function stopRate() {
  if (rateTimer === null) return;
  cancelAnimationFrame(rafHandle);
  clearInterval(rateTimer);
  rateTimer = null;
  el('rate').textContent = '-';
}
startRate();
";

        private const string TestScript = @"
var clicks = 0, downs = 0, ups = 0, wheels = 0, keys = 0, keyups = 0, posts = 0, requests = 0;
var list = el('list');
for (var i = 1; i <= 200; i++) {
  var row = document.createElement('div');
  row.textContent = 'list row ' + i;
  list.appendChild(row);
}
function visibility() { el('visibility').textContent = document.visibilityState; }
visibility();
document.addEventListener('visibilitychange', function () { visibility(); note('visibility ' + document.visibilityState); });
function at(e) { return Math.round(e.clientX) + ',' + Math.round(e.clientY); }
document.addEventListener('click', function (e) {
  el('clicks').textContent = ++clicks;
  if (clicks === 1) note('first click at ' + at(e));
}, true);
document.addEventListener('mousedown', function (e) {
  el('downs').textContent = ++downs + ' (button ' + e.button + ')';
  note('mousedown button=' + e.button + ' at ' + at(e));
}, true);
document.addEventListener('mouseup', function (e) {
  el('ups').textContent = ++ups + ' (button ' + e.button + ')';
  note('mouseup button=' + e.button + ' at ' + at(e));
}, true);
document.addEventListener('mousemove', function (e) { el('pointer').textContent = at(e); }, true);
document.addEventListener('contextmenu', function (e) { e.preventDefault(); }, true);
document.addEventListener('wheel', function (e) {
  el('wheel').textContent = ++wheels + ' (deltaY ' + Math.round(e.deltaY) + ')';
  note('wheel deltaX=' + Math.round(e.deltaX) + ' deltaY=' + Math.round(e.deltaY) + ' at ' + at(e));
}, { capture: true, passive: true });
document.addEventListener('keydown', function (e) {
  el('keys').textContent = ++keys + ' (' + e.key + ')';
  note('keydown key=' + e.key + ' code=' + e.code + (e.ctrlKey ? ' ctrl' : '') + (e.altKey ? ' alt' : '')
    + (e.shiftKey ? ' shift' : ''));
}, true);
document.addEventListener('keyup', function (e) {
  el('keyups').textContent = ++keyups + ' (' + e.key + ')';
  note('keyup key=' + e.key);
}, true);
el('field').addEventListener('input', function () { note('field value=' + el('field').value); });
el('slider').addEventListener('input', function () {
  el('slidervalue').textContent = el('slider').value;
  note('slider value=' + el('slider').value);
});
var scrollTimer = 0;
list.addEventListener('scroll', function () {
  if (scrollTimer) return;
  scrollTimer = setTimeout(function () { scrollTimer = 0; note('list scrollTop=' + Math.round(list.scrollTop)); }, 300);
});
el('post').addEventListener('click', function () { send('button', 'post ' + (++posts)); });
el('request').addEventListener('click', function () {
  if (!window.overlay) return;
  el('answer').textContent = '...';
  window.overlay.request('ask', 'from the page ' + (++requests)).then(function (answer) {
    el('answer').textContent = String(answer);
    note('request answer=' + answer);
  });
});
if (window.overlay) window.overlay.on('host', function (v) { el('host').textContent = v; note('host message=' + v); });
window.chrome && window.chrome.webview && window.chrome.webview.addEventListener('message', function (e) {
  var text = String(e.data);
  if (text.indexOf('st.') === 0) el('host').textContent = text;
});
setInterval(function () { note('status frames=' + rate + '/s visibility=' + document.visibilityState); }, 5000);
function centre(id) {
  var box = el(id).getBoundingClientRect();
  return Math.round(box.left + box.width / 2) + ',' + Math.round(box.top + box.height / 2);
}
setTimeout(function () {
  note('layout inner=' + innerWidth + 'x' + innerHeight + ' dpr=' + devicePixelRatio + ' post=' + centre('post')
    + ' request=' + centre('request') + ' field=' + centre('field') + ' slider=' + centre('slider')
    + ' list=' + centre('list'));
}, 500);
";

        private const string HudScript = @"
var received = 0;
if (window.overlay) window.overlay.on('frame', function (v) {
  el('frame').textContent = v;
  el('count').textContent = ++received;
});
if (window.overlay) window.overlay.on('feed', function (v) { if (v === 'on') startRate(); else stopRate(); });
setTimeout(function () { note('hud inner=' + innerWidth + 'x' + innerHeight + ' dpr=' + devicePixelRatio); }, 500);
setInterval(function () {
  note('hud status hostFrame=' + el('frame').textContent + ' received=' + received + ' frames='
    + (rateTimer === null ? 'not counted' : rate + '/s') + ' visibility=' + document.visibilityState);
}, 5000);
";

        // The page's side of the selftest command. Every answer carries what the
        // host asked with, so that an answer of an earlier run cannot pass a
        // later check.
        private const string SelftestScript = @"
(function () {
  var o = window.overlay;
  if (!o) return;
  var documentId = Math.random().toString(36).slice(2, 10);
  var latest = [];
  o.on('st.echo', function (v) { o.send('st.echo', v); });
  o.on('st.retain', function (v) { o.send('st.retain', documentId + '|' + v); });
  o.on('st.latest', function (v) { latest.push(v); });
  o.onRequest('st.latest-report', function (prefix) {
    var mine = latest.filter(function (v) { return v.indexOf(prefix) === 0; });
    return mine.length + '|' + mine[mine.length - 1];
  });
  o.onRequest('st.ask', function (v) { return 'answer:' + v; });
  o.onRequest('st.never', function () { return new Promise(function () { }); });
  o.onRequest('st.hold', function (v) { o.send('st.held', v); return new Promise(function () { }); });
  // Channel names that a plain object has members for.
  var namesOn = false, ownToString = false, errors = [];
  window.addEventListener('error', function (e) { errors.push(String(e.message)); });
  o.on('st.names-on', function (tag) {
    var threw = [];
    if (ownToString) { o.onRequest('toString', null); ownToString = false; }
    if (!namesOn) ['constructor', 'toString', '__proto__'].forEach(function (name) {
      try {
        var removed = function () { o.send('st.names-got', 'off-failed|' + name); };
        o.on(name, removed);
        o.off(name, removed);
        o.on(name, function (v) { o.send('st.names-got', name + '|' + v); });
      } catch (x) { threw.push(name + ' ' + x); }
    });
    namesOn = threw.length === 0;
    o.send('st.names-ready', tag + '|' + (threw.join('; ') || 'ok'));
  });
  o.on('st.errors-mark', function () { errors = []; });
  o.on('st.errors-report', function (tag) {
    setTimeout(function () {
      o.send('st.errors', tag + '|' + errors.length + '|' + errors.slice(0, 3).join('; '));
    }, 200);
  });
  o.on('st.names-respond', function () {
    ownToString = true;
    o.onRequest('toString', function (v) { return 'own:' + v; });
  });
  o.on('st.go-request', function (v) {
    var parts = v.split('|');
    o.request(parts[0], parts[1], 8000).then(function (answer) { o.send('st.got', parts[1] + '|' + answer); });
  });
  window.chrome.webview.addEventListener('message', function (e) {
    var text = String(e.data);
    if (text.indexOf('st.raw-to-page:') === 0) o.send('st.raw-seen', text);
  });
  o.on('st.go-raw', function (v) { window.chrome.webview.postMessage('st.raw-from-page:' + v); });
  function forge(token, text) {
    var there = !!(window.vuplex && window.vuplex.postMessage);
    if (there) window.vuplex.postMessage(text);
    o.send('st.forge-sent', token + '|' + there);
  }
  o.on('st.go-forge-envelope', function (v) {
    forge(v, JSON.stringify({ __wo: 1, t: 'm', c: 'st.forged', p: v }));
  });
  o.on('st.go-forge-text', function (v) { forge(v, 'st.forged-text:' + v); });
})();
";
    }
}
