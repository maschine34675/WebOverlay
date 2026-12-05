using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WebOverlay;

// Two modes that exist so documentation can say what the library does instead
// of what it is assumed to do (1.13.0).
//
//   script-dialogs  what alert, confirm, prompt and beforeunload do in a panel
//                   and in an interactive HUD. The library switches the
//                   browser's own dialogs off and registers no handler for
//                   them, so the page gets whatever the browser answers.
//   page-facts      what the documentation states about the page's world:
//                   Hide against a parked window (timers, animation frames),
//                   what the shim does with a message nobody listens for, with
//                   a frame and with Retain, what pages share (localStorage
//                   and its events, in one browser and across the second one),
//                   whether an asset changed on disk is read again, a blocked
//                   download logged each time, and what a slow handler on the
//                   shared overlay thread does to another overlay - with the
//                   time limits of a request.
//
// No input of any kind: pages are driven by Post and report over channels, and
// the only window queries are IsWindowVisible and GetWindowRgn. Both modes use
// a host name made for the run, so storage and cache of an earlier run cannot
// answer for this one, and a temp folder that is removed at the end.
internal static partial class NewApi
{
    private static class PfNative
    {
        [DllImport("user32.dll")]
        internal static extern bool IsWindowVisible(IntPtr window);

        [DllImport("gdi32.dll")]
        internal static extern int GetRgnBox(IntPtr region, out RECT box);

        [DllImport("user32.dll")]
        internal static extern int GetWindowRgnBox(IntPtr window, out RECT box);

        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT { public int left, top, right, bottom; }
    }

    /// <summary>One overlay of these two modes and everything it said.</summary>
    private sealed class PfRig
    {
        internal IWebOverlay Overlay;
        internal readonly ConcurrentDictionary<string, ConcurrentQueue<string>> Said =
            new ConcurrentDictionary<string, ConcurrentQueue<string>>();
        internal readonly ConcurrentQueue<string> Raw = new ConcurrentQueue<string>();
        internal volatile bool Loaded, Failed;
        internal string Title;

        internal ConcurrentQueue<string> Queue(string channel) =>
            Said.GetOrAdd(channel, _ => new ConcurrentQueue<string>());

        /// <summary>The next unread message of a channel, waiting up to the timeout; null if none came.</summary>
        internal string Next(string channel, int timeoutMs)
        {
            string value = null;
            ConcurrentQueue<string> queue = Queue(channel);
            wait(() => queue.TryDequeue(out value), timeoutMs);
            return value;
        }

        /// <summary>Everything still unread on a channel, after letting it settle.</summary>
        internal List<string> Drain(string channel, int settleMs)
        {
            Thread.Sleep(settleMs);
            var all = new List<string>();
            ConcurrentQueue<string> queue = Queue(channel);
            while (queue.TryDequeue(out string value))
                all.Add(value);
            return all;
        }

        internal IntPtr Window => Program.FindWindowByTitle(Title);
    }

    private static PfRig pfOpen(string title, OverlayOptions options, string url, Action<PfRig> beforeNavigate = null)
    {
        var rig = new PfRig { Title = title };
        IWebOverlay overlay = WebOverlays.Create(title, options);
        if (overlay == null)
        {
            Console.WriteLine("FAIL create returned null for " + title);
            Environment.Exit(1);
        }
        rig.Overlay = overlay;
        overlay.Failed += () => rig.Failed = true;
        overlay.PageLoaded += () => rig.Loaded = true;
        overlay.ChannelMessage += (channel, payload) => rig.Queue(channel).Enqueue(payload ?? "<null>");
        overlay.MessageReceived += message => rig.Raw.Enqueue(message);
        beforeNavigate?.Invoke(rig);
        if (url != null)
            overlay.Navigate(url);
        return rig;
    }

    private static bool pfLoaded(PfRig rig, int timeoutMs = 25000)
    {
        wait(() => rig.Loaded || rig.Failed, timeoutMs);
        return rig.Loaded && !rig.Failed;
    }

    private static string pfHostName() => "pf" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".assets";

