using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using WebOverlay;

// cert-iframe: a page with an opaque origin (LoadHtml), a real origin
// (a virtual host) or a transparent HUD that embeds a cross-origin iframe of
// a loopback server with a self-signed certificate that AcceptCertificates
// lists. It measures the case of a mod that shows a self-signed server's own
// web page inside its own page, which one mod did through a loopback HTTP
// proxy because the browser refused the certificate.
//
// Reuses CertServer (Round14.cs: TLS server on loopback, ephemeral port, one
// certificate of its own per scenario kept in memory). Rows 277 onward of
// docs/FAULT-TESTS.md. No input of any kind, no certificate store touched.
//
// Labels: CF1.. are checks (PASS/FAIL) where the library makes a promise; a
// MEASUREMENT line is a behaviour of the browser that the library neither
// promises nor changes; INCONCLUSIVE says why nothing could be judged.
//
// Every scenario that needs a certificate accepted uses a server whose
// certificate nothing in this process accepted before, and asserts that the
// library's own "accepted the certificate" line was written for it, so a
// browser that remembered the certificate cannot make a check pass on its own.
// The HUD scenario runs last: a transparent overlay present makes the next
// windowed one land in a second browser.
internal static partial class NewApi
{
    private sealed class CfRun
    {
        public IWebOverlay Overlay;
        public volatile bool Loaded, Failed;
        public string Failure;
        private readonly List<JsonElement> messages = new List<JsonElement>();
        public readonly ConcurrentQueue<string> Other = new ConcurrentQueue<string>();
        public readonly ConcurrentQueue<string> Raw = new ConcurrentQueue<string>();

        public void Add(JsonElement e) { lock (messages) messages.Add(e); }

        public List<JsonElement> Of(string type)
        {
            lock (messages) return messages.Where(m => str(m, "t") == type).ToList();
        }

        /// <summary>The frame's messages the parent forwarded, of one type (d.t).</summary>
        public List<JsonElement> Fwd(string type)
        {
            lock (messages)
                return messages.Where(m => str(m, "t") == "fwd" && m.TryGetProperty("d", out JsonElement d)
                    && d.ValueKind == JsonValueKind.Object && str(d, "t") == type).ToList();
        }

        public bool Has(string type) => Of(type).Count > 0;
        public bool HasFwd(string type) => Fwd(type).Count > 0;
    }

    private static string str(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out JsonElement v))
            return "<absent>";
        switch (v.ValueKind)
        {
            case JsonValueKind.String: return v.GetString();
            case JsonValueKind.Null: return "null";
            default: return v.ToString();
        }
    }

    /// <summary>A field of the frame's own message d inside a forwarded one.</summary>
    private static string dstr(JsonElement fwd, params string[] path)
    {
        JsonElement e = fwd;
        foreach (string name in new[] { "d" }.Concat(path))
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out e))
                return "<absent>";
        }
        return e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString();
    }

    private static string cfStorage(JsonElement hello) =>
        "localStorage access=" + dstr(hello, "storage", "access") + " prev=" + dstr(hello, "storage", "prev")
        + " set=" + dstr(hello, "storage", "set") + " got=" + dstr(hello, "storage", "got")
        + "; sessionStorage=" + dstr(hello, "storage", "session") + "; cookie=" + dstr(hello, "storage", "cookie");

    private static void measured(string label, string text) => Console.WriteLine("MEASUREMENT " + label + ": " + text);

    private static void inconclusive(string label, string reason) => Console.WriteLine("INCONCLUSIVE " + label + ": " + reason);

    private static string mark(string x) => "window.__us=(window.__us||[]).concat('" + x + "');";

    private static UserScript[] cfScripts(string frameOrigin) => new[]
    {
        new UserScript(mark("A")),
        new UserScript(mark("O")) { Origins = new[] { frameOrigin } },
        new UserScript(mark("T")) { TopFrameOnly = true },
        new UserScript(mark("N")) { Origins = new[] { "null" } },
    };

    /// <summary>
    /// The frame's page. It posts a hello from its first inline script (what
    /// the user scripts had left by then, whether the shim exists, what
    /// localStorage does), answers a ping, and reports what a script, an
    /// image, a fetch and an EventSource did. Messages go to the parent with
    /// the target origin given ('*' is the only way to address an opaque
    /// parent) and are accepted only from the parent with the origin
    /// expected.
    /// </summary>
    private static string cfFrameHtml(string target, string expect) => @"<!doctype html><meta charset=utf-8><body style='background:#334'>
