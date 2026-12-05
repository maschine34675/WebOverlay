using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using WebOverlay;

// OverlayOptions.StartHidden (1.13.0), rows 147-155. See Round10.cs for what
// the probe asks of Windows: queries only, no input.
internal static partial class NewApi
{
    /// <summary>
    /// Polls a window by title from before it exists, as fast as a thread can
    /// without sleeping, and remembers whether it was ever there and ever
    /// visible - by IsWindowVisible and by the WS_VISIBLE style bit, which are
    /// different questions for a child of a hidden parent. Anything shown for
    /// a single frame lasts several milliseconds, so a poll this tight sees it.
    /// </summary>
    private sealed class WindowWatcher
    {
        private readonly string title;
        private readonly Thread thread;
        private volatile bool stop;
        internal volatile bool SawWindow;
        internal volatile bool SawVisible;
        internal long Polls;

        internal WindowWatcher(string title)
        {
            this.title = title;
            thread = new Thread(run) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        private void run()
        {
            while (!stop)
            {
                IntPtr window = Program.FindWindowByTitle(title);
                if (window != IntPtr.Zero)
                {
                    SawWindow = true;
                    if (EarlyNative.IsWindowVisible(window)
                        || (EarlyNative.GetWindowLongPtr(window, EarlyNative.GWL_STYLE).ToInt64() & EarlyNative.WS_VISIBLE) != 0)
                        SawVisible = true;
                }
                Polls++;
                Thread.Sleep(0);
            }
        }

        internal void Stop()
        {
            stop = true;
            thread.Join();
        }
    }

    private const string StartHiddenPage = "<!doctype html><html><body style='margin:0;background:#244'><script>"
        + "var frames = 0; (function t() { frames++; requestAnimationFrame(t); })();"
        + "overlay.on('ask', function () { overlay.send('state', document.visibilityState + ',' + frames); });"
        + "overlay.send('hello', document.visibilityState);"
        + "</script></body></html>";

    /// <summary>An overlay and everything it reported, with the time of each thing.</summary>
    private sealed class Watched
    {
        internal IWebOverlay Overlay;
        internal WindowWatcher Watcher;
        internal readonly List<string> Events = new List<string>();
        internal readonly Stopwatch Clock = Stopwatch.StartNew();
        internal volatile bool Loaded, Failed;
        internal string Hello;
        internal string State;
        internal bool VisibleAtReady, VisibleAtLoaded;

        internal void Log(string what) { lock (Events) Events.Add(what); }
        internal int Count(string what) { lock (Events) return Events.FindAll(e => e == what).Count; }
        internal string Sequence() { lock (Events) return string.Join(" ", Events.ToArray()); }

        /// <summary>Asks the page where it is: its visibility state and how many animation frames it has run.</summary>
        internal string Ask()
        {
            State = null;
            Overlay.Post("ask", "");
            wait(() => State != null, 3000);
            return State;
        }
    }

