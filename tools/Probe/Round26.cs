using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using WebOverlay;

// The window engine and several Navigate or LoadHtml calls in quick succession
// (quick-targets): which page ends up showing, what reaches it, and what the
// library says on the way. No input of any kind; two loopback listeners on
// 127.0.0.1 serve the pages reached by address.
//
// The calls of a row are public calls made inside one piece of work on the
// overlay thread, so all of them are queued and then run in one pass without a
// message being dispatched in between. A further queued action reads the
// window's own fields behind them: that is the control that the later call
// really came while the start of the earlier one was still owed.
internal static partial class NewApi
{
    private const int R26Settle = 1500;

    private static string r26Html(string name) => @"<!doctype html><html><body>" + name + @"<script>
      var got = [];
      ['between', 'bkeep', 'after', 'akeep'].forEach(function (c) {
        overlay.on(c, function (p) {
          got.push(c + '=' + p);
          if (location.search.indexOf('tell=1') >= 0) overlay.send('got', '" + name + @":' + c + '=' + p);
        });
      });
      overlay.on('gotwo', function (p) {
        var parts = p.split('|');
        location.href = parts[1];
        setTimeout(function () { location.href = parts[2]; }, Number(parts[0]));
      });
      window.PAGE = '" + name + @"';
      var nonce = String(Date.now()) + String(Math.random()).slice(2, 8);
      overlay.onRequest('who', function () { return '" + name + @":' + nonce; });
      overlay.on('report', function () { overlay.send('report', '" + name + @"|' + got.join(',')); });
      overlay.on('go', function (u) { overlay.send('going', '" + name + @"'); location.href = u; });
      window.addEventListener('hashchange', function () { overlay.send('hash', location.href); });
      overlay.on('back', function () { history.back(); });
      overlay.on('gostop', function (p) {
        var bar = p.indexOf('|');
        location.href = p.slice(bar + 1);
        setTimeout(function () { window.stop(); overlay.send('stopped', '" + name + @"'); }, Number(p.slice(0, bar)));
      });
      overlay.on('askgo', function (u) {
        overlay.request('q', 'x', 30000).then(function (v) { overlay.send('answered', String(v)); });
        location.href = u;
      });
      overlay.send('nonce', nonce);
      overlay.send('loaded', '" + name + @"');
    </script></body></html>";

    private sealed class R26Servers : IDisposable
    {
        private readonly HttpListener one = new HttpListener();
        private readonly HttpListener two = new HttpListener();
        private readonly ConcurrentDictionary<string, int> requests = new ConcurrentDictionary<string, int>();
        public readonly string One, Two;
        /// <summary>Opened to answer the subresource /hold that page L pulls.</summary>
        public readonly ManualResetEventSlim Hold = new ManualResetEventSlim(false);
        /// <summary>Opened to answer /H with its redirect.</summary>
        public readonly ManualResetEventSlim Redirect = new ManualResetEventSlim(false);
        /// <summary>Opened to answer a page asked for with ?held=1.</summary>
        public readonly ManualResetEventSlim Page = new ManualResetEventSlim(false);
        /// <summary>What became of the last answer to such a page.</summary>
        public volatile string Answered = "not answered";
        /// <summary>What became of the last answer to /H.</summary>
        public volatile string Redirected = "not answered";

        public R26Servers()
        {
            int first = r23ClosedPort(), second = r23ClosedPort();
            while (second == first)
                second = r23ClosedPort();
            One = "http://127.0.0.1:" + first;
            Two = "http://127.0.0.1:" + second;
            serve(one, One);
            serve(two, Two);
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
                string name = context.Request.Url.AbsolutePath.TrimStart('/');
                // Any page name with ?to=X answers 302 to X on the second origin.
                string to = context.Request.QueryString["to"];
                if (name.Length == 1 && to != null)
                {
                    context.Response.StatusCode = 302;
                    context.Response.RedirectLocation = Two + "/" + to;
                    context.Response.Close();
                    return;
                }
                // Held open until the row says so: a page that pulls it is
                // still loading.
                if (name == "hold")
                {
                    requests.AddOrUpdate(name, 1, (_, n) => n + 1);
                    Hold.Wait(30000);
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    return;
                }
                // A redirect to an origin no overlay here allows (the same
                // listener port under the name localhost), answered only
                // when the row says so.
                if (name == "H")
                {
                    requests.AddOrUpdate(name, 1, (_, n) => n + 1);
                    Redirect.Wait(30000);
                    try
                    {
                        context.Response.StatusCode = 302;
                        context.Response.RedirectLocation = One.Replace("127.0.0.1", "localhost") + "/Z";
                        context.Response.Close();
                        Redirected = "302 written";
                    }
                    catch (Exception e) { Redirected = "302 not written (" + e.GetType().Name + ")"; }
                    return;
                }
                // The document of the inner frame of page M.
                if (name == "frame")
                {
                    byte[] inner = Encoding.UTF8.GetBytes("<!doctype html><script>parent.postMessage('frame"
                        + context.Request.QueryString["n"] + "', '*');</script>");
                    context.Response.ContentType = "text/html; charset=utf-8";
                    context.Response.Headers["Cache-Control"] = "no-store";
                    context.Response.OutputStream.Write(inner, 0, inner.Length);
                    context.Response.Close();
                    return;
                }
                if (name.Length != 1)
                {
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    return;
                }
                requests.AddOrUpdate(name, 1, (_, n) => n + 1);
                // An answer given late that brings no document: status 204,
                // or an attachment.
                string after = context.Request.QueryString["after"];
                if (after != null)
                {
                    Thread.Sleep(int.Parse(after));
                    if (context.Request.QueryString["answer"] == "attach")
                    {
                        byte[] file = Encoding.UTF8.GetBytes("probe");
                        context.Response.ContentType = "application/octet-stream";
                        context.Response.Headers["Content-Disposition"] = "attachment; filename=\"probe.bin\"";
                        context.Response.OutputStream.Write(file, 0, file.Length);
                    }
                    else
                    {
                        context.Response.StatusCode = 204;
                    }
                    context.Response.Close();
                    return;
                }
                // A response that ends a navigation without a document.
                if (context.Request.QueryString["none"] != null)
                {
                    context.Response.StatusCode = 204;
                    context.Response.Close();
                    return;
                }
                string delay = context.Request.QueryString["ms"];
                if (delay != null)
                    Thread.Sleep(int.Parse(delay));
                // Held open until the row says so: a navigation that has
                // started and has no document yet.
                bool held = context.Request.QueryString["held"] != null;
                if (held)
                    Page.Wait(30000);
                string body = r26Html(name);
                if (name == "M")
                    body = body.Replace("</body>", "<iframe id=\"f\" src=\"/frame?n=1\"></iframe><script>"
                        + "window.addEventListener('message', function (e) { overlay.send('frame', String(e.data)); });"
                        + "overlay.on('reframe', function (u) { document.getElementById('f').src = u; });"
                        + "</script></body>");
                if (name == "L")
                    body = body.Replace("</body>", "<img src=\"/hold\"></body>");
                // A page that says again and again that it is running.
                if (context.Request.QueryString["beat"] != null)
                    body = body.Replace("</body>", "<script>setInterval(function () { overlay.send('beat', nonce); }, "
                        + "200);</script></body>");
                byte[] page = Encoding.UTF8.GetBytes(body);
                context.Response.ContentType = "text/html; charset=utf-8";
                // With ?cache=1 the browser may keep the document for history.
                if (context.Request.QueryString["cache"] == null)
                    context.Response.Headers["Cache-Control"] = "no-store";
                try
                {
                    context.Response.OutputStream.Write(page, 0, page.Length);
                    context.Response.Close();
                    if (held)
                        Answered = "page written";
                }
                catch (Exception e) when (held) { Answered = "page not written (" + e.GetType().Name + ")"; }
            }
            catch (Exception e)
            {
                // A browser that left the page drops its connections.
                Console.WriteLine("[server] " + e.GetType().Name);
            }
        }

        public int Requests(string name) => requests.TryGetValue(name, out int n) ? n : 0;

        public string Url(string name) => One + "/" + name;