<script>
var TARGET = '__TARGET__', EXPECT = '__EXPECT__';
function tryv(fn) { try { return fn(); } catch (e) { return 'THROWS(' + e.name + ')'; } }
function post(o, t) { parent.postMessage(o, t === undefined ? TARGET : t); }
var received = [];
var storage = (function () {
  var s = {};
  try {
    var ls = window.localStorage; s.access = 'ok';
    s.prev = tryv(function () { return ls.getItem('cfk'); });
    s.set = tryv(function () { if (s.prev === null || String(s.prev).indexOf('THROWS') === 0) ls.setItem('cfk', 'v' + Date.now()); return 'ok'; });
    s.got = tryv(function () { return ls.getItem('cfk'); });
  } catch (e) { s.access = 'THROWS(' + e.name + ')'; }
  s.session = tryv(function () { sessionStorage.setItem('cfs', '1'); return sessionStorage.getItem('cfs'); });
  s.cookie = tryv(function () { document.cookie = 'cfc=1; path=/; SameSite=None; Secure'; return document.cookie.indexOf('cfc=1') >= 0 ? 'kept' : 'not kept'; });
  return s;
})();
var hello = {
  t: 'hello', origin: window.origin, locOrigin: location.origin,
  us: (window.__us || []).join(','), ov: typeof window.overlay,
  wv: tryv(function () { return typeof window.chrome.webview; }),
  isTop: tryv(function () { return window === window.top; }),
  storage: storage,
  nullTarget: tryv(function () { parent.postMessage({ t: 'nulltarget' }, 'null'); return 'ok'; })
};
post(hello);
post({ t: 'leak' }, 'https://evil.example');
window.addEventListener('message', function (e) {
  var fromParent = e.source === parent, okOrigin = e.origin === EXPECT;
  if (!fromParent || !okOrigin) { post({ t: 'rej', origin: e.origin }); return; }
  if (e.data && e.data.cmd === 'ping') {
    received.push(e.data.n);
    post({ t: 'pong', n: e.data.n, all: received.join(','), pOriginOk: okOrigin, pSourceOk: fromParent, pOrigin: e.origin });
  }
});
var R = { t: 'report', script: null, img: null, fetch: null, es: 0 };
var im = new Image(); im.onload = function () { R.img = 1; }; im.onerror = function () { R.img = 0; }; im.src = '/px.png';
var sc = document.createElement('script');
sc.onload = function () { R.script = window.__appjs === 1; }; sc.onerror = function () { R.script = 'ERR'; };
sc.src = '/app.js'; document.head.appendChild(sc);
fetch('/data.json').then(function (r) { return r.json(); }).then(function (j) { R.fetch = j.ok; }).catch(function () { R.fetch = 'ERR'; });
var es = new EventSource('/events');
es.onmessage = function () { R.es++; if (R.es >= 3) es.close(); };
var t0 = Date.now(), sent = false;
var timer = setInterval(function () {
  var done = R.img !== null && R.fetch !== null && R.script !== null && R.es >= 3;
  if (sent || (!done && Date.now() - t0 < 6000)) return;
  sent = true; clearInterval(timer); es.close();
  R.sendOverlay = tryv(function () { if (typeof window.overlay === 'undefined') return 'no-overlay'; window.overlay.send('cf-frame', 'from-frame'); return 'called'; });
  R.sendRaw = tryv(function () { window.chrome.webview.postMessage('raw-from-frame'); return 'called'; });
  post(R);
}, 100);
</script></body>".Replace("__TARGET__", target).Replace("__EXPECT__", expect);

    /// <summary>
    /// The parent: one iframe, a message listener that checks e.origin and
    /// e.source and forwards what the frame says with overlay.send on the
    /// channel 'cf', a ping to the frame with a wrong and then the exact
    /// target origin, a message to itself that its own check must reject, and
    /// a reload of the frame when the mod posts 'reload' on the channel 'cmd'.
    /// </summary>
    private static string cfParentHtml(string frameUrl, string frameOrigin, int timeoutMs) => @"<!doctype html><meta charset=utf-8><body style='background:#223;color:#fff'>
