using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using WebOverlay;

// The window engine and calls made around a retarget: what was sent for a page
// the mod replaced before the overlay could load anything (retarget-cold), and
// the order in which the page named receives what was set for it while the
// call was still in flight (retarget-order). No input of any kind.
//
// retarget-cold reaches its two early states without a race. "cold": the
// overlay thread is held while the overlay is created and the calls are made,
// so all of them run before the browser exists. "ready": the calls are made
// from the Ready handler, directly on the window and on one stack, so nothing
// the browser reports comes between them. "shim": the calls up to the second
// page are made cold, the rest from the Ready handler.
internal static partial class NewApi
{
    private const string R25Host = "r25.assets";

    private static string r25Url(string name) => "https://" + R25Host + "/" + name + ".html";

    private static string r25Page(string name) => @"<!doctype html><html><body>" + name + @"<script>
      var got = [];
      ['x', 'y', 'since', 'pre', 'c1', 'c2', 'c3'].forEach(function (c) {
        overlay.on(c, function (p) { got.push(c + '=' + p); });
      });
      window.PAGE = '" + name + @"';
      var nonce = String(Date.now()) + String(Math.random()).slice(2, 8);
      overlay.onRequest('who', function (p) { got.push('q=' + p); return '" + name + @":' + nonce; });
      overlay.on('report', function () { overlay.send('report', got.join(',')); });
      overlay.send('loaded', '" + name + @"');
    </script></body></html>";

