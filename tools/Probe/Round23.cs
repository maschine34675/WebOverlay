using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using WebOverlay;

// The window engine's findings of the review of 69818d7: what a retarget drops
// (retarget), which answer completes a request (answer-channel), a failed
// overlay's open promises (failed-settle), nothing delivered to the mod's code
// after Dispose or during shutdown (dispose-quiet, shutdown-queued), channel
// names that are also names of Object members (channel-names), and addresses in
// log lines (log-addresses for the lines a navigation writes, log-format for
// the formatter called directly). No input of any kind.
//
// Where a race decides a row, the calls are made inside one piece of work on
// the overlay thread: the public methods only queue there, and the queue is
// drained in one pass without a message being dispatched in between, so
// nothing the browser reports can come between the load call and what follows.
internal static partial class NewApi
{
    private static Type r23Host => typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost");

    private static void r23Post(Action action) =>
        r23Host.GetMethod("Post", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Action) }, null)
            .Invoke(null, new object[] { action });

    private static void r23OnOverlay(Action action)
    {
        var done = new ManualResetEventSlim(false);
        r23Post(() => { try { action(); } finally { done.Set(); } });
        if (!done.Wait(10000))
        {
            Console.WriteLine("FAIL the overlay thread did not run the probe's work");
            Environment.Exit(1);
        }
    }

    private static object r23Field(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance).GetValue(target);

    private static int r23Count(object handle, string queue) => ((ICollection)r23Field(handle, queue)).Count;

    private static string r23Text(string s) => s ?? "<null>";

    /// <summary>A request or script answer: how often it came, what it was, and when.</summary>
    private sealed class R23Answer
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        public volatile int Count;
        public volatile string Value = "<pending>";
        public long After = -1;

        public void Take(string value)
        {
            Value = value;
            After = clock.ElapsedMilliseconds;
            Interlocked.Increment(ref Count);
        }

        public override string ToString() =>
            Count == 0 ? "<pending>" : r23Text(Value) + " after " + After + " ms, " + Count + "x";
    }

    // ---- WO-01: what a retarget drops and what it keeps ------------------

    private sealed class R23Rig
    {
        public IWebOverlay Overlay;
        public readonly ConcurrentQueue<string> Loads = new ConcurrentQueue<string>();
        private volatile string report;
        private volatile bool failed;

        public R23Rig(string title, string folder, string host)
        {
            Overlay = WebOverlays.Create(title, new OverlayOptions
            {
                Width = 500,
                Height = 400,
                VirtualHosts = new[] { new VirtualHost(host, folder) },
            });
            if (Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
            Overlay.Failed += () => failed = true;
            Overlay.ChannelMessage += (c, p) =>
            {
                if (c == "loaded") Loads.Enqueue(p);
                else if (c == "report") report = p ?? "";
            };
        }

        /// <summary>Waits for the document number <paramref name="count"/> to say it has subscribed.</summary>
        public bool Loaded(int count)
        {
            wait(() => (Loads.Count >= count && Overlay.IsPageLoaded) || failed, 25000);
            Thread.Sleep(700);
            return Loads.Count >= count && !failed;
        }

        /// <summary>What the page on screen has received, asked for now.</summary>
        public string Report()
        {
            report = null;
            Overlay.Post("report", "");
            wait(() => report != null, 5000);
            return report ?? "<no report>";
        }

        public string Last => Loads.LastOrDefault() ?? "<none>";
    }

    private static int r23Occurrences(string report, string entry) =>
        report.Split(',').Count(part => part == entry);

    private static string r23Page(string name) => @"<!doctype html><html><body>" + name + @"<script>
      var got = [];
      ['a-cfg', 'b-cfg', 'c-cfg', 'b-note', 'plain', 'note', 'since'].forEach(function (c) {
        overlay.on(c, function (p) { got.push(c + '=' + p); });
      });
      window.PAGE = '" + name + @"';
      var nonce = String(Date.now()) + String(Math.random()).slice(2, 8);
      overlay.onRequest('who', function () { return '" + name + @":' + nonce; });
      overlay.on('report', function () { overlay.send('report', got.join(',')); });
      overlay.send('loaded', '" + name + @"');
    </script></body></html>";

    internal static void Retarget()
    {
        const string host = "retarget.assets";
        string folder = Path.Combine(Path.GetTempPath(), "retarget-probe");
        Directory.CreateDirectory(folder);
        foreach (string name in new[] { "A", "B", "C" })
            File.WriteAllText(Path.Combine(folder, name + ".html"), r23Page(name));
        Func<string, string> url = name => "https://" + host + "/" + name + ".html";

        // ---- (i) and (ii): LoadHtml -------------------------------------
        var one = new R23Rig("RetargetOne", folder, host);
        one.Overlay.LoadHtml(r23Page("A"));
        check("T1 (i) page A loaded", one.Loaded(1), "loads=" + one.Loads.Count);

        var script = new R23Answer();
        var who = new R23Answer();
        r23OnOverlay(() =>
        {
            one.Overlay.LoadHtml(r23Page("B"));
            one.Overlay.Post("b-cfg", "kept", PostOptions.Retain);
            one.Overlay.Post("plain", "p");
            one.Overlay.ExecuteScript("window.PAGE", script.Take);
            one.Overlay.Request("who", "", who.Take, 8000);
        });
        one.Loaded(2);
        wait(() => script.Count > 0 && who.Count > 0, 10000);
        string got = one.Report();
        check("T2 (i) B gets the retained value sent right after LoadHtml(B), once",
            one.Last == "B" && r23Occurrences(got, "b-cfg=kept") == 1, "page=" + one.Last + " got=" + got);
        check("T3 (i) B gets the plain message sent right after LoadHtml(B), once",
            r23Occurrences(got, "plain=p") == 1, "got=" + got);
        check("T4 (i) the script sent right after LoadHtml(B) runs on B and returns",
            script.Value == "\"B\"" && script.Count == 1, script.ToString());
        check("T5 (i) the request made right after LoadHtml(B) is answered by B",
            who.Count == 1 && who.Value != null && who.Value.StartsWith("B:"), who.ToString());

        string firstB = who.Value;
        var again = new R23Answer();
        r23OnOverlay(() =>
        {
            one.Overlay.LoadHtml(r23Page("B"));
            one.Overlay.Request("who", "", again.Take, 8000);
        });
        bool reloaded = one.Loaded(3);
        wait(() => again.Count > 0, 10000);
        check("T6 (ii) a request made right after LoadHtml with the same markup is answered by the new document, well before the deadline",
            reloaded && again.Count == 1 && again.Value != null && again.Value.StartsWith("B:")
            && again.Value != firstB && again.After < 6000,
            "loads=" + one.Loads.Count + " answer " + again + " (deadline 8000, before: " + r23Text(firstB) + ")");
        one.Overlay.Dispose();

        // ---- (iii): the same through a same-URL Navigate -----------------
        var three = new R23Rig("RetargetThree", folder, host);
        three.Overlay.Navigate(url("B"));
        three.Loaded(1);
        var before = new R23Answer();
        three.Overlay.Request("who", "", before.Take, 8000);
        wait(() => before.Count > 0, 10000);
        var after = new R23Answer();
        r23OnOverlay(() =>
        {
            three.Overlay.Navigate(url("B"));
            three.Overlay.Request("who", "", after.Take, 8000);
        });
        reloaded = three.Loaded(2);
        wait(() => after.Count > 0, 10000);
        check("T7 (iii) a request made right after a Navigate to the same URL is answered by the new document, well before the deadline",
            reloaded && before.Value != null && before.Value.StartsWith("B:") && after.Count == 1
            && after.Value != null && after.Value.StartsWith("B:") && after.Value != before.Value && after.After < 6000,
            "before " + before + ", after " + after);
        three.Overlay.Dispose();

        // ---- (iv): A to B to C with no wait ------------------------------
        var four = new R23Rig("RetargetFour", folder, host);
        four.Overlay.Navigate(url("A"));
        four.Loaded(1);
        four.Overlay.Post("a-cfg", "from-A", PostOptions.Retain);
        Thread.Sleep(300);
        var bScript = new R23Answer();
        var bWho = new R23Answer();
        var cScript = new R23Answer();
        var cWho = new R23Answer();
        r23OnOverlay(() =>
        {
            four.Overlay.Navigate(url("B"));
            four.Overlay.Post("b-cfg", "from-B", PostOptions.Retain);
            four.Overlay.Post("b-note", "from-B");
            four.Overlay.ExecuteScript("window.PAGE", bScript.Take);
            four.Overlay.Request("who", "", bWho.Take, 30000);
            four.Overlay.Navigate(url("C"));
            four.Overlay.Post("c-cfg", "from-C", PostOptions.Retain);
            four.Overlay.Post("note", "from-C");
            four.Overlay.ExecuteScript("window.PAGE", cScript.Take);
            four.Overlay.Request("who", "", cWho.Take, 8000);
        });
        four.Loaded(2);
        wait(() => cScript.Count > 0 && cWho.Count > 0, 10000);
        wait(() => bScript.Count > 0 && bWho.Count > 0, 3000);
        got = four.Report();
        check("T8 (iv) C gets what was sent for C: retained value and message once, script run on C, request answered by C",
            four.Last == "C" && r23Occurrences(got, "c-cfg=from-C") == 1 && r23Occurrences(got, "note=from-C") == 1
            && cScript.Value == "\"C\"" && cWho.Value != null && cWho.Value.StartsWith("C:"),
            "page=" + four.Last + " got=" + got + " script " + cScript + ", request " + cWho);
        check("T9 (iv) what reaches C holds C's value and message and nothing of A's or B's",
            four.Last == "C" && r23Occurrences(got, "c-cfg=from-C") == 1 && r23Occurrences(got, "note=from-C") == 1
            && !got.Contains("from-A") && !got.Contains("from-B"), "page=" + four.Last + " got=" + got);
        check("T10 (iv) B's script and B's question are answered null at once, not at the 30 s deadline",
            bScript.Count == 1 && bScript.Value == null && bWho.Count == 1 && bWho.Value == null && bWho.After < 8000,
            "script " + bScript + ", request " + bWho);
        four.Overlay.Dispose();

        // ---- (v): Navigate(B) twice --------------------------------------
        var five = new R23Rig("RetargetFive", folder, host);
        five.Overlay.Navigate(url("A"));
        five.Loaded(1);
        five.Overlay.Post("a-cfg", "from-A", PostOptions.Retain);
        Thread.Sleep(300);
        r23OnOverlay(() =>
        {
            five.Overlay.Navigate(url("B"));
            five.Overlay.Navigate(url("B"));
            five.Overlay.Post("b-cfg", "from-B", PostOptions.Retain);
        });
        five.Loaded(2);
        got = five.Report();
        check("T11 (v) after Navigate(B) twice none of A's retained values reach B, and B's own does",
            five.Last == "B" && !got.Contains("from-A") && r23Occurrences(got, "b-cfg=from-B") == 1,
            "page=" + five.Last + " got=" + got);
        five.Overlay.Dispose();

        // ---- (vi): a navigation the filter refuses ------------------------
        var six = new R23Rig("RetargetSix", folder, host);
        six.Overlay.Navigate(url("A"));
        six.Loaded(1);
        six.Overlay.Post("a-cfg", "from-A", PostOptions.Retain);
        Thread.Sleep(300);
        Program.ClearLog();
        var rScript = new R23Answer();
        var rWho = new R23Answer();
        r23OnOverlay(() =>
        {
            six.Overlay.Navigate("file:///C:/Windows/win.ini");
            six.Overlay.Post("since", "retained", PostOptions.Retain);
            six.Overlay.Post("note", "after-refused");
            six.Overlay.ExecuteScript("window.PAGE", rScript.Take);
            six.Overlay.Request("who", "", rWho.Take, 8000);
        });
        wait(() => rScript.Count > 0 && rWho.Count > 0, 4000);
        Thread.Sleep(500);
        got = six.Report();
        bool refused = Program.WarningContains("blocked navigation to");
        check("T12 (vi) a plain message, a script and a request sent right after a refused Navigate reach A at once, with no further load",
            refused && six.Loads.Count == 1 && r23Occurrences(got, "note=after-refused") == 1
            && rScript.Value == "\"A\"" && rWho.Value != null && rWho.Value.StartsWith("A:"),
            "refused=" + refused + " loads=" + six.Loads.Count + " got=" + got + " script " + rScript + ", request " + rWho);
        check("T13 (vi) the retained value set since the refused call reaches A once, and the earlier one is not sent again",
            refused && r23Occurrences(got, "since=retained") == 1 && r23Occurrences(got, "a-cfg=from-A") == 1,
            "got=" + got);
        six.Overlay.Dispose();
        Thread.Sleep(300);
        finish();
    }

    // ---- WO-07: an answer has to name the channel that was asked ---------

    internal static void AnswerChannel()
    {
        const string odd = "qu\"o\\té-ü";
        bool loaded = false, failed = false;
        var overlay = WebOverlays.Create("AnswerChannelProbe", new OverlayOptions { Width = 400, Height = 300 });
        if (overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        overlay.Failed += () => failed = true;
        overlay.PageLoaded += () => loaded = true;
        // The responder never settles, so the shim sends nothing of its own:
        // what reaches the mod is what the raw listener posts.
        overlay.LoadHtml(@"<!doctype html><html><body><script>
          overlay.onRequest('state', function () { return new Promise(function () { }); });
          overlay.onRequest('qu""o\\té-ü', function () { return 'by-the-shim'; });
          window.chrome.webview.addEventListener('message', function (e) {
            var m = JSON.parse(String(e.data));
            if (m.__wo !== 1 || m.t !== 'q' || m.c !== 'state') return;
            function answer(c, p) {
              window.chrome.webview.postMessage(JSON.stringify({ __wo: 1, t: 'a', c: c, p: p, i: m.i }));
            }
            answer('other', 'wrong');
            if (m.p === 'both') answer(m.c, 'right');
          });
        </script></body></html>");
        wait(() => loaded || failed, 25000);
        check("A1 the page loaded", loaded && !failed, "loaded=" + loaded + " failed=" + failed);

        var both = new R23Answer();
        overlay.Request("state", "both", both.Take, 8000);
        wait(() => both.Count > 0, 10000);
        Thread.Sleep(1500);
        check("A2 a wrong-channel answer followed by the right one: the callback fires once, with the second payload",
            both.Count == 1 && both.Value == "right", both.ToString());

        var only = new R23Answer();
        overlay.Request("state", "only", only.Take, 3000);
        wait(() => only.Count > 0, 10000);
        Thread.Sleep(500);
        check("A3 a wrong-channel answer alone: the request ends null at its deadline",
            only.Count == 1 && only.Value == null && only.After >= 2900, only + " (deadline 3000)");

        var quoted = new R23Answer();
        overlay.Request(odd, "", quoted.Take, 8000);
        wait(() => quoted.Count > 0, 10000);
        check("A4 (guard) a channel name with a quote, a backslash and non-ASCII letters is still answered",
            quoted.Value == "by-the-shim", quoted.ToString());

        overlay.Dispose();
        Thread.Sleep(300);
        finish();
    }

    // ---- WO-12: a failed overlay answers what it holds -------------------

    internal static void FailedSettle()
    {
        bool loaded = false;
        var first = WebOverlays.Create("FailedSettleStall", new OverlayOptions { Width = 300, Height = 200 });
        if (first == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        first.PageLoaded += () => loaded = true;
        first.LoadHtml("<p>first</p>");
        wait(() => loaded, 25000);
        check("F1 the browser is up", loaded, "loaded=" + loaded);

        // The overlay thread sleeps while the three calls are made. Commands are
        // drained before creations, so the script and the question are waiting
        // when the creation that fails is run.
        var stalled = new ManualResetEventSlim(false);
        r23Post(() => { stalled.Set(); Thread.Sleep(2000); });
        stalled.Wait(5000);
        var script = new R23Answer();
        var who = new R23Answer();
        var overlay = WebOverlays.Create("FailedSettleProbe", new OverlayOptions
        {
            // No AllowedOrigins: the entry cannot be acted on, so Create fails.
            AcceptCertificates = new[] { new AcceptedCertificate("127.0.0.1:1") },
        });
        if (overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        overlay.ExecuteScript("1", script.Take);
        overlay.Request("who", "", who.Take, 60000);
        bool queuedBeforeFailure = overlay.Failure == OverlayFailure.Unknown && overlay.FailureMessage == null;
        bool failed = false;
        overlay.Failed += () => failed = true;
        wait(() => failed, 8000);
        Thread.Sleep(1500);
        bool certificate = overlay.Failure == OverlayFailure.AcceptCertificatesInvalid;
        int scriptBefore = script.Count, whoBefore = who.Count;
        string scriptState = script.ToString(), whoState = who.ToString();

        var late = new R23Answer();
        overlay.Request("who", "", late.Take, 60000);
        wait(() => late.Count > 0, 3000);
        string lateState = late.ToString();
        int lateBefore = late.Count;

        overlay.Dispose();
        Thread.Sleep(1500);
        check("F2 a script queued before the failure is answered null without Dispose, and only once after it",
            queuedBeforeFailure && certificate && scriptBefore == 1 && script.Count == 1 && script.Value == null,
            "queuedBeforeFailure=" + queuedBeforeFailure + " kind=" + overlay.Failure + " before Dispose: " + scriptState + "; after: " + script);
        check("F3 a request (60 s) queued before the failure is answered null without Dispose, and only once after it",
            queuedBeforeFailure && certificate && whoBefore == 1 && who.Count == 1 && who.Value == null,
            "before Dispose: " + whoState + "; after: " + who);
        check("F4 a request (60 s) made after Failed is answered null at once, once",
            failed && lateBefore == 1 && late.Count == 1 && late.Value == null && late.After < 2000,
            "before Dispose: " + lateState + "; after: " + late);

        first.Dispose();
        Thread.Sleep(300);
        finish();
    }

    // ---- WO-06 case 1: no request handler after Dispose ------------------

    private const string R23AskPage = @"<!doctype html><html><body><script>
      overlay.on('ask', function () { overlay.request('q', 'x', 20000); });
    </script></body></html>";

    private static void r23QueuedRequest(EventDispatch dispatch, string row, string what)
    {
        bool manual = dispatch == EventDispatch.Manual;
        PropertyInfo available = r23Host.GetProperty("MainThreadPumpAvailable", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo pumpMain = r23Host.GetMethod("PumpMainThread", BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo mainQueued = r23Host.GetField("mainThreadQueued", BindingFlags.NonPublic | BindingFlags.Static);
        available.SetValue(null, !manual);

        bool loaded = false;
        int handled = 0;
        var script = new R23Answer();
        var overlay = WebOverlays.Create("DisposeQuiet" + dispatch, new OverlayOptions
        {
            Width = 400,
            Height = 300,
            Dispatch = dispatch,
        });
        if (overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        Action pump = () =>
        {
            if (manual) overlay.PumpEvents();
            else pumpMain.Invoke(null, null);
        };
        Func<int> queued = () => manual ? r23Count(overlay, "manualResults") : (int)mainQueued.GetValue(null);
        overlay.PageLoaded += () => loaded = true;
        overlay.OnRequest("q", p => { Interlocked.Increment(ref handled); return "answered"; });
        overlay.LoadHtml(R23AskPage);
        var clock = Stopwatch.StartNew();
        while (!loaded && clock.ElapsedMilliseconds < 25000)
        {
            pump();
            Thread.Sleep(50);
        }
        for (int i = 0; i < 10; i++)
        {
            pump();
            Thread.Sleep(100);
        }

        // From here on nothing is pumped: what is queued is the request.
        overlay.Post("ask", "");
        wait(() => queued() >= 1, 8000);
        int requestQueued = queued();
        overlay.ExecuteScript("1 + 1", script.Take);
        wait(() => queued() >= requestQueued + 1, 8000);
        int bothQueued = queued();

        var disposer = new Thread(() => overlay.Dispose());
        disposer.Start();
        disposer.Join(10000);
        int scriptInsideDispose = script.Count;
        if (!manual)
        {
            pump();
            Thread.Sleep(500);
            pump();
        }
        Thread.Sleep(1000);
        check(row + " " + what,
            loaded && requestQueued >= 1 && bothQueued > requestQueued && handled == 0
            && script.Count == 1 && script.Value == "2" && (!manual || scriptInsideDispose == 1),
            "loaded=" + loaded + " queued=" + requestQueued + "/" + bothQueued + " handler calls=" + handled
            + " script " + script + " (inside Dispose: " + scriptInsideDispose + ")");
        available.SetValue(null, false);
        Thread.Sleep(300);
    }

    internal static void DisposeQuiet()
    {
        r23QueuedRequest(EventDispatch.Manual, "D1",
            "Manual: a request queued and not pumped does not start the handler when another thread disposes; the queued script result is delivered inside Dispose");
        r23QueuedRequest(EventDispatch.MainThread, "D2",
            "MainThread: a request queued before Dispose does not start the handler at the next pump; the queued script result is delivered");

        // The third way in: a question that reaches the overlay thread between
        // Dispose and the close. The browser cannot be made to deliver there,
        // so the probe calls the window's delegate itself.
        bool loaded = false;
        int handled = 0;
        var overlay = WebOverlays.Create("DisposeQuietLate", new OverlayOptions { Width = 400, Height = 300 });
        if (overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        overlay.PageLoaded += () => loaded = true;
        overlay.OnRequest("q", p => { Interlocked.Increment(ref handled); return "answered"; });
        overlay.LoadHtml("<p>late</p>");
        wait(() => loaded, 25000);
        object window = r23Field(overlay, "window");
        var received = (Action<string, string, Action<string>>)r23Field(window, "RequestReceived");
        var live = new R23Answer();
        r23OnOverlay(() => received("q", "x", live.Take));
        int liveCalls = handled;
        overlay.Dispose();
        var late = new R23Answer();
        r23OnOverlay(() => received("q", "x", late.Take));
        check("D3 a request arriving after Dispose (delegate called by the probe) is answered null and does not start the handler",
            loaded && liveCalls == 1 && live.Value == "answered" && handled == 1 && late.Count == 1 && late.Value == null,
            "live " + live + " late " + late + " handler calls=" + handled);
        Thread.Sleep(300);
        finish();
    }

    // ---- WO-06 case 2: nothing queued is delivered during shutdown -------

    private sealed class R23Quiet
    {
        public IWebOverlay Overlay;
        public int Results, Messages, Events;
        public bool Loaded;

        public R23Quiet(string title)
        {
            Overlay = WebOverlays.Create(title, new OverlayOptions { Width = 400, Height = 300, Dispatch = EventDispatch.Manual });
            if (Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
            Overlay.PageLoaded += () => Loaded = true;
            Overlay.ChannelMessage += (c, p) => Messages++;
            Overlay.LoadHtml(@"<!doctype html><html><body><script>
              overlay.on('say', function () { overlay.send('back', '1'); });
            </script></body></html>");
            var clock = Stopwatch.StartNew();
            while (!Loaded && clock.ElapsedMilliseconds < 25000)
            {
                Overlay.PumpEvents();
                Thread.Sleep(50);
            }
            Thread.Sleep(500);
            Overlay.PumpEvents();
        }

        /// <summary>One script result and one channel message, waiting in the queues.</summary>
        public bool Queue()
        {
            Overlay.ExecuteScript("17", r => Results++);
            Overlay.Post("say", "");
            // A latched handler added now is queued like any other event.
            Overlay.Ready += () => Events++;
            wait(() => r23Count(Overlay, "manualResults") >= 1 && r23Count(Overlay, "manual") >= 2, 8000);
            return r23Count(Overlay, "manualResults") >= 1 && r23Count(Overlay, "manual") >= 2;
        }
    }

    internal static void ShutdownQueued()
    {
        var pumped = new R23Quiet("ShutdownQueuedPump");
        var disposed = new R23Quiet("ShutdownQueuedDispose");
        bool queuedOne = pumped.Queue();
        bool queuedTwo = disposed.Queue();
        check("Q1 both overlays loaded, each with a result and two events waiting unpumped",
            pumped.Loaded && disposed.Loaded && queuedOne && queuedTwo && pumped.Results == 0 && pumped.Messages == 0
            && pumped.Events == 0 && disposed.Results == 0,
            "queued=" + queuedOne + "/" + queuedTwo + " results=" + pumped.Results + " messages=" + pumped.Messages);

        r23Host.GetMethod("Shutdown", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
        Thread.Sleep(2000);
        pumped.Overlay.PumpEvents();
        check("Q2 PumpEvents after Shutdown delivers no queued script result",
            pumped.Results == 0, "results=" + pumped.Results);
        check("Q3 nor a queued channel message or latched Ready handler",
            pumped.Messages == 0 && pumped.Events == 0, "messages=" + pumped.Messages + " ready=" + pumped.Events);

        disposed.Overlay.Dispose();
        check("Q4 Dispose after Shutdown delivers no queued script result",
            disposed.Results == 0, "results=" + disposed.Results);

        var script = new R23Answer();
        var request = new R23Answer();
        disposed.Overlay.ExecuteScript("1", script.Take);
        disposed.Overlay.Request("q", "", request.Take);
        Thread.Sleep(1500);
        check("Q5 ExecuteScript and Request on the disposed handle after Shutdown call nothing back",
            script.Count == 0 && request.Count == 0, "script " + script + ", request " + request);
        finish();
    }

    // ---- WO-14: channel names that Object members are called -------------

    internal static void ChannelNames()
    {
        var channel = new ConcurrentQueue<string>();
        var errors = new ConcurrentQueue<string>();
        bool loaded = false, failed = false;
        var overlay = WebOverlays.Create("ChannelNamesProbe", new OverlayOptions { Width = 400, Height = 300 });
        if (overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        overlay.Failed += () => failed = true;
        overlay.PageLoaded += () => loaded = true;
        overlay.ChannelMessage += (c, p) => channel.Enqueue(c + "|" + p);
        overlay.MessageReceived += m => { if (m.StartsWith("onerror:")) errors.Enqueue(m); };
        overlay.LoadHtml(@"<!doctype html><html><body><script>
          window.onerror = function (msg) { window.chrome.webview.postMessage('onerror:' + msg); };
          ['constructor', 'toString', '__proto__'].forEach(function (name) {
            var result = 'ok';
            try {
              var gone = function () { overlay.send('log', 'removed-handler-ran:' + name); };
              overlay.on(name, gone);
              overlay.off(name, gone);
              overlay.on(name, function (p) { overlay.send('log', 'got:' + name + '=' + p); });
            } catch (e) { result = 'threw'; }
            overlay.send('log', 'sub:' + name + '=' + result);
          });
          overlay.on('register', function () {
            overlay.onRequest('toString', function (p) { return 'mine:' + p; });
            overlay.onRequest('__proto__', function (p) { return 'proto:' + p; });
            overlay.send('log', 'registered');
          });
          overlay.send('log', 'ready');
        </script></body></html>");
        wait(() => loaded || failed, 25000);
        check("N0 the page loaded", loaded && !failed, "loaded=" + loaded + " failed=" + failed);
        Thread.Sleep(700);

        Func<string, bool> logged = s => channel.ToArray().Contains("log|" + s);
        Func<string> log = () => string.Join(",", channel.ToArray().Select(e => e.Substring(4)));
        Func<string> seen = () => errors.Count == 0 ? "no page error" : string.Join(" / ", errors.ToArray());

        check("N1 on() and off() for 'constructor', 'toString' and '__proto__' do not throw",
            logged("sub:constructor=ok") && logged("sub:toString=ok") && logged("sub:__proto__=ok"), log());

        overlay.Post("constructor", "1");
        overlay.Post("toString", "2");
        overlay.Post("__proto__", "3");
        wait(() => logged("got:__proto__=3"), 5000);
        Thread.Sleep(300);
        check("N2 and the mod's posts on those names reach the handlers, the removed ones not",
            logged("got:constructor=1") && logged("got:toString=2") && logged("got:__proto__=3")
            && !log().Contains("removed-handler-ran"), log());

        while (errors.TryDequeue(out _)) { }
        overlay.Post("hasOwnProperty", "x");
        Thread.Sleep(1500);
        check("N3 a post on 'hasOwnProperty' with no subscriber raises no window error", errors.Count == 0, seen());

        foreach (string[] item in new[]
        {
            new[] { "N4", "toString", "" },
            new[] { "N5", "constructor", "payload" },
            new[] { "N6", "__proto__", "" },
            new[] { "N7", "hasOwnProperty", "" },
        })
        {
            while (errors.TryDequeue(out _)) { }
            var answer = new R23Answer();
            overlay.Request(item[1], item[2], answer.Take, 20000);
            wait(() => answer.Count > 0, 5000);
            Thread.Sleep(500);
            check(item[0] + " a mod Request on '" + item[1] + "' with no responder answers null at once, with no page error",
                answer.Count == 1 && answer.Value == null && errors.Count == 0, answer + ", " + seen());
        }

        overlay.Post("register", "");
        wait(() => logged("registered"), 5000);
        while (errors.TryDequeue(out _)) { }
        var toString = new R23Answer();
        var proto = new R23Answer();
        var other = new R23Answer();
        overlay.Request("toString", "a", toString.Take, 20000);
        overlay.Request("__proto__", "b", proto.Take, 20000);
        overlay.Request("valueOf", "c", other.Take, 20000);
        wait(() => toString.Count > 0 && proto.Count > 0 && other.Count > 0, 5000);
        Thread.Sleep(500);
        check("N8 onRequest on 'toString' and '__proto__' answers with the function's value, and 'valueOf' beside them answers null with no page error",
            toString.Value == "mine:a" && proto.Value == "proto:b" && other.Count == 1 && other.Value == null && errors.Count == 0,
            "toString " + toString + ", __proto__ " + proto + ", valueOf " + other + ", " + seen());

        overlay.Dispose();
        Thread.Sleep(300);
        finish();
    }

    // ---- WO-15: what of an address a log line carries --------------------

    private static int r23ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static List<string> r23Lines() => Program.AllLog().Concat(Program.AllWarnings()).ToList();

    private static void r23MarkerRow(string label, params string[] wanted)
    {
        List<string> lines = r23Lines();
        string hit = lines.FirstOrDefault(l => wanted.All(l.Contains));
        List<string> leaks = lines.Where(l => l.Contains("MARK")).ToList();
        check(label, hit != null && leaks.Count == 0,
            leaks.Count > 0 ? "a marker is printed: " + leaks[0] : hit ?? "no line with " + string.Join(" + ", wanted)
                + "; lines: " + string.Join(" / ", lines));
    }

    internal static void LogAddresses()
    {
        int port = r23ClosedPort();
        while (port == 0)
            port = r23ClosedPort();
        int closed = r23ClosedPort();
        int offList = r23ClosedPort();
        const string secrets = "user:MARKU@";
        const string tail = "?MARKQ#MARKF";

        var server = new HttpListener();
        server.Prefixes.Add("http://127.0.0.1:" + port + "/");
        server.Start();
        new Thread(() =>
        {
            while (server.IsListening)
            {
                try
                {
                    HttpListenerContext context = server.GetContext();
                    byte[] page = Encoding.UTF8.GetBytes(
                        "<!doctype html><script>overlay.on('go', function (u) { location.href = u; });"
                        + "overlay.send('loaded', location.pathname);</script>start");
                    context.Response.ContentType = "text/html";
                    context.Response.OutputStream.Write(page, 0, page.Length);
                    context.Response.Close();
                }
                catch { if (!server.IsListening) break; }
            }
        }) { IsBackground = true }.Start();

        int loads = 0;
        bool failed = false;
        var overlay = WebOverlays.Create("LogAddressProbe", new OverlayOptions
        {
            Width = 400,
            Height = 300,
            AllowedOrigins = new[] { "http://127.0.0.1:" + closed },
        });
        if (overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        overlay.Failed += () => failed = true;
        overlay.ChannelMessage += (c, p) => { if (c == "loaded") Interlocked.Increment(ref loads); };

        // ---- the mod's Navigate to a port nobody listens on ----
        Program.ClearLog();
        overlay.Navigate("http://" + secrets + "127.0.0.1:" + closed + "/p-mod" + tail);
        wait(() => Program.WarningContains("the page did not load") || failed, 25000);
        Thread.Sleep(500);
        r23MarkerRow("L1 a mod Navigate that fails: the line names the path and the error status, and no marker is printed",
            "the page did not load", "127.0.0.1:" + closed + "/p-mod", "web error status");

        // ---- a page-started navigation to an origin that is not allowed ----
        overlay.Navigate("http://" + secrets + "127.0.0.1:" + port + "/start" + tail);
        wait(() => loads > 0, 25000);
        check("L2 the start page loaded", loads > 0 && !failed, "loads=" + loads);
        Thread.Sleep(500);
        Program.ClearLog();
        overlay.Post("go", "http://" + secrets + "127.0.0.1:" + offList + "/p-off" + tail);
        wait(() => Program.WarningContains("blocked navigation"), 10000);
        Thread.Sleep(1000);
        r23MarkerRow("L3 a page-started navigation to an off-list origin: the blocked line names the path, and no marker is printed",
            "blocked navigation to", "127.0.0.1:" + offList + "/p-off");

        // ---- a page-started navigation that is allowed and fails ----
        Program.ClearLog();
        overlay.Post("go", "http://" + secrets + "127.0.0.1:" + closed + "/p-page" + tail);
        wait(() => Program.WarningContains("the page did not load"), 25000);
        Thread.Sleep(1000);
        r23MarkerRow("L4 a page-started navigation that fails: the line names an address path and the error status, and no marker is printed",
            "the page did not load", "web error status", "127.0.0.1:" + port + "/start");

        // ---- a data: address ----
        Program.ClearLog();
        overlay.Navigate("data:text/html,<p>MARKD</p>");
        wait(() => Program.WarningContains("data:"), 10000);
        Thread.Sleep(1000);
        r23MarkerRow("L5 a Navigate to a data: address: a line says so, and its content is not printed",
            "a data: address");

        overlay.Dispose();
        server.Stop();
        Thread.Sleep(300);
        finish();
    }

    // ---- log-format: the formatter itself, on addresses no navigation is needed for ----

    private static void r23FormatRow(string label, Func<string, string> format, params string[] pairs)
    {
        var wrong = new List<string>();
        for (int i = 0; i + 1 < pairs.Length; i += 2)
        {
            string got;
            try { got = format(pairs[i]); }
            catch (Exception e) { got = "threw " + (e.InnerException ?? e).GetType().Name; }
            if (got != pairs[i + 1])
                wrong.Add("'" + pairs[i] + "' gave '" + (got ?? "null") + "', expected '" + (pairs[i + 1] ?? "null") + "'");
        }
        check(label, wrong.Count == 0,
            wrong.Count == 0 ? (pairs.Length / 2) + " addresses" : string.Join(" / ", wrong));
    }

    internal static void LogFormat()
    {
        MethodInfo of = typeof(WebOverlays).Assembly.GetType("WebOverlay.LogAddress")
            ?.GetMethod("Of", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null,
                new[] { typeof(string) }, null);
        check("LF0 the library has one formatter for addresses in log lines", of != null,
            of == null ? "no WebOverlay.LogAddress.Of(string)" : "found");
        if (of == null)
        {
            finish();
            return;
        }
        Func<string, string> format = address => (string)of.Invoke(null, new object[] { address });

        // The inputs are in LogFormatCases.cs, which the in-game test plugin reads too.
        foreach (LogFormatCases.Row row in LogFormatCases.Exact())
            r23FormatRow(row.Label, format, row.Pairs);

        string[] odd = LogFormatCases.Odd();
        var bad = new List<string>();
        foreach (string address in odd)
        {
            string shown = address.Length > 60 ? address.Substring(0, 60) + "..." : address;
            try
            {
                string got = format(address);
                if (got == null || got.Length > 203 || got.Contains(LogFormatCases.Marker))
                    bad.Add("'" + shown + "' gave '" + (got ?? "null") + "'");
            }
            catch (Exception e)
            {
                bad.Add("'" + shown + "' threw " + (e.InnerException ?? e).GetType().Name);
            }
        }
        check("LF6 " + odd.Length + " malformed or oversized addresses: none throws, none comes back longer than 203"
            + " characters, none prints a secret part", bad.Count == 0,
            bad.Count == 0 ? odd.Length + " addresses" : string.Join(" / ", bad));

        finish();
    }
}