<iframe id=f width=300 height=150></iframe>
<script>
var FRAME_URL = '__URL__', FRAME_ORIGIN = '__ORIGIN__';
var f = document.getElementById('f'), pinged = false, frameMsgs = 0, loadFired = 0;
function out(o) {
  try { window.overlay.send('cf', JSON.stringify(o)); }
  catch (x) { try { window.chrome.webview.postMessage('cf-noshim:' + x); } catch (y) { } }
}
f.addEventListener('load', function () { loadFired++; out({ t: 'iframe-load', n: loadFired }); });
window.addEventListener('message', function (e) {
  var originOk = e.origin === FRAME_ORIGIN, sourceOk = e.source === f.contentWindow;
  if (!(originOk && sourceOk)) { out({ t: 'rejected', origin: e.origin, srcIsSelf: e.source === window }); return; }
  frameMsgs++;
  var d = e.data;
  out({ t: 'fwd', originOk: originOk, sourceOk: sourceOk, origin: e.origin, d: d });
  if (d && d.t === 'hello' && !pinged) {
    pinged = true;
    f.contentWindow.postMessage({ cmd: 'ping', n: 2 }, 'https://127.0.0.1:1');
    f.contentWindow.postMessage({ cmd: 'ping', n: 3 }, FRAME_ORIGIN);
    window.postMessage({ t: 'spoof' }, '*');
  }
});
if (window.overlay) window.overlay.on('cmd', function (p) { if (p === 'reload') { pinged = false; f.src = FRAME_URL; } });
out({ t: 'parent', origin: window.origin, us: (window.__us || []).join(','), ov: typeof window.overlay,
      env: (window.overlay && window.overlay.env && window.overlay.env.transparency) || null });
