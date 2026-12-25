using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using WebOverlay;

// The window engine, second review pass: the answer to a page's own question
// reaches the document that asked, also when that document is not the mod's
// target (redirect-answer), and a rejected option entry or a malformed page
// request is named without quoting it (log-options). No input of any kind;
// the only addresses are on 127.0.0.1.
internal static partial class NewApi
{
    // ---- redirect-answer -------------------------------------------------

    private const string R24Head = @"<!doctype html><html><head><script>
      var q = new URLSearchParams(location.search);
      function note(kind, a, b) { overlay.send(kind, location.origin + '|' + (a === null ? '<null>' : a) + '|' + (b === undefined ? '' : b)); }
      function ask(channel, tag, deadline) {
        var at = performance.now();
        note('asking', tag);
        overlay.request(channel, tag, deadline).then(function (v) { note('got-' + tag, v, Math.round(performance.now() - at)); });
      }
      overlay.on('push', function (p) { note('pushed', p); });
      window.chrome.webview.addEventListener('message', function (e) {
        var d = String(e.data);
        if (d.charAt(0) !== '{') note('pushed', d);
      });
      overlay.onRequest('state', function () { note('modasked', 'state'); return 'state-of-' + location.pathname; });
      window.addEventListener('load', function () { note('loaded', location.pathname); });
    </script>";

    private static string r24Page(string path)
    {
        switch (path)
        {
            // The mod's target on the first origin.
            case "/home":
                return R24Head + @"<script>
                  overlay.on('go', function (u) { location.href = u; });
                  window.addEventListener('load', function () { setTimeout(function () { ask('menu', 'home', 4000); }, 500); });
                </script></head><body>home</body></html>";
            // Asks well after the load has completed.
            case "/ask":
                return R24Head + @"<script>
                  window.addEventListener('load', function () { setTimeout(function () { ask(q.get('c') || 'menu', 'ask', 4000); }, 500); });
                </script></head><body>ask</body></html>";
            // Asks from the first script of the page. With img=ms the load is
            // held back by an image the server delays.
            case "/early":
                return R24Head + @"<script>ask('menu', 'early', 4000);</script></head><body>early
                  <script>if (q.get('img')) document.write('<img src=""/slow?ms=' + q.get('img') + '"">');</script></body></html>";
            case "/gone":
                return R24Head + @"<script>
                  ask('slow', 'gone', 20000);
                  setTimeout(function () { location.href = '/second'; }, 700);
                </script></head><body>gone</body></html>";
            case "/second":
                return R24Head + @"<script>
                  window.addEventListener('load', function () { setTimeout(function () { ask('never', 'second', 3000); }, 300); });
                </script></head><body>second</body></html>";
            default:
                return R24Head + "</head><body>" + WebUtility.HtmlEncode(path) + "</body></html>";
        }
    }

    /// <summary>Two loopback listeners, so two origins. /go answers 302 to the second one.</summary>
    private sealed class R24Servers : IDisposable
    {
        private readonly HttpListener a = new HttpListener();
        private readonly HttpListener b = new HttpListener();
        public readonly string A, B;

        public R24Servers()
        {
            int portA = r23ClosedPort(), portB = r23ClosedPort();
            while (portB == portA)
                portB = r23ClosedPort();
            A = "http://127.0.0.1:" + portA;
            B = "http://127.0.0.1:" + portB;
            serve(a, A);
            serve(b, B);
        }