        public void Dispose()
        {
            one.Stop();
            two.Stop();
        }
    }

    private sealed class R26Rig : IDisposable
    {
        public readonly IWebOverlay Overlay;
        public readonly ConcurrentQueue<string> Loads = new ConcurrentQueue<string>();
        private volatile string report;
        public volatile bool Failed;
        public volatile bool Ready;
        public volatile int PageLoads;
        public long LoadedStamp;
        public volatile int Going;
        public volatile string Nonce = "<none>";
        public volatile int Beats;
        public volatile string BeatNonce = "<none>";
        public readonly ConcurrentQueue<string> Frames = new ConcurrentQueue<string>();
        public readonly ConcurrentQueue<long> Hashes = new ConcurrentQueue<long>();
        public readonly ConcurrentQueue<string> Answered = new ConcurrentQueue<string>();
        /// <summary>What pages asked for with ?tell=1 say they received, as "page:channel=payload".</summary>
        public readonly ConcurrentQueue<string> Got = new ConcurrentQueue<string>();

        public R26Rig(string title, R26Servers servers, Action<IWebOverlay> onReady = null, string extraOrigin = null)
        {
            Overlay = WebOverlays.Create(title, new OverlayOptions
            {
                Width = 400,
                Height = 300,
                RememberBounds = false,
                AllowedOrigins = extraOrigin == null ? new[] { servers.One, servers.Two }
                    : new[] { servers.One, servers.Two, extraOrigin },
            });
            if (Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
            Overlay.Failed += () => Failed = true;
            Overlay.PageLoaded += () =>
            {
                Interlocked.Exchange(ref LoadedStamp, Stopwatch.GetTimestamp());
                PageLoads++;
            };
            Overlay.ChannelMessage += (c, p) =>
            {
                if (c == "loaded") Loads.Enqueue(p);
                else if (c == "report") report = p ?? "";
                else if (c == "going") Going++;
                else if (c == "nonce") Nonce = p;
                else if (c == "frame") Frames.Enqueue(p);
                else if (c == "beat") { BeatNonce = p; Beats++; }
                else if (c == "hash") Hashes.Enqueue(Stopwatch.GetTimestamp());
                else if (c == "answered") Answered.Enqueue(p);
                else if (c == "got") Got.Enqueue(p);
            };
            Overlay.Ready += () =>
            {
                onReady?.Invoke(Overlay);
                Ready = true;
            };
            wait(() => Ready || Failed, 25000);
        }

        public T Field<T>(string name) => (T)r23Field(r23Field(Overlay, "window"), name);

        public bool WaitFor(string name, int after, int timeoutMs = 15000)
        {
            wait(() => (Loads.Skip(after).LastOrDefault() == name && Overlay.IsPageLoaded) || Failed, timeoutMs);
            return Loads.Skip(after).LastOrDefault() == name && Overlay.IsPageLoaded;
        }

        public string Report()
        {
            report = null;
            Overlay.Post("report", "");
            wait(() => report != null, 4000);
            return report ?? "<no report>";
        }

        public string Who()
        {
            var answer = new R23Answer();
            Overlay.Request("who", "", answer.Take, 4000);
            wait(() => answer.Count > 0, 6000);
            return answer.Count == 0 ? "<pending>" : r23Text(answer.Value);
        }

        public void Dispose()
        {
            Overlay.Dispose();
            Thread.Sleep(400);
        }
    }

    private static void r26Info(string label, string detail) => Console.WriteLine("INFO " + label + " [" + detail + "]");

    private const string R26Took = "a newer page of the mod took the place of a navigation at its start";
    private const string R26Again = "that navigation is started again";
    private const string R26Dropped = "which a newer page of the mod replaced";

    private static string r26Log()
    {
        List<string> warned = Program.AllWarnings();
        List<string> told = Program.AllLog().Where(l => l.Contains("navigation") || l.Contains("completion")).ToList();
        return "warnings: " + (warned.Count == 0 ? "none" : string.Join(" / ", warned))
            + "; diagnostics: " + (told.Count == 0 ? "none" : string.Join(" / ", told));
    }

    private static int r26Times(string report, string entry)
    {
        int bar = report.IndexOf('|');
        return bar < 0 ? -1 : r23Occurrences(report.Substring(bar + 1), entry);
    }

    private sealed class R26Snapshot
    {
        public bool Queued;
        public bool Owed;
        public int BufferedSends;
    }

    private static R26Snapshot r26Take(R26Rig rig) => new R26Snapshot
    {
        Queued = rig.Field<bool>("targetQueued"),
        Owed = rig.Field<bool>("awaitingNavigationStart"),
        BufferedSends = r23Count(r23Field(rig.Overlay, "window"), "outbox"),
    };

    private static void r26Between(R26Rig rig, R23Answer script, R23Answer request)
    {
        rig.Overlay.Post("between", "x");
        rig.Overlay.Post("bkeep", "x", PostOptions.Retain);
        rig.Overlay.ExecuteScript("window.PAGE", script.Take);
        rig.Overlay.Request("who", "", request.Take, 30000);
    }

    private static void r26After(R26Rig rig)
    {
        rig.Overlay.Post("after", "y");
        rig.Overlay.Post("akeep", "y", PostOptions.Retain);
    }

    private sealed class R26Case
    {
        public string Id;
        public string What;
        /// <summary>"url" or "html": page P loaded first; "none": no page before; "ready": inside the Ready handler.</summary>
        public string Prior = "url";
        public Func<R26Servers, Action<IWebOverlay>[]> Calls;
        public string Final = "B";
        /// <summary>Whether what was sent between the first two calls is for the page that ends up showing.</summary>
        public bool BetweenArrives;
        /// <summary>Whether the second call is expected to wait behind the first one's start.</summary>
        public bool Queued = true;
        /// <summary>Queued, and the last call names the page in flight again, so no hand-over is expected.</summary>
        public bool NoHandOver;
        public int Blocked;
        /// <summary>A page whose server must not have been asked at all.</summary>
        public string NeverRequested;
        /// <summary>A page whose server must have been asked this often.</summary>
        public string CountName;
        public int CountWanted;
    }

    private static List<R26Case> r26Cases()
    {
        Action<IWebOverlay> htmlA = o => o.LoadHtml(r26Html("A"));
        Action<IWebOverlay> htmlB = o => o.LoadHtml(r26Html("B"));
        Action<IWebOverlay> htmlC = o => o.LoadHtml(r26Html("C"));
        Func<string, Func<R26Servers, Action<IWebOverlay>>> nav = name => s => o => o.Navigate(s.Url(name));
        Func<R26Servers, Action<IWebOverlay>> navA = nav("A"), navB = nav("B"), navC = nav("C");
        Func<R26Servers, Action<IWebOverlay>> navBTwo = s => o => o.Navigate(s.Two + "/B");
        Action<IWebOverlay> file = o => o.Navigate("file:///C:/Windows/win.ini");
        Action<IWebOverlay> data = o => o.Navigate("data:text/html,refused");

        var list = new List<R26Case>();
        Func<string, string, Func<R26Servers, Action<IWebOverlay>[]>, R26Case> add = (id, what, calls) =>
        {
            var c = new R26Case { Id = id, What = what, Calls = calls };
            list.Add(c);
            return c;
        };

        add("Q01", "LoadHtml(A); LoadHtml(B)", s => new[] { htmlA, htmlB });
        add("Q02", "Navigate(A); Navigate(B), one origin", s => new[] { navA(s), navB(s) });
        add("Q03", "Navigate(A); Navigate(B), two origins", s => new[] { navA(s), navBTwo(s) });
        add("Q04", "LoadHtml(A); Navigate(B)", s => new[] { htmlA, navB(s) });
        add("Q05", "Navigate(A); LoadHtml(B)", s => new[] { navA(s), htmlB });
        add("Q06", "LoadHtml A, B, C", s => new[] { htmlA, htmlB, htmlC }).Final = "C";
        R26Case three = add("Q07", "Navigate A, B, C", s => new[] { navA(s), navB(s), navC(s) });
        three.Final = "C";
        three.NeverRequested = "B";
        foreach (R26Case back in new[]
        {
            add("Q08", "LoadHtml A, B, A", s => new[] { htmlA, htmlB, htmlA }),
            add("Q09", "Navigate A, B, A", s => new[] { navA(s), navB(s), navA(s) }),
        })
        {
            back.Final = "A";
            back.NoHandOver = true;
        }
        R26Case twice = add("Q10", "LoadHtml(A); LoadHtml(A)", s => new[] { htmlA, htmlA });
        twice.Final = "A";
        twice.Queued = false;
        twice.BetweenArrives = true;
        R26Case twiceNav = add("Q11", "Navigate(A); Navigate(A)", s => new[] { navA(s), navA(s) });
        twiceNav.Final = "A";
        twiceNav.Queued = false;
        twiceNav.BetweenArrives = true;
        twiceNav.CountName = "A";
        twiceNav.CountWanted = 1;

        foreach (R26Case refused in new[]
        {
            add("Q12", "LoadHtml(A); Navigate(file:), refused", s => new[] { htmlA, file }),
            add("Q13", "Navigate(A); Navigate(file:), refused", s => new[] { navA(s), file }),
            add("Q14", "Navigate(A); Navigate(data:), refused", s => new[] { navA(s), data }),
        })
        {
            refused.Final = "A";
            refused.BetweenArrives = true;
            refused.Blocked = 1;
        }

        // Q15 and Q16 name the refused address first: its start is where the
        // newer page takes over, so no refusal is expected to be printed.
        add("Q15", "Navigate(file:), refused; LoadHtml(B)", s => new[] { file, htmlB }).Blocked = 0;
        add("Q16", "Navigate(file:), refused; Navigate(B)", s => new[] { file, navB(s) }).Blocked = 0;

        add("Q17", "no page before: LoadHtml(A); LoadHtml(B)", s => new[] { htmlA, htmlB }).Prior = "none";
        add("Q18", "no page before: Navigate(A); Navigate(B)", s => new[] { navA(s), navB(s) }).Prior = "none";
        add("Q19", "no page before: LoadHtml(A); Navigate(B)", s => new[] { htmlA, navB(s) }).Prior = "none";
        add("Q20", "no page before: Navigate(A); LoadHtml(B)", s => new[] { navA(s), htmlB }).Prior = "none";
        add("Q21", "inside the Ready handler: LoadHtml(A); LoadHtml(B)", s => new[] { htmlA, htmlB }).Prior = "ready";
        add("Q22", "inline page before: LoadHtml(A); LoadHtml(B)", s => new[] { htmlA, htmlB }).Prior = "html";
        return list;
    }

    /// <summary>What the window and the browser say, read on the overlay thread.</summary>
    private static string r26State(R26Rig rig)
    {
        string state = "?";
        r23OnOverlay(() =>
        {
            object window = r23Field(rig.Overlay, "window");
            Type api = typeof(WebOverlays).Assembly.GetType("WebOverlay.Interop.WebView2Api");
            int slot = (int)api.GetField("WebView_GetSource", BindingFlags.NonPublic | BindingFlags.Public
                | BindingFlags.Static).GetValue(null);
            string source = (string)window.GetType().GetMethod("readString", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { r23Field(window, "webView"), slot });
            state = "startOwed=" + r23Field(window, "awaitingNavigationStart") + " pageReady=" + r23Field(window, "pageReady")
                + " documentGeneration=" + r23Field(window, "documentGeneration") + " browser source=" + source;
        });
        return state;
    }

    /// <summary>
    /// After a sequence of calls that leaves a page loaded and no start owed,
    /// one more call of the mod: does its page load, and without a wait?
    /// </summary>
    private static void r26Next(R26Servers servers, string id, string what, Action<R26Rig> sequence, string shown,
        bool markup)
    {
        var rig = new R26Rig("Quick" + id, servers);
        rig.Overlay.Navigate(servers.Url("P"));
        rig.WaitFor("P", 0);
        Thread.Sleep(300);
        Program.ClearLog();
        sequence(rig);
        Thread.Sleep(2000);
        string before = r26State(rig);
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        bool queued = rig.Field<bool>("targetQueued");
        bool loaded = rig.Overlay.IsPageLoaded;
        int loadsBefore = rig.Loads.Count, pageLoadsBefore = rig.PageLoads;
        check(id + " " + what + " - control: 2 s later " + shown + " is loaded, no start is owed and nothing waits",
            !owed && !queued && loaded && rig.Loads.LastOrDefault() == shown,
            "startOwed=" + owed + " queued=" + queued + " IsPageLoaded=" + loaded + " last document="
            + rig.Loads.LastOrDefault() + "; " + before);
        long started = Stopwatch.GetTimestamp();
        if (markup) rig.Overlay.LoadHtml(r26Html("C"));
        else rig.Overlay.Navigate(servers.Url("C"));
        bool arrived = rig.WaitFor("C", loadsBefore, 8000);
        double ms = (Interlocked.Read(ref rig.LoadedStamp) - started) * 1000.0 / Stopwatch.Frequency;
        Thread.Sleep(500);
        check(id + " " + what + ", then " + (markup ? "LoadHtml(C)" : "Navigate(C)")
            + ": C loads once, within 4 s",
            arrived && rig.PageLoads - pageLoadsBefore == 1 && ms >= 0 && ms < 4000 && Program.AllWarnings().Count == 0,
            "documents=" + string.Join(">", rig.Loads.Skip(loadsBefore)) + " PageLoaded x" + (rig.PageLoads - pageLoadsBefore)
            + " after " + ms.ToString("0") + " ms; " + r26State(rig) + "; " + r26Log());
        rig.Dispose();
    }

    // ---- a start that does not come --------------------------------------

    private const string R26Overdue = "the browser reported no start of a navigation within 5 s";

    /// <summary>
    /// Puts a loaded overlay into "a start is owed" without a navigation, by
    /// calling the window's own expectStart. On the overlay thread only.
    /// </summary>
    private static void r26Owe(R26Rig rig)
    {
        object window = r23Field(rig.Overlay, "window");
        window.GetType().GetMethod("expectStart", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(window, new object[] { false });
    }

    private static int r26OverdueWarnings() => Program.AllWarnings().Count(w => w.Contains(R26Overdue));

    /// <summary>
    /// A start is owed and never reported. One or two pages are named inside
    /// the grace; the last of them has to load once the grace is up.
    /// </summary>
    private static void r26NoStart(R26Servers servers, string id, string[] names, bool markup)
    {
        var rig = new R26Rig("Quick" + id, servers);
        string calls = string.Join("; ", names.Select(n => (markup ? "LoadHtml(" : "Navigate(") + n + ")"));
        string head = id + " a start that does not come, then " + calls;
        string final = names[names.Length - 1];
        rig.Overlay.Navigate(servers.Url("P"));
        if (!rig.WaitFor("P", 0))
        {
            check(head + " - precondition: page P loaded", false, "loads=" + string.Join(">", rig.Loads));
            rig.Dispose();
            return;
        }
        Thread.Sleep(300);
        int loadsBefore = rig.Loads.Count, pageLoadsBefore = rig.PageLoads;
        var asked = names.ToDictionary(n => n, n => servers.Requests(n));
        var script = new R23Answer();
        var request = new R23Answer();
        R26Snapshot snapshot = null;
        var taken = new ManualResetEventSlim(false);
        long started = 0;
        Program.ClearLog();
        r23OnOverlay(() =>
        {
            r26Owe(rig);
            started = Stopwatch.GetTimestamp();
            r26Between(rig, script, request);
            foreach (string name in names)
            {
                if (markup) rig.Overlay.LoadHtml(r26Html(name));
                else rig.Overlay.Navigate(servers.Url(name));
            }
            r26After(rig);
            r23Post(() =>
            {
                snapshot = r26Take(rig);
                taken.Set();
            });
        });
        taken.Wait(10000);
        Func<double> since = () => (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        while (since() < 4000)
            Thread.Sleep(20);
        double checkedAt = since();
        int earlyDocuments = rig.Loads.Count - loadsBefore;
        int earlyRequests = names.Sum(n => servers.Requests(n) - asked[n]);
        int earlyWarnings = r26OverdueWarnings();
        bool stillQueued = rig.Field<bool>("targetQueued");
        bool arrived = rig.WaitFor(final, loadsBefore);
        double loadedAfter = (Interlocked.Read(ref rig.LoadedStamp) - started) * 1000.0 / Stopwatch.Frequency;
        Thread.Sleep(R26Settle);
        wait(() => script.Count > 0 && request.Count > 0, 6000);

        List<string> loads = rig.Loads.Skip(loadsBefore).ToList();
        int pageLoads = rig.PageLoads - pageLoadsBefore;
        bool isLoaded = rig.Overlay.IsPageLoaded;
        List<string> warned = Program.AllWarnings();
        bool took = Program.LogContains(R26Took);
        string log = r26Log();
        string report = rig.Report();

        check(head + " - control: the calls came while the start was owed and were queued",
            snapshot != null && snapshot.Owed && snapshot.Queued && !took,
            "queued=" + snapshot?.Queued + " startOwed=" + snapshot?.Owed + " bufferedSends=" + snapshot?.BufferedSends
            + " took-the-place line=" + took);
        check(head + " - nothing is handed over before the grace of 5 s is up",
            checkedAt < 4900 && earlyDocuments == 0 && earlyRequests == 0 && earlyWarnings == 0 && stillQueued,
            "at " + checkedAt.ToString("0") + " ms: new documents=" + earlyDocuments + " server requests=" + earlyRequests
            + " overdue warnings=" + earlyWarnings + " still queued=" + stillQueued);
        check(head + " - " + final + " loads within about a second after the grace, once",
            arrived && isLoaded && pageLoads == 1 && loads.Count == 1 && loads[0] == final
            && loadedAfter >= 4990 && loadedAfter < 6500,
            "loaded " + loadedAfter.ToString("0") + " ms after the start was owed; documents=" + string.Join(">", loads)
            + " PageLoaded x" + pageLoads + " IsPageLoaded=" + isLoaded);
        check(head + " - the warning for the missing start appears once, and no other",
            r26OverdueWarnings() == 1 && warned.Count == 1, log);
        check(head + " - a send made after the calls reaches " + final + " once, one made before them does not",
            report.StartsWith(final + "|") && r26Times(report, "after=y") == 1 && r26Times(report, "akeep=y") == 1
            && r26Times(report, "between=x") == 0 && r26Times(report, "bkeep=x") == 0,
            "report=" + report);
        check(head + " - the script and the mod request made before the calls are answered null once",
            script.Count == 1 && script.Value == null && request.Count == 1 && request.Value == null,
            "script " + script + "; request " + request);
        if (names.Length > 1 && !markup)
        {
            int dropped = servers.Requests(names[0]) - asked[names[0]];
            check(head + " - " + names[0] + " is never requested from the server", dropped == 0,
                "requests for " + names[0] + "=" + dropped);
        }
        else if (names.Length > 1)
        {
            check(head + " - " + names[0] + " never becomes a document", arrived && !loads.Contains(names[0]),
                "documents=" + string.Join(">", loads));
        }
        rig.Dispose();
    }

    /// <summary>
    /// A call made when the grace has run out and the queued page still waits,
    /// before the timer has fired. The state is constructed: the start of the
    /// owed wait is moved 6 s back by reflection.
    /// </summary>
    private static void r26Overtaken(R26Servers servers, string id, bool markup)
    {
        var rig = new R26Rig("Quick" + id, servers);
        string head = id + " grace run out, " + (markup ? "LoadHtml(C)" : "Navigate(C)")
            + " still queued, then " + (markup ? "LoadHtml(D)" : "Navigate(D)");
        rig.Overlay.Navigate(servers.Url("P"));
        rig.WaitFor("P", 0);
        Thread.Sleep(300);
        int loadsBefore = rig.Loads.Count, pageLoadsBefore = rig.PageLoads;
        int askedC = servers.Requests("C");
        var script = new R23Answer();
        var request = new R23Answer();
        Program.ClearLog();
        r23OnOverlay(() =>
        {
            r26Owe(rig);
            if (markup) rig.Overlay.LoadHtml(r26Html("C"));
            else rig.Overlay.Navigate(servers.Url("C"));
            r26Between(rig, script, request);
        });
        bool queuedBefore = false;
        int warnedBefore = -1;
        r23OnOverlay(() =>
        {
            queuedBefore = rig.Field<bool>("targetQueued");
            warnedBefore = r26OverdueWarnings();
            object window = r23Field(rig.Overlay, "window");
            var clock = (Stopwatch)window.GetType().GetField("clock", BindingFlags.NonPublic | BindingFlags.Static)
                .GetValue(null);
            window.GetType().GetField("startOwedSince", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(window, clock.ElapsedMilliseconds - 6000);
            if (markup) rig.Overlay.LoadHtml(r26Html("D"));
            else rig.Overlay.Navigate(servers.Url("D"));
            r26After(rig);
        });
        bool arrived = rig.WaitFor("D", loadsBefore);
        // Past the moment the first timer was armed for.
        Thread.Sleep(6000);
        wait(() => script.Count > 0 && request.Count > 0, 6000);
        List<string> loads = rig.Loads.Skip(loadsBefore).ToList();
        int pageLoads = rig.PageLoads - pageLoadsBefore;
        bool isLoaded = rig.Overlay.IsPageLoaded;
        List<string> warned = Program.AllWarnings();
        bool took = Program.LogContains(R26Took);
        string log = r26Log();
        string report = rig.Report();

        check(head + " - control: C was still queued and no warning had been written when D was named",
            queuedBefore && warnedBefore == 0, "queued=" + queuedBefore + " overdue warnings=" + warnedBefore);
        check(head + " - C is handed over by the later call and D takes its place: D loads, once",
            arrived && isLoaded && pageLoads == 1 && loads.Count == 1 && loads[0] == "D" && took,
            "documents=" + string.Join(">", loads) + " PageLoaded x" + pageLoads + " IsPageLoaded=" + isLoaded
            + " took-the-place line=" + took + " requests C=" + (servers.Requests("C") - askedC));
        check(head + " - the warning for the missing start appears once, and no other",
            r26OverdueWarnings() == 1 && warned.Count == 1, log);
        check(head + " - what was sent for C does not reach D, what followed D's call does",
            report.StartsWith("D|") && r26Times(report, "between=x") == 0 && r26Times(report, "bkeep=x") == 0
            && r26Times(report, "after=y") == 1 && r26Times(report, "akeep=y") == 1
            && script.Count == 1 && script.Value == null && request.Count == 1 && request.Value == null,
            "report=" + report + "; script " + script + "; request " + request);
        rig.Dispose();
    }

    // ---- moves inside a document -----------------------------------------

    /// <summary>
    /// Makes the calls in one pass with a send and a request right behind
    /// them, and checks where the overlay ends. <paramref name="sameDocument"/>
    /// and <paramref name="pageLoadsWanted"/> are null where the design says
    /// nothing about what the browser does; they are then only printed.
    /// </summary>
    private static void r26Move(R26Rig rig, string head, string tag, Action<IWebOverlay> calls, string page,
        string address, bool? sameDocument, int? pageLoadsWanted)
    {
        string nonceBefore = rig.Nonce;
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        var request = new R23Answer();
        Program.ClearLog();
        r23OnOverlay(() =>
        {
            calls(rig.Overlay);
            rig.Overlay.Post("after", tag);
            rig.Overlay.Post("akeep", tag, PostOptions.Retain);
            rig.Overlay.Request("who", "", request.Take, 8000);
        });
        Thread.Sleep(2500);
        wait(() => request.Count > 0 && rig.Overlay.IsPageLoaded, 8000);
        bool isLoaded = rig.Overlay.IsPageLoaded;
        int loaded = rig.PageLoads - pageLoads, fresh = rig.Loads.Count - documents;
        string warnings = r26Log();
        bool took = Program.LogContains(R26Took);
        int warningCount = Program.AllWarnings().Count;
        var location = new R23Answer();
        rig.Overlay.ExecuteScript("location.href", location.Take);
        wait(() => location.Count > 0, 4000);
        string report = rig.Report();
        string who = rig.Who();
        bool same = fresh == 0 && who == page + ":" + nonceBefore;
        string seen = "same document=" + same + " new documents=" + fresh + " PageLoaded x" + loaded + " IsPageLoaded="
            + isLoaded + " location.href=" + location.Value + " took-the-place line=" + took;

        r26Info(head + " - what the browser did", seen);
        check(head + " - ends loaded on " + page + " at " + address,
            isLoaded && report.StartsWith(page + "|") && location.Value == "\"" + address + "\"", seen);
        if (sameDocument.HasValue)
            check(head + " - " + (sameDocument.Value ? "the document stays (a script value survives)" : "a new document"),
                same == sameDocument.Value, seen);
        if (pageLoadsWanted.HasValue)
            check(head + " - PageLoaded raised " + pageLoadsWanted.Value + " time(s)", loaded == pageLoadsWanted.Value, seen);
        check(head + " - the send and the request made right after the calls work, and no warning",
            r26Times(report, "after=" + tag) == 1 && r26Times(report, "akeep=" + tag) == 1 && request.Count == 1
            && request.Value != null && request.Value.StartsWith(page + ":") && warningCount == 0,
            "report=" + report + "; request " + request + "; " + warnings);
    }

    private static R26Rig r26OnP(R26Servers servers, string title)
    {
        var rig = new R26Rig(title, servers);
        rig.Overlay.Navigate(servers.Url("P"));
        check(title + " precondition: page P loaded", rig.WaitFor("P", 0), "loads=" + string.Join(">", rig.Loads));
        Thread.Sleep(500);
        return rig;
    }

    private static void r26Moves(R26Servers servers)
    {
        string p = servers.Url("P"), a = servers.Url("A"), b = servers.Url("B");

        R26Rig rig = r26OnP(servers, "QuickQ36");
        r26Move(rig, "Q36 Navigate(P#x) on the loaded P", "t36", o => o.Navigate(p + "#x"), "P", p + "#x", true, 0);
        r26Move(rig, "Q37 then Navigate(P#y)", "t37", o => o.Navigate(p + "#y"), "P", p + "#y", true, 0);
        r26Move(rig, "Q38 Navigate(P#y) again while P#y shows", "t38", o => o.Navigate(p + "#y"), "P", p + "#y",
            null, null);
        r26Move(rig, "Q39 Navigate(P) while P#y shows", "t39", o => o.Navigate(p), "P", p, null, null);
        rig.Dispose();

        rig = r26OnP(servers, "QuickQ40");
        r26Move(rig, "Q40 from P: Navigate(A); Navigate(A#x)", "t40", o => { o.Navigate(a); o.Navigate(a + "#x"); },
            "A", a + "#x", false, 1);
        rig.Dispose();

        rig = r26OnP(servers, "QuickQ41");
        r26Move(rig, "Q41 from P: Navigate(A#x); Navigate(A)", "t41", o => { o.Navigate(a + "#x"); o.Navigate(a); },
            "A", a, false, 1);
        rig.Dispose();

        rig = r26OnP(servers, "QuickQ43");
        rig.Overlay.LoadHtml(r26Html("A"));
        check("Q43 control: the markup page A loaded", rig.WaitFor("A", 1), "loads=" + string.Join(">", rig.Loads));
        Thread.Sleep(500);
        r26Move(rig, "Q43 LoadHtml(A), loaded, then Navigate(B#x)", "t43", o => o.Navigate(b + "#x"), "B", b + "#x",
            false, 1);
        rig.Dispose();
    }

    /// <summary>
    /// The document showing is not the mod's target (a redirect to the second
    /// origin), and the mod names the address showing plus a fragment.
    /// </summary>
    private static void r26FragmentElsewhere(R26Servers servers)
    {
        R26Rig rig = r26OnP(servers, "QuickQ42");
        const string head = "Q42 redirected to the second origin, then Navigate(<address showing>#x)";
        string showing = servers.Two + "/B";
        int loadsBefore = rig.Loads.Count, pageLoadsBefore = rig.PageLoads;
        Program.ClearLog();
        r23OnOverlay(() =>
        {
            rig.Overlay.Navigate(servers.One + "/g?to=B");
            // Buffered while the redirect is under way.
            rig.Overlay.Post("between", "early");
        });
        wait(() => rig.Loads.Count > loadsBefore && rig.Field<bool>("pageReady"), 15000);
        Thread.Sleep(700);
        // Live and retained, for the old target, while the other origin shows.
        rig.Overlay.Post("between", "old");
        rig.Overlay.Post("bkeep", "old", PostOptions.Retain);
        Thread.Sleep(700);
        bool loadedBefore = rig.Overlay.IsPageLoaded;
        int pageLoadsAtCall = rig.PageLoads;
        string nonceBefore = rig.Nonce;
        string state = r26State(rig);
        check(head + " - control: B of the second origin shows, not loaded, PageLoaded not raised for it",
            rig.Loads.LastOrDefault() == "B" && !loadedBefore && pageLoadsAtCall == pageLoadsBefore
            && state.Contains("browser source=" + showing),
            "documents=" + string.Join(">", rig.Loads.Skip(loadsBefore)) + " IsPageLoaded=" + loadedBefore
            + " PageLoaded x" + (pageLoadsAtCall - pageLoadsBefore) + "; " + state + "; " + r26Log());

        Program.ClearLog();
        var request = new R23Answer();
        r23OnOverlay(() =>
        {
            rig.Overlay.Navigate(showing + "#x");
            rig.Overlay.Post("after", "new");
            rig.Overlay.Request("who", "", request.Take, 8000);
        });
        Thread.Sleep(2500);
        wait(() => request.Count > 0, 8000);
        bool isLoaded = rig.Overlay.IsPageLoaded;
        int pageLoads = rig.PageLoads - pageLoadsAtCall;
        var location = new R23Answer();
        rig.Overlay.ExecuteScript("location.href", location.Take);
        wait(() => location.Count > 0, 4000);
        string report = rig.Report();
        string who = rig.Who();
        string seen = "PageLoaded x" + pageLoads + " IsPageLoaded=" + isLoaded + " location.href=" + location.Value
            + " same document=" + (who == "B:" + nonceBefore) + " new documents=" + (rig.Loads.Count - loadsBefore - 1);

        r26Info(head + " - what the browser did", seen);
        check(head + " - PageLoaded once from that call and IsPageLoaded", pageLoads == 1 && isLoaded, seen);
        check(head + " - the document stays at the fragment address",
            who == "B:" + nonceBefore && location.Value == "\"" + showing + "#x\"", seen);
        check(head + " - sends made before the call for the old target do not arrive",
            report.StartsWith("B|") && !report.Contains("early") && !report.Contains("old"), "report=" + report);
        check(head + " - a send made after the call arrives once and a request round trip works",
            r26Times(report, "after=new") == 1 && request.Count == 1 && request.Value == "B:" + nonceBefore,
            "report=" + report + "; request " + request + "; " + r26Log());
        rig.Dispose();
    }

    private static void r26Run(R26Case c, R26Servers servers)
    {
        R23Answer script = null, request = null;
        var snapshotTaken = new ManualResetEventSlim(false);
        R26Snapshot snapshot = null;
        R26Rig rig = null;
        Action<IWebOverlay>[] calls = c.Calls(servers);

        // All of the row's calls and sends, queued in order from the overlay thread.
        Action issue = () =>
        {
            script = new R23Answer();
            request = new R23Answer();
            calls[0](rig.Overlay);
            r26Between(rig, script, request);
            foreach (Action<IWebOverlay> call in calls.Skip(1))
                call(rig.Overlay);
            r26After(rig);
            r23Post(() =>
            {
                snapshot = r26Take(rig);
                snapshotTaken.Set();
            });
        };

        int loadsBefore = 0, pageLoadsBefore = 0;
        int requestsNever = c.NeverRequested == null ? 0 : servers.Requests(c.NeverRequested);
        int requestsCounted = c.CountName == null ? 0 : servers.Requests(c.CountName);
        if (c.Prior == "ready")
        {
            Program.ClearLog();
            // The handler runs on the overlay thread before the rig's
            // constructor returns, so it gets the handle as its argument.
            rig = new R26Rig("Quick" + c.Id, servers, overlay =>
            {
                script = new R23Answer();
                request = new R23Answer();
                calls[0](overlay);
                overlay.Post("between", "x");
                overlay.Post("bkeep", "x", PostOptions.Retain);
                overlay.ExecuteScript("window.PAGE", script.Take);
                overlay.Request("who", "", request.Take, 30000);
                foreach (Action<IWebOverlay> call in calls.Skip(1))
                    call(overlay);
                overlay.Post("after", "y");
                overlay.Post("akeep", "y", PostOptions.Retain);
                object window = r23Field(overlay, "window");
                r23Post(() =>
                {
                    snapshot = new R26Snapshot
                    {
                        Queued = (bool)r23Field(window, "targetQueued"),
                        Owed = (bool)r23Field(window, "awaitingNavigationStart"),
                        BufferedSends = r23Count(window, "outbox"),
                    };
                    snapshotTaken.Set();
                });
            });
        }
        else
        {
            rig = new R26Rig("Quick" + c.Id, servers);
            if (c.Prior != "none")
            {
                if (c.Prior == "html") rig.Overlay.LoadHtml(r26Html("P"));
                else rig.Overlay.Navigate(servers.Url("P"));
                if (!rig.WaitFor("P", 0))
                {
                    check(c.Id + " precondition: page P loaded", false, "loads=" + string.Join(">", rig.Loads));
                    rig.Dispose();
                    return;
                }
                Thread.Sleep(300);
            }
            loadsBefore = rig.Loads.Count;
            pageLoadsBefore = rig.PageLoads;
            Program.ClearLog();
            r23OnOverlay(issue);
        }

        snapshotTaken.Wait(10000);
        bool arrived = rig.WaitFor(c.Final, loadsBefore);
        Thread.Sleep(R26Settle);
        wait(() => script.Count > 0 && request.Count > 0, 6000);

        List<string> loads = rig.Loads.Skip(loadsBefore).ToList();
        int pageLoads = rig.PageLoads - pageLoadsBefore;
        bool isLoaded = rig.Overlay.IsPageLoaded;
        List<string> warned = Program.AllWarnings();
        bool took = Program.LogContains(R26Took);
        bool dropped = Program.LogContains(R26Dropped);
        bool again = Program.LogContains(R26Again);
        string log = r26Log();
        string state = r26State(rig);
        string report = rig.Report();
        string who = rig.Who();
        string head = c.Id + " " + c.What;
        string seen = "queued=" + (snapshot?.Queued.ToString() ?? "?") + " startOwed=" + (snapshot?.Owed.ToString() ?? "?")
            + " bufferedSends=" + (snapshot?.BufferedSends.ToString() ?? "?");

        check(head + " - control: the later call came while the earlier start was owed"
            + (c.NoHandOver ? " (queued), and no hand-over line was written" : ""),
            snapshot != null && snapshot.Owed && snapshot.Queued == c.Queued
            && took == (c.Queued && !c.NoHandOver) && (!c.NoHandOver || !dropped)
            && again == (c.Blocked > 0),
            seen + "; took-the-place line=" + took + " replaced-completion line=" + dropped
            + " started-again line=" + again);
        check(head + " - " + c.Final + " is the page showing, loaded once, and answers",
            arrived && isLoaded && pageLoads == 1 && loads.Count == 1 && loads[0] == c.Final
            && report.StartsWith(c.Final + "|") && who.StartsWith(c.Final + ":"),
            "loads=" + string.Join(">", loads) + " PageLoaded x" + pageLoads + " IsPageLoaded=" + isLoaded
            + " report=" + report + " who=" + who + "; after the wait: " + state);
        int between = c.BetweenArrives ? 1 : 0;
        check(head + " - sends: between the calls " + (c.BetweenArrives ? "once" : "not at all")
            + ", after the last call once",
            r26Times(report, "between=x") == between && r26Times(report, "bkeep=x") == between
            && r26Times(report, "after=y") == 1 && r26Times(report, "akeep=y") == 1,
            "report=" + report);
        bool answers = c.BetweenArrives
            ? script.Count == 1 && script.Value == "\"" + c.Final + "\"" && request.Count == 1
                && request.Value != null && request.Value.StartsWith(c.Final + ":")
            : script.Count == 1 && script.Value == null && request.Count == 1 && request.Value == null;
        check(head + " - the script and the request made between the calls are answered "
            + (c.BetweenArrives ? "by " + c.Final : "null") + " once, within 5 s",
            answers && script.After < 5000 && request.After < 5000,
            "script " + script + "; request " + request);
        check(head + " - warnings: " + c.Blocked + " blocked, nothing else",
            warned.Count == c.Blocked && warned.All(w => w.Contains("blocked navigation")), log);
        if (c.NeverRequested != null)
        {
            int asked = servers.Requests(c.NeverRequested) - requestsNever;
            check(head + " - " + c.NeverRequested + " was never requested from the server", asked == 0,
                "requests for " + c.NeverRequested + "=" + asked);
        }
        if (c.CountName != null)
        {
            int asked = servers.Requests(c.CountName) - requestsCounted;
            check(head + " - " + c.CountName + " was requested " + c.CountWanted + " time(s)", asked == c.CountWanted,
                "requests for " + c.CountName + "=" + asked);
        }
        rig.Dispose();
    }

    /// <summary>Both calls of a chain are ones the filter refuses.</summary>
    private static void r26BothRefused(R26Servers servers, string id, string prior)
    {
        var rig = new R26Rig("Quick" + id, servers);
        string head = id + " both calls refused (" + (prior == "none" ? "no page before" : "page P before, " + prior) + ")";
        string nonce = null;
        if (prior != "none")
        {
            if (prior == "html") rig.Overlay.LoadHtml(r26Html("P"));
            else rig.Overlay.Navigate(servers.Url("P"));
            rig.WaitFor("P", 0);
            Thread.Sleep(300);
            nonce = rig.Who();
        }
        int loadsBefore = rig.Loads.Count, pageLoadsBefore = rig.PageLoads;
        var script = new R23Answer();
        var request = new R23Answer();
        R26Snapshot snapshot = null;
        var taken = new ManualResetEventSlim(false);
        Program.ClearLog();
        r23OnOverlay(() =>
        {
            rig.Overlay.Navigate("file:///C:/Windows/win.ini");
            r26Between(rig, script, request);
            rig.Overlay.Navigate("data:text/html,refused");
            r26After(rig);
            r23Post(() =>
            {
                snapshot = r26Take(rig);
                taken.Set();
            });
        });
        taken.Wait(10000);
        wait(() => Program.AllWarnings().Count(w => w.Contains("blocked navigation")) >= 2, 8000);
        Thread.Sleep(2500);
        bool isLoaded = rig.Overlay.IsPageLoaded;
        string url = rig.Field<string>("pendingUrl");
        string html = rig.Field<string>("pendingHtml");
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        int newLoads = rig.Loads.Count - loadsBefore, pageLoads = rig.PageLoads - pageLoadsBefore;
        string target = url != null ? "url " + url : html != null ? "markup" : "none";
        string log = r26Log();
        bool took = Program.LogContains(R26Took), again = Program.LogContains(R26Again);

        check(head + " - control: the second call was queued and both refusals were reached",
            snapshot != null && snapshot.Queued && took && again
            && Program.AllWarnings().Count(w => w.Contains("blocked navigation")) >= 2,
            "queued=" + snapshot?.Queued + " took=" + took + " startedAgain=" + again + "; " + log);

        if (prior == "none")
        {
            check(head + " - the overlay has no target and is not loaded",
                !isLoaded && url == null && html == null && !owed && newLoads == 0 && pageLoads == 0,
                "target=" + target + " IsPageLoaded=" + isLoaded + " startOwed=" + owed + " newDocuments=" + newLoads
                + " PageLoaded x" + pageLoads + " script " + script + "; request " + request);
        }
        else
        {
            string report = rig.Report();
            string who = rig.Who();
            check(head + " - P stays the loaded target and still works",
                isLoaded && newLoads == 0 && pageLoads == 0 && who == nonce && report.StartsWith("P|")
                && (prior == "html" ? html != null : url == servers.Url("P")),
                "target=" + target + " IsPageLoaded=" + isLoaded + " newDocuments=" + newLoads + " PageLoaded x"
                + pageLoads + " who=" + who + " before=" + nonce + " report=" + report);
            r26Info(head + " - what reached P of the sends made for the refused pages",
                "report=" + report + "; script " + script + "; request " + request);
        }

        // Whatever was seen above, the next call of the mod has to work.
        int before = rig.Loads.Count;
        rig.Overlay.Navigate(servers.Url("B"));
        bool next = rig.WaitFor("B", before);
        Thread.Sleep(500);
        check(head + " - a following Navigate(B) loads B", next && rig.Who().StartsWith("B:"),
            "loads=" + string.Join(">", rig.Loads) + " IsPageLoaded=" + rig.Overlay.IsPageLoaded);
        rig.Dispose();
    }

    /// <summary>A second call made after the first navigation started, before it completed.</summary>
    private static void r26Late(R26Servers servers, string id, bool markup)
    {
        var rig = new R26Rig("Quick" + id, servers);
        string head = id + " Navigate(A, slow answer); after its start " + (markup ? "LoadHtml(B)" : "Navigate(B)");
        rig.Overlay.Navigate(servers.Url("P"));
        rig.WaitFor("P", 0);
        Thread.Sleep(300);
        int loadsBefore = rig.Loads.Count, pageLoadsBefore = rig.PageLoads;
        int askedA = servers.Requests("A"), askedB = servers.Requests("B");
        var script = new R23Answer();
        var request = new R23Answer();
        Program.ClearLog();
        r23OnOverlay(() =>
        {
            rig.Overlay.Navigate(servers.Url("A") + "?ms=2500");
            r26Between(rig, script, request);
        });
        wait(() => servers.Requests("A") > askedA, 10000);
        Thread.Sleep(200);
        R26Snapshot before = null, after = null;
        var taken = new ManualResetEventSlim(false);
        r23OnOverlay(() =>
        {
            before = r26Take(rig);
            if (markup) rig.Overlay.LoadHtml(r26Html("B"));
            else rig.Overlay.Navigate(servers.Url("B"));
            r26After(rig);
            r23Post(() =>
            {
                after = r26Take(rig);
                taken.Set();
            });
        });
        taken.Wait(10000);
        bool arrived = rig.WaitFor("B", loadsBefore);
        // Past the slow answer for A.
        Thread.Sleep(3500);
        List<string> loads = rig.Loads.Skip(loadsBefore).ToList();
        int pageLoads = rig.PageLoads - pageLoadsBefore;
        bool isLoaded = rig.Overlay.IsPageLoaded;
        bool took = Program.LogContains(R26Took);
        List<string> warned = Program.AllWarnings();
        string log = r26Log();
        string report = rig.Report();
        string who = rig.Who();

        check(head + " - control: A had started and nothing was queued",
            before != null && !before.Owed && after != null && !after.Queued && !took
            && servers.Requests("A") - askedA == 1,
            "startOwedBefore=" + before?.Owed + " queuedAfter=" + after?.Queued + " took-the-place line=" + took
            + " requests A=" + (servers.Requests("A") - askedA));
        check(head + " - B is the page showing, loaded once; A never ran",
            arrived && isLoaded && pageLoads == 1 && loads.Count == 1 && loads[0] == "B" && who.StartsWith("B:")
            && (markup || servers.Requests("B") - askedB == 1),
            "loads=" + string.Join(">", loads) + " PageLoaded x" + pageLoads + " IsPageLoaded=" + isLoaded
            + " who=" + who);
        check(head + " - sends: what was sent for A does not reach B, what followed does",
            r26Times(report, "between=x") == 0 && r26Times(report, "bkeep=x") == 0
            && r26Times(report, "after=y") == 1 && r26Times(report, "akeep=y") == 1,
            "report=" + report);
        check(head + " - the script and the request made for A are answered null once",
            script.Count == 1 && script.Value == null && request.Count == 1 && request.Value == null,
            "script " + script + "; request " + request);
        check(head + " - no warning", warned.Count == 0, log);
        rig.Dispose();
    }

    /// <summary>The page on screen leaves by itself around the moment the mod names B.</summary>
    private static void r26PageStarted(R26Servers servers, bool markup)
    {
        foreach (int delay in new[] { 0, 0, 0, 2, 5, 10, 20, 50 })
        {
            var rig = new R26Rig("QuickPageStarted", servers);
            rig.Overlay.Navigate(servers.Url("P"));
            rig.WaitFor("P", 0);
            Thread.Sleep(300);
            int loadsBefore = rig.Loads.Count, pageLoadsBefore = rig.PageLoads;
            int askedR = servers.Requests("R");
            Program.ClearLog();
            Action name = () =>
            {
                if (markup) rig.Overlay.LoadHtml(r26Html("B"));
                else rig.Overlay.Navigate(servers.Url("B"));
                r26After(rig);
            };
            if (delay == 0)
            {
                r23OnOverlay(() =>
                {
                    rig.Overlay.Post("go", servers.Url("R"));
                    name();
                });
            }
            else
            {
                rig.Overlay.Post("go", servers.Url("R"));
                Thread.Sleep(delay);
                r23OnOverlay(name);
            }
            Thread.Sleep(3000);
            bool isLoaded = rig.Overlay.IsPageLoaded;
            string loads = string.Join(">", rig.Loads.Skip(loadsBefore));
            int pageLoads = rig.PageLoads - pageLoadsBefore;
            int going = rig.Going;
            bool owed = rig.Field<bool>("awaitingNavigationStart");
            string log = r26Log();
            string report = rig.Report();
            r26Info("Q27 page-started location.href=R against the mod's " + (markup ? "LoadHtml(B)" : "Navigate(B)")
                + ", mod call " + (delay == 0 ? "queued in the same pass as the message to the page" : delay + " ms after it"),
                "page heard go=" + (going > 0) + " requests R=" + (servers.Requests("R") - askedR) + " documents="
                + loads + " PageLoaded x" + pageLoads + " IsPageLoaded=" + isLoaded + " startOwed=" + owed
                + " report=" + report + "; " + log);
            rig.Dispose();
        }
    }

    private static void r26Timing(R26Servers servers)
    {
        var rig = new R26Rig("QuickTiming", servers);
        var single = new List<double>();
        var chain = new List<double>();
        bool all = true;
        for (int i = 0; i < 20; i++)
        {
            bool two = i % 2 == 1;
            int before = rig.Loads.Count;
            rig.Overlay.Navigate(servers.Url("P"));
            all &= rig.WaitFor("P", before);
            Thread.Sleep(300);
            int loadsBefore = rig.Loads.Count, pageLoadsBefore = rig.PageLoads;
            long started = 0;
            r23OnOverlay(() =>
            {
                if (two) rig.Overlay.LoadHtml(r26Html("A"));
                r23Post(() => started = Stopwatch.GetTimestamp());
                rig.Overlay.LoadHtml(r26Html("B"));
            });
            int waited = 0;
            while (rig.PageLoads == pageLoadsBefore && waited++ < 15000)
                Thread.Sleep(1);
            double ms = (Interlocked.Read(ref rig.LoadedStamp) - started) * 1000.0 / Stopwatch.Frequency;
            bool ok = rig.PageLoads > pageLoadsBefore && rig.WaitFor("B", loadsBefore);
            all &= ok;
            (two ? chain : single).Add(ms);
            Thread.Sleep(200);
        }
        Func<List<double>, string> show = values =>
        {
            var sorted = values.OrderBy(v => v).ToList();
            return string.Join(", ", values.Select(v => v.ToString("0"))) + " ms; median "
                + ((sorted[4] + sorted[5]) / 2).ToString("0") + " ms";
        };
        check("Q28 timing: all twenty loads arrived", all && single.Count == 10 && chain.Count == 10,
            "single=" + single.Count + " chain=" + chain.Count);
        r26Info("Q28 call to PageLoaded of B, a single LoadHtml(B)", show(single));
        r26Info("Q28 second call to PageLoaded of B, LoadHtml(A); LoadHtml(B)", show(chain));
        rig.Dispose();
    }

    private static void r26Fragment(R26Servers servers)
    {
        var rig = new R26Rig("QuickFragment", servers);
        rig.Overlay.Navigate(servers.Url("P"));
        rig.WaitFor("P", 0);
        Thread.Sleep(500);
        string nonce = rig.Who();
        foreach (string fragment in new[] { "#x", "#y" })
        {
            int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
            int generation = rig.Field<int>("documentGeneration");
            ulong navigation = rig.Field<ulong>("activeNavigationId");
            Program.ClearLog();
            rig.Overlay.Navigate(servers.Url("P") + fragment);
            Thread.Sleep(2500);
            int generationAfter = rig.Field<int>("documentGeneration");
            ulong navigationAfter = rig.Field<ulong>("activeNavigationId");
            bool owed = rig.Field<bool>("awaitingNavigationStart");
            bool ready = rig.Field<bool>("pageReady");
            string state = r26State(rig);
            var address = new R23Answer();
            rig.Overlay.ExecuteScript("location.href", address.Take);
            wait(() => address.Count > 0, 4000);
            r26Info("Q29 Navigate to the address showing plus " + fragment,
                "documentGeneration " + generation + " to " + generationAfter + " (moves at an allowed top-level start);"
                + " navigation id " + navigation + " to " + navigationAfter + "; startOwed=" + owed + " pageReady=" + ready
                + " IsPageLoaded=" + rig.Overlay.IsPageLoaded + " PageLoaded x" + (rig.PageLoads - pageLoads)
                + " new documents=" + (rig.Loads.Count - documents) + " same document=" + (rig.Who() == nonce)
                + " location.href=" + address + "; " + state + "; " + r26Log());
        }
        rig.Dispose();
    }

    // ---- the third round: away and back, and starts that do not come -----

    private const BindingFlags R26Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private const string R26Showing = "named the document that is showing again";
    private const string R26ShownSince = "has named the document that is showing since";
    private const string R26Without = "was handed over without it";

    private static string r26Href(R26Rig rig)
    {
        var location = new R23Answer();
        rig.Overlay.ExecuteScript("location.href", location.Take);
        wait(() => location.Count > 0, 4000);
        return r23Text(location.Value);
    }

    private static int r26Warned(string fragment) => Program.AllWarnings().Count(w => w.Contains(fragment));

    /// <summary>
    /// Constructed by reflection, field for field: what Navigate(url) on a
    /// loaded page leaves behind when the browser takes the request and then
    /// never reports its start. On the overlay thread only.
    /// </summary>
    private static void r26Unstarted(R26Rig rig, string url)
    {
        object window = r23Field(rig.Overlay, "window");
        Type type = window.GetType();
        Action<string, object> set = (name, value) => type.GetField(name, R26Private).SetValue(window, value);
        object previous = type.GetMethod("captureTarget", R26Private).Invoke(window, null);
        set("pendingUrl", url);
        set("pendingHtml", null);
        set("htmlLoaded", false);
        set("targetQueued", false);
        set("haveEarlierTarget", false);
        type.GetMethod("expectStart", R26Private).Invoke(window, new object[] { false });
        set("targetHandedToBrowser", true);
        set("targetBeforeNavigation", previous);
        int epoch = (int)r23Field(window, "targetEpoch") + 1;
        set("targetEpoch", epoch);
        set("forgetBefore", epoch);
    }

    /// <summary>
    /// LoadHtml(B) or Navigate(B) and, in the same pass, Navigate(P#x): the
    /// mod goes away and comes back before the navigation away has started.
    /// </summary>
    private static void r26AwayAndBack(R26Servers servers, int first, bool markup)
    {
        Func<int, string> id = n => "Q" + (first + n);
        var rig = r26OnP(servers, "Quick" + id(0));
        string away = markup ? "LoadHtml(B)" : "Navigate(B)";
        string head = "P loaded; send, " + away + ", send, Navigate(P#x), send in one pass";
        string p = servers.Url("P");
        string nonce = rig.Nonce;
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads, askedB = servers.Requests("B");
        bool loadedAfterAway = true;
        R26Snapshot snapshot = null;
        var taken = new ManualResetEventSlim(false);
        long started = 0;
        Program.ClearLog();
        r23OnOverlay(() =>
        {
            started = Stopwatch.GetTimestamp();
            rig.Overlay.Post("after", "one");
            if (markup) rig.Overlay.LoadHtml(r26Html("B"));
            else rig.Overlay.Navigate(servers.Url("B"));
            // The calls are queued, so this is read by an action queued
            // right behind the call away.
            r23Post(() => loadedAfterAway = rig.Overlay.IsPageLoaded);
            rig.Overlay.Post("between", "two");
            rig.Overlay.Post("bkeep", "two", PostOptions.Retain);
            rig.Overlay.Navigate(p + "#x");
            rig.Overlay.Post("after", "three");
            rig.Overlay.Post("akeep", "three", PostOptions.Retain);
            r23Post(() =>
            {
                snapshot = r26Take(rig);
                taken.Set();
            });
        });
        taken.Wait(10000);
        wait(() => rig.Overlay.IsPageLoaded, 4000);
        bool isLoaded = rig.Overlay.IsPageLoaded;
        double ms = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        Thread.Sleep(2000);
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        bool queued = rig.Field<bool>("targetQueued");
        int loaded = rig.PageLoads - pageLoads;
        List<string> fresh = rig.Loads.Skip(documents).ToList();
        bool line = Program.LogContains(R26Showing);
        int warnings = Program.AllWarnings().Count;
        string log = r26Log(), href = r26Href(rig), report = rig.Report(), who = rig.Who();

        check(id(0) + " " + head + " - control: " + away + " took IsPageLoaded away and the second call was queued"
            + " behind its owed start (fails if IsPageLoaded stayed true or nothing was queued)",
            !loadedAfterAway && snapshot != null && snapshot.Queued && snapshot.Owed,
            "IsPageLoaded right after " + away + "=" + loadedAfterAway + " queued=" + snapshot?.Queued + " startOwed="
            + snapshot?.Owed);
        check(id(1) + " " + head + " - loaded within 4 s on the same document at #x (fails on a new nonce, a new"
            + " document, no loaded page or another address)",
            isLoaded && ms < 4500 && fresh.Count == 0 && rig.Nonce == nonce && who == "P:" + nonce
            && href == "\"" + p + "#x\"",
            "IsPageLoaded=" + isLoaded + " after " + ms.ToString("0") + " ms, new documents=" + fresh.Count
            + " nonce before=" + nonce + " who=" + who + " href=" + href);
        check(id(2) + " " + head + " - PageLoaded raised exactly once more (fails at 0 or 2)", loaded == 1,
            "PageLoaded x" + loaded);
        check(id(3) + " " + head + " - B never became a document (fails if B reports itself; control: " + id(8)
            + " sees a later document)", !rig.Loads.Contains("B"), "documents=" + string.Join(">", rig.Loads));
        r26Info(id(3) + " requests the server got for B", (servers.Requests("B") - askedB)
            + (markup ? " (markup, none to expect)" : "") + "; B shown=" + rig.Loads.Contains("B"));
        check(id(4) + " " + head + " - the third send arrives once, the second not at all (fails if two arrives or"
            + " three is missing or doubled)",
            report.StartsWith("P|") && r26Times(report, "after=three") == 1 && r26Times(report, "akeep=three") == 1
            && r26Times(report, "between=two") == 0 && r26Times(report, "bkeep=two") == 0, "report=" + report);
        check(id(5) + " " + head + " - a mod request round trip works (fails on null or no answer)",
            who.StartsWith("P:"), "who=" + who);
        check(id(6) + " " + head + " - the line '" + R26Showing + "' is written and no warning (fails without the"
            + " line or with any warning)", line && warnings == 0, "line=" + line + "; " + log);
        check(id(7) + " " + head + " - 2 s later no start is owed and nothing waits (fails if either flag is set)",
            !owed && !queued, "startOwed=" + owed + " queued=" + queued);

        int beforeC = rig.Loads.Count, pageLoadsBeforeC = rig.PageLoads;
        Program.ClearLog();
        long next = Stopwatch.GetTimestamp();
        rig.Overlay.LoadHtml(r26Html("C"));
        bool arrived = rig.WaitFor("C", beforeC, 8000);
        double took = (Interlocked.Read(ref rig.LoadedStamp) - next) * 1000.0 / Stopwatch.Frequency;
        Thread.Sleep(500);
        check(id(8) + " " + head + ", then LoadHtml(C) - C loads once within 4 s with no warning (fails if C is late,"
            + " doubled or a warning is written)",
            arrived && rig.Loads.Count - beforeC == 1 && rig.PageLoads - pageLoadsBeforeC == 1 && took >= 0
            && took < 4000 && Program.AllWarnings().Count == 0,
            "documents=" + string.Join(">", rig.Loads.Skip(beforeC)) + " PageLoaded x"
            + (rig.PageLoads - pageLoadsBeforeC) + " after " + took.ToString("0") + " ms; " + r26Log());
        rig.Dispose();
    }

    private static void r26FragmentWhileLoading(R26Servers servers)
    {
        var rig = r26OnP(servers, "QuickQ68");
        const string head = "Navigate(L), L still loading (a subresource held), then Navigate(L#x)";
        string l = servers.Url("L");
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads, held = servers.Requests("hold");
        string nonceP = rig.Nonce;
        servers.Hold.Reset();
        Program.ClearLog();
        rig.Overlay.Navigate(l);
        wait(() => rig.Nonce != nonceP && servers.Requests("hold") > held, 10000);
        Thread.Sleep(1000);
        string nonce = rig.Nonce;
        bool loadedEarly = rig.Overlay.IsPageLoaded;
        bool constructible = nonce != nonceP && !loadedEarly && rig.PageLoads == pageLoads;
        check("Q68 " + head + " - control: L's document has reported its nonce while IsPageLoaded is false (fails if"
            + " completion came before the subresource was released; the group would then not be constructible)",
            constructible, "new nonce=" + (nonce != nonceP) + " IsPageLoaded=" + loadedEarly + " PageLoaded x"
            + (rig.PageLoads - pageLoads) + " hold requested=" + (servers.Requests("hold") - held));

        r23OnOverlay(() =>
        {
            rig.Overlay.Navigate(l + "#x");
            rig.Overlay.Post("after", "new");
            rig.Overlay.Post("akeep", "new", PostOptions.Retain);
        });
        Thread.Sleep(1000);
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        bool loadedHeld = rig.Overlay.IsPageLoaded;
        int loadsHeld = rig.PageLoads - pageLoads;
        check("Q69 " + head + " - 1 s later no start is owed and IsPageLoaded is still false (fails if a wait was"
            + " armed or the page counts as loaded)", !owed && !loadedHeld && loadsHeld == 0,
            "startOwed=" + owed + " IsPageLoaded=" + loadedHeld + " PageLoaded x" + loadsHeld);

        servers.Hold.Set();
        wait(() => rig.Overlay.IsPageLoaded, 8000);
        Thread.Sleep(1500);
        int loaded = rig.PageLoads - pageLoads;
        bool isLoaded = rig.Overlay.IsPageLoaded;
        int warnings = Program.AllWarnings().Count;
        string log = r26Log(), href = r26Href(rig), report = rig.Report(), who = rig.Who();
        check("Q70 " + head + ", released - PageLoaded exactly once and IsPageLoaded (fails at 0 or 2)",
            isLoaded && loaded == 1, "IsPageLoaded=" + isLoaded + " PageLoaded x" + loaded + "; " + log);
        check("Q71 " + head + ", released - the same document at #x (fails on a new nonce, a second document or"
            + " another address)", who == "L:" + nonce && rig.Loads.Count - documents == 1
            && href == "\"" + l + "#x\"", "who=" + who + " nonce=" + nonce + " documents="
            + string.Join(">", rig.Loads.Skip(documents)) + " href=" + href);
        check("Q72 " + head + ", released - the send made after the second call arrived once, no warning (fails if"
            + " missing, doubled or a warning)", report.StartsWith("L|") && r26Times(report, "after=new") == 1
            && r26Times(report, "akeep=new") == 1 && warnings == 0, "report=" + report + "; " + log);
        rig.Dispose();
    }

    /// <summary>
    /// A start that never comes (constructed), then Navigate(P#x). Either
    /// inside the grace, so that the call is queued, or after it.
    /// </summary>
    private static void r26UnstartedThenShown(R26Servers servers, bool queuedCase)
    {
        var rig = r26OnP(servers, queuedCase ? "QuickQ73" : "QuickQ80");
        string head = "constructed: Navigate(A) whose start never comes, then "
            + (queuedCase ? "within the grace" : "after the grace (startOwedSince moved 6 s back)") + " Navigate(P#x)";
        string p = servers.Url("P");
        string nonce = rig.Nonce;
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        bool loadedInCall = false, owedInCall = true;
        int pageLoadsInCall = -1, pageLoadsBeforeCall = -1;
        R26Snapshot snapshot = null;
        var taken = new ManualResetEventSlim(false);
        long started = 0;
        Program.ClearLog();
        r23OnOverlay(() =>
        {
            started = Stopwatch.GetTimestamp();
            r26Unstarted(rig, servers.Url("A"));
            rig.Overlay.Post("between", "two");
            rig.Overlay.Post("bkeep", "two", PostOptions.Retain);
            if (!queuedCase)
            {
                object window = r23Field(rig.Overlay, "window");
                long since = (long)r23Field(window, "startOwedSince");
                window.GetType().GetField("startOwedSince", R26Private).SetValue(window, since - 6000);
            }
            // The calls are queued: what is true before and after this one
            // is read by actions queued on both sides of it.
            r23Post(() => pageLoadsBeforeCall = rig.PageLoads);
            rig.Overlay.Navigate(p + "#x");
            r23Post(() =>
            {
                pageLoadsInCall = rig.PageLoads;
                loadedInCall = rig.Overlay.IsPageLoaded;
                owedInCall = rig.Field<bool>("awaitingNavigationStart");
            });
            rig.Overlay.Post("after", "three");
            rig.Overlay.Post("akeep", "three", PostOptions.Retain);
            r23Post(() =>
            {
                snapshot = r26Take(rig);
                taken.Set();
            });
        });
        taken.Wait(10000);

        if (queuedCase)
        {
            while ((Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency < 4000)
                Thread.Sleep(20);
            bool queuedEarly = rig.Field<bool>("targetQueued");
            bool loadedEarly = rig.Overlay.IsPageLoaded;
            int loadsEarly = rig.PageLoads - pageLoads, warnedEarly = Program.AllWarnings().Count;
            double at = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            check("Q73 " + head + " - control: the call was queued, and at 4 s nothing is handed over (fails if"
                + " loaded, not queued any more or a warning before 4.9 s)",
                snapshot != null && snapshot.Queued && snapshot.Owed && at < 4900 && queuedEarly && !loadedEarly
                && loadsEarly == 0 && warnedEarly == 0,
                "queued in the pass=" + snapshot?.Queued + "; at " + at.ToString("0") + " ms queued=" + queuedEarly
                + " IsPageLoaded=" + loadedEarly + " PageLoaded x" + loadsEarly + " warnings=" + warnedEarly);
            wait(() => rig.Overlay.IsPageLoaded, 5000);
        }
        double ms = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        Thread.Sleep(1500);
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        bool isLoaded = rig.Overlay.IsPageLoaded;
        int loaded = rig.PageLoads - pageLoads, warnings = Program.AllWarnings().Count;
        int shownSince = r26Warned(R26ShownSince), fresh = rig.Loads.Count - documents;
        string log = r26Log(), href = r26Href(rig), report = rig.Report(), who = rig.Who();
        string where = "IsPageLoaded=" + isLoaded + " new documents=" + fresh + " who=" + who + " nonce=" + nonce
            + " href=" + href;
        bool same = isLoaded && fresh == 0 && who == "P:" + nonce && href == "\"" + p + "#x\"";

        if (queuedCase)
        {
            check("Q74 " + head + " - after the grace one warning '" + R26ShownSince + "' and no other (fails at 0 or"
                + " 2, or with another warning)", shownSince == 1 && warnings == 1, log);
            check("Q75 " + head + " - then loaded on the same document at #x (fails on a new document or another"
                + " address)", same && ms >= 4990 && ms < 6500, where + " after " + ms.ToString("0") + " ms");
            check("Q76 " + head + " - PageLoaded raised exactly once more (fails at 0 or 2)", loaded == 1,
                "PageLoaded x" + loaded);
            check("Q77 " + head + " - the send made after Navigate(P#x) arrived once (fails if missing or doubled)",
                r26Times(report, "after=three") == 1 && r26Times(report, "akeep=three") == 1, "report=" + report);
            check("Q78 " + head + " - the send made between the constructed call and Navigate(P#x) did not arrive"
                + " (fails if it is in P's report; control: Q77)", report.StartsWith("P|")
                && r26Times(report, "between=two") == 0 && r26Times(report, "bkeep=two") == 0, "report=" + report);
            check("Q79 " + head + " - no start is owed afterwards (fails if the flag is set)", !owed,
                "startOwed=" + owed);
        }
        else
        {
            check("Q80 " + head + " - loaded right after the call, no start owed, nothing queued (fails if it takes a"
                + " later message or the timer)", loadedInCall && !owedInCall && snapshot != null && !snapshot.Queued,
                "IsPageLoaded in the call=" + loadedInCall + " startOwed in the call=" + owedInCall + " queued="
                + snapshot?.Queued);
            check("Q81 " + head + " - the same document at #x (fails on a new document or another address)", same, where);
            check("Q82 " + head + " - PageLoaded raised exactly once more, from inside the call (fails if not raised"
                + " by the time the call returns, or raised again)",
                pageLoadsBeforeCall == pageLoads && pageLoadsInCall == pageLoads + 1 && loaded == 1,
                "PageLoaded before the call x" + (pageLoadsBeforeCall - pageLoads) + " at return x"
                + (pageLoadsInCall - pageLoads) + " in the end x" + loaded);
            check("Q83 " + head + " - the send after the call arrived once, the one before it not (fails otherwise),"
                + " and no warning", report.StartsWith("P|") && r26Times(report, "after=three") == 1
                && r26Times(report, "akeep=three") == 1 && r26Times(report, "between=two") == 0
                && r26Times(report, "bkeep=two") == 0 && warnings == 0, "report=" + report + "; " + log);
        }
        rig.Dispose();
    }

    /// <summary>
    /// A start that never comes (constructed, for A), and within the grace a
    /// call the filter refuses, or one it allows as the control.
    /// </summary>
    private static void r26UnstartedThenOther(R26Servers servers, bool refused)
    {
        var rig = r26OnP(servers, refused ? "QuickQ84" : "QuickQ89");
        string then = refused ? "Navigate(file:), which the filter refuses" : "Navigate(B), which the filter allows";
        string head = "constructed: Navigate(A) whose start never comes, then within the grace " + then;
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads, askedA = servers.Requests("A");
        R26Snapshot snapshot = null;
        var taken = new ManualResetEventSlim(false);
        Program.ClearLog();
        r23OnOverlay(() =>
        {
            r26Unstarted(rig, servers.Url("A"));
            rig.Overlay.Navigate(refused ? "file:///C:/Windows/win.ini" : servers.Url("B"));
            rig.Overlay.Post("after", "three");
            rig.Overlay.Post("akeep", "three", PostOptions.Retain);
            r23Post(() =>
            {
                snapshot = r26Take(rig);
                taken.Set();
            });
        });
        taken.Wait(10000);
        string final = refused ? "A" : "B";
        bool arrived = rig.WaitFor(final, documents);
        Thread.Sleep(2000);
        List<string> fresh = rig.Loads.Skip(documents).ToList();
        int loaded = rig.PageLoads - pageLoads;
        bool isLoaded = rig.Overlay.IsPageLoaded;
        int without = r26Warned(R26Without), blocked = r26Warned("blocked navigation");
        int warnings = Program.AllWarnings().Count;
        bool again = Program.LogContains(R26Again);
        string url = rig.Field<string>("pendingUrl");
        string log = r26Log(), report = rig.Report(), who = rig.Who();
        string where = "documents=" + string.Join(">", fresh) + " PageLoaded x" + loaded + " IsPageLoaded=" + isLoaded
            + " target=" + url + " who=" + who;

        if (refused)
        {
            check("Q84 " + head + " - control: the call was queued behind the owed start (fails if it went to the"
                + " browser at once)", snapshot != null && snapshot.Queued && snapshot.Owed,
                "queued=" + snapshot?.Queued + " startOwed=" + snapshot?.Owed);
            check("Q85 " + head + " - one warning '" + R26Without + "' (fails at 0 or 2)", without == 1, log);
            check("Q86 " + head + " - the refusal of the filter is logged once, and there is no third warning (fails"
                + " without the refusal or with another warning)", blocked == 1 && warnings == 2, log);
            check("Q87 " + head + " - the line '" + R26Again + "' is written (fails without it)", again, log);
            check("Q88 " + head + " - A loads and is the target: PageLoaded once, IsPageLoaded, A's nonce, the send"
                + " made after the refused call arrives once (fails otherwise)",
                arrived && isLoaded && loaded == 1 && fresh.Count == 1 && url == servers.Url("A")
                && who.StartsWith("A:") && who == "A:" + rig.Nonce && report.StartsWith("A|")
                && r26Times(report, "after=three") == 1 && r26Times(report, "akeep=three") == 1,
                where + " report=" + report);
        }
        else
        {
            check("Q89 control of Q84 to Q88: " + head + " - ends on B and A is never shown or requested (fails if A"
                + " appears, or B is not the loaded target)",
                arrived && isLoaded && loaded == 1 && fresh.Count == 1 && fresh[0] == "B" && url == servers.Url("B")
                && servers.Requests("A") == askedA && without == 1 && blocked == 0 && !again
                && r26Times(report, "after=three") == 1,
                where + " requests A=" + (servers.Requests("A") - askedA) + " report=" + report + "; " + log);
        }
        rig.Dispose();
    }

    /// <summary>
    /// A queued page, then the overlay fails (constructed: the private fail
    /// method), or does not as the control.
    /// </summary>
    private static void r26QueuedThenFailed(R26Servers servers, bool fails)
    {
        var rig = r26OnP(servers, fails ? "QuickQ91" : "QuickQ90");
        string head = fails
            ? "constructed: an owed start with LoadHtml(C) queued, then fail(RendererCrashed) by reflection"
            : "constructed: an owed start with LoadHtml(C) queued, no failure";
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        bool queued = false;
        int pageLoadsAtFail = -1;
        Program.ClearLog();
        r23OnOverlay(() =>
        {
            r26Owe(rig);
            rig.Overlay.LoadHtml(r26Html("C"));
            // LoadHtml is queued: the rest has to be queued behind it.
            r23Post(() =>
            {
                queued = rig.Field<bool>("targetQueued");
                if (!fails)
                    return;
                object window = r23Field(rig.Overlay, "window");
                window.GetType().GetMethod("fail", R26Private).Invoke(window,
                    new object[] { OverlayFailure.RendererCrashed, "probe: a constructed renderer failure." });
                pageLoadsAtFail = rig.PageLoads;
            });
        });
        Thread.Sleep(6500);
        List<string> fresh = rig.Loads.Skip(documents).ToList();
        bool isLoaded = rig.Overlay.IsPageLoaded;
        int without = r26Warned(R26Without);
        string seen = "queued before=" + queued + " Failed=" + rig.Failed + " documents=" + string.Join(">", fresh)
            + " PageLoaded x" + (rig.PageLoads - pageLoads) + " IsPageLoaded=" + isLoaded + " queued after="
            + rig.Field<bool>("targetQueued") + "; " + r26Log();
        if (!fails)
        {
            check("Q90 control of Q91 to Q94: " + head + " - 6.5 s later C is a document, PageLoaded was raised and the"
                + " warning '" + R26Without + "' was written (fails if any of these is not observable)",
                queued && fresh.Contains("C") && rig.PageLoads - pageLoads == 1 && isLoaded && without == 1, seen);
        }
        else
        {
            check("Q91 " + head + " - C never became a document (fails if C reports itself)",
                queued && rig.Failed && !fresh.Contains("C"), seen);
            check("Q92 " + head + " - PageLoaded was not raised after Failed (fails if the count moves)",
                rig.Failed && rig.PageLoads == pageLoadsAtFail, seen);
            check("Q93 " + head + " - the warning '" + R26Without + "' was not written (fails if it is)",
                rig.Failed && without == 0, seen);
            check("Q94 " + head + " - IsPageLoaded is false (fails if true)", rig.Failed && !isLoaded, seen);
        }
        rig.Dispose();
    }

    /// <summary>
    /// The page starts a navigation whose answer is held, the mod names B, and
    /// the server then answers with a redirect to a refused origin. Held back:
    /// the answer is let go inside the same pass before the mod's call, so
    /// that the browser's report of the redirect is still undelivered when
    /// the call is made.
    /// </summary>
    private static void r26OlderRedirect(R26Servers servers, bool answeredFirst)
    {
        var rig = r26OnP(servers, answeredFirst ? "QuickQ99" : "QuickQ95");
        int n = answeredFirst ? 99 : 95;
        Func<int, string> id = k => "Q" + (n + k);
        string head = answeredFirst
            ? "the page's own navigation to H held; H answered 302 (refused origin) while the overlay thread is busy,"
                + " then Navigate(B) in the same pass"
            : "the page's own navigation to H held; Navigate(B); only then H answers 302 (refused origin)";
        rig.Overlay.Post("bkeep", "old", PostOptions.Retain);
        Thread.Sleep(300);
        string reportP = rig.Report();
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads, askedH = servers.Requests("H");
        servers.Redirect.Reset();
        servers.Redirected = "not answered";
        Program.ClearLog();
        rig.Overlay.Post("go", servers.Url("H"));
        wait(() => servers.Requests("H") > askedH, 10000);
        Thread.Sleep(300);
        bool reached = servers.Requests("H") > askedH;
        r23OnOverlay(() =>
        {
            if (answeredFirst)
            {
                servers.Redirect.Set();
                Thread.Sleep(1000);
            }
            rig.Overlay.Navigate(servers.Url("B"));
            rig.Overlay.Post("after", "new");
            rig.Overlay.Post("akeep", "new", PostOptions.Retain);
        });
        if (!answeredFirst)
        {
            Thread.Sleep(200);
            servers.Redirect.Set();
        }
        bool arrived = rig.WaitFor("B", documents, 8000);
        Thread.Sleep(2500);
        List<string> fresh = rig.Loads.Skip(documents).ToList();
        int loaded = rig.PageLoads - pageLoads;
        bool isLoaded = rig.Overlay.IsPageLoaded;
        int blocked = r26Warned("blocked navigation");
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        string url = rig.Field<string>("pendingUrl");
        string log = r26Log(), report = rig.Report(), who = rig.Who();
        string seen = "documents=" + string.Join(">", fresh) + " PageLoaded x" + loaded + " IsPageLoaded=" + isLoaded
            + " startOwed=" + owed + " target=" + url + " who=" + who + " report=" + report + "; " + log;

        r26Info(id(0) + " " + head + " - what became of the held navigation",
            "server: " + servers.Redirected + "; refused-redirect warnings=" + blocked
            + (blocked == 0 ? " - the redirect never reached the filter, these rows do not reach that path"
                : " - the redirect reached the filter"));
        check(id(0) + " " + head + " - control: the server had the request for H, and the value retained before had"
            + " reached P (fails otherwise)", reached && reportP.Contains("bkeep=old"),
            "H requested=" + reached + " P report=" + reportP);
        check(id(1) + " " + head + " - B loads and is the target: PageLoaded once, IsPageLoaded, B's nonce (fails if"
            + " another page stays, none loads or PageLoaded is not exactly once)",
            arrived && isLoaded && loaded == 1 && fresh.Count == 1 && fresh[0] == "B" && url == servers.Url("B")
            && !owed && who == "B:" + rig.Nonce, seen);
        check(id(2) + " " + head + " - the send made after Navigate(B) arrives at B once (fails if missing or doubled)",
            report.StartsWith("B|") && r26Times(report, "after=new") == 1 && r26Times(report, "akeep=new") == 1, seen);
        check(id(3) + " " + head + " - what was retained before the call for P is not replayed into B (fails if B has"
            + " bkeep=old; control: the value retained after the call is there)",
            report.StartsWith("B|") && r26Times(report, "bkeep=old") == 0 && r26Times(report, "akeep=new") == 1, seen);
        if (answeredFirst)
            check(id(4) + " " + head + " - control: the redirect was refused by the filter while B's start was owed"
                + " (fails if no refusal is logged: the rows above then say nothing about a redirect)", blocked == 1,
                "server: " + servers.Redirected + "; " + log);
        rig.Dispose();
    }

    internal static void QuickTargets()
    {
        Type host = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost");
        host.GetField("Diagnose", BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, true);
        using var servers = new R26Servers();

        // Only the rows of the sixth round, with the ids they have in a full
        // run: used to run them against an earlier library, in which the rows
        // before them stop the run at a field it does not have.
        if (Environment.GetEnvironmentVariable("PROBE_R26_ONLY") == "sixth")
        {
            r26Row = 303;
            r26Sixth(servers);
            finish();
        }

        // First the plain measurement: what the browser does with a navigation
        // handed over from inside the start of one that is then cancelled.
        {
            var rig = new R26Rig("QuickFirst", servers);
            rig.Overlay.Navigate(servers.Url("P"));
            rig.WaitFor("P", 0);
            Thread.Sleep(300);
            int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
            Program.ClearLog();
            r23OnOverlay(() =>
            {
                rig.Overlay.LoadHtml(r26Html("A"));
                rig.Overlay.LoadHtml(r26Html("B"));
            });
            Thread.Sleep(5000);
            r26Info("Q00 measurement: LoadHtml(A); LoadHtml(B), five seconds later",
                "documents=" + string.Join(">", rig.Loads.Skip(documents)) + " PageLoaded x" + (rig.PageLoads - pageLoads)
                + " IsPageLoaded=" + rig.Overlay.IsPageLoaded + "; " + r26Log());
            rig.Dispose();
        }

        foreach (R26Case c in r26Cases())
            r26Run(c, servers);

        r26BothRefused(servers, "Q23", "url");
        r26BothRefused(servers, "Q24", "html");
        r26BothRefused(servers, "Q25", "none");
        r26Late(servers, "Q26a", false);
        r26Late(servers, "Q26b", true);
        r26PageStarted(servers, true);
        r26PageStarted(servers, false);
        r26Timing(servers);
        r26Fragment(servers);

        // Calls after a sequence for which the run may have seen no further
        // start of a navigation.
        Action<R26Rig> fragment = rig => rig.Overlay.Navigate(servers.Url("P") + "#x");
        Action<R26Rig> back = rig => r23OnOverlay(() =>
        {
            rig.Overlay.Navigate(servers.Url("A"));
            rig.Overlay.Navigate(servers.Url("B"));
            rig.Overlay.Navigate(servers.Url("A"));
        });
        r26Next(servers, "Q30", "after Navigate(P#x)", fragment, "P", true);
        r26Next(servers, "Q31", "after Navigate(P#x)", fragment, "P", false);
        r26Next(servers, "Q33", "after Navigate A, B, A", back, "A", true);
        r26Next(servers, "Q34", "after Navigate A, B, A", back, "A", false);

        r26Moves(servers);
        r26FragmentElsewhere(servers);

        r26NoStart(servers, "Q44", new[] { "C" }, true);
        r26NoStart(servers, "Q45", new[] { "C" }, false);
        r26NoStart(servers, "Q46", new[] { "C", "D" }, true);
        r26NoStart(servers, "Q47", new[] { "C", "D" }, false);
        r26Overtaken(servers, "Q48", true);
        r26Overtaken(servers, "Q49", false);
        r26AwayAndBack(servers, 50, true);
        r26AwayAndBack(servers, 59, false);
        r26FragmentWhileLoading(servers);
        r26UnstartedThenShown(servers, true);
        r26UnstartedThenShown(servers, false);
        r26UnstartedThenOther(servers, true);
        r26UnstartedThenOther(servers, false);
        r26QueuedThenFailed(servers, false);
        r26QueuedThenFailed(servers, true);
        r26OlderRedirect(servers, false);
        r26OlderRedirect(servers, true);
        r26Fourth(servers);
        r26Fifth(servers);
        r26Sixth(servers);
        finish();
    }

    // ---- the fourth round: the document on screen from the browser's reports

    private const string R26NotLoaded = "did not load";
    private const string R26Moved = "moved inside the document that is showing";
    private const string R26HasAddress = "has the address the mod named";

    private static int r26Row = 103;

    private static string r26Id() => "Q" + (++r26Row);

    private sealed class R26Event
    {
        public string Kind;
        public ulong Id;
        public string Detail;
        public long Stamp;
        public bool Owed;
    }

    private static readonly List<object> r26Callbacks = new List<object>();

    // For a library that does not name these (the comparison build).
    private static readonly Dictionary<string, int> r26Slots = new Dictionary<string, int>
    {
        ["WebView_GetSource"] = 4,
        ["WebView_AddContentLoading"] = 9,
        ["WebView_AddSourceChanged"] = 11,
        ["NavCompletedArgs_GetWebErrorStatus"] = 4,
        ["ContentLoadingArgs_GetIsErrorPage"] = 3,
        ["ContentLoadingArgs_GetNavigationId"] = 4,
        ["SourceChangedArgs_GetIsNewDocument"] = 3,
    };

    private static readonly Dictionary<string, Guid> r26Iids = new Dictionary<string, Guid>
    {
        ["IID_ContentLoading"] = new Guid("364471e7-f2be-4910-bdba-d72077d51c4b"),
        ["IID_SourceChanged"] = new Guid("3c067f9f-5388-4772-8b48-79f7ef1ab37c"),
    };

    /// <summary>
    /// The browser's own reports, taken by handlers of the probe's that are
    /// subscribed behind the library's on the same view: each runs after the
    /// library's handler for the same event.
    /// </summary>
    private sealed class R26Events
    {
        private readonly ConcurrentQueue<R26Event> list = new ConcurrentQueue<R26Event>();

        /// <summary>Called on the overlay thread for each report, behind the library's handler.</summary>
        public volatile Action<R26Event> Hook;

        public R26Events(R26Rig rig)
        {
            r23OnOverlay(() =>
            {
                object window = r23Field(rig.Overlay, "window");
                System.Reflection.Assembly library = typeof(WebOverlays).Assembly;
                Type api = library.GetType("WebOverlay.Interop.WebView2Api");
                Type callback = library.GetType("WebOverlay.Interop.ComCallback");
                const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                Func<string, int> slot = n => api.GetField(n, any) is FieldInfo found ? (int)found.GetValue(null)
                    : r26Slots[n];
                Func<IntPtr, string, string, object> read = (args, slotName, type) =>
                {
                    var method = (Delegate)api.GetMethod("Method", any)
                        .MakeGenericMethod(api.GetNestedType(type, BindingFlags.Public | BindingFlags.NonPublic))
                        .Invoke(null, new object[] { args, slot(slotName) });
                    var values = new object[] { args, null };
                    method.DynamicInvoke(values);
                    return values[1];
                };
                MethodInfo text = window.GetType().GetMethod("readString", BindingFlags.NonPublic | BindingFlags.Static);
                Func<IntPtr, string, string> readText = (target, slotName) =>
                    (string)text.Invoke(null, new object[] { target, slot(slotName) });
                IntPtr view = (IntPtr)r23Field(window, "webView");
                Action<string, string, Func<IntPtr, R26Event>> add = (iid, addSlot, make) =>
                {
                    Func<IntPtr, IntPtr, int> handler = (sender, args) =>
                    {
                        try
                        {
                            R26Event e = make(args);
                            e.Stamp = Stopwatch.GetTimestamp();
                            e.Owed = (bool)r23Field(window, "awaitingNavigationStart");
                            list.Enqueue(e);
                            Hook?.Invoke(e);
                        }
                        catch (Exception error) { Console.WriteLine("[recorder] " + error); }
                        return 0;
                    };
                    object made = Activator.CreateInstance(callback, BindingFlags.Public | BindingFlags.NonPublic
                        | BindingFlags.Instance, null, new object[] { api.GetField(iid, any) is FieldInfo named
                            ? named.GetValue(null) : r26Iids[iid], handler }, null);
                    r26Callbacks.Add(made);
                    var subscribe = (Delegate)api.GetMethod("Method", any)
                        .MakeGenericMethod(api.GetNestedType("AddEventDelegate", BindingFlags.Public | BindingFlags.NonPublic))
                        .Invoke(null, new object[] { view, slot(addSlot) });
                    var values = new object[] { view, r23Field(made, "Pointer"), 0L };
                    int hr = (int)subscribe.DynamicInvoke(values);
                    if (hr != 0)
                        Console.WriteLine("[recorder] subscribe " + addSlot + " hr=0x" + hr.ToString("X8"));
                };
                add("IID_NavigationStarting", "WebView_AddNavigationStarting", args => new R26Event
                {
                    Kind = "start",
                    Id = (ulong)read(args, "NavArgs_GetNavigationId", "GetULongDelegate"),
                    Detail = readText(args, "NavArgs_GetUri"),
                });
                add("IID_ContentLoading", "WebView_AddContentLoading", args => new R26Event
                {
                    Kind = "contentLoading",
                    Id = (ulong)read(args, "ContentLoadingArgs_GetNavigationId", "GetULongDelegate"),
                    Detail = "errorPage=" + read(args, "ContentLoadingArgs_GetIsErrorPage", "GetIntDelegate"),
                });
                add("IID_SourceChanged", "WebView_AddSourceChanged", args => new R26Event
                {
                    Kind = "sourceChanged",
                    Detail = "newDocument=" + read(args, "SourceChangedArgs_GetIsNewDocument", "GetIntDelegate")
                        + " source=" + readText(view, "WebView_GetSource"),
                });
                add("IID_NavigationCompleted", "WebView_AddNavigationCompleted", args => new R26Event
                {
                    Kind = "completed",
                    Id = (ulong)read(args, "NavCompletedArgs_GetNavigationId", "GetULongDelegate"),
                    Detail = "success=" + read(args, "NavCompletedArgs_GetIsSuccess", "GetIntDelegate")
                        + " status=" + read(args, "NavCompletedArgs_GetWebErrorStatus", "GetIntDelegate"),
                });
            });
        }

        public List<R26Event> All => list.ToList();

        public List<R26Event> Since(long mark) => list.Where(e => e.Stamp >= mark).ToList();

        public static string Show(List<R26Event> events, long mark) => events.Count == 0 ? "no event"
            : string.Join(" | ", events.Select(e => e.Kind + (e.Id != 0 ? " #" + e.Id : "") + " " + e.Detail
                + (e.Owed ? " (start owed after the library's handler)" : "") + " at " + r26Ms(mark, e.Stamp) + " ms"));
    }

    private static string r26Ms(long from, long to) => ((to - from) * 1000.0 / Stopwatch.Frequency).ToString("0");

    private static double r26Since(long mark) => (Stopwatch.GetTimestamp() - mark) * 1000.0 / Stopwatch.Frequency;

    private static void r26Until(long mark, int ms)
    {
        while (r26Since(mark) < ms)
            Thread.Sleep(20);
    }

    /// <summary>A following LoadHtml(C): one document, once, within 4 s.</summary>
    private static void r26ThenMarkup(R26Rig rig, string head)
    {
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        Program.ClearLog();
        long mark = Stopwatch.GetTimestamp();
        rig.Overlay.LoadHtml(r26Html("C"));
        bool arrived = rig.WaitFor("C", documents, 8000);
        double took = (Interlocked.Read(ref rig.LoadedStamp) - mark) * 1000.0 / Stopwatch.Frequency;
        Thread.Sleep(500);
        check(r26Id() + " " + head + ", then LoadHtml(C) - C loads once within 4 s (fails if C is late, missing or"
            + " doubled, or PageLoaded is not raised exactly once)",
            arrived && rig.Loads.Count - documents == 1 && rig.PageLoads - pageLoads == 1 && took >= 0 && took < 4000,
            "documents=" + string.Join(">", rig.Loads.Skip(documents)) + " PageLoaded x" + (rig.PageLoads - pageLoads)
            + " after " + took.ToString("0") + " ms; " + r26Log());
    }

    /// <summary>
    /// The control of "A never becomes a document": the same held navigation,
    /// not disturbed and then released, does become one.
    /// </summary>
    private static void r26HeldControl(R26Servers servers, string variant, string address, bool pageStarted)
    {
        var rig = r26OnP(servers, "QuickHeldControl");
        var events = new R26Events(rig);
        servers.Page.Reset();
        int asked = servers.Requests("A");
        long mark = Stopwatch.GetTimestamp();
        if (pageStarted) rig.Overlay.Post("go", address);
        else rig.Overlay.Navigate(address);
        wait(() => servers.Requests("A") > asked, 10000);
        Thread.Sleep(1500);
        bool before = events.Since(mark).Any(e => e.Kind == "contentLoading");
        long released = Stopwatch.GetTimestamp();
        servers.Page.Set();
        wait(() => events.Since(released).Any(e => e.Kind == "completed"), 8000);
        Thread.Sleep(500);
        List<R26Event> all = events.Since(mark);
        R26Event start = all.FirstOrDefault(e => e.Kind == "start" && e.Detail == address);
        check(r26Id() + " control, " + variant + ": the held navigation to A, left alone, has no document while held"
            + " and becomes one when released (fails if the probe cannot see A become a document)",
            !before && start != null && all.Any(e => e.Kind == "contentLoading" && e.Id == start.Id),
            "content before release=" + before + " " + R26Events.Show(all, mark) + "; server: " + servers.Answered);
        rig.Dispose();
    }

    /// <summary>
    /// P (or P#x) is loaded and showing, a navigation to A is held by the
    /// server, and the mod names P#x.
    /// </summary>
    private static void r26DuringNavigation(R26Servers servers, string variant, string address, bool pageStarted,
        bool identical)
    {
        var rig = r26OnP(servers, "QuickDuring");
        var events = new R26Events(rig);
        string fragment = servers.Url("P") + "#x";
        string head = (identical ? "P#x showing" : "P showing") + ", a held navigation to A (" + variant
            + "), then " + (identical ? "Navigate(P#x), the address showing" : "Navigate(P#x)");
        if (identical)
        {
            rig.Overlay.Navigate(fragment);
            wait(() => rig.Hashes.Count > 0 && rig.Overlay.IsPageLoaded, 8000);
            Thread.Sleep(500);
        }
        string nonce = rig.Nonce;
        servers.Page.Reset();
        servers.Answered = "not answered";
        int asked = servers.Requests("A");
        long began = Stopwatch.GetTimestamp();
        if (pageStarted) rig.Overlay.Post("go", address);
        else rig.Overlay.Navigate(address);
        wait(() => servers.Requests("A") > asked && !rig.Field<bool>("awaitingNavigationStart"), 10000);
        Thread.Sleep(500);
        R26Event startA = events.Since(began).FirstOrDefault(e => e.Kind == "start" && e.Detail == address);
        string state = r26State(rig);
        check(r26Id() + " " + head + " - control: the server has the request, the library has taken A's start, A has"
            + " not completed and the source is still the old document (fails otherwise: the state is then not"
            + " reached)", servers.Requests("A") > asked && startA != null
            && !rig.Field<bool>("awaitingNavigationStart")
            && !events.Since(began).Any(e => e.Kind == "completed" && e.Id == startA.Id)
            && state.Contains("browser source=" + (identical ? fragment : servers.Url("P"))),
            state + "; " + R26Events.Show(events.Since(began), began));

        int documents = rig.Loads.Count, pageLoads = rig.PageLoads, hashes = rig.Hashes.Count;
        Program.ClearLog();
        long mark = 0;
        r23OnOverlay(() =>
        {
            mark = Stopwatch.GetTimestamp();
            rig.Overlay.Post("between", "two");
            rig.Overlay.Navigate(fragment);
            rig.Overlay.Post("after", "three");
            rig.Overlay.Post("akeep", "three", PostOptions.Retain);
        });
        r26Until(mark, 2000);
        bool loadedAt2 = rig.Overlay.IsPageLoaded;
        wait(() => rig.Overlay.IsPageLoaded, 7000);
        double loadedAfter = rig.PageLoads > pageLoads
            ? (Interlocked.Read(ref rig.LoadedStamp) - mark) * 1000.0 / Stopwatch.Frequency : -1;
        Thread.Sleep(1500);

        List<R26Event> since = events.Since(mark);
        bool isLoaded = rig.Overlay.IsPageLoaded;
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        bool queued = rig.Field<bool>("targetQueued");
        int loaded = rig.PageLoads - pageLoads, fresh = rig.Loads.Count - documents;
        int notLoaded = r26Warned(R26NotLoaded), hasAddress = r26Warned(R26HasAddress);
        int warnings = Program.AllWarnings().Count;
        bool movedLine = Program.LogContains(R26Moved);
        string log = r26Log();
        R26Event endOfA = startA == null ? null : since.FirstOrDefault(e => e.Kind == "completed" && e.Id == startA.Id);
        string source = r26State(rig);
        string href = r26Href(rig), report = rig.Report(), who = rig.Who();
        bool startForFragment = since.Any(e => e.Kind == "start" && e.Detail == fragment);
        R26Event sourceMove = since.FirstOrDefault(e => e.Kind == "sourceChanged");
        string hashAt = rig.Hashes.Count > hashes ? r26Ms(mark, rig.Hashes.Last()) + " ms" : "no hashchange";

        r26Info(head + " - what the browser did", "A ended: " + (endOfA == null ? "no completion reported"
            : endOfA.Detail + " after " + r26Ms(mark, endOfA.Stamp) + " ms") + "; move inside P reported: "
            + (sourceMove == null ? "no sourceChanged" : "after " + r26Ms(mark, sourceMove.Stamp) + " ms")
            + ", page's hashchange: " + hashAt + "; start for P#x: " + startForFragment + "; new documents=" + fresh
            + " href=" + href + " nonce same=" + (who == "P:" + nonce) + "; events since the call: "
            + R26Events.Show(since, mark));
        r26Info(head + " - what the library did", "IsPageLoaded at 2 s=" + loadedAt2 + " PageLoaded after "
            + loadedAfter.ToString("0") + " ms; " + source + "; " + log);

        bool same = fresh == 0 && who == "P:" + nonce && href == "\"" + fragment + "\"";
        string where = "IsPageLoaded=" + isLoaded + " at 2 s=" + loadedAt2 + " PageLoaded x" + loaded + " after "
            + loadedAfter.ToString("0") + " ms, new documents=" + fresh + " who=" + who + " nonce=" + nonce + " href="
            + href;
        if (identical)
        {
            bool atOnce = loadedAfter >= 0 && loadedAfter < 2000 && hasAddress == 0;
            bool byTimer = loadedAfter >= 4990 && loadedAfter < 6500 && hasAddress == 1;
            check(r26Id() + " " + head + " - ends loaded on the same document at #x (fails on a new document, another"
                + " address or no loaded page)", isLoaded && same, where);
            check(r26Id() + " " + head + " - loaded either within 2 s without the warning (a report of the browser) or"
                + " after the 5 s grace with exactly one warning '" + R26HasAddress + "' (fails at any other time or"
                + " count)", atOnce || byTimer, (atOnce ? "AT ONCE" : byTimer ? "BY THE TIMER" : "NEITHER") + "; "
                + where + "; " + log);
            check(r26Id() + " " + head + " - PageLoaded raised exactly once more and no other warning (fails at 0 or 2,"
                + " or with another warning)", loaded == 1 && warnings == hasAddress, where + "; " + log);
        }
        else
        {
            check(r26Id() + " " + head + " - loaded within 2 s on the same document at #x (fails on a new document,"
                + " another address, no loaded page or later than 2 s)", isLoaded && loadedAt2 && same, where);
            check(r26Id() + " " + head + " - PageLoaded raised exactly once more (fails at 0 or 2)", loaded == 1, where);
            check(r26Id() + " " + head + " - no warning that contains '" + R26NotLoaded + "' (fails if one is written;"
                + " control: the error page rows wait for that warning)", notLoaded == 0, log);
            check(r26Id() + " " + head + " - the line '" + R26Moved + "' is written (fails without it)", movedLine, log);
        }
        check(r26Id() + " " + head + " - the send made after the call arrives once (fails if missing or doubled)",
            report.StartsWith("P|") && r26Times(report, "after=three") == 1 && r26Times(report, "akeep=three") == 1,
            "report=" + report);
        if (!identical && !pageStarted)
            check(r26Id() + " " + head + " - the send made between the two calls does not arrive (fails if it is in P's"
                + " report; control: the row above)", report.StartsWith("P|") && r26Times(report, "between=two") == 0,
                "report=" + report);
        else
            r26Info(head + " - a send made before the call, while A was in flight",
                "between=two arrived " + r26Times(report, "between=two") + "x; report=" + report);
        check(r26Id() + " " + head + " - no start is owed and nothing waits (fails if either flag is set)",
            !owed && !queued, "startOwed=" + owed + " queued=" + queued);

        long released = Stopwatch.GetTimestamp();
        servers.Page.Set();
        Thread.Sleep(3000);
        List<R26Event> later = events.Since(released);
        check(r26Id() + " " + head + " - A's response released: A never becomes a document (fails if a content report"
            + " of A or A's page arrives; control: the held control of this variant)",
            startA != null && !events.All.Any(e => e.Kind == "contentLoading" && e.Id == startA.Id)
            && !rig.Loads.Contains("A") && rig.Who() == "P:" + nonce,
            "documents=" + string.Join(">", rig.Loads) + " events after release: " + R26Events.Show(later, released)
            + "; server: " + servers.Answered);
        r26ThenMarkup(rig, head);
        rig.Dispose();
    }

    private static string r26Order(List<R26Event> events, long mark, ulong idOfL)
    {
        int done = events.FindIndex(e => e.Kind == "completed" && e.Id == idOfL);
        int start = events.FindIndex(e => e.Kind == "start" && e.Id != idOfL);
        return done < 0 ? "no completion of L" : start < 0 ? "no other start" : done < start
            ? "L's completion BEFORE the other start" : "L's completion AFTER the other start";
    }

    /// <summary>
    /// L is loading (a subresource held). It is released, and in one pass the
    /// mod calls Navigate(A), Navigate(L#x); or a refused address.
    /// </summary>
    private static void r26Finishing(R26Servers servers, bool completionFirst, bool refused)
    {
        var rig = r26OnP(servers, "QuickFinishing");
        var events = new R26Events(rig);
        string l = servers.Url("L");
        string nonceP = rig.Nonce;
        int pageLoads = rig.PageLoads, documents = rig.Loads.Count, held = servers.Requests("hold");
        int askedA = servers.Requests("A");
        servers.Hold.Reset();
        long began = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate(l);
        wait(() => rig.Nonce != nonceP && servers.Requests("hold") > held, 10000);
        Thread.Sleep(700);
        string nonce = rig.Nonce;
        string head = "L loading (subresource held), released " + (completionFirst
            ? "1 s before the calls with the overlay thread busy" : "by an action queued behind the calls")
            + ", " + (refused ? "Navigate(file:), refused" : "Navigate(A); Navigate(L#x)") + " in one pass";
        rig.Overlay.Post("bkeep", "kept", PostOptions.Retain);
        Thread.Sleep(300);
        R26Event startL = events.Since(began).FirstOrDefault(e => e.Kind == "start" && e.Detail == l);
        check(r26Id() + " " + head + " - control: L has reported its nonce, is not loaded and has not completed (fails"
            + " otherwise)", startL != null && nonce != nonceP && !rig.Overlay.IsPageLoaded && rig.PageLoads == pageLoads
            && !events.Since(began).Any(e => e.Kind == "completed" && e.Id == startL.Id),
            "IsPageLoaded=" + rig.Overlay.IsPageLoaded + " " + R26Events.Show(events.Since(began), began));
        ulong idOfL = startL == null ? 0 : startL.Id;
        Program.ClearLog();
        long mark = 0;
        r23OnOverlay(() =>
        {
            mark = Stopwatch.GetTimestamp();
            if (completionFirst)
            {
                servers.Hold.Set();
                Thread.Sleep(1000);
            }
            if (refused)
                rig.Overlay.Navigate("file:///C:/Windows/win.ini");
            else
            {
                rig.Overlay.Navigate(servers.Url("A"));
                rig.Overlay.Navigate(l + "#x");
            }
            rig.Overlay.Post("after", "new");
            rig.Overlay.Post("akeep", "new", PostOptions.Retain);
            if (!completionFirst)
                r23Post(() => servers.Hold.Set());
        });
        wait(() => rig.Overlay.IsPageLoaded, 4000);
        bool in4 = rig.Overlay.IsPageLoaded;
        Thread.Sleep(2500);
        List<R26Event> since = events.Since(mark);
        string order = r26Order(since, mark, idOfL);
        bool isLoaded = rig.Overlay.IsPageLoaded;
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        bool queued = rig.Field<bool>("targetQueued");
        int loaded = rig.PageLoads - pageLoads;
        int blocked = r26Warned("blocked navigation"), warnings = Program.AllWarnings().Count;
        string log = r26Log(), href = r26Href(rig), report = rig.Report(), who = rig.Who();
        string seen = "order: " + order + "; IsPageLoaded within 4 s=" + in4 + " in the end=" + isLoaded + " PageLoaded x"
            + loaded + " who=" + who + " nonce=" + nonce + " href=" + href + " documents="
            + string.Join(">", rig.Loads.Skip(documents)) + " startOwed=" + owed + " queued=" + queued;
        r26Info(head + " - the order of the reports", order + ": " + R26Events.Show(since, mark) + "; " + log);
        check(r26Id() + " " + head + " - the order of the two events is the one this variant is for (fails if the other"
            + " order happened)", order == (completionFirst ? "L's completion BEFORE the other start"
            : "L's completion AFTER the other start"), order);
        if (refused)
        {
            check(r26Id() + " " + head + " - the refusal is logged once and there is no other warning (fails"
                + " otherwise)", blocked == 1 && warnings == 1, log);
            check(r26Id() + " " + head + " - L stays and ends loaded within 4 s, the same document (fails if it stays"
                + " not loaded or another document shows)", in4 && isLoaded && who == "L:" + nonce
                && href == "\"" + l + "\"" && rig.Loads.Count - documents == 1, seen);
        }
        else
        {
            check(r26Id() + " " + head + " - loaded within 4 s on the same document L at #x (fails on a new document,"
                + " another address or no loaded page)", in4 && isLoaded && who == "L:" + nonce
                && href == "\"" + l + "#x\"" && rig.Loads.Count - documents == 1, seen);
        }
        check(r26Id() + " " + head + " - PageLoaded raised exactly once since Navigate(L) (fails at 0 or 2)",
            loaded == 1, seen);
        check(r26Id() + " " + head + " - the send made after the last call arrives once (fails if missing or doubled)",
            report.StartsWith("L|") && r26Times(report, "after=new") == 1 && r26Times(report, "akeep=new") == 1,
            "report=" + report);
        if (refused)
            check(r26Id() + " " + head + " - what was retained for L before the refused call is delivered (fails if"
                + " bkeep=kept is missing)", r26Times(report, "bkeep=kept") >= 1,
                "bkeep=kept x" + r26Times(report, "bkeep=kept") + " report=" + report);
        else
            check(r26Id() + " " + head + " - A never becomes a document (fails if A reports itself or a content report"
                + " of another navigation arrives; control: the held controls)", !rig.Loads.Contains("A")
                && !since.Any(e => e.Kind == "contentLoading" && e.Id != idOfL),
                "documents=" + string.Join(">", rig.Loads) + " requests A=" + (servers.Requests("A") - askedA));
        check(r26Id() + " " + head + " - no start is owed and nothing waits (fails if either flag is set)",
            !owed && !queued, "startOwed=" + owed + " queued=" + queued);
        rig.Dispose();
    }

    /// <summary>As rows Q99 to Q103, but the mod's call is one the filter refuses.</summary>
    private static void r26TwoRefusals(R26Servers servers)
    {
        var rig = r26OnP(servers, "QuickTwoRefusals");
        const string head = "the page's own navigation to H held; H answered 302 (refused origin) while the overlay"
            + " thread is busy, then Navigate(file:), refused, in the same pass";
        string nonce = rig.Nonce;
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads, askedH = servers.Requests("H");
        servers.Redirect.Reset();
        servers.Redirected = "not answered";
        Program.ClearLog();
        rig.Overlay.Post("go", servers.Url("H"));
        wait(() => servers.Requests("H") > askedH, 10000);
        Thread.Sleep(300);
        r23OnOverlay(() =>
        {
            servers.Redirect.Set();
            Thread.Sleep(1000);
            rig.Overlay.Navigate("file:///C:/Windows/win.ini");
            rig.Overlay.Post("after", "new");
            rig.Overlay.Post("akeep", "new", PostOptions.Retain);
        });
        Thread.Sleep(3000);
        bool isLoaded = rig.Overlay.IsPageLoaded;
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        bool queued = rig.Field<bool>("targetQueued");
        int loaded = rig.PageLoads - pageLoads, blocked = r26Warned("blocked navigation");
        int warnings = Program.AllWarnings().Count;
        string url = rig.Field<string>("pendingUrl");
        string log = r26Log(), report = rig.Report(), who = rig.Who();
        string seen = "IsPageLoaded=" + isLoaded + " PageLoaded x" + loaded + " documents="
            + string.Join(">", rig.Loads.Skip(documents)) + " target=" + url + " who=" + who + " startOwed=" + owed
            + " report=" + report + "; server: " + servers.Redirected + "; " + log;
        check(r26Id() + " " + head + " - both refusals are logged, and nothing else (fails with fewer than two"
            + " refusals or another warning; Q103 is the control that the redirect reaches the filter)",
            blocked == 2 && warnings == 2, log);
        check(r26Id() + " " + head + " - P stays and is loaded, no further PageLoaded (fails if not loaded, raised"
            + " again or another document; control: with an allowed call the overlay leaves, rows Q99 to Q103)",
            isLoaded && loaded == 0 && rig.Loads.Count == documents && who == "P:" + nonce && url == servers.Url("P"), seen);
        check(r26Id() + " " + head + " - a send made after the call arrives once (fails if missing or doubled)",
            report.StartsWith("P|") && r26Times(report, "after=new") == 1 && r26Times(report, "akeep=new") == 1, seen);
        check(r26Id() + " " + head + " - no start is owed and nothing waits (fails if either flag is set)",
            !owed && !queued, "startOwed=" + owed + " queued=" + queued);
        r26ThenMarkup(rig, head);
        rig.Dispose();
    }

    private static void r26InnerFrame(R26Servers servers)
    {
        var rig = new R26Rig("QuickFrame", servers);
        var events = new R26Events(rig);
        string m = servers.Url("M");
        const string head = "page M with an inner frame, the frame's src changed after M completed, then Navigate(M#x)";
        long began = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate(m);
        rig.WaitFor("M", 0);
        wait(() => rig.Frames.Contains("frame1"), 8000);
        Thread.Sleep(500);
        rig.Overlay.Post("reframe", "/frame?n=2");
        wait(() => rig.Frames.Contains("frame2"), 8000);
        Thread.Sleep(500);
        check(r26Id() + " " + head + " - control: M completed, then the second frame document reported itself (fails if"
            + " the frame did not change)", rig.Overlay.IsPageLoaded && rig.Frames.Contains("frame2"),
            "frames=" + string.Join(",", rig.Frames) + " " + R26Events.Show(events.Since(began), began));
        string nonce = rig.Nonce;
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        bool loadedInCall = false, owedInCall = true;
        Program.ClearLog();
        long mark = 0;
        var samples = new List<bool>();
        r23OnOverlay(() =>
        {
            mark = Stopwatch.GetTimestamp();
            rig.Overlay.Navigate(m + "#x");
            r23Post(() =>
            {
                loadedInCall = rig.Overlay.IsPageLoaded;
                owedInCall = rig.Field<bool>("awaitingNavigationStart");
            });
            rig.Overlay.Post("after", "three");
            rig.Overlay.Post("akeep", "three", PostOptions.Retain);
        });
        while (r26Since(mark) < 2500)
        {
            samples.Add(rig.Overlay.IsPageLoaded);
            Thread.Sleep(10);
        }
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        int loaded = rig.PageLoads - pageLoads, warnings = Program.AllWarnings().Count;
        string log = r26Log(), href = r26Href(rig), report = rig.Report(), who = rig.Who();
        r26Info(head + " - the browser's reports", R26Events.Show(events.Since(mark), mark));
        check(r26Id() + " " + head + " - IsPageLoaded stays true, read right after the call and every 10 ms for 2.5 s"
            + " (fails on any false)", loadedInCall && !owedInCall && samples.Count > 0 && samples.All(v => v),
            "in the call=" + loadedInCall + " startOwed in the call=" + owedInCall + " false samples="
            + samples.Count(v => !v) + " of " + samples.Count);
        check(r26Id() + " " + head + " - PageLoaded is not raised again (fails if it is; control: the moves of rows"
            + " Q104 on raise it once)", loaded == 0, "PageLoaded x" + loaded);
        check(r26Id() + " " + head + " - the same document at #x (fails on a new nonce, a document or another address)",
            rig.Loads.Count == documents && who == "M:" + nonce && href == "\"" + m + "#x\"",
            "who=" + who + " nonce=" + nonce + " href=" + href);
        check(r26Id() + " " + head + " - the send after the call arrives once, no start owed, no warning (fails"
            + " otherwise)", report.StartsWith("M|") && r26Times(report, "after=three") == 1
            && r26Times(report, "akeep=three") == 1 && !owed && warnings == 0,
            "report=" + report + " startOwed=" + owed + "; " + log);
        rig.Dispose();
    }

    private static void r26ErrorPage(R26Servers servers)
    {
        var rig = r26OnP(servers, "QuickErrorPage");
        var events = new R26Events(rig);
        string dead = "http://127.0.0.1:" + r23ClosedPort() + "/E";
        const string head = "Navigate to a closed port, its error page, then Navigate(<that address>#x)";
        Program.ClearLog();
        long began = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate(dead);
        wait(() => r26Warned(R26NotLoaded) > 0, 20000);
        // The browser tries its error page once more about a second later.
        Thread.Sleep(2500);
        check(r26Id() + " " + head + " - control: the warning '" + R26NotLoaded + "' was written (fails without it)",
            r26Warned(R26NotLoaded) >= 1, r26Log() + "; " + R26Events.Show(events.Since(began), began));
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        Program.ClearLog();
        long mark = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate(dead + "#x");
        r26Until(mark, 3000);
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        bool queued = rig.Field<bool>("targetQueued");
        bool isLoaded = rig.Overlay.IsPageLoaded;
        List<R26Event> since = events.Since(mark);
        bool started = since.Any(e => e.Kind == "start" && e.Detail == dead + "#x");
        r26Info(head + " - what the browser did", "start for the address with #x: " + started + "; "
            + R26Events.Show(since, mark) + "; " + r26Log());
        check(r26Id() + " " + head + " - 3 s later no start is owed and nothing waits (fails if either flag is set)",
            !owed && !queued, "startOwed=" + owed + " queued=" + queued);
        check(r26Id() + " " + head + " - the overlay is not loaded and PageLoaded was not raised (fails otherwise;"
            + " control: the row below sees it raised)", !isLoaded && rig.PageLoads == pageLoads,
            "IsPageLoaded=" + isLoaded + " PageLoaded x" + (rig.PageLoads - pageLoads) + " documents="
            + string.Join(">", rig.Loads.Skip(documents)));
        r26ThenMarkup(rig, head);
        rig.Dispose();
    }

    private static void r26LastResort(R26Servers servers)
    {
        var rig = r26OnP(servers, "QuickTimer");
        var events = new R26Events(rig);
        string fragment = servers.Url("P") + "#x";
        const string head = "constructed: P#x loaded, then the state Navigate(P#x) leaves when it went to the browser"
            + " while the document could not be relied on (no call to the browser), watchForSilentMove";
        rig.Overlay.Navigate(fragment);
        wait(() => rig.Hashes.Count > 0 && rig.Overlay.IsPageLoaded, 8000);
        Thread.Sleep(500);
        string nonce = rig.Nonce;
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        Program.ClearLog();
        long mark = 0;
        r23OnOverlay(() =>
        {
            object window = r23Field(rig.Overlay, "window");
            Type type = window.GetType();
            Action<string, object> set = (name, value) => type.GetField(name, R26Private).SetValue(window, value);
            mark = Stopwatch.GetTimestamp();
            object previous = type.GetMethod("captureTarget", R26Private).Invoke(window, null);
            set("pendingUrl", fragment);
            set("pendingHtml", null);
            set("htmlLoaded", false);
            set("targetQueued", false);
            set("haveEarlierTarget", false);
            type.GetMethod("expectStart", R26Private).Invoke(window, new object[] { false });
            set("targetHandedToBrowser", true);
            set("targetBeforeNavigation", previous);
            // The same address again is no retarget: no epoch, no mark.
            type.GetMethod("watchForSilentMove", R26Private).Invoke(window, null);
            rig.Overlay.Post("after", "three");
            rig.Overlay.Post("akeep", "three", PostOptions.Retain);
        });
        r26Until(mark, 4500);
        bool loadedEarly = rig.Overlay.IsPageLoaded;
        bool owedEarly = rig.Field<bool>("awaitingNavigationStart");
        int loadsEarly = rig.PageLoads - pageLoads, warnedEarly = Program.AllWarnings().Count;
        double at = r26Since(mark);
        check(r26Id() + " " + head + " - nothing changes before 4.9 s (fails if loaded, not owed, raised or warned)",
            at < 4900 && !loadedEarly && owedEarly && loadsEarly == 0 && warnedEarly == 0,
            "at " + at.ToString("0") + " ms IsPageLoaded=" + loadedEarly + " startOwed=" + owedEarly + " PageLoaded x"
            + loadsEarly + " warnings=" + warnedEarly);
        wait(() => rig.Overlay.IsPageLoaded, 4000);
        double after = rig.PageLoads > pageLoads
            ? (Interlocked.Read(ref rig.LoadedStamp) - mark) * 1000.0 / Stopwatch.Frequency : -1;
        Thread.Sleep(1500);
        int hasAddress = r26Warned(R26HasAddress), warnings = Program.AllWarnings().Count;
        int loaded = rig.PageLoads - pageLoads;
        bool isLoaded = rig.Overlay.IsPageLoaded;
        bool owed = rig.Field<bool>("awaitingNavigationStart");
        string log = r26Log(), href = r26Href(rig), report = rig.Report(), who = rig.Who();
        check(r26Id() + " " + head + " - after the grace exactly one warning '" + R26HasAddress + "' and no other (fails"
            + " at 0 or 2, or with another warning)", hasAddress == 1 && warnings == 1, log);
        check(r26Id() + " " + head + " - loaded on the same document at #x, 4.99 to 6.5 s after, no start owed (fails"
            + " otherwise)", isLoaded && !owed && after >= 4990 && after < 6500 && rig.Loads.Count == documents
            && who == "P:" + nonce && href == "\"" + fragment + "\"",
            "after " + after.ToString("0") + " ms IsPageLoaded=" + isLoaded + " startOwed=" + owed + " who=" + who
            + " nonce=" + nonce + " href=" + href);
        check(r26Id() + " " + head + " - PageLoaded raised exactly once more (fails at 0 or 2)", loaded == 1,
            "PageLoaded x" + loaded);
        check(r26Id() + " " + head + " - the send made after the constructed call arrives once (fails if missing or"
            + " doubled)", report.StartsWith("P|") && r26Times(report, "after=three") == 1
            && r26Times(report, "akeep=three") == 1, "report=" + report);
        rig.Dispose();
    }

    private static void r26Fourth(R26Servers servers)
    {
        string one = servers.Url("A") + "?held=1", two = servers.Two + "/A?held=1";
        foreach (var v in new[]
        {
            new { Name = "started by the mod, same origin", Address = one, ByPage = false },
            new { Name = "started by the mod, second origin", Address = two, ByPage = false },
            new { Name = "started by the page", Address = one, ByPage = true },
        })
        {
            r26HeldControl(servers, v.Name, v.Address, v.ByPage);
            r26DuringNavigation(servers, v.Name, v.Address, v.ByPage, false);
        }
        r26DuringNavigation(servers, "started by the mod", one, false, true);
        r26DuringNavigation(servers, "started by the page", one, true, true);
        r26Finishing(servers, true, false);
        r26Finishing(servers, false, false);
        r26Finishing(servers, true, true);
        r26Finishing(servers, false, true);
        r26TwoRefusals(servers);
        r26InnerFrame(servers);
        r26ErrorPage(servers);
        r26LastResort(servers);
        servers.Page.Set();
        servers.Hold.Set();
    }

    // ---- the fifth round: after a page of the mod that did not load ------

    private static string r26Beat(R26Servers servers) => servers.Url("P") + "?beat=1";

    /// <summary>P with a heartbeat, loaded.</summary>
    private static R26Rig r26OnBeat(R26Servers servers, string title)
    {
        var rig = new R26Rig(title, servers);
        rig.Overlay.Navigate(r26Beat(servers));
        check(title + " precondition: page P loaded", rig.WaitFor("P", 0), "loads=" + string.Join(">", rig.Loads));
        Thread.Sleep(500);
        return rig;
    }

    /// <summary>Whether the document with that nonce sends a heartbeat within 2 s.</summary>
    private static bool r26Alive(R26Rig rig, string nonce)
    {
        int before = rig.Beats;
        wait(() => rig.Beats > before + 1, 2000);
        return rig.Beats > before + 1 && rig.BeatNonce == nonce;
    }

    /// <summary>The address of a page of the mod that does not load: B on P's origin.</summary>
    private static string r26NoLoad(R26Servers servers, bool none) =>
        none ? servers.Url("B") + "?none=1" : servers.Url("H");

    /// <summary>
    /// Navigate(B), which does not load, and waits until its navigation has
    /// ended and the library has had time to say what it says.
    /// </summary>
    private static List<R26Event> r26FailB(R26Servers servers, R26Rig rig, R26Events events, bool none)
    {
        string b = r26NoLoad(servers, none);
        servers.Redirect.Set();
        long mark = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate(b);
        wait(() =>
        {
            R26Event start = events.Since(mark).FirstOrDefault(e => e.Kind == "start" && e.Detail == b);
            return start != null && events.Since(mark).Any(e => e.Kind == "completed" && e.Id == start.Id);
        }, 10000);
        Thread.Sleep(2000);
        List<R26Event> since = events.Since(mark);
        r26Info("measurement, Navigate(B) with " + (none ? "a 204 response" : "a redirect to a refused origin")
            + " - the browser's reports and the library's log", R26Events.Show(since, mark) + "; " + r26Log());
        return since;
    }

    /// <summary>
    /// A fragment of the document that is still showing after a page of the
    /// mod did not load. <paramref name="order"/>: "ended" (the call is made
    /// after B's navigation has ended), "busy" (B's answer is let go while the
    /// overlay thread is busy, and the call is made in the same pass) or
    /// "hook" (the call is made from the probe's handler of the refused start,
    /// behind the library's handler).
    /// </summary>
    private static void r26FragmentAfterNoLoad(R26Servers servers, bool none, string order, bool keep)
    {
        var rig = r26OnBeat(servers, "QuickNoLoad");
        var events = new R26Events(rig);
        string p = r26Beat(servers), fragment = p + "#x", b = r26NoLoad(servers, none);
        string nonce = rig.Nonce;
        string head = "P loaded, Navigate(B) with " + (none ? "a 204 response" : "a refused redirect") + ", "
            + (order == "ended" ? "B's navigation ended" : order == "busy"
                ? "B's redirect let go while the overlay thread is busy, the next calls in the same pass"
                : "the next calls made from a handler of the refused start, behind the library's")
            + (keep ? ", with retained values" : "") + "; send old, Navigate(P#x), send new";
        if (keep)
        {
            rig.Overlay.Post("bkeep", "v1", PostOptions.Retain);
            Thread.Sleep(300);
            string first = rig.Report();
            check(r26Id() + " " + head + " - control: the value retained before Navigate(B) had reached P once (fails"
                + " otherwise)", r26Times(first, "bkeep=v1") == 1, "report=" + first);
        }
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        bool owedAtCall = false, overAtCall = false;
        int warnedAtCall = -1;
        var called = new ManualResetEventSlim(false);
        long mark = 0;
        Action calls = () =>
        {
            mark = Stopwatch.GetTimestamp();
            r23Post(() =>
            {
                warnedAtCall = r26Warned("blocked navigation");
                overAtCall = rig.Field<bool>("activeNavigationOver");
            });
            if (keep) rig.Overlay.Post("between", "forB", PostOptions.Retain);
            rig.Overlay.Post("between", "old");
            rig.Overlay.Navigate(fragment);
            rig.Overlay.Post("after", "new");
            if (keep) rig.Overlay.Post("akeep", "v2", PostOptions.Retain);
            r23Post(() =>
            {
                owedAtCall = rig.Field<bool>("awaitingNavigationStart");
                called.Set();
            });
        };

        if (order == "ended")
        {
            Program.ClearLog();
            r26FailB(servers, rig, events, none);
            int blocked = r26Warned("blocked navigation"), failed = r26Warned(R26NotLoaded);
            bool loaded = rig.Overlay.IsPageLoaded, owed = rig.Field<bool>("awaitingNavigationStart");
            check(r26Id() + " " + head + " - control: the warning '" + R26NotLoaded + "' was written, IsPageLoaded is"
                + " false and no start is owed (fails otherwise)", failed >= 1 && (none || blocked == 1) && !loaded
                && !owed, "blocked=" + blocked + " did-not-load=" + failed + " IsPageLoaded=" + loaded + " startOwed="
                + owed + "; " + r26Log());
            bool alive = r26Alive(rig, nonce);
            check(r26Id() + " " + head + " - control: P is still the document, the same nonce, and still reports (fails"
                + " without a heartbeat of that document or with a new document)",
                alive && rig.Loads.Count == documents, "alive=" + alive + " new documents=" + (rig.Loads.Count - documents));
            Program.ClearLog();
            r23OnOverlay(calls);
        }
        else
        {
            Action<R26Event> hook = null;
            servers.Redirect.Reset();
            int asked = servers.Requests("H");
            long began = Stopwatch.GetTimestamp();
            Program.ClearLog();
            if (order == "hook")
            {
                bool once = false;
                hook = e =>
                {
                    if (once || e.Kind != "start" || !e.Detail.EndsWith("/Z")) return;
                    once = true;
                    calls();
                };
                events.Hook = hook;
            }
            rig.Overlay.Navigate(b);
            wait(() => servers.Requests("H") > asked && !rig.Field<bool>("awaitingNavigationStart"), 10000);
            Thread.Sleep(300);
            if (order == "busy")
                r23OnOverlay(() =>
                {
                    servers.Redirect.Set();
                    Thread.Sleep(1000);
                    calls();
                });
            else
                servers.Redirect.Set();
        }
        called.Wait(10000);
        r26Until(mark, 2000);
        bool loadedAt2 = rig.Overlay.IsPageLoaded;
        Thread.Sleep(2000);

        List<R26Event> since = events.Since(mark);
        bool moved = Program.LogContains(R26Moved);
        bool isLoaded = rig.Overlay.IsPageLoaded;
        bool stillOwed = rig.Field<bool>("awaitingNavigationStart"), queued = rig.Field<bool>("targetQueued");
        int raised = rig.PageLoads - pageLoads, fresh = rig.Loads.Count - documents;
        int warnings = Program.AllWarnings().Count, refusals = r26Warned("blocked navigation");
        string log = r26Log();
        string href = isLoaded ? r26Href(rig) : "<not asked, not loaded>";
        string report = isLoaded ? rig.Report() : "<not asked, not loaded>";
        string who = isLoaded ? rig.Who() : "<not asked, not loaded>";
        string route = "route taken: " + (moved ? "a report of the browser afterwards (line '" + R26Moved + "')"
            : "the call itself (no '" + R26Moved + "' line)");
        r26Info(head + " - order and route", "at the call: blocked warnings=" + warnedAtCall + " B over=" + overAtCall
            + "; startOwed behind the call=" + owedAtCall + "; " + route + "; events since the call: "
            + R26Events.Show(since, mark) + "; " + log);
        if (order != "ended")
            check(r26Id() + " " + head + " - control: the call was made before the end of B's navigation had reached"
                + " the library (fails if B's navigation was over at the call)", !overAtCall && warnedAtCall >= 0
                && warnedAtCall == (order == "hook" ? 1 : 0),
                "blocked warnings at the call=" + warnedAtCall + " B over=" + overAtCall);
        if (keep)
            r26Info(head + " - what arrived", "report=" + report);

        string tail = " (" + route + ")";
        check(r26Id() + " " + head + " - within 2 s IsPageLoaded is true" + tail + " (fails on false at 2 s)",
            loadedAt2 && isLoaded, "at 2 s=" + loadedAt2 + " in the end=" + isLoaded);
        check(r26Id() + " " + head + " - the document is the same P and its address ends in #x (fails on a new nonce, a"
            + " new document or another address)", fresh == 0 && who == "P:" + nonce && href == "\"" + fragment + "\"",
            "new documents=" + fresh + " who=" + who + " nonce=" + nonce + " href=" + href);
        check(r26Id() + " " + head + " - PageLoaded raised exactly once since Navigate(B) (fails at 0 or 2)",
            raised == 1, "PageLoaded x" + raised);
        check(r26Id() + " " + head + " - the send new arrived exactly once (fails if missing or doubled)",
            r26Times(report, "after=new") == 1, "report=" + report);
        check(r26Id() + " " + head + " - the send old did not arrive (fails if it is in P's report; control: the row"
            + " above)", report.StartsWith("P|") && r26Times(report, "between=old") == 0, "report=" + report);
        check(r26Id() + " " + head + " - no start is owed and nothing is queued (fails if either flag is set)",
            !stillOwed && !queued, "startOwed=" + stillOwed + " queued=" + queued);
        if (order == "ended")
            check(r26Id() + " " + head + " - no warning was written after the ones for B (fails on any warning)",
                warnings == 0, log);
        else
            check(r26Id() + " " + head + " - no warning but the one refusal of B's redirect (fails on any other warning"
                + " or a second refusal)", warnings == 1 && refusals == 1, log);
        if (keep)
        {
            check(r26Id() + " " + head + " - the value retained on P before Navigate(B) is not delivered again by the"
                + " call that names the new page (fails if it is there twice; control: it arrived once before)",
                r26Times(report, "bkeep=v1") == 1, "bkeep=v1 x" + r26Times(report, "bkeep=v1") + " report=" + report);
            check(r26Id() + " " + head + " - the value retained after Navigate(B) and before Navigate(P#x) does not"
                + " arrive (fails if it is in P's report; control: the row below)",
                report.StartsWith("P|") && r26Times(report, "between=forB") == 0, "report=" + report);
            check(r26Id() + " " + head + " - the value retained after Navigate(P#x) arrives exactly once (fails if"
                + " missing or doubled)", r26Times(report, "akeep=v2") == 1, "report=" + report);
        }
        rig.Dispose();
    }

    /// <summary>The same while the page before B is itself still loading.</summary>
    private static void r26FragmentAfterNoLoadLoading(R26Servers servers)
    {
        var rig = r26OnP(servers, "QuickNoLoadLoading");
        var events = new R26Events(rig);
        const string head = "Navigate(L), L still loading (a subresource held), Navigate(B) with a refused redirect,"
            + " Navigate(L#x), send new";
        string l = servers.Url("L"), fragment = l + "#x";
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads, held = servers.Requests("hold");
        string nonceP = rig.Nonce;
        servers.Hold.Reset();
        long began = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate(l);
        wait(() => rig.Nonce != nonceP && servers.Requests("hold") > held, 10000);
        Thread.Sleep(700);
        string nonce = rig.Nonce;
        check(r26Id() + " " + head + " - control: L has reported its nonce while IsPageLoaded is false (fails"
            + " otherwise)", nonce != nonceP && !rig.Overlay.IsPageLoaded && rig.PageLoads == pageLoads,
            "new nonce=" + (nonce != nonceP) + " IsPageLoaded=" + rig.Overlay.IsPageLoaded);
        Program.ClearLog();
        r26FailB(servers, rig, events, false);
        R26Event startL = events.Since(began).FirstOrDefault(e => e.Kind == "start" && e.Detail == l);
        R26Event doneL = startL == null ? null
            : events.Since(began).FirstOrDefault(e => e.Kind == "completed" && e.Id == startL.Id);
        r26Info(head + " - L's completion before the release", doneL == null ? "none reported" : doneL.Detail);
        int blocked = r26Warned("blocked navigation");
        check(r26Id() + " " + head + " - control: B's redirect was refused and no start is owed (fails otherwise)",
            blocked == 1 && !rig.Field<bool>("awaitingNavigationStart"), r26Log());
        Program.ClearLog();
        r23OnOverlay(() =>
        {
            rig.Overlay.Navigate(fragment);
            rig.Overlay.Post("after", "new");
        });
        Thread.Sleep(1500);
        bool loadedHeld = rig.Overlay.IsPageLoaded;
        int raisedHeld = rig.PageLoads - pageLoads;
        check(r26Id() + " " + head + " - before the release IsPageLoaded is false and PageLoaded was not raised (fails"
            + " otherwise; control: after the release both are seen)", !loadedHeld && raisedHeld == 0,
            "IsPageLoaded=" + loadedHeld + " PageLoaded x" + raisedHeld);
        long released = Stopwatch.GetTimestamp();
        servers.Hold.Set();
        wait(() => rig.Overlay.IsPageLoaded, 4000);
        bool in4 = rig.Overlay.IsPageLoaded;
        Thread.Sleep(1500);
        int raised = rig.PageLoads - pageLoads, warnings = Program.AllWarnings().Count;
        bool owed = rig.Field<bool>("awaitingNavigationStart"), queued = rig.Field<bool>("targetQueued");
        string log = r26Log();
        string href = in4 ? r26Href(rig) : "<not asked>", report = in4 ? rig.Report() : "<not asked>",
            who = in4 ? rig.Who() : "<not asked>";
        r26Info(head + " - the reports after the release", R26Events.Show(events.Since(released), released) + "; " + log);
        check(r26Id() + " " + head + " - within 4 s after the release IsPageLoaded is true on the same document at #x"
            + " (fails if not loaded, a new document or another address)", in4 && who == "L:" + nonce
            && href == "\"" + fragment + "\"" && rig.Loads.Count - documents == 1,
            "IsPageLoaded=" + in4 + " who=" + who + " nonce=" + nonce + " href=" + href + " documents="
            + string.Join(">", rig.Loads.Skip(documents)));
        check(r26Id() + " " + head + " - PageLoaded raised exactly once since Navigate(L) (fails at 0 or 2)",
            raised == 1, "PageLoaded x" + raised);
        check(r26Id() + " " + head + " - the send new arrived exactly once (fails if missing or doubled)",
            r26Times(report, "after=new") == 1, "report=" + report);
        check(r26Id() + " " + head + " - no start is owed, nothing queued and no warning after B's (fails otherwise)",
            !owed && !queued && warnings == 0, "startOwed=" + owed + " queued=" + queued + "; " + log);
        rig.Dispose();
    }

    /// <summary>A refused call after a page of the mod that did not load.</summary>
    private static void r26RefusedAfterNoLoad(R26Servers servers, bool none)
    {
        var rig = r26OnBeat(servers, "QuickRefusedNoLoad");
        var events = new R26Events(rig);
        string p = r26Beat(servers), fragment = p + "#y";
        string nonce = rig.Nonce;
        string head = "P loaded, Navigate(B) with " + (none ? "a 204 response" : "a refused redirect")
            + " ended, retain forB, send forB, Navigate(file:), refused";
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        Program.ClearLog();
        r26FailB(servers, rig, events, none);
        check(r26Id() + " " + head + " - control: B did not load, IsPageLoaded is false and no start is owed (fails"
            + " otherwise)", r26Warned(R26NotLoaded) >= 1 && !rig.Overlay.IsPageLoaded
            && !rig.Field<bool>("awaitingNavigationStart"), r26Log());
        Program.ClearLog();
        long mark = 0;
        r23OnOverlay(() =>
        {
            mark = Stopwatch.GetTimestamp();
            rig.Overlay.Post("bkeep", "forB", PostOptions.Retain);
            rig.Overlay.Post("between", "forB");
            rig.Overlay.Navigate("file:///C:/Windows/win.ini");
        });
        int samples = 0, loadedSamples = 0;
        while (r26Since(mark) < 3000)
        {
            samples++;
            if (rig.Overlay.IsPageLoaded) loadedSamples++;
            Thread.Sleep(50);
        }
        int blocked = r26Warned("blocked navigation");
        check(r26Id() + " " + head + " - the second refusal is logged, once (fails at 0 or 2)", blocked == 1, r26Log());
        check(r26Id() + " " + head + " - during 3 s IsPageLoaded is never true, sampled every 50 ms (fails on any true;"
            + " control: the rows after Navigate(P#y) see it true)", loadedSamples == 0 && samples > 20,
            "true samples=" + loadedSamples + " of " + samples);
        check(r26Id() + " " + head + " - PageLoaded is not raised (fails if it is; control: the row after"
            + " Navigate(P#y))", rig.PageLoads == pageLoads, "PageLoaded x" + (rig.PageLoads - pageLoads));
        bool alive = r26Alive(rig, nonce);
        check(r26Id() + " " + head + " - control: P is still the document and alive (fails without a heartbeat of that"
            + " document)", alive && rig.Loads.Count == documents, "alive=" + alive + " new documents="
            + (rig.Loads.Count - documents));
        check(r26Id() + " " + head + " - no start is owed and nothing is queued (fails if either flag is set)",
            !rig.Field<bool>("awaitingNavigationStart") && !rig.Field<bool>("targetQueued"),
            "startOwed=" + rig.Field<bool>("awaitingNavigationStart") + " queued=" + rig.Field<bool>("targetQueued"));

        Program.ClearLog();
        r23OnOverlay(() =>
        {
            mark = Stopwatch.GetTimestamp();
            rig.Overlay.Navigate(fragment);
            rig.Overlay.Post("after", "new");
        });
        r26Until(mark, 2000);
        bool loadedAt2 = rig.Overlay.IsPageLoaded;
        Thread.Sleep(1500);
        int raised = rig.PageLoads - pageLoads;
        string log = r26Log();
        string report = loadedAt2 ? rig.Report() : "<not asked>", who = loadedAt2 ? rig.Who() : "<not asked>";
        check(r26Id() + " " + head + ", then Navigate(P#y) - loaded within 2 s on the same document (fails if not"
            + " loaded or another document)", loadedAt2 && who == "P:" + nonce && rig.Loads.Count == documents,
            "at 2 s=" + loadedAt2 + " who=" + who + " nonce=" + nonce + "; " + log);
        check(r26Id() + " " + head + ", then Navigate(P#y) - PageLoaded raised exactly once (fails at 0 or 2)",
            raised == 1, "PageLoaded x" + raised);
        check(r26Id() + " " + head + ", then Navigate(P#y) - P has received neither the send forB nor the retained forB"
            + " (fails if either is in its report; control: the row below)", report.StartsWith("P|")
            && r26Times(report, "between=forB") == 0 && r26Times(report, "bkeep=forB") == 0, "report=" + report);
        check(r26Id() + " " + head + ", then Navigate(P#y) - control: the send made after it is there once (fails if"
            + " missing or doubled)", r26Times(report, "after=new") == 1, "report=" + report);
        r26ThenMarkup(rig, head + ", Navigate(P#y)");
        rig.Dispose();
    }

    private static void r26AfterMeasurement(R26Rig rig, string head)
    {
        bool owed = rig.Field<bool>("awaitingNavigationStart"), queued = rig.Field<bool>("targetQueued");
        check(r26Id() + " " + head + " - 3 s later no start is owed and nothing is queued (fails if either flag is set)",
            !owed && !queued, "startOwed=" + owed + " queued=" + queued);
    }

    private static string r26Seen(R26Rig rig, int documents, int pageLoads)
    {
        return "IsPageLoaded=" + rig.Overlay.IsPageLoaded + " startOwed=" + rig.Field<bool>("awaitingNavigationStart")
            + " queued=" + rig.Field<bool>("targetQueued") + " PageLoaded x" + (rig.PageLoads - pageLoads)
            + " new documents=" + string.Join(">", rig.Loads.Skip(documents)) + "; " + r26Log();
    }

    /// <summary>A navigation to a held A, then a call the filter refuses.</summary>
    private static void r26MeasureRefused(R26Servers servers, bool byPage)
    {
        var rig = r26OnP(servers, "QuickMeasureRefused");
        var events = new R26Events(rig);
        string a = servers.Url("A") + "?held=1";
        string head = "P loaded, " + (byPage ? "the page" : "the mod") + " starts a navigation to a held A, then"
            + " Navigate(file:), refused";
        servers.Page.Reset();
        servers.Answered = "not answered";
        int asked = servers.Requests("A"), documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        long began = Stopwatch.GetTimestamp();
        if (byPage) rig.Overlay.Post("go", a);
        else rig.Overlay.Navigate(a);
        wait(() => servers.Requests("A") > asked && !rig.Field<bool>("awaitingNavigationStart"), 10000);
        Thread.Sleep(500);
        R26Event startA = events.Since(began).FirstOrDefault(e => e.Kind == "start" && e.Detail == a);
        check(r26Id() + " " + head + " - control: the server has the request and the library has taken A's start"
            + " (fails otherwise)", startA != null && !rig.Field<bool>("awaitingNavigationStart"),
            R26Events.Show(events.Since(began), began));
        Program.ClearLog();
        long mark = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate("file:///C:/Windows/win.ini");
        r26Until(mark, 3000);
        List<R26Event> since = events.Since(mark);
        int refused = since.FindIndex(e => e.Kind == "start" && e.Detail.StartsWith("file:"));
        int done = since.FindIndex(e => e.Kind == "completed" && startA != null && e.Id == startA.Id);
        r26Info("MEASURE " + head + " - A at the refused call", "A ended: " + (done < 0 ? "no completion in 3 s"
            : since[done].Detail + (done < refused ? " BEFORE" : " AFTER") + " the refused start") + "; "
            + R26Events.Show(since, mark));
        r26Info("MEASURE " + head + " - the overlay 3 s later", r26Seen(rig, documents, pageLoads));
        r26AfterMeasurement(rig, head);
        Program.ClearLog();
        long released = Stopwatch.GetTimestamp();
        servers.Page.Set();
        r26Until(released, 3000);
        bool content = startA != null && events.All.Any(e => e.Kind == "contentLoading" && e.Id == startA.Id);
        r26Info("MEASURE " + head + " - A's response released", "A became a document=" + content + " reported itself="
            + rig.Loads.Skip(documents).Contains("A") + "; server: " + servers.Answered + "; "
            + R26Events.Show(events.Since(released), released) + "; " + r26Seen(rig, documents, pageLoads));
        r26ThenMarkup(rig, head);
        rig.Dispose();
    }

    /// <summary>L still loading, a held A, then a fragment of L.</summary>
    private static void r26MeasureLoading(R26Servers servers)
    {
        var rig = r26OnP(servers, "QuickMeasureLoading");
        var events = new R26Events(rig);
        const string head = "L loading (subresource held), Navigate(A) held, then Navigate(L#x)";
        string l = servers.Url("L"), a = servers.Url("A") + "?held=1";
        string nonceP = rig.Nonce;
        int held = servers.Requests("hold"), asked = servers.Requests("A"), pageLoads = rig.PageLoads;
        servers.Hold.Reset();
        servers.Page.Reset();
        long began = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate(l);
        wait(() => rig.Nonce != nonceP && servers.Requests("hold") > held, 10000);
        Thread.Sleep(700);
        int documents = rig.Loads.Count;
        R26Event startL = events.Since(began).FirstOrDefault(e => e.Kind == "start" && e.Detail == l);
        check(r26Id() + " " + head + " - control: L has its document, is not loaded and has not completed (fails"
            + " otherwise)", startL != null && !rig.Overlay.IsPageLoaded
            && !events.Since(began).Any(e => e.Kind == "completed" && e.Id == startL.Id),
            R26Events.Show(events.Since(began), began));
        Program.ClearLog();
        long mark = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate(a);
        wait(() => servers.Requests("A") > asked && !rig.Field<bool>("awaitingNavigationStart"), 10000);
        Thread.Sleep(1500);
        R26Event doneL = startL == null ? null
            : events.Since(mark).FirstOrDefault(e => e.Kind == "completed" && e.Id == startL.Id);
        r26Info("MEASURE " + head + " - L's completion when A is named", (doneL == null ? "no completion of L reported"
            : "L completed " + doneL.Detail) + "; " + R26Events.Show(events.Since(mark), mark) + "; " + r26Log());
        Program.ClearLog();
        long named = Stopwatch.GetTimestamp();
        r23OnOverlay(() =>
        {
            rig.Overlay.Navigate(l + "#x");
            rig.Overlay.Post("after", "new");
        });
        r26Until(named, 7000);
        r26Info("MEASURE " + head + " - 7 s after Navigate(L#x)", r26Seen(rig, documents, pageLoads) + "; events: "
            + R26Events.Show(events.Since(named), named));
        long released = Stopwatch.GetTimestamp();
        servers.Page.Set();
        servers.Hold.Set();
        r26Until(released, 3000);
        string seen = r26Seen(rig, documents, pageLoads);
        string extra = rig.Overlay.IsPageLoaded ? " who=" + rig.Who() + " href=" + r26Href(rig) + " report="
            + rig.Report() : "";
        r26Info("MEASURE " + head + " - everything released, 3 s later", seen + extra + "; events: "
            + R26Events.Show(events.Since(released), released));
        r26AfterMeasurement(rig, head);
        r26ThenMarkup(rig, head);
        rig.Dispose();
    }

    /// <summary>history.back() in the page, then a fragment of the earlier page.</summary>
    private static void r26MeasureHistory(R26Servers servers, bool cacheable)
    {
        string query = cacheable ? "?cache=1" : "";
        string p1 = servers.Url("P") + query, p2 = servers.Url("B") + query, fragment = p1 + "#x";
        var rig = new R26Rig("QuickHistory", servers);
        var events = new R26Events(rig);
        string head = "P1 loaded, Navigate(P2) loaded, the page calls history.back(), then Navigate(P1#x), "
            + (cacheable ? "pages without Cache-Control" : "pages sent with no-store");
        rig.Overlay.Navigate(p1);
        check(r26Id() + " " + head + " - control: P1 loaded (fails otherwise)", rig.WaitFor("P", 0),
            "loads=" + string.Join(">", rig.Loads));
        Thread.Sleep(500);
        string nonce1 = rig.Nonce;
        int documents = rig.Loads.Count;
        rig.Overlay.Navigate(p2);
        check(r26Id() + " " + head + " - control: P2 loaded (fails otherwise)", rig.WaitFor("B", documents),
            "loads=" + string.Join(">", rig.Loads));
        Thread.Sleep(500);
        string nonce2 = rig.Nonce;
        documents = rig.Loads.Count;
        int pageLoads = rig.PageLoads;
        Program.ClearLog();
        long mark = Stopwatch.GetTimestamp();
        rig.Overlay.Post("back", "");
        wait(() => events.Since(mark).Any(e => e.Kind == "completed") && rig.Overlay.IsPageLoaded, 10000);
        Thread.Sleep(2000);
        bool loaded = rig.Overlay.IsPageLoaded;
        string who = loaded ? rig.Who() : "<not asked>", href = loaded ? r26Href(rig) : "<not asked>";
        List<R26Event> since = events.Since(mark);
        r26Info("MEASURE " + head + " - the return", "content reported: " + since.Any(e => e.Kind == "contentLoading")
            + "; document: " + (who == "P:" + nonce1 ? "the earlier one restored (same nonce)"
            : who.StartsWith("P:") ? "a new one (new nonce)" : who) + "; href=" + href + "; "
            + R26Events.Show(since, mark) + "; " + r26Seen(rig, documents, pageLoads));
        check(r26Id() + " " + head + " - control: after the return P1 is showing and loaded (fails otherwise)",
            loaded && who.StartsWith("P:") && href == "\"" + p1 + "\"", "who=" + who + " href=" + href);
        documents = rig.Loads.Count;
        pageLoads = rig.PageLoads;
        Program.ClearLog();
        long named = 0;
        r23OnOverlay(() =>
        {
            named = Stopwatch.GetTimestamp();
            rig.Overlay.Navigate(fragment);
            rig.Overlay.Post("after", "three");
        });
        int samples = 0, unloaded = 0;
        while (r26Since(named) < 3000)
        {
            samples++;
            if (!rig.Overlay.IsPageLoaded) unloaded++;
            Thread.Sleep(10);
        }
        List<R26Event> moved = events.Since(named);
        r26Info("MEASURE " + head + " - Navigate(P1#x) after the return", R26Events.Show(moved, named) + "; "
            + r26Seen(rig, documents, pageLoads));
        check(r26Id() + " " + head + " - IsPageLoaded stays true through the call (fails on any false sample)",
            unloaded == 0 && samples > 50, "false samples=" + unloaded + " of " + samples);
        check(r26Id() + " " + head + " - PageLoaded is not raised again after the one for the return (fails if it is)",
            rig.PageLoads == pageLoads, "PageLoaded x" + (rig.PageLoads - pageLoads));
        string after = rig.Who(), address = r26Href(rig), report = rig.Report();
        check(r26Id() + " " + head + " - the document is the same, at #x (fails on a new nonce, a new document or"
            + " another address)", after == who && rig.Loads.Count == documents && address == "\"" + fragment + "\"",
            "who=" + after + " before=" + who + " href=" + address);
        check(r26Id() + " " + head + " - the send arrives exactly once (fails if missing or doubled)",
            r26Times(report, "after=three") == 1, "report=" + report);
        r26AfterMeasurement(rig, head);
        r26ThenMarkup(rig, head);
        rig.Dispose();
    }

    private static void r26Fifth(R26Servers servers)
    {
        r26FragmentAfterNoLoad(servers, false, "ended", false);
        r26FragmentAfterNoLoad(servers, false, "busy", false);
        r26FragmentAfterNoLoad(servers, false, "hook", false);
        r26FragmentAfterNoLoad(servers, false, "ended", true);
        r26FragmentAfterNoLoad(servers, true, "ended", false);
        r26FragmentAfterNoLoadLoading(servers);
        r26RefusedAfterNoLoad(servers, false);
        r26RefusedAfterNoLoad(servers, true);
        r26MeasureRefused(servers, true);
        r26MeasureRefused(servers, false);
        r26MeasureLoading(servers);
        r26MeasureHistory(servers, false);
        r26MeasureHistory(servers, true);
        servers.Page.Set();
        servers.Hold.Set();
    }

    // ---- the sixth round: a navigation of the page's own without a document

    private const string R26File = "file:///C:/Windows/win.ini";
    private const string R26Blocked = "blocked navigation";

    /// <summary>A flag of the window, false where the library has no such field.</summary>
    private static bool r26Flag(R26Rig rig, string name)
    {
        object window = r23Field(rig.Overlay, "window");
        FieldInfo field = window.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Public
            | BindingFlags.Instance);
        return field != null && (bool)field.GetValue(window);
    }

    private static string r26Lines()
    {
        List<string> lines = Program.AllLog(), warned = Program.AllWarnings();
        return "warnings: " + (warned.Count == 0 ? "none" : string.Join(" / ", warned))
            + "; other log lines: " + (lines.Count == 0 ? "none" : string.Join(" / ", lines));
    }

    private static R26Event r26StartOf(R26Events events, long mark, string address) =>
        events.Since(mark).FirstOrDefault(e => e.Kind == "start" && e.Detail == address);

    private static R26Event r26EndOf(R26Events events, long mark, R26Event start) => start == null ? null
        : events.Since(mark).FirstOrDefault(e => e.Kind == "completed" && e.Id == start.Id);

    private static bool r26Content(R26Events events, R26Event start) =>
        start != null && events.All.Any(e => e.Kind == "contentLoading" && e.Id == start.Id);

    /// <summary>IsPageLoaded every 50 ms until that long after the mark: the
    /// number of samples, and in loaded how many of them were true.</summary>
    private static int r26Samples(R26Rig rig, long mark, int untilMs, out int loaded)
    {
        int samples = 0;
        loaded = 0;
        while (r26Since(mark) < untilMs)
        {
            samples++;
            if (rig.Overlay.IsPageLoaded)
                loaded++;
            Thread.Sleep(50);
        }
        return samples;
    }

    /// <summary>
    /// What the browser does with a navigation the page starts that brings no
    /// document, and with one to a closed port as the control. INFO lines.
    /// </summary>
    private static void r26MeasurePageNav(R26Servers servers, string kind)
    {
        int port = r23ClosedPort();
        string dead = "http://127.0.0.1:" + port;
        var rig = new R26Rig("QuickMeasurePage", servers, null, dead);
        rig.Overlay.Navigate(r26Beat(servers));
        check("QuickMeasurePage precondition: page P loaded (" + kind + ")", rig.WaitFor("P", 0),
            "loads=" + string.Join(">", rig.Loads));
        Thread.Sleep(500);
        var events = new R26Events(rig);
        string address = kind == "204" ? servers.Url("A") + "?after=500&answer=204"
            : kind == "attach" ? servers.Url("A") + "?after=500&answer=attach"
            : kind == "stop" ? servers.Url("A") + "?held=1" : dead + "/E";
        string what = kind == "204" ? "answered 204 after 500 ms"
            : kind == "attach" ? "answered with an attachment after 500 ms"
            : kind == "stop" ? "held, window.stop() 300 ms after location.href"
            : "a closed port on an allowed loopback origin (control)";
        string head = "MEASURE P loaded, the PAGE sets location.href, " + what;
        servers.Page.Reset();
        string nonce = rig.Nonce;
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        Program.ClearLog();
        long mark = Stopwatch.GetTimestamp();
        if (kind == "stop") rig.Overlay.Post("gostop", "300|" + address);
        else rig.Overlay.Post("go", address);
        int samples = 0, unloaded = 0;
        while (r26Since(mark) < 15000 && r26EndOf(events, mark, r26StartOf(events, mark, address)) == null)
        {
            if (r26StartOf(events, mark, address) != null && r26EndOf(events, mark, r26StartOf(events, mark, address)) == null)
            {
                samples++;
                if (!rig.Overlay.IsPageLoaded)
                    unloaded++;
            }
            Thread.Sleep(20);
        }
        Thread.Sleep(1000);
        bool loadedAt1 = rig.Overlay.IsPageLoaded;
        int raisedAt1 = rig.PageLoads - pageLoads;
        // The browser's second attempt at its error page comes about a second later.
        if (kind == "closed")
            Thread.Sleep(2000);
        R26Event start = r26StartOf(events, mark, address), end = r26EndOf(events, mark, start);
        bool alive = r26Alive(rig, nonce);
        r26Info(head + " - the browser's reports", R26Events.Show(events.Since(mark), mark));
        r26Info(head + " - summary", "start=" + (start != null) + " contentLoading for it=" + r26Content(events, start)
            + " completion=" + (end == null ? "none within 15 s" : end.Detail) + "; IsPageLoaded false in " + unloaded
            + " of " + samples + " samples while pending; 1 s after the end IsPageLoaded=" + loadedAt1
            + " PageLoaded x" + raisedAt1 + "; in the end IsPageLoaded=" + rig.Overlay.IsPageLoaded + " PageLoaded x"
            + (rig.PageLoads - pageLoads) + "; P the same document and alive=" + alive + " new documents="
            + (rig.Loads.Count - documents));
        r26Info(head + " - warnings and log lines", r26Lines());
        servers.Page.Set();
        rig.Dispose();
    }

    /// <summary>
    /// A navigation of the page's own that ends without a document: the page
    /// is the page again, with everything that waited.
    /// </summary>
    private static void r26Ended(R26Servers servers, string kind)
    {
        var rig = r26OnBeat(servers, "QuickPageEnded");
        var events = new R26Events(rig);
        string address = kind == "204" ? servers.Url("A") + "?after=1500&answer=204"
            : kind == "attach" ? servers.Url("A") + "?after=1500&answer=attach"
            : servers.Url("A") + "?held=1";
        string head = "P loaded, the PAGE navigates to an address " + (kind == "204" ? "answered 204 after 1.5 s"
            : kind == "attach" ? "answered with an attachment after 1.5 s"
            : "that is held, and calls window.stop() 1.5 s later");
        servers.Page.Reset();
        string nonce = rig.Nonce, fragment = r26Beat(servers) + "#x";
        rig.Overlay.Post("bkeep", "v1", PostOptions.Retain);
        Thread.Sleep(300);
        string first = rig.Report();
        check(r26Id() + " " + head + " - control: the value retained before the navigation had reached P once (fails"
            + " otherwise)", r26Times(first, "bkeep=v1") == 1, "report=" + first);
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        Program.ClearLog();
        long mark = Stopwatch.GetTimestamp();
        if (kind == "stop") rig.Overlay.Post("gostop", "1500|" + address);
        else rig.Overlay.Post("go", address);
        wait(() => r26StartOf(events, mark, address) != null, 10000);
        bool pendingLoaded = true, overAtSend = true;
        r23OnOverlay(() =>
        {
            pendingLoaded = rig.Overlay.IsPageLoaded;
            overAtSend = r26EndOf(events, mark, r26StartOf(events, mark, address)) != null;
            rig.Overlay.Post("between", "two");
            rig.Overlay.Post("akeep", "three", PostOptions.Retain);
        });
        check(r26Id() + " " + head + " - control: while the navigation is pending IsPageLoaded is false, and the sends"
            + " below were made then (fails if true or the navigation had ended)", !pendingLoaded && !overAtSend,
            "IsPageLoaded=" + pendingLoaded + " ended at the sends=" + overAtSend);
        wait(() => r26EndOf(events, mark, r26StartOf(events, mark, address)) != null, 10000);
        R26Event start = r26StartOf(events, mark, address), end = r26EndOf(events, mark, start);
        check(r26Id() + " " + head + " - control: the browser ended it with a failed completion and reported no document"
            + " for it (fails otherwise: the rows below are then about another case)", end != null
            && end.Detail.StartsWith("success=0") && !r26Content(events, start),
            R26Events.Show(events.Since(mark), mark));
        long ended = end == null ? Stopwatch.GetTimestamp() : end.Stamp;
        wait(() => rig.Overlay.IsPageLoaded, 2000);
        bool back = rig.Overlay.IsPageLoaded;
        double took = r26Since(ended);
        Thread.Sleep(1500);
        int raised = rig.PageLoads - pageLoads;
        int notLoaded = r26Warned(R26NotLoaded);
        string log = r26Log();
        if (kind == "attach")
            check(r26Id() + " " + head + " - control: the navigation had become a download and it was blocked, one"
                + " warning (fails at 0 or 2)", r26Warned("blocked a download") == 1, log);
        check(r26Id() + " " + head + " - within 2 s of its end IsPageLoaded is true again (fails on false)", back,
            "IsPageLoaded=" + back + " seen " + took.ToString("0") + " ms after the completion; " + log);
        check(r26Id() + " " + head + " - PageLoaded was not raised since the page's navigation started (fails if it is;"
            + " control: the LoadHtml(C) row raises it)", raised == 0, "PageLoaded x" + raised);
        check(r26Id() + " " + head + " - no warning contains '" + R26NotLoaded + "' (fails if one is written; control:"
            + " the rows of the page's navigation to a closed port see it)", notLoaded == 0, log);
        bool alive = r26Alive(rig, nonce);
        check(r26Id() + " " + head + " - P is the same document and alive (fails without a heartbeat of that document"
            + " or with a new document)", alive && rig.Loads.Count == documents,
            "alive=" + alive + " new documents=" + (rig.Loads.Count - documents));
        string report = rig.Report();
        check(r26Id() + " " + head + " - the plain send made while it was pending arrived exactly once (fails at 0 or 2)",
            report.StartsWith("P|") && r26Times(report, "between=two") == 1, "report=" + report);
        check(r26Id() + " " + head + " - the value retained while it was pending arrived exactly once (fails at 0 or 2)",
            r26Times(report, "akeep=three") == 1, "report=" + report);
        check(r26Id() + " " + head + " - the value retained on P before it was not delivered a second time (fails at 2"
            + " or 0; control: it was there once before)", r26Times(report, "bkeep=v1") == 1, "report=" + report);

        documents = rig.Loads.Count;
        pageLoads = rig.PageLoads;
        Program.ClearLog();
        long named = 0;
        r23OnOverlay(() =>
        {
            named = Stopwatch.GetTimestamp();
            rig.Overlay.Navigate(fragment);
            rig.Overlay.Post("after", "four");
        });
        int samples = r26Samples(rig, named, 1000, out int loadedSamples);
        check(r26Id() + " " + head + ", then Navigate(P#x) - IsPageLoaded is never false in samples every 50 ms for 1 s"
            + " (fails on any false)", samples >= 10 && loadedSamples == samples,
            "true samples=" + loadedSamples + " of " + samples);
        Thread.Sleep(500);
        string href = r26Href(rig), after = rig.Report(), who = rig.Who();
        check(r26Id() + " " + head + ", then Navigate(P#x) - no PageLoaded and the same document at #x (fails if raised,"
            + " on a new nonce or document, or another address)", rig.PageLoads == pageLoads
            && rig.Loads.Count == documents && who == "P:" + nonce && href == "\"" + fragment + "\"",
            "PageLoaded x" + (rig.PageLoads - pageLoads) + " who=" + who + " nonce=" + nonce + " href=" + href + "; "
            + r26Log());
        check(r26Id() + " " + head + ", then Navigate(P#x) - the send made after it arrives once (fails at 0 or 2)",
            r26Times(after, "after=four") == 1, "report=" + after);
        r26ThenMarkup(rig, head + ", Navigate(P#x)");
        servers.Page.Set();
        rig.Dispose();
    }

    /// <summary>The control: the page's navigation ends on the browser's error page.</summary>
    private static void r26EndedOnErrorPage(R26Servers servers)
    {
        string dead = "http://127.0.0.1:" + r23ClosedPort();
        var rig = new R26Rig("QuickPageDead", servers, null, dead);
        rig.Overlay.Navigate(r26Beat(servers));
        check("QuickPageDead precondition: page P loaded", rig.WaitFor("P", 0), "loads=" + string.Join(">", rig.Loads));
        Thread.Sleep(500);
        var events = new R26Events(rig);
        string address = dead + "/E", nonce = rig.Nonce;
        const string head = "control: P loaded, the PAGE navigates to a closed port on an allowed origin";
        int pageLoads = rig.PageLoads;
        Program.ClearLog();
        long mark = Stopwatch.GetTimestamp();
        rig.Overlay.Post("go", address);
        wait(() => r26EndOf(events, mark, r26StartOf(events, mark, address)) != null, 20000);
        R26Event start = r26StartOf(events, mark, address), end = r26EndOf(events, mark, start);
        check(r26Id() + " " + head + " - the browser reported its error page as that navigation's document and then a"
            + " failed completion (fails otherwise)", end != null && end.Detail.StartsWith("success=0")
            && events.Since(mark).Any(e => e.Kind == "contentLoading" && e.Id == start.Id && e.Detail == "errorPage=1"),
            R26Events.Show(events.Since(mark), mark));
        Thread.Sleep(1000);
        bool at1 = rig.Overlay.IsPageLoaded;
        r23OnOverlay(() =>
        {
            rig.Overlay.Post("between", "lost");
            rig.Overlay.Post("after", "lost");
        });
        long from = Stopwatch.GetTimestamp();
        int samples = r26Samples(rig, from, 3000, out int loadedSamples);
        check(r26Id() + " " + head + " - IsPageLoaded is false 1 s after its end and stays false for 3 s (fails on any"
            + " true; control: the rows of the navigations without a document see it true)",
            !at1 && loadedSamples == 0 && samples > 20 && rig.PageLoads == pageLoads,
            "at 1 s=" + at1 + " true samples=" + loadedSamples + " of " + samples + " PageLoaded x"
            + (rig.PageLoads - pageLoads));
        check(r26Id() + " " + head + " - a warning with '" + R26NotLoaded + "' was written (fails without it)",
            r26Warned(R26NotLoaded) >= 1, r26Log());
        bool alive = r26Alive(rig, nonce);
        int documents = rig.Loads.Count;
        rig.Overlay.LoadHtml(r26Html("C"));
        bool there = rig.WaitFor("C", documents, 8000);
        rig.Overlay.Post("after", "seen");
        Thread.Sleep(500);
        string report = there ? rig.Report() : "<not asked>";
        check(r26Id() + " " + head + " - nothing sent meanwhile is reported by a page: P is gone, and LoadHtml(C) shows"
            + " neither send (fails if P still beats or C has one; control: C has the send made after it loaded)",
            !alive && there && r26Times(report, "between=lost") == 0 && r26Times(report, "after=lost") == 0
            && r26Times(report, "after=seen") == 1, "P alive=" + alive + " report=" + report);
        rig.Dispose();
    }

    /// <summary>The page's navigation to a held A, ended by a call the filter refuses.</summary>
    private static void r26ByPageRefused(R26Servers servers)
    {
        var rig = r26OnBeat(servers, "QuickByPageRefused");
        var events = new R26Events(rig);
        string a = servers.Url("A") + "?held=1", nonce = rig.Nonce;
        const string head = "P loaded, the PAGE navigates to a held A, send, Navigate(file:), refused, send";
        servers.Page.Reset();
        servers.Answered = "not answered";
        int asked = servers.Requests("A");
        long began = Stopwatch.GetTimestamp();
        rig.Overlay.Post("go", a);
        wait(() => servers.Requests("A") > asked && r26StartOf(events, began, a) != null, 10000);
        Thread.Sleep(500);
        R26Event startA = r26StartOf(events, began, a);
        check(r26Id() + " " + head + " - control: before the call the server has the request, A has started and not"
            + " ended and IsPageLoaded is false (fails otherwise)", startA != null
            && r26EndOf(events, began, startA) == null && !rig.Overlay.IsPageLoaded,
            "IsPageLoaded=" + rig.Overlay.IsPageLoaded + " " + R26Events.Show(events.Since(began), began));
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        Program.ClearLog();
        long mark = 0;
        r23OnOverlay(() =>
        {
            mark = Stopwatch.GetTimestamp();
            rig.Overlay.Post("between", "two");
            rig.Overlay.Post("bkeep", "mid", PostOptions.Retain);
            rig.Overlay.Navigate(R26File);
            rig.Overlay.Post("after", "three");
            rig.Overlay.Post("akeep", "three", PostOptions.Retain);
        });
        wait(() => rig.Overlay.IsPageLoaded, 2000);
        bool back = rig.Overlay.IsPageLoaded;
        double took = r26Since(mark);
        Thread.Sleep(2000);
        int raised = rig.PageLoads - pageLoads, blocked = r26Warned(R26Blocked);
        int warnings = Program.AllWarnings().Count;
        string log = r26Log();
        check(r26Id() + " " + head + " - within 2 s IsPageLoaded is true again (fails on false)", back && took < 2500,
            "IsPageLoaded=" + back + " after " + took.ToString("0") + " ms; " + log);
        check(r26Id() + " " + head + " - PageLoaded was not raised since (fails if it is; control: the LoadHtml(C) row)",
            raised == 0, "PageLoaded x" + raised);
        check(r26Id() + " " + head + " - the only warning is the blocked one (fails with none, two or another one)",
            blocked == 1 && warnings == 1, log);
        bool alive = r26Alive(rig, nonce);
        check(r26Id() + " " + head + " - P is the same document and alive (fails without a heartbeat of that document"
            + " or with a new document)", alive && rig.Loads.Count == documents,
            "alive=" + alive + " new documents=" + (rig.Loads.Count - documents));
        string report = rig.Report();
        check(r26Id() + " " + head + " - the send made between the page's navigation and the refused call arrived exactly"
            + " once (fails at 0 or 2)", report.StartsWith("P|") && r26Times(report, "between=two") == 1,
            "report=" + report);
        check(r26Id() + " " + head + " - the sends made after the refused call, plain and retained, arrived exactly once"
            + " (fails at 0 or 2)", r26Times(report, "after=three") == 1 && r26Times(report, "akeep=three") == 1,
            "report=" + report);
        // Its own id, so that the rows after it keep theirs. Two runs each with the libraries of the
        // first and the second part of the sixth round showed 0 here (an INFO line then).
        check("Q357a " + head + " - the value retained while A was pending, before the refused call, arrived exactly"
            + " once (fails at 0 or 2)", r26Times(report, "bkeep=mid") == 1,
            "bkeep=mid arrived " + r26Times(report, "bkeep=mid") + "x; report=" + report);
        check(r26Id() + " " + head + " - no start is owed and nothing is queued (fails if either flag is set)",
            !r26Flag(rig, "awaitingNavigationStart") && !r26Flag(rig, "targetQueued"),
            "startOwed=" + r26Flag(rig, "awaitingNavigationStart") + " queued=" + r26Flag(rig, "targetQueued"));
        long released = Stopwatch.GetTimestamp();
        servers.Page.Set();
        Thread.Sleep(3000);
        check(r26Id() + " " + head + " - A's response released: A never becomes a document (fails on a content report"
            + " of A or A's page; control: the held control 'started by the page')", startA != null
            && !r26Content(events, startA) && !rig.Loads.Contains("A") && rig.Who() == "P:" + nonce,
            "documents=" + string.Join(">", rig.Loads) + " events after release: "
            + R26Events.Show(events.Since(released), released) + "; server: " + servers.Answered);
        r26ThenMarkup(rig, head);
        rig.Dispose();
    }

    /// <summary>The MOD's own held navigation, ended by a refused call: a known limit.</summary>
    private static void r26ByModRefused(R26Servers servers)
    {
        var rig = r26OnBeat(servers, "QuickByModRefused");
        var events = new R26Events(rig);
        string a = servers.Url("A") + "?held=1";
        const string head = "P loaded, the MOD's Navigate(A) held and started, then Navigate(file:), refused";
        servers.Page.Reset();
        int asked = servers.Requests("A"), pageLoads = rig.PageLoads;
        long began = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate(a);
        wait(() => servers.Requests("A") > asked && r26StartOf(events, began, a) != null, 10000);
        Thread.Sleep(500);
        R26Event startA = r26StartOf(events, began, a);
        check(r26Id() + " " + head + " - control: A has started and not ended at the call (fails otherwise)",
            startA != null && r26EndOf(events, began, startA) == null, R26Events.Show(events.Since(began), began));
        Program.ClearLog();
        long mark = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate(R26File);
        r26Until(mark, 3000);
        R26Event endA = r26EndOf(events, mark, startA);
        check(r26Id() + " " + head + " - KNOWN LIMIT, not a wish: 3 s later IsPageLoaded is still false, the browser"
            + " having ended A (fails if loaded or A did not end; a change of the decision in design.md would fail it)",
            !rig.Overlay.IsPageLoaded && rig.PageLoads == pageLoads && endA != null
            && endA.Detail.StartsWith("success=0"), "IsPageLoaded=" + rig.Overlay.IsPageLoaded + " A: "
            + (endA == null ? "no completion" : endA.Detail) + "; " + r26Log());
        servers.Page.Set();
        Thread.Sleep(1000);
        int documents = rig.Loads.Count;
        Program.ClearLog();
        rig.Overlay.Navigate(a);
        bool there = rig.WaitFor("A", documents, 8000);
        Thread.Sleep(1000);
        check(r26Id() + " " + head + ", then Navigate(A) again with the hold released - A loads and PageLoaded is raised"
            + " once (fails if not loaded, or raised 0 or 2 times)", there && rig.PageLoads - pageLoads == 1,
            "loaded=" + there + " PageLoaded x" + (rig.PageLoads - pageLoads) + " documents="
            + string.Join(">", rig.Loads.Skip(documents)) + "; " + r26Log());
        rig.Dispose();
    }

    /// <summary>
    /// P asks the mod a question and starts a navigation in the same script
    /// turn; the mod answers after the navigation has started. <paramref
    /// name="variant"/>: "204", "reply-then-move" or "move-then-reply".
    /// </summary>
    private static void r26AnswerOverEnded(R26Servers servers, string variant)
    {
        var rig = r26OnBeat(servers, "QuickAnswer");
        var events = new R26Events(rig);
        Action<string> held = null;
        int handled = 0;
        rig.Overlay.OnRequest("q", (p, reply) => { handled++; Volatile.Write(ref held, reply); });
        string a = variant == "204" ? servers.Url("A") + "?after=1500&answer=204" : servers.Url("A") + "?held=1";
        string nonce = rig.Nonce, fragment = r26Beat(servers) + "#x";
        string head = "P loaded, P asks the mod and navigates to " + (variant == "204" ? "an address answered 204"
            : "a held A") + " in one script turn, " + (variant == "204" ? "the answer given while it is pending"
            : variant == "reply-then-move" ? "the answer given while it is pending, then Navigate(P#x)"
            : "Navigate(P#x), then the answer");
        servers.Page.Reset();
        int pageLoads = rig.PageLoads, documents = rig.Loads.Count;
        Program.ClearLog();
        long mark = Stopwatch.GetTimestamp();
        rig.Overlay.Post("askgo", a);
        wait(() => Volatile.Read(ref held) != null && r26StartOf(events, mark, a) != null, 10000);
        Thread.Sleep(300);
        R26Event start = r26StartOf(events, mark, a);
        bool pending = start != null && r26EndOf(events, mark, start) == null && !rig.Overlay.IsPageLoaded;
        check(r26Id() + " " + head + " - control: the handler has the question, the navigation has started and not ended,"
            + " IsPageLoaded is false and P has no answer yet (fails otherwise)",
            pending && held != null && rig.Answered.Count == 0,
            "handled=" + handled + " pending=" + pending + " answers=" + rig.Answered.Count);
        if (variant == "move-then-reply")
        {
            rig.Overlay.Navigate(fragment);
            Thread.Sleep(1000);
            held?.Invoke("ans");
        }
        else
        {
            held?.Invoke("ans");
            Thread.Sleep(300);
            if (variant == "reply-then-move")
                rig.Overlay.Navigate(fragment);
        }
        wait(() => rig.Answered.Count > 0, 8000);
        Thread.Sleep(2000);
        check(r26Id() + " " + head + " - the answer reaches P exactly once (fails at 0 or 2, or with another value)",
            handled == 1 && rig.Answered.Count == 1 && rig.Answered.First() == "ans",
            "answers=" + string.Join(",", rig.Answered) + " handled=" + handled + "; " + r26Log() + "; "
            + R26Events.Show(events.Since(mark), mark));
        bool alive = r26Alive(rig, nonce);
        string href = rig.Overlay.IsPageLoaded ? r26Href(rig) : "<not asked>";
        int expected = variant == "204" ? 0 : 1;
        check(r26Id() + " " + head + " - on the same document, loaded" + (variant == "204" ? ", no PageLoaded"
            : " at #x, PageLoaded once for the call") + " (fails on a new document or address, not loaded or another"
            + " count)", alive && rig.Loads.Count == documents && rig.Overlay.IsPageLoaded
            && href == "\"" + (variant == "204" ? r26Beat(servers) : fragment) + "\""
            && rig.PageLoads - pageLoads == expected, "alive=" + alive + " IsPageLoaded=" + rig.Overlay.IsPageLoaded
            + " PageLoaded x" + (rig.PageLoads - pageLoads) + " href=" + href);
        servers.Page.Set();
        rig.Dispose();
    }

    /// <summary>
    /// L is loading (a subresource held). It is released with the overlay
    /// thread busy, and in the same pass the mod makes two calls the filter
    /// refuses.
    /// </summary>
    private static void r26TwoRefusalsWhileFinishing(R26Servers servers)
    {
        var rig = r26OnP(servers, "QuickTwoFinishing");
        var events = new R26Events(rig);
        string l = servers.Url("L"), nonceP = rig.Nonce;
        int pageLoads = rig.PageLoads, documents = rig.Loads.Count, held = servers.Requests("hold");
        const string head = "L loading (subresource held), released 1 s before the calls with the overlay thread busy,"
            + " Navigate(file: one), Navigate(file: two) in one pass, both refused";
        servers.Hold.Reset();
        long began = Stopwatch.GetTimestamp();
        rig.Overlay.Navigate(l);
        wait(() => rig.Nonce != nonceP && servers.Requests("hold") > held, 10000);
        Thread.Sleep(700);
        string nonce = rig.Nonce;
        R26Event startL = r26StartOf(events, began, l);
        check(r26Id() + " " + head + " - control: L has reported its nonce, is not loaded and has not completed (fails"
            + " otherwise)", startL != null && nonce != nonceP && !rig.Overlay.IsPageLoaded
            && r26EndOf(events, began, startL) == null, R26Events.Show(events.Since(began), began));
        Program.ClearLog();
        long mark = 0;
        r23OnOverlay(() =>
        {
            mark = Stopwatch.GetTimestamp();
            servers.Hold.Set();
            Thread.Sleep(1000);
            rig.Overlay.Navigate(R26File);
            rig.Overlay.Navigate("file:///C:/Windows/system.ini");
            rig.Overlay.Post("after", "new");
        });
        wait(() => rig.Overlay.IsPageLoaded, 4000);
        bool in4 = rig.Overlay.IsPageLoaded;
        Thread.Sleep(2500);
        R26Event endL = r26EndOf(events, mark, startL);
        List<R26Event> since = events.Since(mark);
        int loaded = rig.PageLoads - pageLoads, blocked = r26Warned(R26Blocked);
        int warnings = Program.AllWarnings().Count;
        bool again = Program.LogContains(R26Again);
        bool owed = r26Flag(rig, "awaitingNavigationStart"), queued = r26Flag(rig, "targetQueued");
        string log = r26Log();
        string report = in4 ? rig.Report() : "<not asked>", who = in4 ? rig.Who() : "<not asked>";
        r26Info(head + " - the order of the reports", R26Events.Show(since, mark) + "; " + log);
        check(r26Id() + " " + head + " - control: L's completion reached the library while a start was owed, and the"
            + " first call's navigation was started again after the second was refused (fails otherwise: the order"
            + " is then not the one this row is for)", endL != null && endL.Owed && again,
            "completion=" + (endL == null ? "none" : endL.Detail + " owed=" + endL.Owed) + " started again=" + again);
        check(r26Id() + " " + head + " - both refusals are logged and no other warning (fails otherwise)",
            blocked == 2 && warnings == 2, log);
        check(r26Id() + " " + head + " - L is reported loaded after both, the same document (fails if it stays not"
            + " loaded or another document shows)", in4 && who == "L:" + nonce && rig.Loads.Count - documents == 1,
            "IsPageLoaded within 4 s=" + in4 + " who=" + who + " nonce=" + nonce);
        check(r26Id() + " " + head + " - PageLoaded raised exactly once since Navigate(L) (fails at 0 or 2)",
            loaded == 1, "PageLoaded x" + loaded);
        check(r26Id() + " " + head + " - the send made after the calls arrives once, no start owed, nothing queued"
            + " (fails otherwise)", r26Times(report, "after=new") == 1 && !owed && !queued,
            "report=" + report + " startOwed=" + owed + " queued=" + queued);
        rig.Dispose();
    }

    private static void r26Sixth(R26Servers servers)
    {
        r26MeasurePageNav(servers, "204");
        r26MeasurePageNav(servers, "attach");
        r26MeasurePageNav(servers, "stop");
        r26MeasurePageNav(servers, "closed");
        r26Ended(servers, "204");
        r26Ended(servers, "attach");
        r26Ended(servers, "stop");
        r26EndedOnErrorPage(servers);
        r26ByPageRefused(servers);
        r26ByModRefused(servers);
        r26AnswerOverEnded(servers, "204");
        r26AnswerOverEnded(servers, "reply-then-move");
        r26AnswerOverEnded(servers, "move-then-reply");
        r26TwoRefusalsWhileFinishing(servers);
        r26TwoPageNavigations(servers);
        r26EndedAfterSettle(servers);
        servers.Page.Set();
        servers.Hold.Set();
    }

    // ---- the sixth round, second part ------------------------------------

    /// <summary>
    /// The page navigates to a held A and, 300 ms later, to B. The order of the
    /// browser's reports is an INFO line; the rows are about where things end up.
    /// </summary>
    private static void r26TwoPageNavigations(R26Servers servers)
    {
        var rig = new R26Rig("QuickTwoPageNav", servers);
        string p = r26Beat(servers) + "&tell=1", a = servers.Url("A") + "?held=1",
            b = servers.Url("B") + "?tell=1&ms=500";
        rig.Overlay.Navigate(p);
        check("QuickTwoPageNav precondition: page P loaded", rig.WaitFor("P", 0), "loads=" + string.Join(">", rig.Loads));
        Thread.Sleep(500);
        var events = new R26Events(rig);
        var states = new ConcurrentQueue<string>();
        const string head = "P loaded, the PAGE sets location.href to a held A and 300 ms later to B (B answered after"
            + " 500 ms), a plain send and a retained value in between";
        servers.Page.Reset();
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        Program.ClearLog();
        long mark = Stopwatch.GetTimestamp();
        events.Hook = e => states.Enqueue(e.Kind + (e.Id != 0 ? " #" + e.Id : "") + ": IsPageLoaded="
            + rig.Overlay.IsPageLoaded + " PageLoaded x" + (rig.PageLoads - pageLoads));
        rig.Overlay.Post("gotwo", "300|" + a + "|" + b);
        wait(() => r26StartOf(events, mark, a) != null, 10000);
        long sent = 0;
        r23OnOverlay(() =>
        {
            rig.Overlay.Post("between", "two");
            rig.Overlay.Post("akeep", "three", PostOptions.Retain);
            sent = Stopwatch.GetTimestamp();
        });
        var samples = new List<string>();
        string last = null;
        while (r26Since(mark) < 4000)
        {
            string now = "B started=" + (r26StartOf(events, mark, b) != null) + " IsPageLoaded="
                + rig.Overlay.IsPageLoaded;
            if (now != last)
                samples.Add((last = now) + " from " + r26Since(mark).ToString("0") + " ms");
            Thread.Sleep(5);
        }
        wait(() => rig.Overlay.IsPageLoaded && rig.Loads.LastOrDefault() == "B", 8000);
        Thread.Sleep(1500);
        events.Hook = null;
        R26Event startA = r26StartOf(events, mark, a), startB = r26StartOf(events, mark, b);
        R26Event endA = r26EndOf(events, mark, startA);
        List<string> got = rig.Got.ToList();
        int plainP = got.Count(g => g == "P:between=two"), plainB = got.Count(g => g == "B:between=two");
        r26Info("MEASURE " + head + " - the browser's reports", R26Events.Show(events.Since(mark), mark)
            + "; sends made at " + r26Ms(mark, sent) + " ms");
        r26Info("MEASURE " + head + " - A and B", "completion of A=" + (endA == null ? "none" : endA.Detail + " at "
            + r26Ms(mark, endA.Stamp) + " ms") + ", start of B=" + (startB == null ? "none" : "at "
            + r26Ms(mark, startB.Stamp) + " ms") + "; A's completion came " + (endA == null || startB == null
            ? "<not comparable>" : endA.Stamp < startB.Stamp ? "BEFORE the start of B" : "AFTER the start of B")
            + "; content reported for A=" + r26Content(events, startA) + " for B=" + r26Content(events, startB));
        r26Info("MEASURE " + head + " - what the overlay reported", "after the library's handler of each report: "
            + string.Join(" | ", states) + "; changes in samples every 5 ms: " + string.Join(" | ", samples));
        r26Info("MEASURE " + head + " - who received", "the plain send: P x" + plainP + ", B x" + plainB
            + "; the retained value: P x" + got.Count(g => g == "P:akeep=three") + ", B x"
            + got.Count(g => g == "B:akeep=three") + "; " + r26Lines());
        check(r26Id() + " " + head + " - control: the sends were made after A had started and before B started (fails"
            + " otherwise: the rows below are then about another order)", startA != null && startB != null
            && sent > startA.Stamp && sent < startB.Stamp,
            "A at " + (startA == null ? "none" : r26Ms(mark, startA.Stamp)) + " sends at " + r26Ms(mark, sent)
            + " B at " + (startB == null ? "none" : r26Ms(mark, startB.Stamp)));
        check(r26Id() + " " + head + " - B is reported loaded and PageLoaded was raised exactly once (fails if B is not"
            + " loaded, or at 0 or 2)", rig.Overlay.IsPageLoaded && rig.Loads.LastOrDefault() == "B"
            && rig.Loads.Count - documents == 1 && rig.PageLoads - pageLoads == 1,
            "IsPageLoaded=" + rig.Overlay.IsPageLoaded + " documents=" + string.Join(">", rig.Loads.Skip(documents))
            + " PageLoaded x" + (rig.PageLoads - pageLoads));
        check(r26Id() + " " + head + " - no warning contains '" + R26NotLoaded + "' (fails if one is written; control:"
            + " the rows of the page's navigation to a closed port see it)", r26Warned(R26NotLoaded) == 0, r26Log());
        check(r26Id() + " " + head + " - the retained value reaches B exactly once (fails at 0 or 2)",
            got.Count(g => g == "B:akeep=three") == 1, "got=" + string.Join(",", got));
        check(r26Id() + " " + head + " - the plain send is reported exactly once in total, by P or by B (fails at 0 or"
            + " 2)", plainP + plainB == 1, "P x" + plainP + " B x" + plainB + " got=" + string.Join(",", got));
        servers.Page.Set();
        rig.Dispose();
    }

    /// <summary>
    /// A page of the mod does not load, Navigate(P#x) settles on P, and then a
    /// navigation of P's own ends without a document.
    /// </summary>
    private static void r26EndedAfterSettle(R26Servers servers)
    {
        var rig = r26OnBeat(servers, "QuickEndedSettled");
        var events = new R26Events(rig);
        string nonce = rig.Nonce, fragment = r26Beat(servers) + "#x", c = servers.Url("A") + "?after=500&answer=204";
        const string head = "P loaded, the mod's Navigate(B) answered 204, Navigate(P#x), then the PAGE navigates to an"
            + " address answered 204 after 500 ms";
        const string older = "; expected to fail on the library of the first part of the sixth round (the navigation"
            + " adopted last was still the failed one); no run against that library exists";
        int documents = rig.Loads.Count, pageLoads = rig.PageLoads;
        Program.ClearLog();
        r26FailB(servers, rig, events, true);
        check(r26Id() + " " + head + " - control: B did not load, one '" + R26NotLoaded + "' warning, IsPageLoaded is"
            + " false (fails otherwise)", r26Warned(R26NotLoaded) == 1 && !rig.Overlay.IsPageLoaded,
            "IsPageLoaded=" + rig.Overlay.IsPageLoaded + "; " + r26Log());
        ulong activeBefore = rig.Field<ulong>("activeNavigationId"), shownBefore = rig.Field<ulong>("shownNavigationId");
        rig.Overlay.Navigate(fragment);
        wait(() => rig.Overlay.IsPageLoaded && rig.PageLoads > pageLoads, 4000);
        Thread.Sleep(1000);
        check(r26Id() + " " + head + " - control: after Navigate(P#x) P is loaded at #x with PageLoaded once (fails"
            + " otherwise)", rig.Overlay.IsPageLoaded && rig.PageLoads - pageLoads == 1
            && r26Href(rig) == "\"" + fragment + "\"", "IsPageLoaded=" + rig.Overlay.IsPageLoaded + " PageLoaded x"
            + (rig.PageLoads - pageLoads));
        ulong active = 0, shown = 1;
        bool over = false;
        r23OnOverlay(() =>
        {
            active = rig.Field<ulong>("activeNavigationId");
            shown = rig.Field<ulong>("shownNavigationId");
            over = rig.Field<bool>("activeNavigationOver");
        });
        check(r26Id() + " " + head + " - after Navigate(P#x) settled, the navigation the bookkeeping goes by is the one"
            + " of the document showing and is over (fails if activeNavigationId differs from shownNavigationId or"
            + " activeNavigationOver is false; control: they differed after B)" + older,
            activeBefore != shownBefore && active == shown && over,
            "after B: active=" + activeBefore + " shown=" + shownBefore + "; after the call: active=" + active
            + " shown=" + shown + " over=" + over);

        pageLoads = rig.PageLoads;
        int warnedBefore = r26Warned(R26NotLoaded);
        long mark = Stopwatch.GetTimestamp();
        rig.Overlay.Post("go", c);
        wait(() => r26StartOf(events, mark, c) != null, 10000);
        bool pendingLoaded = true, overAtSend = true;
        r23OnOverlay(() =>
        {
            pendingLoaded = rig.Overlay.IsPageLoaded;
            overAtSend = r26EndOf(events, mark, r26StartOf(events, mark, c)) != null;
            rig.Overlay.Post("between", "two");
        });
        wait(() => r26EndOf(events, mark, r26StartOf(events, mark, c)) != null, 10000);
        R26Event start = r26StartOf(events, mark, c), end = r26EndOf(events, mark, start);
        check(r26Id() + " " + head + " - control: the send was made while it was pending and not loaded, and it ended"
            + " with a failed completion without a document (fails otherwise)", !pendingLoaded && !overAtSend
            && end != null && end.Detail.StartsWith("success=0") && !r26Content(events, start),
            "IsPageLoaded at the send=" + pendingLoaded + " ended then=" + overAtSend + " "
            + R26Events.Show(events.Since(mark), mark));
        long ended = end == null ? Stopwatch.GetTimestamp() : end.Stamp;
        wait(() => rig.Overlay.IsPageLoaded, 2000);
        bool back = rig.Overlay.IsPageLoaded;
        double took = r26Since(ended);
        Thread.Sleep(1500);
        string log = r26Log();
        check(r26Id() + " " + head + " - within 2 s of that end IsPageLoaded is true again (fails on false)" + older,
            back, "IsPageLoaded=" + back + " seen " + took.ToString("0") + " ms after the completion; " + log);
        check(r26Id() + " " + head + " - no PageLoaded since the page's navigation started (fails if raised; control:"
            + " the row of Navigate(P#x) above raised one)", rig.PageLoads == pageLoads,
            "PageLoaded x" + (rig.PageLoads - pageLoads));
        check(r26Id() + " " + head + " - no further warning with '" + R26NotLoaded + "' (fails if there are more than"
            + " before the page's navigation; control: the one for B was written)" + older,
            warnedBefore == 1 && r26Warned(R26NotLoaded) == warnedBefore,
            "before=" + warnedBefore + " after=" + r26Warned(R26NotLoaded) + "; " + log);
        bool alive = r26Alive(rig, nonce);
        check(r26Id() + " " + head + " - P is the same document and alive (fails without a heartbeat of that document"
            + " or with a new document)", alive && rig.Loads.Count == documents,
            "alive=" + alive + " new documents=" + (rig.Loads.Count - documents));
        string report = rig.Report();
        check(r26Id() + " " + head + " - the plain send made while it was pending arrives exactly once (fails at 0 or"
            + " 2)" + older, report.StartsWith("P|") && r26Times(report, "between=two") == 1, "report=" + report);
        rig.Dispose();
    }
}