setTimeout(function () { out({ t: 'timeout', frameMsgs: frameMsgs, loadFired: loadFired }); }, __TIMEOUT__);
f.src = FRAME_URL;
</script></body>".Replace("__URL__", frameUrl).Replace("__ORIGIN__", frameOrigin).Replace("__TIMEOUT__", timeoutMs.ToString());

    private static CfRun cfStart(string name, OverlayOptions options, string html, string url)
    {
        var run = new CfRun();
        if (options.Width == 0)
        {
            options.Width = 360;
            options.Height = 240;
        }
        run.Overlay = WebOverlays.Create(name, options);
        if (run.Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        run.Overlay.PageLoaded += () => run.Loaded = true;
        run.Overlay.Failed += () => { run.Failed = true; run.Failure = run.Overlay.FailureMessage; };
        run.Overlay.MessageReceived += m => run.Raw.Enqueue(m);
        run.Overlay.ChannelMessage += (channel, payload) =>
        {
            if (channel != "cf")
            {
                run.Other.Enqueue(channel + "|" + payload);
                return;
            }
            try { run.Add(JsonDocument.Parse(payload).RootElement.Clone()); }
            catch (Exception ex) { run.Other.Enqueue("cf-unparsed|" + ex.Message + "|" + payload); }
        };
        if (html != null) run.Overlay.LoadHtml(html);
        else run.Overlay.Navigate(url);
        return run;
    }

    private static OverlayOptions cfOptions(CertServer server, bool hud)
    {
        OverlayOptions o = pinned(server, CertServer.Fingerprint(server.Certificate));
        o.UserScripts = cfScripts("https://" + server.Authority);
        if (hud)
        {
            o.Transparent = true;
            o.Interactive = false;
            o.Frame = false;
            o.RememberBounds = false;
            o.CloseKeys = new int[0];
        }
        return o;
    }

    private static bool acceptedPinned(CertServer s) =>
        CollectedLog().Any(l => l.Contains("accepted the certificate of " + s.Authority) && l.EndsWith(", pinned."));

    private static string fmt(IEnumerable<string> lines) =>
        lines.Any() ? string.Join(" ; ", lines.Select(l => l.Length > 220 ? l.Substring(0, 220) + "..." : l)) : "(nothing)";

    private static string framePath(CertServer s) => s.Saw("/frame.html") ? "/frame.html" : "/frame-vh.html";

    /// <summary>The frame loaded; its sub-resources worked (when a resource label is given).</summary>
    private static void cfLoadChecks(string loadLabel, string serverLabel, string resourceLabel, string kind, CfRun run, CertServer s, string frameOrigin, string parentOrigin)
    {
        var hellos = run.Fwd("hello");
        JsonElement hello = hellos.FirstOrDefault();
        bool got = hellos.Count > 0;
        s.Heads.TryGetValue(framePath(s), out string head);
        bool iframeDest = head != null && head.IndexOf("Sec-Fetch-Dest: iframe", StringComparison.OrdinalIgnoreCase) >= 0;
        var parent = run.Of("parent").FirstOrDefault();
        check(loadLabel + " [" + kind + "] the cross-origin frame of the accepted server loads: its own inline script posted to the parent, the parent forwarded it with overlay.send (e.origin and e.source checked), the frame's origin is the server's",
            got && str(parent, "origin") == parentOrigin && dstr(hello, "origin") == frameOrigin
            && str(hellos[0], "originOk") == "True" && str(hellos[0], "sourceOk") == "True",
            "hello=" + got + " parentOrigin=" + str(parent, "origin") + " frameOrigin=" + (got ? dstr(hello, "origin") : "<none>") + " failed=" + run.Failed);
        check(serverLabel + " [" + kind + "] the server saw the frame request as an iframe navigation after a completed handshake, and the library logged the pinned acceptance for this server (so the browser's memory did not do it)",
            got && (s.Saw("/frame.html") || s.Saw("/frame-vh.html")) && s.Handshakes > 0 && iframeDest && acceptedPinned(s),
            "handshakes=" + s.Handshakes + " iframeDest=" + iframeDest + " acceptedLine=" + acceptedPinned(s));
        if (resourceLabel == null) return;
        JsonElement report = run.Fwd("report").FirstOrDefault();
        bool rep = run.HasFwd("report");
        check(resourceLabel + " [" + kind + "] inside the frame a script, an image, a fetch of JSON and an EventSource with 3 events all work, and the server saw all four requests",
            rep && dstr(report, "script") == "True" && dstr(report, "img") == "1" && dstr(report, "fetch") == "42" && dstr(report, "es") == "3"
            && s.Saw("/app.js") && s.Saw("/px.png") && s.Saw("/data.json") && s.Saw("/events"),
            rep ? "script=" + dstr(report, "script") + " img=" + dstr(report, "img") + " fetch=" + dstr(report, "fetch") + " es=" + dstr(report, "es") : "no report");
    }

    private static void cfScriptChecks(string id, string kind, CfRun run)
    {
        var parent = run.Of("parent").FirstOrDefault();
        var hello = run.Fwd("hello").FirstOrDefault();
        bool got = run.HasFwd("hello");
        string frameUs = got ? dstr(hello, "us") : "<none>";
        check(id + "a [" + kind + "] a user script with Origins = [server origin] runs inside the frame BEFORE the frame's own inline script: that script read A,O at its own parse time (A unrestricted, O origin-restricted, in array order)",
            got && frameUs == "A,O", "frame saw '" + frameUs + "'");
        check(id + "b [" + kind + "] a TopFrameOnly script does not run in the frame and does run in the parent",
            got && !frameUs.Contains("T") && str(parent, "us").Contains("T"), "frame '" + frameUs + "', parent '" + str(parent, "us") + "'");
        check(id + "c [" + kind + "] a script with Origins = [\"null\"] runs in the opaque parent and not in the frame (its origin is real); the origin-restricted script does not run in the parent",
            got && !frameUs.Contains("N") && str(parent, "us") == "A,T,N", "frame '" + frameUs + "', parent '" + str(parent, "us") + "'");
    }

    private static void cfShimMeasure(string id, CfRun run)
    {
        var hello = run.Fwd("hello").FirstOrDefault();
        var report = run.Fwd("report").FirstOrDefault();
        if (!run.HasFwd("hello") || !run.HasFwd("report"))
        {
            inconclusive(id, "the frame did not report, nothing to measure");
            return;
        }
        string chan = run.Other.FirstOrDefault(x => x.StartsWith("cf-frame|")) ?? "<not delivered>";
        string raw = run.Raw.FirstOrDefault(x => x.StartsWith("raw-from-frame")) ?? "<not delivered>";
        measured(id, "in the cross-origin frame typeof window.overlay=" + dstr(hello, "ov") + ", typeof chrome.webview=" + dstr(hello, "wv")
            + "; overlay.send('cf-frame') from inside it: " + dstr(report, "sendOverlay") + " -> ChannelMessage " + chan
            + "; chrome.webview.postMessage('raw-from-frame'): " + dstr(report, "sendRaw") + " -> MessageReceived " + raw);
        var lines = Program.AllWarnings().Concat(CollectedLog().Where(l => !l.Contains("accepted the certificate"))).ToList();
        measured(id + "-log", "what the library logged in this scenario apart from the acceptance line: " + fmt(lines));
    }

    private static void cfPostMessageChecks(string id, string kind, CfRun run, string parentOrigin, bool opaque)
    {
        var pongs = run.Fwd("pong");
        var all = run.Of("fwd");
        bool originsOk = all.Count > 0 && all.All(m => str(m, "originOk") == "True" && str(m, "sourceOk") == "True");
        JsonElement pong = pongs.FirstOrDefault();
        bool ponged = pongs.Count > 0;
        check(id + "a [" + kind + "] parent to frame with the exact target origin: the frame got the ping sent to its origin (n=3), NOT the one sent to another origin (n=2), checked the parent's e.origin ('" + parentOrigin + "') and e.source, and answered",
            ponged && dstr(pong, "n") == "3" && dstr(pong, "all") == "3" && dstr(pong, "pOriginOk") == "True" && dstr(pong, "pSourceOk") == "True" && dstr(pong, "pOrigin") == parentOrigin,
            ponged ? "n=" + dstr(pong, "n") + " received=" + dstr(pong, "all") + " pOrigin=" + dstr(pong, "pOrigin") : "no pong");
        check(id + "b [" + kind + "] frame to parent: every message that reached the parent's check came from the frame's window and origin; the parent's own message to itself was rejected by the check; the frame's message to a wrong target origin never arrived",
            originsOk && run.Of("rejected").Any(m => str(m, "srcIsSelf") == "True") && !run.HasFwd("leak") && !run.HasFwd("spoof"),
            "forwarded=" + all.Count + " allOk=" + originsOk + " rejectedSelf=" + run.Of("rejected").Count + " leak=" + run.HasFwd("leak"));
        var hello = run.Fwd("hello").FirstOrDefault();
        if (run.HasFwd("hello"))
            measured(id + "c [" + kind + "]", "the frame's postMessage to the parent with targetOrigin 'null': " + dstr(hello, "nullTarget")
                + (opaque ? " (an opaque parent can be addressed only with '*', which is what the frame used)" : " (the frame used the exact origin)"));
    }

    internal static void CertIframe()
    {
        var servers = new List<CertServer>();
        AppDomain.CurrentDomain.ProcessExit += (sender, e) =>
        {
            foreach (CertServer s in servers.ToArray())
                try { s.Dispose(); } catch { }
        };
        Func<string, CertServer> server = name =>
        {
            var s = new CertServer(CertServer.MakeCertificate(name));
            s.HtmlRoutes["/frame.html"] = cfFrameHtml("*", "null");
            s.HtmlRoutes["/frame-vh.html"] = cfFrameHtml("https://probe.assets", "https://probe.assets");
            servers.Add(s);
            return s;
        };
        string folder = Path.Combine(Path.GetTempPath(), "cert-iframe-probe");
        var runs = new List<CfRun>();
        Func<CfRun, CfRun> keep = r => { runs.Add(r); return r; };
        Program.ClearLog();
        setDiagnose(true);

        // ---- CF1, CF3, CF4, CF5, CF8: opaque parent (LoadHtml), windowed ----
        CertServer sA = server("cf-a");
        string originA = "https://" + sA.Authority;
        Program.ClearLog();
        CfRun a = keep(cfStart("CertIframeA", cfOptions(sA, false), cfParentHtml(originA + "/frame.html", originA, 12000), null));
        wait(() => a.HasFwd("report") || a.Failed, 30000);
        Thread.Sleep(1500);
        Console.WriteLine("parent: " + (a.Of("parent").Count > 0 ? a.Of("parent")[0].ToString() : "<none>"));
        Console.WriteLine("hello: " + (a.HasFwd("hello") ? a.Fwd("hello")[0].ToString() : "<none>"));
        cfLoadChecks("CF1", "CF1b", "CF3", "opaque LoadHtml parent", a, sA, originA, "null");
        cfScriptChecks("CF4", "opaque LoadHtml parent", a);
        cfShimMeasure("CF4d", a);
        cfPostMessageChecks("CF8", "opaque LoadHtml parent", a, "null", true);

        // CF5: storage in the cross-origin frame under the opaque parent.
        JsonElement h1 = a.Fwd("hello").FirstOrDefault();
        bool h1ok = a.HasFwd("hello");
        int reqBefore = sA.Count("/frame.html");
        a.Overlay.Post("cmd", "reload");
        wait(() => a.Fwd("hello").Count >= 2, 20000);
        Thread.Sleep(500);
        var hellosA = a.Fwd("hello");
        bool reloaded = hellosA.Count >= 2 && sA.Count("/frame.html") == reqBefore + 1;
        a.Overlay.Dispose();
        runs.Remove(a);
        Thread.Sleep(600);
        Program.ClearLog();
        CfRun a2 = keep(cfStart("CertIframeA2", cfOptions(sA, false), cfParentHtml(originA + "/frame.html", originA, 12000), null));
        wait(() => a2.HasFwd("hello") || a2.Failed, 30000);
        bool h3ok = a2.HasFwd("hello");
        if (!h1ok)
            inconclusive("CF5 [opaque parent]", "the frame did not load, nothing to measure");
        else
        {
            measured("CF5a [opaque parent] first load", cfStorage(h1) + " (does reading window.localStorage throw: " + (dstr(h1, "storage", "access").StartsWith("THROWS") ? "yes" : "no") + ")");
            if (reloaded)
                measured("CF5b [opaque parent] after the parent set the frame's src again (the server saw a second frame request)", cfStorage(hellosA[1]));
            else
                inconclusive("CF5b [opaque parent]", "the frame did not reload (hellos=" + hellosA.Count + ")");
            if (h3ok)
                measured("CF5c [opaque parent] in the frame of a NEW overlay (first disposed, another created in the same process, same server and options)", cfStorage(a2.Fwd("hello")[0]));
            else
                inconclusive("CF5c [opaque parent]", "the frame of the new overlay did not load");
        }
        a2.Overlay.Dispose();
        runs.Remove(a2);
        Thread.Sleep(600);

        // ---- CF2: a second server, its own certificate, in AllowedOrigins, not accepted ----
        CertServer sListed = server("cf-listed");
        CertServer sB = server("cf-b");
        string originB = "https://" + sB.Authority;
        Program.ClearLog();
        CfRun b = keep(cfStart("CertIframeB", pinned(sListed, CertServer.Fingerprint(sListed.Certificate), sB),
            cfParentHtml(originB + "/frame.html", originB, 4000), null));
        wait(() => b.Has("timeout") || b.Failed, 30000);
        Thread.Sleep(500);
        var timeoutMsg = b.Of("timeout").FirstOrDefault();
        string aboutB = fmt(Program.AllWarnings().Concat(CollectedLog()).Where(l => l.Contains(sB.Authority)));
        check("CF2 a frame of a server whose certificate is in AllowedOrigins but not in AcceptCertificates does not load: the browser tried it (load event, abandoned handshake, library line), the parent got no message from it within 4 s, and no request reached the server",
            b.Has("parent") && b.Has("timeout") && str(timeoutMsg, "frameMsgs") == "0" && !b.HasFwd("hello") && sB.RequestCount == 0 && !b.Failed
            // the stimulus must have happened: the browser navigated the frame and walked away from the handshake, and the library saw the certificate error
            && str(timeoutMsg, "loadFired") != "0" && sB.HandshakeFailures >= 1 && aboutB.Contains("not covered by AcceptCertificates"),
            "parent=" + b.Has("parent") + " frameMsgs=" + str(timeoutMsg, "frameMsgs") + " requests=" + sB.RequestCount + " loadFired=" + str(timeoutMsg, "loadFired")
            + " abandonedHandshakes=" + sB.HandshakeFailures + " libraryLine=" + aboutB.Contains("not covered by AcceptCertificates"));
        measured("CF2b what the server and the parent saw", "handshakes completed=" + sB.Handshakes + ", handshakes the browser abandoned=" + sB.HandshakeFailures
            + ", requests=" + sB.RequestCount + ", iframe load events in the parent=" + str(timeoutMsg, "loadFired")
            + "; the library logged about it: " + aboutB);
        b.Overlay.Dispose();
        runs.Remove(b);
        Thread.Sleep(600);

        // ---- CF7: parent from a virtual host (a real origin): checks 1, 5, 8 ----
        // Control first: the same virtual host page without any iframe, and what the library logs for it.
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plain.html"), "<!doctype html><meta charset=utf-8><body>no frame here</body>");
        CertServer sP = server("cf-plain");
        OverlayOptions po = pinned(sP, CertServer.Fingerprint(sP.Certificate));
        po.VirtualHosts = new[] { new VirtualHost("probe.assets", folder) };
        Program.ClearLog();
        CfRun plain = keep(cfStart("CertIframePlain", po, null, "https://probe.assets/plain.html"));
        wait(() => plain.Loaded || plain.Failed, 30000);
        Thread.Sleep(1500);
        measured("CF7g control: a virtual host page with no iframe", "loaded=" + plain.Loaded + "; the library warned: " + fmt(Program.AllWarnings()));
        plain.Overlay.Dispose();
        runs.Remove(plain);
        Thread.Sleep(600);
        CertServer sD = server("cf-d");
        string originD = "https://" + sD.Authority;
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "parent.html"), cfParentHtml(originD + "/frame-vh.html", originD, 12000));
        OverlayOptions vo = pinned(sD, CertServer.Fingerprint(sD.Certificate));
        vo.VirtualHosts = new[] { new VirtualHost("probe.assets", folder) };
        Program.ClearLog();
        CfRun d = keep(cfStart("CertIframeD", vo, null, "https://probe.assets/parent.html"));
        wait(() => d.HasFwd("report") || d.Failed, 30000);
        Thread.Sleep(1500);
        cfLoadChecks("CF7", "CF7b", "CF7c", "virtual host parent, https://probe.assets", d, sD, originD, "https://probe.assets");
        measured("CF7h [virtual host parent with the iframe]", "the library warned: " + fmt(Program.AllWarnings()));
        cfPostMessageChecks("CF8v", "virtual host parent", d, "https://probe.assets", false);
        JsonElement dh1 = d.Fwd("hello").FirstOrDefault();
        bool dh1ok = d.HasFwd("hello");
        int dBefore = sD.Count("/frame-vh.html");
        d.Overlay.Post("cmd", "reload");
        wait(() => d.Fwd("hello").Count >= 2, 20000);
        Thread.Sleep(500);
        var dHellos = d.Fwd("hello");
        bool dReloaded = dHellos.Count >= 2 && sD.Count("/frame-vh.html") == dBefore + 1;
        d.Overlay.Dispose();
        runs.Remove(d);
        Thread.Sleep(600);
        CfRun d2 = keep(cfStart("CertIframeD2", vo, null, "https://probe.assets/parent.html"));
        wait(() => d2.HasFwd("hello") || d2.Failed, 30000);
        if (!dh1ok)
            inconclusive("CF7d [virtual host parent]", "the frame did not load, nothing to measure");
        else
        {
            measured("CF7d [virtual host parent] storage on the first load", cfStorage(dh1) + " (does reading window.localStorage throw: " + (dstr(dh1, "storage", "access").StartsWith("THROWS") ? "yes" : "no") + ")");
            if (dReloaded)
                measured("CF7e [virtual host parent] after the parent set the frame's src again (the server saw a second frame request)", cfStorage(dHellos[1]));
            else
                inconclusive("CF7e [virtual host parent]", "the frame did not reload (hellos=" + dHellos.Count + ")");
            if (d2.HasFwd("hello"))
                measured("CF7f [virtual host parent] in the frame of a NEW overlay", cfStorage(d2.Fwd("hello")[0]));
            else
                inconclusive("CF7f [virtual host parent]", "the frame of the new overlay did not load");
        }
        d2.Overlay.Dispose();
        runs.Remove(d2);
        Thread.Sleep(600);

        // ---- CF6: transparent HUD, Interactive = false (TSD's minimap). Last: a HUD makes the next windowed overlay start a second browser ----
        CertServer sE = server("cf-e");
        string originE = "https://" + sE.Authority;
        Program.ClearLog();
        CfRun hud = keep(cfStart("CertIframeHud", cfOptions(sE, true), cfParentHtml(originE + "/frame.html", originE, 12000), null));
        wait(() => hud.HasFwd("report") || hud.Failed || (hud.Has("parent") && str(hud.Of("parent")[0], "env") != "composition"), 30000);
        Thread.Sleep(1500);
        string env = hud.Has("parent") ? str(hud.Of("parent")[0], "env") : "<parent did not run>";
        if (hud.Failed || env != "composition")
            inconclusive("CF6 [transparent HUD, Interactive=false]", "this VM did not give a composed HUD: failed=" + hud.Failed + " (" + hud.Failure + "), page env.transparency=" + env + "; not counted as PASS");
        else
        {
            cfLoadChecks("CF6", "CF6b", "CF6c", "transparent HUD parent, Interactive=false", hud, sE, originE, "null");
            cfScriptChecks("CF6s", "transparent HUD parent", hud);
        }
        hud.Overlay.Dispose();
        runs.Remove(hud);
        Thread.Sleep(500);

        foreach (CfRun run in runs)
            run.Overlay.Dispose();
        foreach (CertServer s in servers)
            s.Dispose();
        try { Directory.Delete(folder, true); } catch { }
        Thread.Sleep(300);
        setDiagnose(false);
        finish();
    }
}