    private static string pfFolder(string name)
    {
        string folder = Path.Combine(Path.GetTempPath(), name + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(folder);
        lock (pfFolders)
        {
            if (pfFolders.Count == 0)
                AppDomain.CurrentDomain.ProcessExit += (sender, e) => { foreach (string f in pfFolders.ToArray()) pfRemove(f); };
            pfFolders.Add(folder);
        }
        return folder;
    }

    // Removed again at process exit, so an Environment.Exit in the middle of a
    // run leaves no folder behind.
    private static readonly List<string> pfFolders = new List<string>();

    private static void pfRemove(string folder)
    {
        try { Directory.Delete(folder, true); } catch { }
    }

    private static OverlayOptions pfPanel(string host, string folder) => new OverlayOptions
    {
        Width = 420,
        Height = 300,
        VirtualHosts = new[] { new VirtualHost(host, folder) },
    };

    private static OverlayOptions pfHud(string host, string folder) => new OverlayOptions
    {
        Transparent = true,
        Interactive = true,
        Width = 420,
        Height = 300,
        VirtualHosts = new[] { new VirtualHost(host, folder) },
    };

    // ---- script dialogs ------------------------------------------------------

    private const string PfDialogPageA = @"<!doctype html><html><body><script>
      function say(k, v) { overlay.send('r', k + '=' + v); }
      function shown(v) { return v === undefined ? 'undefined' : v === null ? 'null' : JSON.stringify(v); }
      overlay.on('go', function () {
        var t = performance.now(), a = alert('probe alert'), da = Math.round(performance.now() - t);
        say('alert', shown(a) + ' in ' + da + 'ms');
        t = performance.now(); var c = confirm('probe confirm'), dc = Math.round(performance.now() - t);
        say('confirm', shown(c) + ' in ' + dc + 'ms');
        t = performance.now(); var p = prompt('probe prompt', 'preset'), dp = Math.round(performance.now() - t);
        say('prompt', shown(p) + ' in ' + dp + 'ms');
        say('after', 'running');
      });
      overlay.on('leave', function () {
        window.addEventListener('beforeunload', function (e) { e.preventDefault(); e.returnValue = 'stay'; return 'stay'; });
        say('leave', 'armed, activation=' + (navigator.userActivation ? navigator.userActivation.hasBeenActive : 'n/a'));
        location.href = 'dlg-b.html';
      });
    </script></body></html>";

    private const string PfDialogPageB = @"<!doctype html><html><body><script>
      overlay.send('r', 'b-loaded=yes');
    </script></body></html>";

    internal static void ScriptDialogs()
    {
        string folder = pfFolder("wo-dialogs");
        string host = pfHostName();
        File.WriteAllText(Path.Combine(folder, "dlg-a.html"), PfDialogPageA);
        File.WriteAllText(Path.Combine(folder, "dlg-b.html"), PfDialogPageB);
        Program.ClearLog();
        try
        {
            foreach (bool hud in new[] { false, true })
            {
                string kind = hud ? "HUD" : "panel";
                PfRig rig = pfOpen("ScriptDialogs " + kind, hud ? pfHud(host, folder) : pfPanel(host, folder),
                    "https://" + host + "/dlg-a.html");
                if (!pfLoaded(rig))
                {
                    check("D0 the " + kind + " page loaded", false, "failed=" + rig.Failed);
                    rig.Overlay.Dispose();
                    continue;
                }
                rig.Overlay.Post("go", "1");
                string alertLine = null, confirmLine = null, promptLine = null, after = null;
                var lines = new Dictionary<string, string>();
                wait(() =>
                {
                    string line;
                    while ((line = rig.Next("r", 0)) != null)
                    {
                        int eq = line.IndexOf('=');
                        lines[line.Substring(0, eq)] = line.Substring(eq + 1);
                    }
                    return lines.ContainsKey("after");
                }, 20000);
                lines.TryGetValue("alert", out alertLine);
                lines.TryGetValue("confirm", out confirmLine);
                lines.TryGetValue("prompt", out promptLine);
                lines.TryGetValue("after", out after);
                Console.WriteLine("   " + kind + ": alert -> " + alertLine + "; confirm -> " + confirmLine
                    + "; prompt -> " + promptLine + "; after -> " + after);
                string detail = "alert " + alertLine + ", confirm " + confirmLine + ", prompt " + promptLine;
                bool quick = pfUnder(alertLine, 1000) && pfUnder(confirmLine, 1000) && pfUnder(promptLine, 1000);
                check((hud ? "D2" : "D1") + " in a " + kind + ", alert returns undefined, confirm returns false and prompt returns null, each at once, and the page runs on",
                    alertLine != null && alertLine.StartsWith("undefined") && confirmLine != null && confirmLine.StartsWith("false")
                    && promptLine != null && promptLine.StartsWith("null") && quick && after == "running", detail);

                // The overlay still answers afterwards: nothing was left blocked.
                var rtt = Stopwatch.StartNew();
                rig.Overlay.Post("go", "2");
                bool again = rig.Next("r", 8000) != null;
                check((hud ? "D4" : "D3") + " the " + kind + " keeps answering after the dialogs", again, "round trip " + rtt.ElapsedMilliseconds + " ms");

                // beforeunload: a handler that asks to stay. No input, so the page has had no user
                // activation, which is what Chromium requires before it honours the handler at all.
                rig.Drain("r", 1500);
                rig.Overlay.Post("leave", "1");
                string leave = rig.Next("r", 5000);
                string bLoaded = null;
                wait(() =>
                {
                    string line = rig.Next("r", 0);
                    if (line != null && line.StartsWith("b-loaded"))
                        bLoaded = line;
                    return bLoaded != null;
                }, 8000);
                Console.WriteLine("   " + kind + ": " + leave + "; the next page " + (bLoaded ?? "did not load"));
                check((hud ? "D6" : "D5") + " in a " + kind + ", a beforeunload handler that asks to stay does not hold a navigation back (page without user activation)",
                    leave != null && bLoaded != null, leave + "; " + (bLoaded ?? "no load of the next page"));
                rig.Overlay.Dispose();
                Thread.Sleep(500);
            }
            check("D7 nothing about the dialogs is logged as a warning, so a mod has no sign of them",
                !Program.WarningContains("dialog"), string.Join(" | ", Program.AllWarnings()));
        }
        finally
        {
            pfRemove(folder);
        }
        finish();
    }

    private static bool pfUnder(string line, int limitMs)
    {
        if (line == null)
            return false;
        int at = line.LastIndexOf(" in ", StringComparison.Ordinal);
        if (at < 0)
            return false;
        string number = line.Substring(at + 4).Replace("ms", "");
        return int.TryParse(number, out int value) && value < limitMs;
    }

    // ---- page facts ------------------------------------------------------------

    private const string PfTickPage = @"<!doctype html><html><body><script>
      var ticks = 0, frames = 0;
      setInterval(function () { ticks++; }, 50);
      (function raf() { frames++; requestAnimationFrame(raf); })();
      overlay.on('q', function () {
        overlay.send('state', JSON.stringify({ ticks: ticks, frames: frames, vis: document.visibilityState }));
      });
      overlay.on('echo', function (p) { overlay.send('echo', p); });
    </script></body></html>";

    private const string PfTopPage = @"<!doctype html><html><body>
      <iframe src='frame.html'></iframe>
      <script>
      function got(s) { overlay.send('top-got', s); }
      overlay.on('ping', function (p) { got('ping:' + p); });
      overlay.on('replay-ch', function (p) { got('replay-ch:' + p); });
      overlay.on('late-arm', function () {
        overlay.on('late-ch', function (p) { got('late-ch:' + p); });
        overlay.send('armed', '1');
      });
      setTimeout(function () { overlay.on('late-replay', function (p) { got('late-replay:' + p); }); }, 1500);
      overlay.on('reload', function () { location.reload(); });
      window.addEventListener('message', function (e) {
        if (e.data && e.data.fromFrame) overlay.send('frame-said', e.data.fromFrame);
      });
      overlay.send('top-info', 'overlay=' + typeof window.overlay + ' webview=' + typeof (window.chrome && window.chrome.webview));
    </script></body></html>";

    private const string PfFramePage = @"<!doctype html><html><body><script>
      var has = typeof window.overlay;
      var bridge = typeof (window.chrome && window.chrome.webview);
      var info = 'overlay=' + has + ' webview=' + bridge + ' origin=' + window.origin
        + ' top.overlay=' + (has === 'object' ? typeof window.top.overlay + (window.top.overlay === window.overlay ? ' same' : ' own') : 'n/a');
      window.parent.postMessage({ fromFrame: info }, '*');
      if (has === 'object') {
        overlay.on('ping', function (p) { overlay.send('frame-got', 'ping:' + p); });
        overlay.on('replay-ch', function (p) { overlay.send('frame-got', 'replay-ch:' + p); });
        overlay.send('frame-info', info);
        window.top.overlay.send('via-top', 'sent from the frame through top.overlay');
      }
    </script></body></html>";

    private const string PfStoragePage = @"<!doctype html><html><body><script>
      window.addEventListener('storage', function (e) { overlay.send('storage-event', e.key + '=' + e.newValue); });
      overlay.on('set', function (p) { localStorage.setItem('k', p); overlay.send('set-done', p); });
      overlay.on('get', function () { overlay.send('got', String(localStorage.getItem('k'))); });
    </script></body></html>";

    private const string PfCachePage = @"<!doctype html><html><body>
      <script src='asset.js'></script>
      <script>
        overlay.send('asset', String(window.ASSET));
        fetch('asset.js').then(function (r) { return r.text(); }).then(function (t) { overlay.send('fetched', t.trim()); });
        overlay.on('reload', function () { location.reload(); });
      </script></body></html>";

    private const string PfDownloadPage = @"<!doctype html><html><body><script>
      var n = 0;
      overlay.on('echo', function (p) { overlay.send('echo', p); });
      overlay.on('reload', function () { location.reload(); });
      overlay.on('dl', function () {
        var a = document.createElement('a');
        n++;
        a.href = 'data:text/plain;base64,' + btoa('hello' + n);
        a.download = 'probe' + n + '.txt';
        document.body.appendChild(a);
        a.click();
        setTimeout(function () { overlay.send('dl-done', 'clicked'); }, 300);
      });
    </script></body></html>";

    private const string PfEchoPage = @"<!doctype html><html><body><script>
      overlay.on('echo', function (p) { overlay.send('echo', p); });
      overlay.on('trigger', function (p) { overlay.send('slow', p); });
      overlay.on('ask-work', function () {
        var t = performance.now();
        overlay.request('work', 'x').then(function (v) { overlay.send('work', v + ' in ' + Math.round(performance.now() - t) + 'ms'); });
      });
      overlay.on('ask-short', function () {
        var t = performance.now();
        overlay.request('late', 'x', 400).then(function (v) { overlay.send('short', String(v) + ' in ' + Math.round(performance.now() - t) + 'ms'); });
      });
      overlay.onRequest('slowpage', function () {
        return new Promise(function (resolve) { setTimeout(function () { overlay.send('responder-finished', '1'); resolve('late'); }, 1500); });
      });
    </script></body></html>";

    private static void pfSummary(string label, string text) => Console.WriteLine("   " + label + ": " + text);

    private static int pfInt(string json, string field)
    {
        int at = json.IndexOf("\"" + field + "\":", StringComparison.Ordinal);
        if (at < 0)
            return -1;
        string tail = json.Substring(at + field.Length + 3);
        int end = 0;
        while (end < tail.Length && char.IsDigit(tail[end]))
            end++;
        return end == 0 ? -1 : int.Parse(tail.Substring(0, end));
    }

    private static string pfText(string json, string field)
    {
        int at = json.IndexOf("\"" + field + "\":\"", StringComparison.Ordinal);
        if (at < 0)
            return null;
        string tail = json.Substring(at + field.Length + 4);
        int end = tail.IndexOf('"');
        return end < 0 ? null : tail.Substring(0, end);
    }

    private static string pfState(PfRig rig)
    {
        rig.Overlay.Post("q", "1");
        return rig.Next("state", 8000);
    }

    internal static void PageFacts()
    {
        string folder = pfFolder("wo-pagefacts");
        string host = pfHostName();
        File.WriteAllText(Path.Combine(folder, "tick.html"), PfTickPage);
        File.WriteAllText(Path.Combine(folder, "top.html"), PfTopPage);
        File.WriteAllText(Path.Combine(folder, "frame.html"), PfFramePage);
        File.WriteAllText(Path.Combine(folder, "store.html"), PfStoragePage);
        File.WriteAllText(Path.Combine(folder, "cache.html"), PfCachePage);
        File.WriteAllText(Path.Combine(folder, "asset.js"), "window.ASSET = 'v1';");
        File.WriteAllText(Path.Combine(folder, "dl.html"), PfDownloadPage);
        File.WriteAllText(Path.Combine(folder, "echo.html"), PfEchoPage);
        Program.ClearLog();
        try
        {
            pfHideAndPark(host, folder);
            pfFrames(host, folder);
            pfStorage(host, folder);
            pfCache(host, folder);
            pfDownloadsOnHud(host, folder);
            pfSharedThread(host, folder);
        }
        finally
        {
            pfRemove(folder);
        }
        finish();
    }

    // Hide stops rendering, not the page; an empty shape keeps it rendering.
    private static void pfHideAndPark(string host, string folder)
    {
        Console.WriteLine("== Hide and parking");
        foreach (bool hud in new[] { false, true })
        {
            string kind = hud ? "HUD" : "panel";
            PfRig rig = pfOpen("PageFacts tick " + kind, hud ? pfHud(host, folder) : pfPanel(host, folder),
                "https://" + host + "/tick.html");
            if (!pfLoaded(rig))
            {
                check("P0 the " + kind + " page loaded", false, "failed=" + rig.Failed);
                rig.Overlay.Dispose();
                continue;
            }
            Thread.Sleep(600);
            string s0 = pfState(rig);
            Thread.Sleep(2000);
            string s1 = pfState(rig);
            rig.Overlay.Hide();
            Thread.Sleep(300);
            string h0 = pfState(rig);
            Thread.Sleep(2000);
            string h1 = pfState(rig);
            Thread.Sleep(10000);
            string l0 = pfState(rig);
            Thread.Sleep(3000);
            string l1 = pfState(rig);
            bool messageWhileHidden = h0 != null && h1 != null;
            if (s0 == null || s1 == null || h0 == null || h1 == null || l0 == null || l1 == null)
            {
                check((hud ? "P2" : "P1") + " " + kind + ": the page answered in every phase", false,
                    "s0=" + s0 + " s1=" + s1 + " h0=" + h0 + " h1=" + h1 + " l0=" + l0 + " l1=" + l1);
                rig.Overlay.Dispose();
                continue;
            }
            int shownTicks = pfInt(s1, "ticks") - pfInt(s0, "ticks"), shownFrames = pfInt(s1, "frames") - pfInt(s0, "frames");
            int hiddenTicks = pfInt(h1, "ticks") - pfInt(h0, "ticks"), hiddenFrames = pfInt(h1, "frames") - pfInt(h0, "frames");
            int lateTicks = pfInt(l1, "ticks") - pfInt(l0, "ticks"), lateFrames = pfInt(l1, "frames") - pfInt(l0, "frames");
            pfSummary(kind + " shown, 2 s", "ticks " + shownTicks + " (50 ms timer, 40 at full rate), frames " + shownFrames + ", " + pfText(s1, "vis"));
            pfSummary(kind + " hidden at once, 2 s", "ticks " + hiddenTicks + ", frames " + hiddenFrames + ", " + pfText(h1, "vis"));
            pfSummary(kind + " hidden for 12 s, then 3 s", "ticks " + lateTicks + " (60 at full rate), frames " + lateFrames + ", " + pfText(l1, "vis"));
            check((hud ? "P2" : "P1") + " a hidden " + kind + " keeps running its scripts: timers fire and messages round-trip, while it reports hidden and draws no animation frame",
                shownFrames > 20 && shownTicks > 20 && hiddenTicks > 0 && messageWhileHidden && hiddenFrames == 0 && lateFrames == 0
                && pfText(h1, "vis") == "hidden" && pfText(l1, "vis") == "hidden",
                "shown " + shownTicks + " ticks " + shownFrames + " frames; hidden " + hiddenTicks + "/" + hiddenFrames + "; later " + lateTicks + "/" + lateFrames);

            rig.Overlay.Show();
            Thread.Sleep(700);
            string r0 = pfState(rig);
            Thread.Sleep(1500);
            string r1 = pfState(rig);
            check((hud ? "P4" : "P3") + " after Show the " + kind + " draws frames again and reports visible",
                r0 != null && r1 != null && pfInt(r1, "frames") - pfInt(r0, "frames") > 10 && pfText(r1, "vis") == "visible",
                "frames " + (r0 == null || r1 == null ? -1 : pfInt(r1, "frames") - pfInt(r0, "frames")));

            if (hud)
            {
                // Parking: the window stays shown and the shape is an empty rectangle.
                rig.Overlay.SetShape(new[] { new OverlayRegion(0, 0, 0, 0) });
                Thread.Sleep(600);
                string p0 = pfState(rig);
                Thread.Sleep(2000);
                string p1 = pfState(rig);
                IntPtr window = rig.Window;
                bool visible = window != IntPtr.Zero && PfNative.IsWindowVisible(window);
                PfNative.RECT box = default;
                int regionKind = window == IntPtr.Zero ? -1 : PfNative.GetWindowRgnBox(window, out box);
                int parkedFrames = p0 == null || p1 == null ? -1 : pfInt(p1, "frames") - pfInt(p0, "frames");
                int parkedTicks = p0 == null || p1 == null ? -1 : pfInt(p1, "ticks") - pfInt(p0, "ticks");
                pfSummary("HUD parked with a 0 x 0 shape, 2 s", "ticks " + parkedTicks + ", frames " + parkedFrames + ", "
                    + (p1 == null ? "?" : pfText(p1, "vis")) + ", window visible " + visible + ", region kind " + regionKind
                    + " box " + (box.right - box.left) + "x" + (box.bottom - box.top));
                check("P5 a HUD parked with an empty shape stays shown, reports visible and keeps drawing frames (the page keeps rendering)",
                    visible && parkedFrames > 20 && p1 != null && pfText(p1, "vis") == "visible" && parkedTicks > 20,
                    "visible " + visible + ", frames " + parkedFrames + ", ticks " + parkedTicks);
                rig.Overlay.SetShape(null);
            }
            rig.Overlay.Dispose();
            Thread.Sleep(600);
        }
    }

    // What the shim does with messages nobody listens for, with a frame, and with Retain.
    private static void pfFrames(string host, string folder)
    {
        Console.WriteLine("== messages, frames and replay");
        PfRig rig = pfOpen("PageFacts frames", pfPanel(host, folder), "https://" + host + "/top.html", r =>
        {
            // Retained before the page exists: replayed when the top document loads.
            r.Overlay.Post("replay-ch", "R1", PostOptions.Retain);
            r.Overlay.Post("late-replay", "L1", PostOptions.Retain);
        });
        if (!pfLoaded(rig))
        {
            check("F0 the page loaded", false, "failed=" + rig.Failed);
            rig.Overlay.Dispose();
            return;
        }
        Thread.Sleep(2200);
        var topFirst = rig.Drain("top-got", 300);
        string topInfo = rig.Next("top-info", 100);
        string frameInfo = rig.Next("frame-info", 2000);
        string frameSaid = rig.Next("frame-said", 2000);
        pfSummary("top document", topInfo + "; after load it was handed " + string.Join(",", topFirst));
        pfSummary("frame, as it reported itself to its parent", frameSaid ?? "(nothing)");
        pfSummary("frame, over its own overlay.send", frameInfo ?? "(nothing reached the mod)");
        check("F1 a Retain value is replayed when the top document loads, to a handler registered while it parsed - not to one registered 1.5 s later",
            topFirst.Count(x => x == "replay-ch:R1") == 1 && !topFirst.Exists(x => x.StartsWith("late-replay")) , string.Join(",", topFirst));

        rig.Overlay.Post("ping", "P1");
        var afterPing = rig.Drain("top-got", 800);
        var frameGot = rig.Drain("frame-got", 100);
        pfSummary("a message posted to a channel both documents listen on", "top got " + string.Join(",", afterPing) + "; frame got " + string.Join(",", frameGot));
        check("F2 a message the mod posts reaches the top document's handler and not the one a same-origin frame registered",
            afterPing.Contains("ping:P1") && frameGot.Count == 0 && frameSaid != null && frameSaid.Contains("overlay=object"),
            "top " + string.Join(",", afterPing) + "; frame " + string.Join(",", frameGot));

        check("F3 a same-origin frame of the page has its own window.overlay and chrome.webview, and top.overlay is the top document's",
            frameSaid != null && frameSaid.Contains("overlay=object") && frameSaid.Contains("webview=object")
            && frameSaid.Contains("top.overlay=object own"), "frame " + (frameSaid ?? "nothing"));
        string viaTop = rig.Next("via-top", 1500);
        bool droppedWarning = Program.AllWarnings().Exists(w => w.Contains("dropped a message"));
        check("F3b what the frame sends over its own overlay.send never reaches the mod, and is not logged as dropped - while the same send through top.overlay arrives",
            frameInfo == null && !droppedWarning && viaTop != null,
            "frame's own send " + (frameInfo ?? "nothing") + "; through top.overlay " + (viaTop ?? "nothing") + "; dropped warning " + droppedWarning);

        rig.Overlay.Post("late-ch", "1");
        var lost = rig.Drain("top-got", 600);
        rig.Overlay.Post("late-arm", "1");
        string armed = rig.Next("armed", 3000);
        rig.Overlay.Post("late-ch", "2");
        var later = rig.Drain("top-got", 800);
        check("F4 a message to a channel nobody listens on yet is gone: a handler registered afterwards hears the next one only",
            armed != null && lost.Count == 0 && later.Contains("late-ch:2") && !later.Contains("late-ch:1"),
            "before the handler " + string.Join(",", lost) + "; after " + string.Join(",", later));

        rig.Overlay.Post("reload", "1");
        Thread.Sleep(4000);
        var afterReload = rig.Drain("top-got", 500);
        check("F5 the page reloading itself gets the Retain value again - the replay is on every load of the top document - and still not the late handler's",
            afterReload.Count(x => x == "replay-ch:R1") == 1 && !afterReload.Exists(x => x.StartsWith("late-replay")), string.Join(",", afterReload));
        rig.Overlay.Dispose();
        Thread.Sleep(500);
    }

    // Storage across overlays of one browser and into the second browser.
    private static void pfStorage(string host, string folder)
    {
        Console.WriteLine("== shared storage");
        PfRig a = pfOpen("PageFacts storage A", pfPanel(host, folder), "https://" + host + "/store.html");
        PfRig b = pfOpen("PageFacts storage B", pfPanel(host, folder), "https://" + host + "/store.html");
        if (!pfLoaded(a) || !pfLoaded(b))
        {
            check("S0 both pages loaded", false, "a=" + a.Loaded + " b=" + b.Loaded);
            a.Overlay.Dispose();
            b.Overlay.Dispose();
            return;
        }
        a.Overlay.Post("set", "from-a");
        a.Next("set-done", 5000);
        b.Overlay.Post("get", "1");
        string seen = b.Next("got", 5000);
        b.Overlay.Post("set", "from-b");
        b.Next("set-done", 5000);
        string eventInA = a.Next("storage-event", 5000);
        check("S1 two panels of one origin share localStorage and the second hears the first's write as a storage event",
            seen == "from-a" && eventInA == "k=from-b", "B read " + seen + "; A heard " + eventInA);
        a.Overlay.Dispose();
        b.Overlay.Dispose();
        Thread.Sleep(1500);

        // A HUD first, then a window: the window gets the second browser (rows 32-34).
        Program.ClearLog();
        PfRig hud = pfOpen("PageFacts storage HUD", pfHud(host, folder), "https://" + host + "/store.html");
        if (!pfLoaded(hud))
        {
            check("S2 the HUD page loaded", false, "failed=" + hud.Failed);
            hud.Overlay.Dispose();
            return;
        }
        hud.Overlay.Post("set", "from-hud");
        hud.Next("set-done", 5000);
        PfRig panel = pfOpen("PageFacts storage panel", pfPanel(host, folder), "https://" + host + "/store.html");
        bool second = pfLoaded(panel) && Program.LogContains("needs a second browser");
        panel.Overlay.Post("get", "1");
        string panelSees = panel.Next("got", 5000);
        panel.Overlay.Post("set", "from-panel");
        panel.Next("set-done", 5000);
        string hudEvent = hud.Next("storage-event", 2500);
        hud.Overlay.Post("get", "1");
        string hudSees = hud.Next("got", 5000);
        check("S2 a panel opened while a HUD is up lives in the second browser: it does not see the HUD's value for the same origin, and neither side hears the other's storage event",
            second && panelSees == "null" && hudEvent == null && hudSees == "from-hud",
            "second browser " + second + "; panel read " + panelSees + "; HUD heard " + (hudEvent ?? "nothing") + " and read " + hudSees);
        hud.Overlay.Dispose();
        panel.Overlay.Dispose();
        Thread.Sleep(800);
    }

    // Is a file that changed on disk read again.
    private static void pfCache(string host, string folder)
    {
        Console.WriteLine("== assets that change on disk");
        PfRig first = pfOpen("PageFacts cache 1", pfPanel(host, folder), "https://" + host + "/cache.html");
        if (!pfLoaded(first))
        {
            check("C0 the page loaded", false, "failed=" + first.Failed);
            first.Overlay.Dispose();
            return;
        }
        string asset1 = first.Next("asset", 5000), fetched1 = first.Next("fetched", 5000);
        File.WriteAllText(Path.Combine(folder, "asset.js"), "window.ASSET = 'v2';");
        first.Overlay.Post("reload", "1");
        string asset2 = first.Next("asset", 6000), fetched2 = first.Next("fetched", 6000);
        first.Overlay.Dispose();
        Thread.Sleep(800);
        PfRig second = pfOpen("PageFacts cache 2", pfPanel(host, folder), "https://" + host + "/cache.html");
        pfLoaded(second);
        string asset3 = second.Next("asset", 6000), fetched3 = second.Next("fetched", 6000);
        second.Overlay.Dispose();
        pfSummary("first load", asset1 + " / fetch " + fetched1);
        pfSummary("same overlay reloaded after the file changed", asset2 + " / fetch " + fetched2);
        pfSummary("a new overlay, same browser, same origin", asset3 + " / fetch " + fetched3);
        check("C1 a script under a virtual host that changed on disk is read again on a reload and by a new overlay of the same browser (no stale copy within the session)",
            asset1 == "v1" && asset2 == "v2" && asset3 == "v2"
            && fetched2 == "window.ASSET = 'v2';" && fetched3 == "window.ASSET = 'v2';",
            asset1 + " -> " + asset2 + " -> " + asset3 + "; fetch " + fetched1 + " -> " + fetched2 + " -> " + fetched3);
        Thread.Sleep(400);
    }

    // A blocked download is logged once per attempt, over a HUD as over a panel.
    private static void pfDownloadsOnHud(string host, string folder)
    {
        Console.WriteLine("== downloads over a HUD");
        Program.ClearLog();
        PfRig rig = pfOpen("PageFacts downloads HUD", pfHud(host, folder), "https://" + host + "/dl.html");
        if (!pfLoaded(rig))
        {
            check("W0 the HUD page loaded", false, "failed=" + rig.Failed);
            rig.Overlay.Dispose();
            return;
        }
        for (int i = 0; i < 3; i++)
        {
            rig.Overlay.Post("dl", "1");
            rig.Next("dl-done", 5000);
        }
        Thread.Sleep(800);
        int inOneDocument = Program.AllWarnings().FindAll(w => w.Contains("blocked a download")).Count;
        // The same overlay, the page loaded again by the mod (a navigation of the browser's own kind).
        rig.Loaded = false;
        rig.Overlay.Navigate("https://" + host + "/dl.html?again");
        pfLoaded(rig);
        Thread.Sleep(500);
        rig.Overlay.Post("dl", "1");
        rig.Next("dl-done", 5000);
        Thread.Sleep(800);
        int afterNavigate = Program.AllWarnings().FindAll(w => w.Contains("blocked a download")).Count;
        rig.Overlay.Post("echo", "alive");
        bool alive = rig.Next("echo", 5000) == "alive";
        pfSummary("same overlay, page navigated again by the mod, one more click", afterNavigate + " warning(s) in all");
        rig.Overlay.Dispose();
        Thread.Sleep(600);

        // A second overlay, same URL: the library keeps no memory of what it blocked.
        PfRig other = pfOpen("PageFacts downloads HUD 2", pfHud(host, folder), "https://" + host + "/dl.html");
        pfLoaded(other);
        other.Overlay.Post("dl", "1");
        other.Next("dl-done", 5000);
        Thread.Sleep(800);
        int inAll = Program.AllWarnings().FindAll(w => w.Contains("blocked a download")).Count;
        pfSummary("warnings", string.Join(" | ", Program.AllWarnings().FindAll(w => w.Contains("download"))));
        check("W1 over an interactive HUD a scripted download is blocked and logged as one warning naming its URL; two more in the same document log nothing more (the browser refuses them before the library hears of them)",
            inOneDocument == 1, inOneDocument + " warning(s) for 3 clicks in one document");
        check("W2 the mod loading the page again by Navigate is a fresh start for the browser's limit: its next scripted download is logged again",
            afterNavigate == inOneDocument + 1, afterNavigate + " warning(s) after the second load, " + inOneDocument + " before");
        check("W3 a second overlay's download of the same URL is logged again - the library keeps no memory of what it blocked - and the HUD page that was refused is unharmed",
            inAll == afterNavigate + 1 && alive, inAll + " warning(s) in all, " + afterNavigate + " before the second overlay; first page answers " + alive);
        other.Overlay.Dispose();
        Thread.Sleep(400);
        return;
    }

    // The overlay thread is shared; what a slow handler costs, and the limits of a request.
    private static void pfSharedThread(string host, string folder)
    {
        Console.WriteLine("== the shared overlay thread, and request limits");
        PfRig a = pfOpen("PageFacts thread A", pfPanel(host, folder), "https://" + host + "/echo.html");
        PfRig b = pfOpen("PageFacts thread B", pfPanel(host, folder), "https://" + host + "/echo.html");
        if (!pfLoaded(a) || !pfLoaded(b))
        {
            check("T0 both pages loaded", false, "a=" + a.Loaded + " b=" + b.Loaded);
            a.Overlay.Dispose();
            b.Overlay.Dispose();
            return;
        }
        Thread.Sleep(500);
        Func<long> bRoundTrip = () =>
        {
            var watch = Stopwatch.StartNew();
            b.Overlay.Post("echo", "t");
            return b.Next("echo", 6000) == null ? -1 : watch.ElapsedMilliseconds;
        };
        long baseline = 0;
        for (int i = 0; i < 5; i++)
            baseline = Math.Max(baseline, bRoundTrip());
        pfSummary("B round trip with nothing else going on, slowest of 5", baseline + " ms");

        // T1: a handler of A that sleeps 800 ms on the overlay thread.
        a.Overlay.ChannelMessage += (c, p) => { if (c == "slow") Thread.Sleep(800); };
        a.Overlay.Post("trigger", "1");
        Thread.Sleep(150);
        long delayed = bRoundTrip();
        Thread.Sleep(1200);
        pfSummary("B round trip while A's ChannelMessage handler slept 800 ms (default dispatch)", delayed + " ms");
        check("T1 a ChannelMessage handler that sleeps 800 ms on the default dispatch stalls another overlay's round trip for most of that time",
            baseline >= 0 && baseline < 250 && delayed >= 400, "baseline " + baseline + " ms, during " + delayed + " ms");

        // T2: the same handler under manual dispatch runs on the thread that pumps.
        PfRig m = pfOpen("PageFacts thread manual", new OverlayOptions
        {
            Width = 420, Height = 300, Dispatch = EventDispatch.Manual,
            VirtualHosts = new[] { new VirtualHost(host, folder) },
        }, "https://" + host + "/echo.html");
        bool stopPump = false;
        var pumper = new Thread(() =>
        {
            while (!Volatile.Read(ref stopPump))
            {
                m.Overlay.PumpEvents();
                Thread.Sleep(5);
            }
        }) { IsBackground = true };
        pumper.Start();
        if (!pfLoaded(m))
        {
            check("T2 the manual-dispatch page loaded", false, "failed=" + m.Failed);
            Volatile.Write(ref stopPump, true);
            m.Overlay.Dispose();
            a.Overlay.Dispose();
            b.Overlay.Dispose();
            return;
        }
        m.Overlay.ChannelMessage += (c, p) => { if (c == "slow") Thread.Sleep(800); };
        m.Overlay.Post("trigger", "1");
        Thread.Sleep(200);
        long unaffected = bRoundTrip();
        Thread.Sleep(1000);
        pfSummary("B round trip while a handler slept 800 ms on the mod's own pumping thread (Dispatch = Manual)", unaffected + " ms");
        check("T2 the same handler under Dispatch = Manual sleeps on the thread that pumps, and the other overlay's round trip is not stalled",
            unaffected >= 0 && unaffected < 250, "during " + unaffected + " ms");
        Volatile.Write(ref stopPump, true);
        pumper.Join(3000);
        m.Overlay.Dispose();

        // T3: OnRequest answered synchronously with a sleep, against the deferred form answered from a worker.
        a.Drain("work", 0);
        a.Overlay.OnRequest("work", payload => { Thread.Sleep(800); return "sync-done"; });
        a.Overlay.Post("ask-work", "1");
        Thread.Sleep(150);
        long syncDelayed = bRoundTrip();
        string syncAnswer = a.Next("work", 5000);
        a.Overlay.OnRequest("work", (payload, reply) => Task.Run(() => { Thread.Sleep(800); reply("deferred-done"); }));
        a.Overlay.Post("ask-work", "1");
        Thread.Sleep(150);
        long deferredDuring = bRoundTrip();
        string deferredAnswer = a.Next("work", 5000);
        pfSummary("synchronous OnRequest that sleeps 800 ms: B round trip " + syncDelayed + " ms, the page got", syncAnswer);
        pfSummary("deferred OnRequest answered from a worker after 800 ms: B round trip " + deferredDuring + " ms, the page got", deferredAnswer);
        check("T3 a synchronous OnRequest that sleeps 800 ms stalls the other overlay; the deferred form answered from a worker does not, and the page still gets its answer",
            syncDelayed >= 400 && deferredDuring >= 0 && deferredDuring < 250 && syncAnswer != null && syncAnswer.StartsWith("sync-done")
            && deferredAnswer != null && deferredAnswer.StartsWith("deferred-done"),
            "sync stalled B for " + syncDelayed + " ms; deferred " + deferredDuring + " ms; answers " + syncAnswer + " / " + deferredAnswer);

        // T4: a page request with a 400 ms deadline whose answer comes after 1000 ms.
        a.Overlay.OnRequest("late", (payload, reply) => Task.Run(() => { Thread.Sleep(1000); reply("too-late"); }));
        a.Overlay.Post("ask-short", "1");
        string shortLine = a.Next("short", 5000);
        var extra = a.Drain("short", 1500);
        check("T4 a page request with a 400 ms deadline whose reply comes after 1000 ms resolves null at about 400 ms, once; the late reply is dropped",
            shortLine != null && shortLine.StartsWith("null in ") && pfUnder(shortLine, 800) && !pfUnder(shortLine, 350) && extra.Count == 0,
            shortLine + "; later " + string.Join(",", extra));

        // T5: a request of the mod's to a page that answers after 1500 ms, deadline 500 ms.
        int callbacks = 0;
        string answerValue = "unset";
        var clock = Stopwatch.StartNew();
        long answeredAt = -1;
        a.Overlay.Request("slowpage", "x", value =>
        {
            answeredAt = clock.ElapsedMilliseconds;
            answerValue = value ?? "null";
            Interlocked.Increment(ref callbacks);
        }, 500);
        wait(() => Volatile.Read(ref callbacks) > 0, 4000);
        string finished = a.Next("responder-finished", 4000);
        Thread.Sleep(600);
        pfSummary("Request deadline 500 ms, page answers after 1500 ms", "answer " + answerValue + " after " + answeredAt + " ms; page responder finished: "
            + (finished != null) + "; callbacks " + callbacks);
        check("T5 a request with a 500 ms deadline answers null between 500 ms and 500 ms plus the 250 ms sweep, once; the page's slow responder still runs to its end and its reply changes nothing",
            callbacks == 1 && answerValue == "null" && answeredAt >= 450 && answeredAt < 1100 && finished != null,
            "answer " + answerValue + " at " + answeredAt + " ms, callbacks " + callbacks + ", responder finished " + (finished != null));

        a.Overlay.Dispose();
        b.Overlay.Dispose();
        Thread.Sleep(500);
    }
}