    private static Watched openWatched(string title, OverlayOptions options, Action<Watched> beforeLoad = null)
    {
        var w = new Watched();
        w.Watcher = new WindowWatcher(title);
        w.Overlay = WebOverlays.Create(title, options);
        if (w.Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        IWebOverlay o = w.Overlay;
        o.Failed += () => { w.Failed = true; w.Log("Failed"); };
        o.Ready += () => { w.VisibleAtReady = o.IsVisible; w.Log("Ready"); };
        o.PageLoaded += () => { w.VisibleAtLoaded = o.IsVisible; w.Loaded = true; w.Log("PageLoaded"); };
        o.VisibilityChanged += v => w.Log("Visibility:" + v);
        o.Closed += () => w.Log("Closed");
        o.ChannelMessage += (c, p) =>
        {
            if (c == "hello") w.Hello = p;
            if (c == "state") w.State = p;
        };
        beforeLoad?.Invoke(w);
        o.LoadHtml(StartHiddenPage);
        return w;
    }

    private static void closeWatched(Watched w)
    {
        w.Watcher.Stop();
        w.Overlay.Dispose();
        Thread.Sleep(400);
    }

    private static OverlayOptions hiddenPanel() =>
        new OverlayOptions { Width = 500, Height = 400, Frame = false, RememberBounds = false, StartHidden = true };

    private static int framesOf(string state)
    {
        if (state == null) return -1;
        string[] parts = state.Split(',');
        return parts.Length == 2 && int.TryParse(parts[1], out int n) ? n : -1;
    }

    internal static void StartHidden()
    {
        warmUp();

        // S1-S3: a panel that starts hidden, loads, then is shown.
        Watched a = openWatched("StartHiddenA", hiddenPanel());
        wait(() => a.Loaded || a.Failed, 25000);
        Thread.Sleep(1500);
        check("S1 the window was built and never visible - IsWindowVisible and WS_VISIBLE polled without a break from before Create until after the page loaded",
            a.Watcher.SawWindow && !a.Watcher.SawVisible && !a.Overlay.IsVisible,
            "saw=" + a.Watcher.SawWindow + " visible=" + a.Watcher.SawVisible + " polls=" + a.Watcher.Polls);
        check("S2 Ready and PageLoaded arrive while it is hidden",
            a.Loaded && a.Overlay.IsPageLoaded && a.Count("Ready") == 1 && a.Count("PageLoaded") == 1 && !a.VisibleAtReady && !a.VisibleAtLoaded && !a.Failed,
            a.Sequence());
        check("S3 the page's scripts ran hidden and its first message arrived", a.Hello != null, "hello=" + (a.Hello ?? "<none>"));
        check("S4 nothing was reported for the hidden time: no VisibilityChanged, no Closed",
            a.Count("Visibility:True") == 0 && a.Count("Visibility:False") == 0 && a.Count("Closed") == 0, a.Sequence());

        string hiddenA = a.Ask();
        Thread.Sleep(700);
        string hiddenB = a.Ask();
        Console.WriteLine("INFO hidden page state " + hiddenA + " then " + hiddenB + " (visibilityState,frames)");
        check("S5 a hidden page does not render: it reports itself hidden and runs no animation frames",
            hiddenA != null && hiddenA.StartsWith("hidden") && framesOf(hiddenA) >= 0 && framesOf(hiddenA) == framesOf(hiddenB),
            hiddenA + " -> " + hiddenB);

        VisibilityOutcome? outcome = null;
        a.Overlay.Show(o => outcome = o);
        wait(() => outcome != null, 5000);
        Thread.Sleep(400);
        IntPtr windowA = Program.FindWindowByTitle("StartHiddenA");
        check("S6 Show shows it and answers Applied, with one ordinary VisibilityChanged(true) and no Closed",
            outcome == VisibilityOutcome.Applied && a.Overlay.IsVisible && EarlyNative.IsWindowVisible(windowA)
            && a.Count("Visibility:True") == 1 && a.Count("Visibility:False") == 0 && a.Count("Closed") == 0,
            "outcome=" + outcome + " " + a.Sequence());
        string shownA = a.Ask();
        Thread.Sleep(700);
        string shownB = a.Ask();
        check("S7 once shown the page is visible and renders",
            shownA != null && shownA.StartsWith("visible") && framesOf(shownB) > framesOf(shownA) && framesOf(shownA) >= 0,
            shownA + " -> " + shownB);

        VisibilityOutcome? again = null;
        a.Overlay.Show(o => again = o);
        wait(() => again != null, 3000);
        check("S8 a second Show answers AlreadyThere and reports nothing", again == VisibilityOutcome.AlreadyThere
            && a.Count("Visibility:True") == 1, "again=" + again);

        a.Overlay.Toggle();
        wait(() => !a.Overlay.IsVisible, 3000);
        Thread.Sleep(300);
        bool hiddenByToggle = !EarlyNative.IsWindowVisible(windowA) && a.Count("Visibility:False") == 1 && a.Count("Closed") == 1;
        a.Overlay.Toggle();
        wait(() => a.Overlay.IsVisible, 3000);
        Thread.Sleep(300);
        check("S9 Toggle hides it and shows it again, each a normal transition",
            hiddenByToggle && EarlyNative.IsWindowVisible(windowA) && a.Count("Visibility:True") == 2, a.Sequence());
        closeWatched(a);

        // S10: Toggle is the first thing that ever happens: it shows.
        Watched t = openWatched("StartHiddenToggle", hiddenPanel());
        wait(() => t.Loaded || t.Failed, 25000);
        Thread.Sleep(500);
        bool neverBefore = !t.Watcher.SawVisible;
        t.Overlay.Toggle();
        wait(() => t.Overlay.IsVisible, 5000);
        Thread.Sleep(300);
        check("S10 Toggle as the first call shows a hidden-start overlay",
            neverBefore && t.Overlay.IsVisible && EarlyNative.IsWindowVisible(Program.FindWindowByTitle("StartHiddenToggle"))
            && t.Count("Visibility:True") == 1, t.Sequence());
        closeWatched(t);

        // S11: a Show made before the browser view exists is honoured.
        Watched early = openWatched("StartHiddenShowEarly", hiddenPanel(), w => w.Overlay.Show());
        wait(() => early.Loaded || early.Failed, 25000);
        Thread.Sleep(500);
        check("S11 a Show right after Create wins over StartHidden and shows once",
            early.Overlay.IsVisible && early.Count("Visibility:True") == 1 && early.Count("Closed") == 0, early.Sequence());
        closeWatched(early);

        // S12: a Hide in the same gap is already met; nothing is ever visible.
        VisibilityOutcome? hideOutcome = null;
        Watched hideGap = openWatched("StartHiddenHideEarly", hiddenPanel(), w => w.Overlay.Hide(o => hideOutcome = o));
        wait(() => hideGap.Loaded || hideGap.Failed, 25000);
        Thread.Sleep(800);
        check("S12 a Hide right after Create answers AlreadyThere and nothing is ever visible",
            hideOutcome == VisibilityOutcome.AlreadyThere && !hideGap.Watcher.SawVisible && hideGap.Count("Closed") == 0,
            "outcome=" + hideOutcome + " visible=" + hideGap.Watcher.SawVisible + " " + hideGap.Sequence());
        closeWatched(hideGap);

        // S13: counterproof for the watcher - the same page without
        // StartHidden is seen visible.
        Watched control = openWatched("StartHiddenControl",
            new OverlayOptions { Width = 500, Height = 400, Frame = false, RememberBounds = false });
        wait(() => control.Loaded || control.Failed, 25000);
        Thread.Sleep(800);
        check("S13 counterproof: without StartHidden the same watcher sees the window visible",
            control.Watcher.SawVisible && control.Overlay.IsVisible && control.Count("Visibility:True") == 1,
            "visible=" + control.Watcher.SawVisible + " " + control.Sequence());
        closeWatched(control);

        // S14: disposed while hidden - silent.
        Watched quiet = openWatched("StartHiddenDispose", hiddenPanel());
        wait(() => quiet.Loaded || quiet.Failed, 25000);
        Thread.Sleep(300);
        quiet.Overlay.Dispose();
        Thread.Sleep(600);
        check("S14 disposing a hidden-start overlay that was never shown reports no visibility change and no Closed",
            quiet.Count("Visibility:True") == 0 && quiet.Count("Visibility:False") == 0 && quiet.Count("Closed") == 0
            && !quiet.Watcher.SawVisible, quiet.Sequence());
        quiet.Watcher.Stop();

        // S15: RememberBounds - the first Show still takes the remembered spot.
        rememberedSpot();

        // S16: a transparent interactive HUD (the composition path) and the
        // second browser that a windowed overlay needs while it is up.
        Watched hud = openWatched("StartHiddenHud", new OverlayOptions
        {
            Transparent = true,
            Interactive = true,
            Width = 600,
            Height = 400,
            StartHidden = true,
        });
        wait(() => hud.Loaded || hud.Failed, 25000);
        Thread.Sleep(1200);
        check("S16 an interactive HUD starts hidden, loads hidden and is never visible",
            hud.Loaded && !hud.Failed && !hud.Watcher.SawVisible && !hud.Overlay.IsVisible
            && !hud.VisibleAtReady && !hud.VisibleAtLoaded && hud.Hello != null && hud.Count("Visibility:True") == 0,
            "visible=" + hud.Watcher.SawVisible + " hello=" + hud.Hello + " " + hud.Sequence());
        string hudHiddenA = hud.Ask();
        Thread.Sleep(700);
        string hudHiddenB = hud.Ask();
        Console.WriteLine("INFO hidden HUD state " + hudHiddenA + " then " + hudHiddenB);
        check("S16b a hidden composed HUD does not render either: hidden, and no animation frames",
            hudHiddenA != null && hudHiddenA.StartsWith("hidden") && framesOf(hudHiddenA) >= 0 && framesOf(hudHiddenA) == framesOf(hudHiddenB),
            hudHiddenA + " -> " + hudHiddenB);
        VisibilityOutcome? hudOutcome = null;
        hud.Overlay.Show(o => hudOutcome = o);
        wait(() => hudOutcome != null, 5000);
        Thread.Sleep(500);
        string hudState = hud.Ask();
        check("S17 and Show shows it", hudOutcome == VisibilityOutcome.Applied && hud.Overlay.IsVisible
            && EarlyNative.IsWindowVisible(Program.FindWindowByTitle("StartHiddenHud"))
            && hudState != null && hudState.StartsWith("visible"), "outcome=" + hudOutcome + " state=" + hudState);

        // The HUD is alive and composed, so a windowed overlay now gets the
        // library's second browser.
        Watched second = openWatched("StartHiddenSecond", hiddenPanel());
        wait(() => second.Loaded || second.Failed, 30000);
        Thread.Sleep(1000);
        check("S18 beside a live HUD, in the second browser, a hidden-start panel loads hidden and is never visible",
            second.Loaded && !second.Failed && !second.Watcher.SawVisible && !second.VisibleAtLoaded && second.Hello != null,
            "visible=" + second.Watcher.SawVisible + " " + second.Sequence());
        VisibilityOutcome? secondOutcome = null;
        second.Overlay.Show(o => secondOutcome = o);
        wait(() => secondOutcome != null, 5000);
        Thread.Sleep(400);
        check("S19 and Show shows it there too", secondOutcome == VisibilityOutcome.Applied && second.Overlay.IsVisible
            && EarlyNative.IsWindowVisible(Program.FindWindowByTitle("StartHiddenSecond")), "outcome=" + secondOutcome);
        closeWatched(second);
        closeWatched(hud);
        finish();
    }

    /// <summary>S15, in its own method for the reflection it needs.</summary>
    private static void rememberedSpot()
    {
        Type store = typeof(WebOverlays).Assembly.GetType("WebOverlay.BoundsStore");
        Type stored = store.GetNestedType("StoredBounds", BindingFlags.NonPublic);
        MethodInfo save = store.GetMethod("Save", BindingFlags.NonPublic | BindingFlags.Static);
        object bounds = Activator.CreateInstance(stored);
        stored.GetField("X").SetValue(bounds, 321);
        stored.GetField("Y").SetValue(bounds, 123);
        stored.GetField("Width").SetValue(bounds, 480);
        stored.GetField("Height").SetValue(bounds, 360);
        save.Invoke(null, new[] { "StartHiddenProbe/spot", bounds });

        Watched w = openWatched("StartHiddenSpot", new OverlayOptions
        {
            Width = 500,
            Height = 400,
            Frame = false,
            RememberBounds = true,
            PersistenceKey = "StartHiddenProbe/spot",
            StartHidden = true,
        });
        wait(() => w.Loaded || w.Failed, 25000);
        Thread.Sleep(500);
        w.Overlay.Show();
        wait(() => w.Overlay.IsVisible, 5000);
        Thread.Sleep(500);
        Program.RECTP rect = Program.GetRect(Program.FindWindowByTitle("StartHiddenSpot"));
        check("S15 with RememberBounds the first Show opens at the remembered spot, not the default",
            rect.left == 321 && rect.top == 123 && rectWidth(rect) == 480 && rectHeight(rect) == 360, describeRect(rect));
        closeWatched(w);
    }
}