    private static string r25Folder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "r25-probe");
        Directory.CreateDirectory(folder);
        foreach (string name in new[] { "A", "B", "C" })
            File.WriteAllText(Path.Combine(folder, name + ".html"), r25Page(name));
        return folder;
    }

    private sealed class R25Rig
    {
        public IWebOverlay Overlay;
        public readonly ConcurrentQueue<string> Loads = new ConcurrentQueue<string>();
        private volatile string report;
        public volatile bool Failed;

        public R25Rig(string title, string folder)
        {
            Overlay = WebOverlays.Create(title, new OverlayOptions
            {
                Width = 500,
                Height = 400,
                VirtualHosts = new[] { new VirtualHost(R25Host, folder) },
            });
            if (Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
            Overlay.Failed += () => Failed = true;
            Overlay.ChannelMessage += (c, p) =>
            {
                if (c == "loaded") Loads.Enqueue(p);
                else if (c == "report") report = p ?? "";
            };
        }

        public object Window => r23Field(Overlay, "window");

        /// <summary>Waits for document number <paramref name="count"/>, then lets the replay arrive.</summary>
        public void Loaded(int count)
        {
            wait(() => (Loads.Count >= count && Overlay.IsPageLoaded) || Failed, 25000);
            Thread.Sleep(800);
        }

        /// <summary>Waits for a document of that name to be the last one loaded.</summary>
        public void LoadedPage(string name)
        {
            wait(() => (Loads.LastOrDefault() == name && Overlay.IsPageLoaded) || Failed, 25000);
            Thread.Sleep(900);
        }

        public string Report()
        {
            report = null;
            Overlay.Post("report", "");
            wait(() => report != null, 5000);
            return report ?? "<no report>";
        }

        public string LoadList => string.Join(">", Loads);
        public string Last => Loads.LastOrDefault() ?? "<none>";
    }

    /// <summary>
    /// The mod's calls, either through the public handle (queued for the
    /// overlay thread) or directly on the window (inside a Ready handler).
    /// </summary>
    private sealed class R25Calls
    {
        private readonly IWebOverlay handle;
        private readonly object window;

        public R25Calls(IWebOverlay handle, object window)
        {
            this.handle = handle;
            this.window = window;
        }

        private void direct(string method, params object[] args) =>
            window.GetType().GetMethod(method, BindingFlags.Public | BindingFlags.Instance).Invoke(window, args);

        public void Load(string html)
        {
            if (window == null) handle.LoadHtml(html);
            else direct("LoadHtml", html);
        }

        public void Nav(string url)
        {
            if (window == null) handle.Navigate(url);
            else direct("Navigate", url);
        }

        public void Send(string channel, string payload, PostOptions options = PostOptions.None)
        {
            if (window == null) handle.Post(channel, payload, options);
            else direct("PostToChannel", channel, payload, options);
        }

        public void Script(string script, Action<string> result)
        {
            if (window == null) handle.ExecuteScript(script, result);
            else direct("ExecuteScript", script, result);
        }

        public void Ask(string payload, Action<string> answer, int timeout)
        {
            if (window == null) handle.Request("who", payload, answer, timeout);
            else direct("RequestFromPage", "who", payload, answer, timeout);
        }
    }

    // ---- retarget-cold -----------------------------------------------------

    private sealed class R25Sequence
    {
        public string Id;
        public string What;
        public Action<R25Calls> First;
        public Action<R25Calls> Second;
        public string Target = "B";
        public string Expected;
        /// <summary>A script and a request are made for A: null expected, or A's own answer.</summary>
        public R23Answer Script;
        public R23Answer Who;
        public bool NavigateOn;
    }

    private static List<R25Sequence> r25Sequences()
    {
        var list = new List<R25Sequence>();
        const PostOptions keep = PostOptions.Retain;
        string a = r25Page("A"), b = r25Page("B");

        list.Add(new R25Sequence
        {
            Id = "K", What = "control: sent before any page was named, then LoadHtml(A)",
            First = c => { c.Send("x", "v0", keep); c.Send("y", "p0"); },
            Second = c => c.Load(a),
            Target = "A", Expected = "x=v0,y=p0",
        });

        Action<string, string, Action<R25Calls>, Action<R25Calls>> neither = (id, what, nameA, nameB) =>
        {
            var s = new R25Sequence { Id = id, What = what, Expected = "", Script = new R23Answer(), Who = new R23Answer() };
            s.First = c =>
            {
                nameA(c);
                c.Send("x", "forA", keep);
                c.Send("y", "forA");
                c.Script("got.push('script=forA'); window.PAGE", s.Script.Take);
                c.Ask("forA", s.Who.Take, 30000);
            };
            s.Second = nameB;
            list.Add(s);
        };
        neither("L", "LoadHtml(A), sends for A, LoadHtml(B)", c => c.Load(a), c => c.Load(b));
        neither("N", "Navigate(A), sends for A, Navigate(B)", c => c.Nav(r25Url("A")), c => c.Nav(r25Url("B")));
        list.Last().NavigateOn = true;
        neither("M1", "LoadHtml(A), sends for A, Navigate(B)", c => c.Load(a), c => c.Nav(r25Url("B")));
        list.Last().NavigateOn = true;
        neither("M2", "Navigate(A), sends for A, LoadHtml(B)", c => c.Nav(r25Url("A")), c => c.Load(b));

        list.Add(new R25Sequence
        {
            Id = "P", What = "sent before any page, LoadHtml(A), sends for A, LoadHtml(B)",
            First = c =>
            {
                c.Send("pre", "v0", keep);
                c.Send("since", "p0");
                c.Load(a);
                c.Send("x", "forA", keep);
                c.Send("y", "forA");
            },
            Second = c => c.Load(b),
            Expected = "pre=v0,since=p0",
        });
        list.Add(new R25Sequence
        {
            Id = "O", What = "LoadHtml(A), send for A, LoadHtml(B), send for B",
            First = c => { c.Load(a); c.Send("x", "forA", keep); c.Send("y", "forA"); },
            Second = c =>
            {
                c.Load(b);
                c.Send("x", "B1", keep);
                c.Send("y", "B2");
                c.Send("since", "B3");
                c.Send("pre", "B4");
            },
            Expected = "x=B1,y=B2,since=B3,pre=B4",
        });

        var same = new R25Sequence
        {
            Id = "S", What = "LoadHtml(A), send for A, LoadHtml(A) with identical markup",
            Target = "A", Expected = "x=forA,y=forA,q=forA", Who = new R23Answer(),
        };
        same.First = c =>
        {
            c.Load(a);
            c.Send("x", "forA", keep);
            c.Send("y", "forA");
            c.Ask("forA", same.Who.Take, 30000);
        };
        same.Second = c => c.Load(a);
        list.Add(same);

        list.Add(new R25Sequence
        {
            Id = "V", What = "x and y retained before any page, LoadHtml(A), x retained again, LoadHtml(B)",
            First = c => { c.Send("x", "v0", keep); c.Send("y", "v0", keep); c.Load(a); c.Send("x", "v1", keep); },
            Second = c => c.Load(b),
            Expected = "y=v0",
        });
        return list;
    }

    private static int r25OverlayThread;

    internal static void RetargetCold()
    {
        string folder = r25Folder();
        var keeper = new R25Rig("ColdKeeper", folder);
        bool keeperReady = false;
        keeper.Overlay.Ready += () => keeperReady = true;
        wait(() => keeperReady, 25000);
        r23OnOverlay(() => r25OverlayThread = Environment.CurrentManagedThreadId);
        check("K0 the overlay thread is up", keeperReady, "ready=" + keeperReady);

        foreach (string state in new[] { "cold", "ready", "shim" })
            foreach (R25Sequence sequence in r25Sequences())
                r25Cold(state, sequence, folder);

        keeper.Overlay.Dispose();
        Thread.Sleep(300);
        finish();
    }

    private static void r25Cold(string state, R25Sequence s, string folder)
    {
        string tag = state + " " + s.Id;
        Console.WriteLine("---- " + tag + ": " + s.What);
        Program.ClearLog();
        var release = new ManualResetEventSlim(false);
        var held = new ManualResetEventSlim(false);
        r23Post(() => { held.Set(); release.Wait(10000); });
        if (!held.Wait(10000)) { check(tag + " the overlay thread could be held", false, ""); return; }

        var rig = new R25Rig("Cold-" + state + "-" + s.Id, folder);
        // Their clocks start here, with this row's own calls.
        if (s.Who != null) s.Who = new R23Answer();
        if (s.Script != null) s.Script = new R23Answer();
        string reached = "<not measured>";
        bool stateReached = false;
        var measured = new ManualResetEventSlim(false);
        if (state != "cold")
        {
            rig.Overlay.Ready += () =>
            {
                try
                {
                    object window = rig.Window;
                    bool onThread = Environment.CurrentManagedThreadId == r25OverlayThread;
                    bool view = (IntPtr)r23Field(window, "webView") != IntPtr.Zero;
                    bool pageReady = (bool)r23Field(window, "pageReady");
                    bool owed = (bool)r23Field(window, "navigationOwedToShim");
                    bool handed = (bool)r23Field(window, "targetHandedToBrowser");
                    reached = "onOverlayThread=" + onThread + " browser=" + view + " pageReady=" + pageReady
                        + " shimOwed=" + owed + " handedOver=" + handed + " loads=" + rig.Loads.Count;
                    stateReached = onThread && view && !pageReady && !handed && rig.Loads.Count == 0
                        && (state != "shim" || owed);
                    var calls = new R25Calls(rig.Overlay, window);
                    if (state == "ready")
                        s.First(calls);
                    s.Second(calls);
                }
                catch (Exception ex)
                {
                    reached += " threw " + (ex.InnerException ?? ex).Message;
                    stateReached = false;
                }
                measured.Set();
            };
        }
        var queued = new R25Calls(rig.Overlay, null);
        if (state != "ready")
            s.First(queued);
        if (state == "cold")
        {
            s.Second(queued);
            r23Post(() =>
            {
                bool view = (IntPtr)r23Field(rig.Window, "webView") != IntPtr.Zero;
                reached = "browser=" + view + " loads=" + rig.Loads.Count + " after all calls";
                stateReached = !view && rig.Loads.Count == 0;
                measured.Set();
            });
        }
        var clock = Stopwatch.StartNew();
        release.Set();
        measured.Wait(25000);
        check(tag + " state reached: " + (state == "cold" ? "all calls ran before the browser existed"
            : state == "ready" ? "all calls made in Ready, before a page started"
            : "second part made in Ready with the first navigation still held for the shim"),
            stateReached, reached);

        rig.LoadedPage(s.Target);
        if (s.Script != null)
            wait(() => s.Script.Count > 0, 8000);
        if (s.Who != null)
            wait(() => s.Who.Count > 0, 8000);
        string got = rig.Report();
        check(tag + " " + s.Target + " receives exactly '" + s.Expected + "'",
            stateReached && rig.Last == s.Target && got == s.Expected,
            "got='" + got + "' loads=" + rig.LoadList + " loaded after " + clock.ElapsedMilliseconds + " ms incl. settling");

        if (s.Target == "B" && s.Who != null)
        {
            check(tag + " the request made for A (deadline 30000) is answered null promptly",
                stateReached && s.Who.Count == 1 && s.Who.Value == null && s.Who.After < 10000,
                s.Who + " (measured from the call, browser start included)");
            check(tag + " the script queued for A is answered null",
                stateReached && s.Script.Count == 1 && s.Script.Value == null && s.Script.After < 10000,
                s.Script.ToString());
        }
        else if (s.Who != null)
        {
            check(tag + " the request made for A is answered by A, once",
                stateReached && s.Who.Count == 1 && s.Who.Value != null && s.Who.Value.StartsWith("A:")
                && s.Who.After < 10000, s.Who.ToString());
        }

        // A normal round trip with the page that is up, then a later retarget.
        var live = new R23Answer();
        rig.Overlay.Post("since", "live");
        rig.Overlay.Request("who", "live", live.Take, 8000);
        wait(() => live.Count > 0, 8000);
        rig.Overlay.Post("x", "for" + s.Target, PostOptions.Retain);
        Thread.Sleep(500);
        string after = rig.Report();
        bool roundTrip = after.Contains("since=live") && after.Contains("q=live")
            && after.Contains("x=for" + s.Target)
            && live.Value != null && live.Value.StartsWith(s.Target + ":");
        check(tag + " a normal round trip with " + s.Target + " works", roundTrip,
            "got='" + after + "' request " + live);

        if (s.NavigateOn) rig.Overlay.Navigate(r25Url("C"));
        else rig.Overlay.LoadHtml(r25Page("C"));
        rig.LoadedPage("C");
        string onC = rig.Report();
        check(tag + " a later retarget to C drops what " + s.Target + " was sent",
            roundTrip && rig.Last == "C" && onC == "", "got='" + onC + "' loads=" + rig.LoadList);

        rig.Overlay.Dispose();
        Thread.Sleep(300);
    }

    // ---- retarget-order ----------------------------------------------------

    private static R25Rig r25Start(string title, string folder, params string[] retainedOnA)
    {
        var rig = new R25Rig(title, folder);
        rig.Overlay.Navigate(r25Url("A"));
        rig.Loaded(1);
        foreach (string channel in retainedOnA)
            rig.Overlay.Post(channel, "old", PostOptions.Retain);
        Thread.Sleep(500);
        return rig;
    }

    private static void r25End(R25Rig rig)
    {
        rig.Overlay.Dispose();
        Thread.Sleep(300);
    }

    /// <summary>All calls in one piece of work on the overlay thread, so no message of the browser's comes between.</summary>
    private static void r25Pass(R25Rig rig, Action<IWebOverlay> calls) => r23OnOverlay(() => calls(rig.Overlay));

    internal static void RetargetOrder()
    {
        string folder = r25Folder();
        const PostOptions keep = PostOptions.Retain, latest = PostOptions.LatestOnly;
        string b = r25Page("B");

        // ---- control: no retarget ----------------------------------------
        var rig = r25Start("OrderControl", folder, "c1", "c2", "c3");
        string before = rig.Report();
        rig.Overlay.Post("c3", "new", keep);
        rig.Overlay.Post("c1", "new", keep);
        Thread.Sleep(500);
        rig.Overlay.Navigate(r25Url("A"));
        rig.Loaded(2);
        string got = rig.Report();
        check("C1 control, no retarget: a retained value set again keeps its first place on reload",
            before == "c1=old,c2=old,c3=old" && rig.Loads.Count == 2 && got == "c1=new,c2=old,c3=new",
            "before='" + before + "' after reload='" + got + "' loads=" + rig.LoadList);
        r25Pass(rig, o => { o.Navigate(r25Url("A")); o.Post("c2", "newer", keep); });
        rig.Loaded(3);
        got = rig.Report();
        check("C2 control, set again while the same page is reloading: the places stay",
            rig.Loads.Count == 3 && got == "c1=new,c2=newer,c3=new", "got='" + got + "' loads=" + rig.LoadList);
        r25End(rig);

        // ---- retained ----------------------------------------------------
        foreach (bool navigate in new[] { false, true })
        {
            string id = navigate ? "O2 (Navigate)" : "O1 (LoadHtml)";
            rig = r25Start("OrderRetained" + navigate, folder, "c1", "c2", "c3");
            before = rig.Report();
            Action<IWebOverlay> go = o => { if (navigate) o.Navigate(r25Url("B")); else o.LoadHtml(b); };
            r25Pass(rig, o =>
            {
                foreach (string c in new[] { "c1", "c2", "c3" }) o.Post(c, "A2", keep);
                foreach (string c in new[] { "c1", "c2", "c3" }) o.Post(c, "A3", latest);
                go(o);
                o.Post("c3", "B", keep);
                o.Post("c1", "B", keep);
                o.Post("c2", "B", keep);
            });
            rig.LoadedPage("B");
            got = rig.Report();
            bool control = before == "c1=old,c2=old,c3=old" && rig.Last == "B";
            check(id + " retained: B receives its own values and none of A's",
                control && !got.Contains("A2") && !got.Contains("A3") && !got.Contains("old")
                && got.Split(',').OrderBy(x => x).SequenceEqual(new[] { "c1=B", "c2=B", "c3=B" }),
                "A had='" + before + "' B got='" + got + "'");
            check(id + " retained: in the order set for B (c3, c1, c2)", control && got == "c3=B,c1=B,c2=B",
                "B got='" + got + "'");
            go(rig.Overlay);
            rig.Loaded(3);
            string again = rig.Report();
            check(id + " retained: a reload of B replays the same order",
                control && rig.Loads.Count == 3 && again == "c3=B,c1=B,c2=B",
                "got='" + again + "' loads=" + rig.LoadList);
            r25End(rig);
        }

        // ---- latest-only -------------------------------------------------
        foreach (bool waiting in new[] { true, false })
        {
            string id = waiting ? "O3 (A's values still waiting)" : "O4 (A ready)";
            rig = r25Start("OrderLatest" + waiting, folder);
            bool wasLoaded = rig.Last == "A";
            bool pending = false;
            if (!waiting)
            {
                foreach (string c in new[] { "c1", "c2", "c3" }) rig.Overlay.Post(c, "A", latest);
                Thread.Sleep(500);
                pending = rig.Report() == "c1=A,c2=A,c3=A";
            }
            int held = -1;
            r23OnOverlay(() =>
            {
                if (waiting)
                {
                    // On the window itself, so what waits can be counted
                    // before the retarget: the control of this row.
                    var direct = new R25Calls(rig.Overlay, rig.Window);
                    direct.Nav(r25Url("A"));
                    foreach (string c in new[] { "c1", "c2", "c3" }) direct.Send(c, "A", latest);
                    held = r23Count(rig.Window, "outbox");
                }
                rig.Overlay.LoadHtml(b);
                rig.Overlay.Post("c3", "B", latest);
                rig.Overlay.Post("c1", "B", latest);
                rig.Overlay.Post("c2", "B", latest);
                rig.Overlay.Post("c1", "B2", latest);
            });
            rig.LoadedPage("B");
            got = rig.Report();
            bool control = wasLoaded && rig.Last == "B" && (waiting ? held == 3 : pending);
            string detail = "B got='" + got + "' loads=" + rig.LoadList
                + (waiting ? " A's values waiting at the retarget=" + held : " A had the three values=" + pending);
            check(id + " latest-only: B receives nothing sent for A",
                control && !got.Contains("=A"), detail);
            check(id + " latest-only: in the order set for B (c3, c1, c2)",
                control && got.Split(',').Select(x => x.Split('=')[0]).SequenceEqual(new[] { "c3", "c1", "c2" }), detail);
            check(id + " latest-only: c1 sent twice for B arrives once, with the newer payload",
                control && got.Split(',').Count(x => x.StartsWith("c1=")) == 1 && r23Occurrences(got, "c1=B2") == 1, detail);
            r25End(rig);
        }

        // ---- plain, retained and latest-only mixed ------------------------
        rig = r25Start("OrderMixed", folder);
        r25Pass(rig, o =>
        {
            o.Navigate(r25Url("A"));
            o.Post("c1", "A", keep);
            o.Post("c2", "A", keep);
            o.Post("c3", "A", latest);
            o.Post("c1", "A-plain");
            o.LoadHtml(b);
            o.Post("c3", "B", keep);
            o.Post("c1", "B", keep);
            o.Post("c2", "B");
        });
        rig.LoadedPage("B");
        got = rig.Report();
        check("O5 mixed (two retained, one plain): B receives c3, c1, c2 and nothing of A's",
            rig.Last == "B" && got == "c3=B,c1=B,c2=B", "B got='" + got + "' loads=" + rig.LoadList);
        r25End(rig);

        // ---- two retargets in one pass ------------------------------------
        foreach (PostOptions kind in new[] { latest, keep })
        {
            string id = kind == keep ? "O7 (retained)" : "O6 (latest-only)";
            rig = r25Start("OrderTwice" + kind, folder);
            r25Pass(rig, o =>
            {
                o.Navigate(r25Url("B"));
                o.Post("c1", "first", kind);
                o.Navigate(r25Url("C"));
                o.Post("c2", "first", kind);
                o.Post("c1", "second", kind);
            });
            rig.LoadedPage("C");
            got = rig.Report();
            check(id + " Navigate(B), c1, Navigate(C), c2, c1 again: C receives c2 then the newer c1",
                rig.Last == "C" && got == "c2=first,c1=second", "C got='" + got + "' loads=" + rig.LoadList);
            r25End(rig);
        }

        // ---- a retargeting call the origin filter refuses -----------------
        const string refusedUrl = "file:///C:/Windows/win.ini";

        rig = r25Start("RefusedRetained", folder, "c1", "c2", "c3");
        before = rig.Report();
        Program.ClearLog();
        r25Pass(rig, o =>
        {
            o.Navigate(refusedUrl);
            o.Post("c3", "new", keep);
            o.Post("c1", "new", keep);
            o.Post("c2", "new", keep);
        });
        wait(() => Program.WarningContains("blocked navigation to"), 8000);
        Thread.Sleep(800);
        got = rig.Report();
        bool refused = Program.WarningContains("blocked navigation to") && rig.Loads.Count == 1;
        check("F1 refused, retained: A stays and receives what was sent after the call, in that order (each channel twice in all)",
            refused && before == "c1=old,c2=old,c3=old" && got == before + ",c3=new,c1=new,c2=new",
            "refused=" + refused + " before='" + before + "' A got='" + got + "'");
        rig.Overlay.Navigate(r25Url("A"));
        rig.Loaded(2);
        got = rig.Report();
        check("F2 refused, retained: a later reload of A replays in the order set since the call",
            refused && rig.Loads.Count == 2 && got == "c3=new,c1=new,c2=new", "got='" + got + "' loads=" + rig.LoadList);
        r25End(rig);

        rig = r25Start("RefusedLatest", folder);
        Program.ClearLog();
        r25Pass(rig, o =>
        {
            o.Post("c1", "before", latest);
            o.Navigate(refusedUrl);
            o.Post("c3", "new", latest);
            o.Post("c1", "new", latest);
            o.Post("c2", "new", latest);
            o.Post("c1", "newer", latest);
        });
        wait(() => Program.WarningContains("blocked navigation to"), 8000);
        Thread.Sleep(800);
        got = rig.Report();
        refused = Program.WarningContains("blocked navigation to") && rig.Loads.Count == 1;
        check("F3 refused, latest-only, A ready: c1 from before the call, then c3, c1 (newer only), c2",
            refused && got == "c1=before,c3=new,c1=newer,c2=new", "refused=" + refused + " A got='" + got + "'");
        r25End(rig);

        rig = r25Start("RefusedWaiting", folder);
        Program.ClearLog();
        r25Pass(rig, o =>
        {
            o.Navigate(r25Url("A"));
            o.Post("c1", "old", latest);
            o.Navigate(refusedUrl);
            o.Post("c3", "new", latest);
            o.Post("c1", "new", latest);
            o.Post("c2", "new", latest);
        });
        wait(() => Program.WarningContains("blocked navigation to"), 8000);
        rig.Loaded(2);
        got = rig.Report();
        refused = Program.WarningContains("blocked navigation to");
        check("F4 refused while c1 still waited for A: A gets one c1, the newer, in its place (c3, c1, c2)",
            refused && rig.Last == "A" && got == "c3=new,c1=new,c2=new",
            "refused=" + refused + " A got='" + got + "' loads=" + rig.LoadList);
        r25End(rig);

        rig = r25Start("RefusedThenSet", folder, "c1", "c2", "c3");
        Program.ClearLog();
        rig.Overlay.Navigate(refusedUrl);
        wait(() => Program.WarningContains("blocked navigation to"), 8000);
        refused = Program.WarningContains("blocked navigation to");
        Thread.Sleep(500);
        rig.Overlay.Post("c1", "2", keep);
        Thread.Sleep(500);
        rig.Overlay.Navigate(r25Url("A"));
        rig.Loaded(2);
        got = rig.Report();
        check("F5 a refused call that is over: a retained value set afterwards keeps its place",
            refused && rig.Loads.Count == 2 && got == "c1=2,c2=old,c3=old",
            "refused=" + refused + " got='" + got + "' loads=" + rig.LoadList);
        r25End(rig);

        finish();
    }
}