        private void serve(HttpListener listener, string origin)
        {
            listener.Prefixes.Add(origin + "/");
            listener.Start();
            new Thread(() =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = listener.GetContext(); }
                    catch { break; }
                    ThreadPool.QueueUserWorkItem(_ => respond(context));
                }
            }) { IsBackground = true }.Start();
        }

        private void respond(HttpListenerContext context)
        {
            try
            {
                string path = context.Request.Url.AbsolutePath;
                if (path == "/go")
                {
                    context.Response.StatusCode = 302;
                    context.Response.RedirectLocation = B + context.Request.QueryString["to"];
                }
                else if (path == "/slow")
                {
                    Thread.Sleep(int.Parse(context.Request.QueryString["ms"]));
                    context.Response.StatusCode = 404;
                }
                else
                {
                    byte[] page = Encoding.UTF8.GetBytes(r24Page(path));
                    context.Response.ContentType = "text/html; charset=utf-8";
                    context.Response.Headers["Cache-Control"] = "no-store";
                    context.Response.OutputStream.Write(page, 0, page.Length);
                }
                context.Response.Close();
            }
            catch (Exception e)
            {
                // A browser that left the page drops its connections.
                Console.WriteLine("[server] " + e.GetType().Name);
            }
        }

        /// <summary>The address on the first origin that redirects to <paramref name="target"/> on the second.</summary>
        public string Redirect(string target) => A + "/go?to=" + Uri.EscapeDataString(target);

        public void Dispose()
        {
            a.Stop();
            b.Stop();
        }
    }

    /// <summary>One overlay with both origins allowed, and everything its pages said, in order.</summary>
    private sealed class R24Rig : IDisposable
    {
        public readonly IWebOverlay Overlay;
        private readonly ConcurrentQueue<(string Kind, string Text, long At)> said = new ConcurrentQueue<(string, string, long)>();
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public readonly ConcurrentDictionary<string, int> Handled = new ConcurrentDictionary<string, int>();
        public readonly ConcurrentDictionary<string, long> HandledAt = new ConcurrentDictionary<string, long>();
        public volatile Action<string> Held;
        public volatile bool Failed;
        public volatile int PageLoadedCount;
        /// <summary>The script the "refuse" handler ran after its refused Navigate.</summary>
        public volatile R23Answer RefusedScript;

        public R24Rig(string title, R24Servers servers)
        {
            Overlay = WebOverlays.Create(title, new OverlayOptions
            {
                Width = 500,
                Height = 400,
                AllowedOrigins = new[] { servers.A, servers.B },
            });
            if (Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
            Overlay.Failed += () => Failed = true;
            Overlay.PageLoaded += () => PageLoadedCount++;
            Overlay.ChannelMessage += (c, p) => said.Enqueue((c, p, Clock.ElapsedMilliseconds));
            Overlay.OnRequest("menu", p => { count(p); return "menu-for-" + p; });
            Overlay.OnRequest("later", (p, reply) =>
            {
                count(p);
                new Thread(() => { Thread.Sleep(600); reply("later-for-" + p); }) { IsBackground = true }.Start();
            });
            Overlay.OnRequest("slow", (p, reply) => { count(p); Held = reply; });
            Overlay.OnRequest("never", (p, reply) => count(p));
            // Names a page the filter refuses, sends on its own, then answers.
            Overlay.OnRequest("refuse", p =>
            {
                count(p);
                Overlay.Navigate(R24Refused);
                Overlay.Post("MOD-raw-refused");
                Overlay.Post("push", "MOD-plain-refused");
                Overlay.Post("push", "MOD-retain-refused", PostOptions.Retain);
                var script = new R23Answer();
                RefusedScript = script;
                Overlay.ExecuteScript("note('pushed', 'MOD-script-refused'); 'ran'", script.Take);
                return "refused-for-" + p;
            });
        }

        private void count(string tag)
        {
            Handled.AddOrUpdate(tag, 1, (_, n) => n + 1);
            HandledAt[tag] = Clock.ElapsedMilliseconds;
        }

        public int Times(string tag) => Handled.TryGetValue(tag, out int n) ? n : 0;

        /// <summary>Every message of a kind, as "origin|a|b".</summary>
        public List<string> All(string kind) => said.ToArray().Where(m => m.Kind == kind).Select(m => m.Text).ToList();

        public long At(string kind) => said.ToArray().Where(m => m.Kind == kind).Select(m => m.At).DefaultIfEmpty(-1).First();

        public string First(string kind) => All(kind).FirstOrDefault();

        public bool Heard(string kind, int timeoutMs = 20000)
        {
            wait(() => All(kind).Count > 0 || Failed, timeoutMs);
            return All(kind).Count > 0;
        }

        public void Dispose()
        {
            Overlay.Dispose();
            Thread.Sleep(300);
        }
    }

    /// <summary>Whether "origin|value|ms" is this value on this origin; ms comes out.</summary>
    private static bool r24Got(string message, string origin, string value, out int ms)
    {
        ms = -1;
        string[] parts = (message ?? "").Split('|');
        if (parts.Length != 3)
            return false;
        int.TryParse(parts[2], out ms);
        return parts[0] == origin && parts[1] == value;
    }

    /// <summary>One redirect or direct case: the handler runs once and the page receives its value.</summary>
    private static void r24AnswerRow(R24Servers servers, string row, string label, string target, string tag, string value,
        Func<R24Rig, (bool, string)> control)
    {
        Program.ClearLog();
        using (var rig = new R24Rig("Redirect" + row, servers))
        {
            rig.Overlay.Navigate(servers.Redirect(target));
            bool heard = rig.Heard("got-" + tag);
            rig.Heard("loaded");
            Thread.Sleep(800);
            bool right = r24Got(rig.First("got-" + tag), servers.B, value, out int ms);
            (bool reached, string how) = control(rig);
            check(row + " " + label,
                heard && right && rig.Times(tag) == 1 && rig.All("got-" + tag).Count == 1 && ms >= 0 && ms < 3000
                && reached && rig.PageLoadedCount == 0 && !rig.Overlay.IsPageLoaded,
                "page got " + r23Text(rig.First("got-" + tag)) + " (origin|value|ms, deadline 4000), handler runs " + rig.Times(tag)
                + ", " + how + ", PageLoaded raised " + rig.PageLoadedCount + "x, IsPageLoaded " + rig.Overlay.IsPageLoaded
                + ", warnings: " + (Program.AllWarnings().Count == 0 ? "none" : string.Join(" / ", Program.AllWarnings())));
        }
    }

    internal static void RedirectAnswer()
    {
        setDiagnose(true);
        using var servers = new R24Servers();
        Console.WriteLine("origin of the target " + servers.A + ", second origin " + servers.B);

        // ---- control ------------------------------------------------------
        using (var rig = new R24Rig("RedirectControl", servers))
        {
            rig.Overlay.Navigate(servers.A + "/home");
            bool heard = rig.Heard("got-home");
            check("RA1 control: a page on the target origin asks and receives the handler's value",
                heard && r24Got(rig.First("got-home"), servers.A, "menu-for-home", out int ms) && rig.Times("home") == 1,
                "page got " + r23Text(rig.First("got-home")) + ", handler runs " + rig.Times("home"));
        }

        // ---- the redirect -------------------------------------------------
        r24AnswerRow(servers, "RA2", "302 to the second origin, the page asks after its load: one handler run and its value",
            "/ask", "ask", "menu-for-ask",
            rig => (rig.At("loaded") >= 0 && rig.At("loaded") < rig.At("asking"),
                "load reported at " + rig.At("loaded") + " ms, question at " + rig.At("asking") + " ms"));
        r24AnswerRow(servers, "RA3", "the handler keeps the reply and answers 600 ms later",
            "/ask?c=later", "ask", "later-for-ask",
            rig => (rig.At("got-ask") - rig.At("asking") >= 550,
                "question to answer " + (rig.At("got-ask") - rig.At("asking")) + " ms on the mod's clock"));
        r24AnswerRow(servers, "RA4", "the page asks from its first inline script",
            "/early", "early", "menu-for-early",
            rig => (rig.At("asking") >= 0 && rig.At("asking") <= rig.At("loaded"),
                "question at " + rig.At("asking") + " ms, load reported at " + rig.At("loaded") + " ms"));
        r24AnswerRow(servers, "RA5", "the same while an image holds the load back for 1500 ms, so the answer waits in the outbox",
            "/early?img=1500", "early", "menu-for-early",
            rig => (rig.HandledAt.TryGetValue("early", out long at) && rig.At("loaded") - at >= 1000,
                "handler ran " + (rig.HandledAt.TryGetValue("early", out long h) ? rig.At("loaded") - h : -1)
                + " ms before the load was reported"));

        // ---- what the mod sends on its own --------------------------------
        using (var rig = new R24Rig("RedirectOwnSends", servers))
        {
            rig.Overlay.Navigate(servers.A + "/home");
            rig.Heard("got-home");
            var onA = new R23Answer();
            rig.Overlay.Post("MOD-raw-A");
            rig.Overlay.Post("push", "MOD-plain-A");
            rig.Overlay.ExecuteScript("note('pushed', 'MOD-script-A'); 'ran'", onA.Take);
            wait(() => rig.All("pushed").Count >= 3 && onA.Count > 0, 8000);
            check("RA6 control: on the target, Post, PostToChannel and ExecuteScript reach the page",
                rig.All("pushed").Count == 3 && onA.Value == "\"ran\"",
                "page received " + string.Join(", ", rig.All("pushed")) + "; script " + onA);

            // Buffered: sent while the redirect is under way and the image
            // holds the load back.
            Program.ClearLog();
            var buffered = new R23Answer();
            r23OnOverlay(() =>
            {
                rig.Overlay.Navigate(servers.Redirect("/early?img=1500"));
                rig.Overlay.Post("MOD-raw-buffered");
                rig.Overlay.Post("push", "MOD-plain-buffered");
                rig.Overlay.Post("push", "MOD-retain-buffered", PostOptions.Retain);
                rig.Overlay.ExecuteScript("note('pushed', 'MOD-script-buffered'); 'ran'", buffered.Take);
            });
            bool heard = rig.Heard("got-early");
            wait(() => buffered.Count > 0, 8000);
            Thread.Sleep(1000);
            List<string> reached = rig.All("pushed").Where(m => m.StartsWith(servers.B + "|")).ToList();
            check("RA7 sends buffered during the redirect do not reach the second origin, the script is answered null, the page's own answer arrives",
                heard && r24Got(rig.First("got-early"), servers.B, "menu-for-early", out _) && reached.Count == 0
                && buffered.Count == 1 && buffered.Value == null && Program.WarningContains("buffered send(s)"),
                "page got " + r23Text(rig.First("got-early")) + "; received on the second origin: "
                + (reached.Count == 0 ? "nothing" : string.Join(", ", reached)) + "; script " + buffered
                + "; warnings: " + string.Join(" / ", Program.AllWarnings()));

            // Live: the second origin is up and its load is over.
            Program.ClearLog();
            var live = new R23Answer();
            rig.Overlay.Post("MOD-raw-live");
            rig.Overlay.Post("push", "MOD-plain-live");
            rig.Overlay.Post("push", "MOD-retain-live", PostOptions.Retain);
            rig.Overlay.ExecuteScript("note('pushed', 'MOD-script-live'); 'ran'", live.Take);
            wait(() => live.Count > 0, 8000);
            Thread.Sleep(1000);
            reached = rig.All("pushed").Where(m => m.StartsWith(servers.B + "|")).ToList();
            int messageWarnings = Program.AllWarnings().Count(w => w.Contains("dropped a message; the page is not the mod's target document."));
            check("RA8 sends made while the second origin shows do not reach it, the script is answered null, the warnings are there",
                reached.Count == 0 && live.Count == 1 && live.Value == null && messageWarnings == 3
                && Program.WarningContains("dropped a script; the page is not the mod's target document."),
                "received on the second origin: " + (reached.Count == 0 ? "nothing" : string.Join(", ", reached)) + "; script " + live
                + "; 'dropped a message' warnings " + messageWarnings + " for 3 messages; warnings: " + string.Join(" / ", Program.AllWarnings()));
        }

        // ---- a late answer for a document that has gone -------------------
        using (var rig = new R24Rig("RedirectGone", servers))
        {
            rig.Overlay.Navigate(servers.Redirect("/gone"));
            bool second = rig.Heard("asking", 20000);
            wait(() => rig.Times("second") == 1 || rig.Failed, 20000);
            bool secondAsked = rig.Times("second") == 1;
            bool held = rig.Held != null;
            rig.Held?.Invoke("slow-for-gone");
            rig.Heard("got-second", 10000);
            Thread.Sleep(800);
            bool nul = r24Got(rig.First("got-second"), servers.B, "<null>", out int ms);
            check("RA9 an answer given after the asking document has gone is not delivered to the one that followed (same question number)",
                second && held && secondAsked && nul && ms >= 2900 && rig.All("got-gone").Count == 0
                && rig.All("got-second").Count == 1,
                "reply kept " + held + ", given after the next page's question reached the handler " + secondAsked
                + "; next page got " + r23Text(rig.First("got-second")) + " (deadline 3000), gone page's answers " + rig.All("got-gone").Count);
        }

        // ---- a request of the mod while the page ends up elsewhere ---------
        using (var rig = new R24Rig("RedirectModRequest", servers))
        {
            rig.Overlay.Navigate(servers.A + "/home");
            rig.Heard("got-home");
            var request = new R23Answer();
            bool loadedAtCall = true;
            const int Deadline = 8000;
            r23OnOverlay(() =>
            {
                rig.Overlay.Navigate(servers.Redirect("/early?img=1500"));
                rig.Overlay.Request("state", "", request.Take, Deadline);
                loadedAtCall = rig.All("loaded").Any(m => m.StartsWith(servers.B + "|"));
            });
            wait(() => request.Count > 0, Deadline + 3000);
            bool onB = rig.Heard("got-early");
            Thread.Sleep(500);
            check("RA10 a mod request made while the page is on its way to the second origin is answered null well before its deadline",
                !loadedAtCall && onB && request.Count == 1 && request.Value == null && request.After < 5000
                && rig.All("modasked").Count == 0,
                "answered " + r23Text(request.Value) + " after " + request.After + " ms (deadline " + Deadline + " ms), "
                + request.Count + "x; second origin was asked " + rig.All("modasked").Count + "x");

            // Not a row: the same call made once the other origin is up.
            var later = new R23Answer();
            rig.Overlay.Request("state", "", later.Take, 3000);
            wait(() => later.Count > 0, 6000);
            Console.WriteLine("INFO a mod request made after the second origin had loaded: " + later + " (deadline 3000 ms)");
        }

        // ---- a link, no redirect ------------------------------------------
        using (var rig = new R24Rig("RedirectLink", servers))
        {
            rig.Overlay.Navigate(servers.A + "/home");
            rig.Heard("got-home");
            rig.Overlay.Post("go", servers.B + "/ask");
            rig.Heard("got-ask");
            check("RA11 a link from the target page to the second origin: the document there asks and receives the value",
                r24Got(rig.First("got-ask"), servers.B, "menu-for-ask", out _) && rig.Times("ask") == 1,
                "page got " + r23Text(rig.First("got-ask")) + ", handler runs " + rig.Times("ask"));

            rig.Overlay.Navigate(servers.A + "/home");
            wait(() => rig.All("got-home").Count >= 2, 15000);
            var back = new R23Answer();
            rig.Overlay.Request("state", "", back.Take, 8000);
            rig.Overlay.Post("push", "MOD-back");
            wait(() => back.Count > 0 && rig.All("pushed").Count > 0, 8000);
            check("RA12 after the mod navigates back to its target, the page's question, the mod's request and a post work again",
                rig.All("got-home").Count == 2 && r24Got(rig.All("got-home")[1], servers.A, "menu-for-home", out _)
                && back.Value == "state-of-/home" && rig.All("pushed").Contains(servers.A + "|MOD-back|"),
                "page got " + string.Join(", ", rig.All("got-home")) + "; request " + back + "; pushed " + string.Join(", ", rig.All("pushed")));
        }

        // ---- an answer given after a refused call of the handler ----------
        r24Refusal(servers, "RA13", "after a redirect to the second origin", false,
            rig => rig.Overlay.Navigate(servers.Redirect("/ask?c=refuse")));
        r24Refusal(servers, "RA16", "after a link to the second origin", false, rig =>
        {
            rig.Overlay.Navigate(servers.A + "/home");
            rig.Heard("got-home");
            rig.Overlay.Post("go", servers.B + "/ask?c=refuse");
        });
        r24Refusal(servers, "RA19", "control, the target page showing", true,
            rig => rig.Overlay.Navigate(servers.A + "/ask?c=refuse"));

        setDiagnose(false);
        finish();
    }

    private const string R24Refused = "file:///C:/Windows/win.ini";

    /// <summary>
    /// The page asks, the mod's handler names a refused address, sends on its
    /// own and answers. Three rows, numbered from <paramref name="first"/>.
    /// </summary>
    private static void r24Refusal(R24Servers servers, string first, string how, bool onTarget, Action<R24Rig> reach)
    {
        int number = int.Parse(first.Substring(2));
        string origin = onTarget ? servers.A : servers.B;
        Program.ClearLog();
        using (var rig = new R24Rig("Redirect" + first, servers))
        {
            reach(rig);
            bool heard = rig.Heard("got-ask");
            wait(() => Program.WarningContains("blocked navigation to"), 8000);
            Thread.Sleep(1500);
            bool refused = Program.WarningContains("blocked navigation to");
            bool asked = (rig.First("asking") ?? "").Length > 0 && rig.All("asking").Any(m => m == origin + "|ask|");
            List<string> pushed = rig.All("pushed").Where(m => m.Contains("-refused")).ToList();
            string warnings = string.Join(" / ", Program.AllWarnings());
            R23Answer script = rig.RefusedScript;

            check("RA" + number + " " + how + ": the handler's Navigate was refused and logged, one handler run",
                asked && refused && rig.Times("ask") == 1,
                "asked from " + origin + " " + asked + ", handler runs " + rig.Times("ask") + ", warnings: " + warnings);
            check("RA" + (number + 1) + " " + how + ": the page that stays receives the handler's value, not null",
                refused && heard && r24Got(rig.First("got-ask"), origin, "refused-for-ask", out int ms) && ms < 3000
                && rig.All("got-ask").Count == 1,
                "page got " + r23Text(rig.First("got-ask")) + " (origin|value|ms, deadline 4000)");
            string received = pushed.Count == 0 ? "nothing" : string.Join(", ", pushed);
            string detail = "page received " + received + "; script " + (script == null ? "<not run>" : script.ToString())
                + "; IsPageLoaded " + rig.Overlay.IsPageLoaded;
            if (onTarget)
                check("RA" + (number + 2) + " " + how + ": the mod's sends and the script of the handler arrive",
                    refused && pushed.Count == 4 && pushed.All(m => m.StartsWith(origin + "|"))
                    && script != null && script.Count == 1 && script.Value == "\"ran\"", detail);
            else
                check("RA" + (number + 2) + " " + how + ": the mod's own sends made in the handler do not reach it",
                    refused && rig.Times("ask") == 1 && pushed.Count == 0 && (script == null || script.Value != "\"ran\""),
                    detail);
        }
    }

    // ---- log-options -----------------------------------------------------

    private const string R24Secret = "https://MARKU:MARKP@h.example:443/?token=MARKT#MARKF";

    private sealed class R24Created
    {
        public IWebOverlay Overlay;
        public volatile bool Ready, Failed;
        public readonly ConcurrentQueue<string> Messages = new ConcurrentQueue<string>();

        public R24Created(string title, OverlayOptions options)
        {
            options.Width = 400;
            options.Height = 300;
            Overlay = WebOverlays.Create(title, options);
            if (Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
            Overlay.Ready += () => Ready = true;
            Overlay.Failed += () => Failed = true;
            Overlay.MessageReceived += m => Messages.Enqueue(m);
        }

        public void Settle()
        {
            wait(() => Ready || Failed, 25000);
            Thread.Sleep(500);
        }
    }

    /// <summary>Everything said since the last clear, with the overlay's failure text.</summary>
    private static List<string> r24Said(IWebOverlay overlay)
    {
        List<string> lines = r23Lines();
        if (overlay.FailureMessage != null)
            lines.Add("FailureMessage: " + overlay.FailureMessage);
        return lines;
    }

    private static void r24TextRow(string label, IWebOverlay overlay, bool precondition, string[] wanted, string[] unwanted = null)
    {
        List<string> lines = r24Said(overlay);
        List<string> missing = wanted.Where(w => !lines.Any(l => l.Contains(w))).ToList();
        var forbidden = new List<string> { "MARK" };
        if (unwanted != null)
            forbidden.AddRange(unwanted);
        List<string> leaks = lines.Where(l => forbidden.Any(l.Contains)).ToList();
        string shown = string.Join(" / ", lines.Where(l => wanted.Any(l.Contains) || l.StartsWith("FailureMessage")));
        check(label, precondition && missing.Count == 0 && leaks.Count == 0,
            "precondition " + precondition
            + (leaks.Count > 0 ? "; PRINTED: " + string.Join(" / ", leaks) : "")
            + (missing.Count > 0 ? "; missing: " + string.Join(" + ", missing) + "; lines: " + string.Join(" / ", lines) : "; " + shown));
    }

    internal static void LogOptions()
    {
        setDiagnose(true);
        string folder = Path.Combine(Path.GetTempPath(), "log-options-probe");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.html"),
            "<!doctype html><script>window.chrome.webview.postMessage('vhost-page');</script>");
        const string runs = "window.chrome.webview.postMessage('user-script-ran');";

        // ---- user script origins -----------------------------------------
        Program.ClearLog();
        var scripts = new R24Created("LogOptionsScript", new OverlayOptions
        {
            UserScripts = new[] { new UserScript(runs) { Origins = new[] { "null", R24Secret, "C:\\MARKDIR\\x" } } },
        });
        scripts.Overlay.LoadHtml("<p>scripts</p>");
        scripts.Settle();
        wait(() => scripts.Messages.Contains("user-script-ran"), 10000);
        r24TextRow("LO1 a user script's rejected origins are named by position (2 and 3) and not quoted; the valid first entry still works",
            scripts.Overlay, scripts.Ready && scripts.Messages.Contains("user-script-ran"),
            new[] { "user script 1: the origin at position 2 is not", "user script 1: the origin at position 3 is not" },
            new[] { "is skipped", "position 1 is not" });
        scripts.Overlay.Dispose();

        Program.ClearLog();
        var goodScript = new R24Created("LogOptionsScriptGood", new OverlayOptions
        {
            UserScripts = new[] { new UserScript(runs) { Origins = new[] { "null", "https://ok.example" } } },
        });
        goodScript.Overlay.LoadHtml("<p>scripts</p>");
        goodScript.Settle();
        wait(() => goodScript.Messages.Contains("user-script-ran"), 10000);
        check("LO2 control: valid origins are accepted with no origin warning",
            goodScript.Ready && goodScript.Messages.Contains("user-script-ran") && !r23Lines().Any(l => l.Contains("the origin at position")),
            "ready=" + goodScript.Ready + " ran=" + goodScript.Messages.Contains("user-script-ran")
            + " warnings=" + string.Join(" / ", Program.AllWarnings()));
        goodScript.Overlay.Dispose();

        // ---- AcceptCertificates ------------------------------------------
        r24Certificate("LO3 an AcceptCertificates authority that is a whole address: the failure names entry 1 and quotes nothing",
            new[] { new AcceptedCertificate(R24Secret) }, "AcceptCertificates entry 1: ");
        r24Certificate("LO4 an authority with a password and no scheme: entry 1, not quoted",
            new[] { new AcceptedCertificate("user:MARKP") }, "AcceptCertificates entry 1: ");
        r24Certificate("LO5 a valid entry followed by a bad one: the failure names entry 2",
            new[] { new AcceptedCertificate("h.example:443", new string('a', 64)), new AcceptedCertificate(R24Secret) },
            "AcceptCertificates entry 2: ");

        Program.ClearLog();
        var goodCertificate = new R24Created("LogOptionsCertGood", new OverlayOptions
        {
            AllowedOrigins = new[] { "https://h.example" },
            AcceptCertificates = new[] { new AcceptedCertificate("h.example:443", new string('a', 64)) },
        });
        goodCertificate.Overlay.LoadHtml("<p>cert</p>");
        goodCertificate.Settle();
        check("LO6 control: a valid certificate entry is accepted with no warning about it",
            goodCertificate.Ready && !goodCertificate.Failed && !r23Lines().Any(l => l.Contains("AcceptCertificates entry")),
            "ready=" + goodCertificate.Ready + " failed=" + goodCertificate.Failed + " warnings=" + string.Join(" / ", Program.AllWarnings()));
        goodCertificate.Overlay.Dispose();

        // ---- VirtualHosts -------------------------------------------------
        r24VirtualHosts("LO7 a VirtualHosts host that is a whole address: entry 1, not quoted",
            new[] { new VirtualHost(R24Secret, folder) },
            new[] { "VirtualHosts entry 1: a virtual host name must be a bare host" }, null);
        r24VirtualHosts("LO8 a good host with a folder that does not exist: host name and position, not the folder",
            new[] { new VirtualHost("a.assets", folder), new VirtualHost("b.assets", "C:\\Users\\MARKDIR\\none-here") },
            new[] { "virtual host b.assets (VirtualHosts entry 2): the folder is empty or does not exist." },
            new[] { "none-here", "C:\\Users" });
        r24VirtualHosts("LO9 a null entry before a bad one: the position counts the null entry",
            new VirtualHost[] { null, new VirtualHost(R24Secret, folder) },
            new[] { "VirtualHosts entry 1: a virtual host name", "VirtualHosts entry 2: a virtual host name" }, null);

        Program.ClearLog();
        var goodHost = new R24Created("LogOptionsHostGood", new OverlayOptions
        {
            VirtualHosts = new[] { new VirtualHost("a.assets", folder) },
        });
        goodHost.Overlay.Navigate("https://a.assets/index.html");
        goodHost.Settle();
        wait(() => goodHost.Messages.Contains("vhost-page"), 10000);
        check("LO10 control: a valid mapping serves its page with no VirtualHosts warning",
            goodHost.Ready && goodHost.Messages.Contains("vhost-page")
            && !r23Lines().Any(l => l.Contains("VirtualHosts entry") || l.Contains("virtual host a.assets")),
            "ready=" + goodHost.Ready + " page=" + goodHost.Messages.Contains("vhost-page")
            + " warnings=" + string.Join(" / ", Program.AllWarnings()));
        goodHost.Overlay.Dispose();

        // ---- what a page sends where a shape or an edge is expected -------
        const string longText = R24Secret;
        r24PageRow("LO11 a long malformed shape is reported by its length only", "__wo.shape", longText,
            "ignored a malformed shape from the page (a text of " + longText.Length + " characters)", null);
        r24PageRow("LO12 a short lower-case word as a shape is quoted", "__wo.shape", "rounded",
            "ignored a malformed shape from the page (\"rounded\")", null);
        r24PageRow("LO13 a long malformed move or resize request is reported by its length only", "__wo.drag", longText,
            "malformed move or resize request from the page (a text of " + longText.Length + " characters)", null);
        r24PageRow("LO14 a mistyped edge is quoted", "__wo.drag", "bottom-rigth",
            "malformed move or resize request from the page (\"bottom-rigth\")", null);
        r24PageRow("LO15 a short text that is not only a to z and hyphen is reported by its length", "__wo.drag", "C:\\MARKDIR",
            "malformed move or resize request from the page (a text of 10 characters)", null);
        r24PageRow("LO16 21 lower-case letters, one over the limit, are reported by their length", "__wo.drag", new string('q', 21),
            "malformed move or resize request from the page (a text of 21 characters)", new string('q', 21));

        setDiagnose(false);
        finish();
    }

    private static void r24Certificate(string label, AcceptedCertificate[] entries, string wanted)
    {
        Program.ClearLog();
        var created = new R24Created("LogOptionsCert", new OverlayOptions
        {
            AllowedOrigins = new[] { "https://h.example" },
            AcceptCertificates = entries,
        });
        created.Settle();
        r24TextRow(label, created.Overlay,
            created.Failed && created.Overlay.Failure == OverlayFailure.AcceptCertificatesInvalid
            && (created.Overlay.FailureMessage ?? "").Contains(wanted),
            new[] { wanted }, new[] { "h.example" });
        created.Overlay.Dispose();
    }

    private static void r24VirtualHosts(string label, VirtualHost[] hosts, string[] wanted, string[] unwanted)
    {
        Program.ClearLog();
        var created = new R24Created("LogOptionsHost", new OverlayOptions { VirtualHosts = hosts });
        created.Settle();
        r24TextRow(label, created.Overlay,
            created.Failed && created.Overlay.Failure == OverlayFailure.VirtualHostFailed, wanted, unwanted);
        created.Overlay.Dispose();
    }

    private static void r24PageRow(string label, string channel, string payload, string wanted, string unwanted)
    {
        Program.ClearLog();
        var created = new R24Created("LogOptionsPage", new OverlayOptions());
        bool sent = false;
        created.Overlay.ChannelMessage += (c, p) => { if (c == "sent") sent = true; };
        string message = "{\"__wo\":1,\"t\":\"m\",\"c\":\"" + channel + "\",\"p\":\""
            + payload.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}";
        string literal = "'" + message.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
        created.Overlay.LoadHtml("<script>window.chrome.webview.postMessage(" + literal + "); overlay.send('sent', '');</script>");
        wait(() => sent || created.Failed, 25000);
        Thread.Sleep(500);
        r24TextRow(label, created.Overlay, sent, new[] { wanted }, unwanted == null ? null : new[] { unwanted });
        created.Overlay.Dispose();
    }
}
