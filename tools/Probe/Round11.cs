using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using WebOverlay;

// hud-clickthrough: IWebOverlay.SetClickThrough and
// OverlayOptions.ClickThroughWhileGameHoldsMouse (1.13.0), for an interactive
// HUD and, where the rule reaches them, a display-only HUD and a panel.
//
// Nothing here sends input to the operating system. What is asked of Windows
// is a query (GetWindowLongPtr, WindowFromPoint, GetLayeredWindowAttributes,
// a pixel of the screen) or a window message posted to the probe's own
// overlay window (WM_MOUSEMOVE, WM_LBUTTONDOWN). Two things change the
// desktop's foreground window, as the click-through mode does: the panel
// part brings the probe's backdrop to the front, and the last part its
// stand-in game window. The cursor is never moved.
//
// "Click-through" is read the way a click would find it: WindowFromPoint at a
// point inside the window, whose top-level window is either the overlay or
// the backdrop the probe put underneath it. A row that finds a third window
// names it by class, title and process, says whether it stands under or in
// front of the overlay, and lists the windows at the point. One such window
// was there for an interactive HUD in every run that measured it, on the VM
// and on the second machine (runtime 158.0.4370.61): the browser process
// keeps a top-level window of its own at the HUD's place (class
// Chrome_WidgetWin_1, layered, not click-through), at the bottom of the order
// and so under the backdrop. The last part reads the HUD the way a game has
// it, owned by a game window, where that window lies under the game.
//
// The backdrop has a thread of its own that dispatches (Program.cs,
// createProbeWindow). On the probe's main thread, which does not dispatch
// while the mode runs, Windows at times put a window of class 'Ghost' in its
// place, and the click of CT40b found that instead of the backdrop. Measured
// on the second machine in one day: with the backdrop on the main thread 4 of
// 26 runs of the mode met a window that was neither (the row could name it in
// 3 of them, the ghost each time), 3 of the 4 directly after a run of
// shutdown-owner-blocked; with the backdrop on its own thread none of 18 did.
// Why mostly after that mode was not measured.
internal static partial class NewApi
{
    internal static void HudClickThrough() => HudClickThroughProbe.Run();

    private static class HudClickThroughProbe
    {
        private const long LAYERED = 0x00080000;
        private const long TRANSPARENT = 0x00000020;
        private const long NOREDIRECTIONBITMAP = 0x00200000;
        private const long NOACTIVATE = 0x08000000;
        private const long APPWINDOW = 0x00040000;
        private const int GWL_EXSTYLE = -20;
        private const uint WM_MOUSEMOVE = 0x0200;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP = 0x0202;

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetCapture();

        private delegate bool EnumWindowsProc(IntPtr window, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
        private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int max);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int InternalGetWindowText(IntPtr window, System.Text.StringBuilder text, int max);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr window, uint command);

        private const uint GW_HWNDNEXT = 2;
        private const uint GW_OWNER = 4;

        // The stand-in game window of the last part; zero before and after it.
        private static IntPtr gameWindow;

        private sealed class Hud
        {
            internal IWebOverlay Overlay;
            internal string Title;
            internal IntPtr Window;
            internal object WindowObject;
            internal double Dpr = 1;
            internal readonly ConcurrentQueue<string> Messages = new ConcurrentQueue<string>();
            internal int Count(string text)
            {
                int n = 0;
                foreach (string m in Messages)
                    if (m == text)
                        n++;
                return n;
            }
            internal string Last(string prefix)
            {
                string found = null;
                foreach (string m in Messages)
                    if (m.StartsWith(prefix))
                        found = m;
                return found;
            }
        }

        private static string page() =>
            "<!doctype html><html><body style='margin:0;background:transparent'>"
            + "<div id='box' style='position:absolute;left:0;top:0;width:300px;height:200px;background:#0000ff'></div>"
            + "<script>"
            + "var box=document.getElementById('box');"
            + "function say(s){window.chrome.webview.postMessage(s);}"
            + "box.addEventListener('mouseenter',function(){say('enter');});"
            + "box.addEventListener('mouseleave',function(){say('leave');});"
            + "box.addEventListener('mousedown',function(){say('down');});"
            + "box.addEventListener('mouseup',function(){say('up');});"
            + "window.chrome.webview.addEventListener('message',function(e){"
            + "if(e.data==='q')say('state hover='+box.matches(':hover')+' active='+box.matches(':active'));});"
            + "say('dpr='+window.devicePixelRatio);"
            + "</script></body></html>";

        private static Hud open(string title, OverlayOptions options)
        {
            var hud = new Hud { Title = title };
            hud.Overlay = WebOverlays.Create(title, options);
            if (hud.Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
            bool loaded = false, failed = false;
            hud.Overlay.Failed += () => failed = true;
            hud.Overlay.PageLoaded += () => loaded = true;
            hud.Overlay.MessageReceived += m => hud.Messages.Enqueue(m);
            hud.Overlay.LoadHtml(page());
            wait(() => (loaded && hud.Last("dpr=") != null) || failed, 25000);
            string dpr = hud.Last("dpr=");
            if (dpr != null && double.TryParse(dpr.Substring(4), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double d))
                hud.Dpr = d;
            Thread.Sleep(900);
            hud.Window = Program.FindWindowByTitle(title);
            FieldInfo field = hud.Overlay.GetType().GetField("window", BindingFlags.NonPublic | BindingFlags.Instance);
            hud.WindowObject = field?.GetValue(hud.Overlay);
            return hud;
        }

        private static long ex(IntPtr window) => EarlyNative.GetWindowLongPtr(window, GWL_EXSTYLE).ToInt64();

        private static void setEx(IntPtr window, long value) =>
            SetWindowLongPtr(window, GWL_EXSTYLE, new IntPtr(value));

        private static bool has(long style, long bit) => (style & bit) == bit;

        private static string bits(long style) =>
            "0x" + style.ToString("X8") + (has(style, LAYERED) ? " LAYERED" : "")
            + (has(style, TRANSPARENT) ? " TRANSPARENT" : "");

        private static long others(long style) => style & ~(LAYERED | TRANSPARENT);

        /// <summary>A point inside the page's blue box, in screen pixels.</summary>
        private static EarlyNative.POINT pointIn(Hud hud)
        {
            Program.RECTP rect = Program.GetRect(hud.Window);
            return new EarlyNative.POINT
            {
                x = rect.left + (int)Math.Round(80 * hud.Dpr),
                y = rect.top + (int)Math.Round(80 * hud.Dpr),
            };
        }

        private static IntPtr rootAt(EarlyNative.POINT point)
        {
            IntPtr found = EarlyNative.WindowFromPoint(point);
            if (found == IntPtr.Zero)
                return IntPtr.Zero;
            IntPtr root = EarlyNative.GetAncestor(found, EarlyNative.GA_ROOT);
            return root == IntPtr.Zero ? found : root;
        }

        private static string who(IntPtr root, Hud hud, IntPtr backdrop)
        {
            if (root == hud.Window)
                return "the overlay";
            if (root == IntPtr.Zero)
                return "no window";
            if (root == backdrop)
                return "the backdrop";
            if (root == gameWindow)
                return "the game window";
            return "another window " + (isUnder(root, hud) ? "under" : "in front of") + " the overlay, " + describe(root)
                + "; at the point, front first: " + stackAt(pointIn(hud), hud, backdrop);
        }

        /// <summary>
        /// A window by class, title, process, rectangle and extended style, so
        /// a row that met a window it did not expect says which. Nothing here
        /// sends a message: the title is read without asking the window.
        /// </summary>
        private static string describe(IntPtr window)
        {
            var cls = new System.Text.StringBuilder(80);
            GetClassName(window, cls, 80);
            var title = new System.Text.StringBuilder(80);
            InternalGetWindowText(window, title, 80);
            GetWindowThreadProcessId(window, out uint pid);
            string process = "?";
            try { process = Process.GetProcessById((int)pid).ProcessName; }
            catch { }
            Program.RECTP r = Program.GetRect(window);
            return "0x" + window.ToString("X") + " class '" + cls + "' title '" + title + "' of " + process + " (pid " + pid
                + (pid == (uint)Environment.ProcessId ? ", this probe" : "") + ") at " + r.left + "," + r.top + "-" + r.right + "," + r.bottom
                + " ex " + bits(ex(window))
                + (cls.ToString() == "Ghost" ? " (what Windows puts in the place of a top-level window whose thread does not answer)" : "");
        }

        /// <summary>
        /// The visible top-level windows whose rectangle holds the point, in
        /// the order EnumWindows lists them, which is front first. At most six.
        /// </summary>
        private static string stackAt(EarlyNative.POINT point, Hud hud, IntPtr backdrop)
        {
            var parts = new List<string>();
            EnumWindows((w, _) =>
            {
                if (!EarlyNative.IsWindowVisible(w))
                    return true;
                Program.RECTP r = Program.GetRect(w);
                if (point.x < r.left || point.x >= r.right || point.y < r.top || point.y >= r.bottom)
                    return true;
                parts.Add(w == hud.Window ? "the overlay (" + bits(ex(w)) + ")" : w == backdrop ? "the backdrop"
                    : w == gameWindow ? "the game window" : describe(w));
                return parts.Count < 6;
            }, IntPtr.Zero);
            return parts.Count == 0 ? "none" : string.Join(" | ", parts);
        }

        /// <summary>Whether a top-level window stands under the overlay in the order of the windows: GetWindow(GW_HWNDNEXT) from the overlay downwards.</summary>
        private static bool isUnder(IntPtr window, Hud hud)
        {
            IntPtr next = hud.Window;
            for (int i = 0; i < 5000 && next != IntPtr.Zero; i++)
            {
                next = GetWindow(next, GW_HWNDNEXT);
                if (next == window)
                    return true;
            }
            return false;
        }

        // What the last verdict read at the point, so that the text of a row names
        // the window its verdict saw and not one read a moment later. What the text
        // says about that window, and the list after "front first", is read when the
        // text is built.
        private static IntPtr lastRoot;

        private static bool takes(Hud hud) => (lastRoot = rootAt(pointIn(hud))) == hud.Window;

        private static bool passes(Hud hud, IntPtr backdrop) => (lastRoot = rootAt(pointIn(hud))) == backdrop;

        /// <summary>Lays the backdrop under the overlay, covering it, without taking focus.</summary>
        private static void putBackdropUnder(IntPtr backdrop, Hud hud)
        {
            Program.RECTP r = Program.GetRect(hud.Window);
            // Just below the overlay in the z-order, and a little larger.
            SetWindowPos(backdrop, hud.Window, r.left - 40, r.top - 40, r.right - r.left + 80, r.bottom - r.top + 80,
                0x0010 /* SWP_NOACTIVATE */);
            Thread.Sleep(300);
        }

        private static bool settle(Func<bool> condition, int milliseconds = 3000)
        {
            wait(condition, milliseconds);
            // A little longer, so a flip that follows the first answer is seen.
            Thread.Sleep(150);
            return condition();
        }

        private static IntPtr mouseAt(Hud hud, double cssX, double cssY) =>
            (IntPtr)(((int)Math.Round(cssY * hud.Dpr) << 16) | ((int)Math.Round(cssX * hud.Dpr) & 0xFFFF));

        private static string askPage(Hud hud)
        {
            int before = 0;
            foreach (string m in hud.Messages)
                if (m.StartsWith("state "))
                    before++;
            hud.Overlay.Post("q");
            string answer = null;
            wait(() =>
            {
                int n = 0;
                string last = null;
                foreach (string m in hud.Messages)
                    if (m.StartsWith("state "))
                    {
                        n++;
                        last = m;
                    }
                answer = last;
                return n > before;
            }, 3000);
            return answer;
        }

        private static int pressedCounter(Hud hud) =>
            (int)hud.WindowObject.GetType().GetField("mouseButtonsDown", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(hud.WindowObject);

        private static bool onOverlayThread(Action action)
        {
            var done = new ManualResetEventSlim(false);
            hostType().GetMethod("Post", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Action) }, null)
                .Invoke(null, new object[] { (Action)(() => { try { action(); } finally { done.Set(); } }) });
            return done.Wait(5000);
        }

        private static void frames(int count)
        {
            MethodInfo update = hostType().GetMethod("UpdateClickThrough", BindingFlags.NonPublic | BindingFlags.Static);
            for (int i = 0; i < count; i++)
                update.Invoke(null, null);
        }

        private static OverlayOptions hudOptions() => new OverlayOptions
        {
            Transparent = true,
            Interactive = true,
            Width = 700,
            Height = 400,
        };

        private static bool inconclusive;

        internal static void Run()
        {
            IntPtr backdrop = Program.CreateBackdrop();
            Program.SetCursorCaptured(false);

            // ---------------------------------------------------------------
            // A. An interactive HUD that asked for nothing new. ClickThrough-
            // WhenUnfocused is on it, which for a HUD has never done anything
            // and must not start now.
            // ---------------------------------------------------------------
            OverlayOptions plain = hudOptions();
            plain.ClickThroughWhenUnfocused = true;
            Hud hud = open("HudClickThroughA", plain);
            check("CT1 the interactive HUD came up and its window was found",
                hud.Window != IntPtr.Zero && hud.Last("dpr=") != null,
                "window 0x" + hud.Window.ToString("X") + " dpr=" + hud.Dpr);
            if (hud.Window == IntPtr.Zero)
                finish();
            putBackdropUnder(backdrop, hud);
            Program.RECTP area = Program.GetRect(hud.Window);
            Console.WriteLine("INFO the HUD covers " + area.left + "," + area.top + "-" + area.right + "," + area.bottom
                + ", the point used is " + pointIn(hud).x + "," + pointIn(hud).y + ", dpr " + hud.Dpr);

            long start = ex(hud.Window);
            bool startTakes = takes(hud);
            check("CT2 created without WS_EX_LAYERED and without WS_EX_TRANSPARENT, taking the mouse",
                !has(start, LAYERED) && !has(start, TRANSPARENT) && has(start, NOREDIRECTIONBITMAP) && startTakes,
                bits(start) + ", under the point: " + who(lastRoot, hud, backdrop));

            // The picture before anything happens: the blue box and, outside
            // it, the backdrop shining through.
            EarlyNative.POINT inBox = pointIn(hud);
            var outside = new EarlyNative.POINT
            {
                x = area.left + (int)Math.Round(450 * hud.Dpr),
                y = area.top + (int)Math.Round(300 * hud.Dpr),
            };
            bool drawn = isBlue(Program.SampleScreenPublic(inBox.x, inBox.y)) && isGreen(Program.SampleScreenPublic(outside.x, outside.y));
            if (!drawn)
            {
                inconclusive = true;
                Console.WriteLine("INCONCLUSIVE CT-picture: the desktop is not being composited or something covers the HUD ("
                    + Program.DescribeColor(Program.SampleScreenPublic(inBox.x, inBox.y)) + " in the box, "
                    + Program.DescribeColor(Program.SampleScreenPublic(outside.x, outside.y)) + " outside); the picture rows are not judged");
            }

            // The old option does nothing for a HUD, with the cursor held.
            Program.SetCursorCaptured(true);
            Program.SettleClickThrough();
            check("CT3 ClickThroughWhenUnfocused still does nothing for an interactive HUD",
                takes(hud) && ex(hud.Window) == start, bits(ex(hud.Window)));
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();

            // What does the system need to skip a window in hit-testing? Asked
            // of this very window, from outside, and put back.
            setEx(hud.Window, start | TRANSPARENT);
            Thread.Sleep(200);
            bool transparentOnly = passes(hud, backdrop);
            string transparentOnlyWho = who(lastRoot, hud, backdrop);
            setEx(hud.Window, start | TRANSPARENT | LAYERED);
            Thread.Sleep(200);
            bool both = passes(hud, backdrop);
            string bothWho = who(lastRoot, hud, backdrop);
            setEx(hud.Window, start);
            Thread.Sleep(200);
            check("CT4 measured on this window: WS_EX_TRANSPARENT with WS_EX_LAYERED lets the click through, WS_EX_TRANSPARENT alone does not",
                both && !transparentOnly && takes(hud),
                "both bits: " + bothWho + "; transparent alone: " + transparentOnlyWho + "; and back to " + bits(ex(hud.Window)));

            // The switch.
            hud.Overlay.SetClickThrough(true);
            bool nowThrough = settle(() => passes(hud, backdrop));
            long through = ex(hud.Window);
            check("CT5 SetClickThrough(true): the click finds the window below, TRANSPARENT is set, every other bit is as it was",
                nowThrough && has(through, TRANSPARENT) && others(through) == others(start),
                bits(start) + " -> " + bits(through) + ", " + who(lastRoot, hud, backdrop));
            check("CT5b the other bits are exactly the starting ones", (through & ~(LAYERED | TRANSPARENT)) == (start & ~(LAYERED | TRANSPARENT)),
                bits(through & ~(LAYERED | TRANSPARENT)) + " vs " + bits(start & ~(LAYERED | TRANSPARENT)));
            if (!inconclusive)
            {
                bool still = isBlue(Program.SampleScreenPublic(inBox.x, inBox.y)) && isGreen(Program.SampleScreenPublic(outside.x, outside.y));
                check("CT6 the picture is still drawn while it is click-through: the box, and the backdrop through the rest",
                    still, Program.DescribeColor(Program.SampleScreenPublic(inBox.x, inBox.y)) + " in the box, "
                    + Program.DescribeColor(Program.SampleScreenPublic(outside.x, outside.y)) + " outside");
            }
            hud.Overlay.SetClickThrough(false);
            bool back = settle(() => takes(hud));
            long restored = ex(hud.Window);
            check("CT7 SetClickThrough(false): the window takes the mouse again and the style is the starting one, bit for bit",
                back && restored == start, bits(start) + " -> " + bits(restored));
            if (!inconclusive)
            {
                bool still = isBlue(Program.SampleScreenPublic(inBox.x, inBox.y)) && isGreen(Program.SampleScreenPublic(outside.x, outside.y));
                check("CT8 and the picture is still drawn after the round trip",
                    still, Program.DescribeColor(Program.SampleScreenPublic(inBox.x, inBox.y)) + " in the box, "
                    + Program.DescribeColor(Program.SampleScreenPublic(outside.x, outside.y)) + " outside");
            }

            // Pointer state. The page is given a pointer inside its box and a
            // pressed button with posted messages; click-through must make
            // it let go and see the pointer leave.
            PostMessage(hud.Window, WM_MOUSEMOVE, IntPtr.Zero, mouseAt(hud, 80, 80));
            wait(() => hud.Count("enter") > 0, 3000);
            PostMessage(hud.Window, WM_LBUTTONDOWN, (IntPtr)1, mouseAt(hud, 80, 80));
            wait(() => hud.Count("down") > 0, 3000);
            string held = askPage(hud);
            int counterBefore = pressedCounter(hud);
            bool captureBefore = false;
            onOverlayThread(() => captureBefore = GetCapture() == hud.Window);
            int leavesBefore = hud.Count("leave");
            hud.Overlay.SetClickThrough(true);
            bool left = settle(() => hud.Count("leave") > leavesBefore, 3000);
            string released = askPage(hud);
            int counterAfter = pressedCounter(hud);
            bool captureAfter = true;
            onOverlayThread(() => captureAfter = GetCapture() == hud.Window);
            check("CT9 turning click-through on makes the page see the pointer leave and the press end",
                hud.Count("enter") > 0 && hud.Count("down") > 0 && held != null && held.Contains("hover=true") && held.Contains("active=true")
                && left && released != null && released.Contains("hover=false") && released.Contains("active=false"),
                "before: " + held + "; after: " + released + "; leave events " + hud.Count("leave"));
            check("CT9b the library's own press count is back at zero and it holds no capture",
                counterBefore > 0 && counterAfter == 0 && !captureAfter,
                "pressed " + counterBefore + " -> " + counterAfter + "; capture held before: " + captureBefore + ", after: " + captureAfter
                + (captureBefore ? "" : " (a posted press does not obtain the capture; the count is what is shown)"));
            hud.Overlay.SetClickThrough(false);
            settle(() => takes(hud));
            PostMessage(hud.Window, WM_LBUTTONUP, IntPtr.Zero, mouseAt(hud, 80, 80));
            Thread.Sleep(200);

            // Only a change of the wanted state writes. Another party that
            // clears the bit is not corrected until the wish itself changes.
            hud.Overlay.SetClickThrough(true);
            settle(() => passes(hud, backdrop));
            setEx(hud.Window, ex(hud.Window) | APPWINDOW);
            setEx(hud.Window, ex(hud.Window) & ~TRANSPARENT);
            Thread.Sleep(150);
            for (int i = 0; i < 5; i++)
                hud.Overlay.SetClickThrough(true);
            frames(40);
            Thread.Sleep(300);
            long afterOther = ex(hud.Window);
            check("CT10 the same wish again, and 40 frames, write nothing: a bit another party cleared stays cleared",
                !has(afterOther, TRANSPARENT) && has(afterOther, APPWINDOW), bits(afterOther));
            hud.Overlay.SetClickThrough(false);
            settle(() => takes(hud));
            long afterOff = ex(hud.Window);
            hud.Overlay.SetClickThrough(true);
            bool throughAgain = settle(() => passes(hud, backdrop));
            long afterOn = ex(hud.Window);
            check("CT10b a change of the wish writes again, and a bit another party set (WS_EX_APPWINDOW) stays throughout",
                throughAgain && has(afterOn, APPWINDOW) && has(afterOff, APPWINDOW) && has(afterOn, TRANSPARENT) && !has(afterOff, TRANSPARENT),
                "off " + bits(afterOff) + ", on " + bits(afterOn));
            hud.Overlay.SetClickThrough(false);
            settle(() => takes(hud));
            setEx(hud.Window, ex(hud.Window) & ~APPWINDOW);

            // Rapid toggling: the last call wins, and a flood of calls is not
            // a flood of commands.
            Program.ClearLog();
            long queuedBefore = workQueued();
            for (int i = 0; i < 20000; i++)
                hud.Overlay.SetClickThrough(i % 2 == 0);        // ends false
            for (int i = 0; i < 1001; i++)
                hud.Overlay.SetClickThrough(i % 2 == 0);        // ends true
            Thread.Sleep(100);
            bool endsTrue = settle(() => passes(hud, backdrop));
            for (int i = 0; i < 1000; i++)
                hud.Overlay.SetClickThrough(i % 2 == 0);        // ends false
            bool endsFalse = settle(() => takes(hud));
            check("CT11 rapid toggling ends on the last value, both ways, with nothing dropped and nothing logged",
                endsTrue && endsFalse && !Program.LogContains("dropped") && !Program.WarningContains("dropped")
                && !Program.WarningContains("full"),
                "ends true -> " + endsTrue + ", ends false -> " + endsFalse);
            stallOverlayThread(1200);
            long beforeStall = workQueued();
            for (int i = 0; i < 20000; i++)
                hud.Overlay.SetClickThrough(i % 2 == 0);
            hud.Overlay.SetClickThrough(true);
            long queuedDuring = workQueued() - beforeStall;
            Thread.Sleep(1500);
            bool afterStall = settle(() => passes(hud, backdrop), 4000);
            check("CT12 20,001 calls while the overlay thread is busy are one queued command, and the last one is what is applied",
                queuedDuring <= 2 && afterStall && !Program.WarningContains("dropped"),
                "commands queued: " + queuedDuring + ", through afterwards: " + afterStall);
            hud.Overlay.SetClickThrough(false);
            settle(() => takes(hud));
            hud.Overlay.Dispose();
            Thread.Sleep(500);

            // ---------------------------------------------------------------
            // B. The option, driven through the per-frame pass.
            // ---------------------------------------------------------------
            OverlayOptions withOption = hudOptions();
            withOption.ClickThroughWhileGameHoldsMouse = true;
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            hud = open("HudClickThroughB", withOption);
            putBackdropUnder(backdrop, hud);
            long startB = ex(hud.Window);
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            check("CT20 with the cursor free the HUD that asked for ClickThroughWhileGameHoldsMouse takes the mouse",
                takes(hud) && ex(hud.Window) == startB, bits(ex(hud.Window)));
            Program.SetCursorCaptured(true);
            frames(2);
            Thread.Sleep(200);
            check("CT21 one or two frames of a changed answer are not enough (the same settling as the panel's option)",
                takes(hud), "under the point: " + who(lastRoot, hud, backdrop));
            Program.SettleClickThrough();
            bool held2 = settle(() => passes(hud, backdrop));
            check("CT22 the game holds the mouse: the HUD lets it through",
                held2 && has(ex(hud.Window), TRANSPARENT), bits(ex(hud.Window)) + ", " + who(lastRoot, hud, backdrop));
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            bool free2 = settle(() => takes(hud));
            check("CT23 the cursor is free again: the HUD takes the mouse, and the style is the starting one",
                free2 && ex(hud.Window) == startB, bits(ex(hud.Window)));

            // A contested answer leaves it alone, as T9 does for a panel.
            Program.SetCursorCaptured(true);
            Program.SettleClickThrough();
            settle(() => passes(hud, backdrop));
            bool settledThrough = passes(hud, backdrop);
            bool churned = false;
            for (int i = 0; i < 30; i++)
            {
                Program.SetCursorCaptured(i % 2 == 0);
                Program.UpdateClickThrough();
                if (passes(hud, backdrop) != settledThrough)
                    churned = true;
            }
            check("CT24 an answer that alternates every frame leaves the HUD as it was", !churned && settledThrough,
                "settled " + (settledThrough ? "click-through" : "clickable") + ", changed: " + churned);

            // The combination: through while either says so.
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            settle(() => takes(hud));
            hud.Overlay.SetClickThrough(true);
            bool forced = settle(() => passes(hud, backdrop));
            hud.Overlay.SetClickThrough(false);
            bool cleared = settle(() => takes(hud));
            check("CT25 free cursor: SetClickThrough(true) forces the HUD through whatever the cursor does, and (false) takes the force away",
                forced && cleared, "forced -> " + forced + ", cleared -> " + cleared);
            Program.SetCursorCaptured(true);
            Program.SettleClickThrough();
            settle(() => passes(hud, backdrop));
            hud.Overlay.SetClickThrough(true);
            Thread.Sleep(300);
            hud.Overlay.SetClickThrough(false);
            Thread.Sleep(500);
            bool stillByOption = passes(hud, backdrop);
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            bool optionLetGo = settle(() => takes(hud));
            check("CT26 game holding the mouse: SetClickThrough(false) only withdraws the force, the option still decides, and lets go when the cursor frees",
                stillByOption && optionLetGo, "(false) while held -> " + (stillByOption ? "still through" : "clickable") + "; cursor free -> " + (optionLetGo ? "clickable" : "still through"));
            hud.Overlay.SetClickThrough(true);
            settle(() => passes(hud, backdrop));
            Program.SetCursorCaptured(true);
            Program.SettleClickThrough();
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            bool forceHolds = passes(hud, backdrop);
            hud.Overlay.SetClickThrough(false);
            bool forceGone = settle(() => takes(hud));
            check("CT27 a force survives the option going on and off, and ends only with the call",
                forceHolds && forceGone, "held through the cycle: " + forceHolds + ", ended with (false): " + forceGone);

            // The per-frame pass no longer writes a style from the calling
            // thread. With the overlay thread busy the pass returns at once
            // and the style is unchanged; applied once the thread is free. The
            // counterproof is what the old code did: the same cross-thread
            // write from the calling thread, which waits for the thread.
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            settle(() => takes(hud));
            Program.SetCursorCaptured(true);
            stallOverlayThread(1500);
            var timer = Stopwatch.StartNew();
            frames(12);
            long passMs = timer.ElapsedMilliseconds;
            bool unchangedWhileBusy = takes(hud);
            check("CT30 with the overlay thread busy for 1.5 s, twelve per-frame passes that change a HUD's state return at once and write nothing yet",
                passMs < 400 && unchangedWhileBusy, "twelve passes took " + passMs + " ms, still clickable: " + unchangedWhileBusy);
            bool applied = settle(() => passes(hud, backdrop), 5000);
            check("CT31 and the change is applied on the overlay thread once it is free",
                applied, "click-through afterwards: " + applied);
            stallOverlayThread(1200);
            timer.Restart();
            setEx(hud.Window, ex(hud.Window));          // what the old path did, from the calling thread
            long crossMs = timer.ElapsedMilliseconds;
            check("CT32 counterproof: the same style write made from the calling thread waits for the busy overlay thread",
                crossMs > 700, "the write took " + crossMs + " ms against " + passMs + " ms for twelve passes");
            Thread.Sleep(500);
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            settle(() => takes(hud));
            hud.Overlay.Dispose();
            Thread.Sleep(500);

            // ---------------------------------------------------------------
            // C. A wish made before the window exists.
            // ---------------------------------------------------------------
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            warmUp();
            earlyOpen("HudClickThroughEarly", true, false, out Hud early, out long earlyFirst, out int hiddenThrough);
            check("CT40 SetClickThrough(true) right after Create is in place at the first show, and was on the window while it was still hidden",
                has(earlyFirst, TRANSPARENT) && hiddenThrough > 0,
                "at the first show " + bits(earlyFirst) + ", hidden samples with the bit: " + hiddenThrough);
            putBackdropUnder(backdrop, early);
            check("CT40b and the window lets the click through", passes(early, backdrop),
                who(lastRoot, early, backdrop));
            early.Overlay.SetClickThrough(false);
            check("CT40c a later (false) takes it back", settle(() => takes(early)), who(lastRoot, early, backdrop));
            early.Overlay.Dispose();
            Thread.Sleep(500);

            earlyOpen("HudClickThroughEarlyLast", false, true, out Hud last, out long lastFirst, out int lastHidden);
            check("CT41 (true) then (false) before the window exists: the last call wins, nothing is click-through at any time",
                !has(lastFirst, TRANSPARENT) && lastHidden == 0, "at the first show " + bits(lastFirst) + ", hidden samples with the bit: " + lastHidden);
            last.Overlay.Dispose();
            Thread.Sleep(500);

            SetSeam("SimulateLostEarlyClickThrough", true);
            earlyOpen("HudClickThroughEarlyLost", true, false, out Hud lost, out long lostFirst, out int lostHidden);
            SetSeam("SimulateLostEarlyClickThrough", false);
            check("CT42 counterproof, with the early call forgotten (the seam): the window is not click-through at the first show",
                !has(lostFirst, TRANSPARENT) && lostHidden == 0, "at the first show " + bits(lostFirst) + ", hidden samples with the bit: " + lostHidden);
            lost.Overlay.Dispose();
            Thread.Sleep(500);

            // ---------------------------------------------------------------
            // D. A display-only HUD is click-through for good.
            // ---------------------------------------------------------------
            Hud display = open("HudClickThroughDisplay", new OverlayOptions { Transparent = true, Width = 700, Height = 400 });
            putBackdropUnder(backdrop, display);
            long displayStart = ex(display.Window);
            display.Overlay.SetClickThrough(false);
            Thread.Sleep(700);
            bool stays = passes(display, backdrop) && ex(display.Window) == displayStart;
            display.Overlay.SetClickThrough(true);
            Thread.Sleep(500);
            display.Overlay.SetClickThrough(false);
            Thread.Sleep(500);
            check("CT50 a display-only HUD ignores SetClickThrough: click-through created, click-through after (false), (true) and (false), style untouched",
                stays && passes(display, backdrop) && ex(display.Window) == displayStart && has(displayStart, TRANSPARENT) && has(displayStart, LAYERED),
                bits(displayStart) + " -> " + bits(ex(display.Window)));
            display.Overlay.Dispose();
            Thread.Sleep(500);

            // ---------------------------------------------------------------
            // E. A panel: forced through, and combined with its own option.
            // ---------------------------------------------------------------
            bool panelLoaded = false;
            var panel = WebOverlays.Create("HudClickThroughPanel", new OverlayOptions
            {
                Width = 500,
                Height = 400,
                Frame = false,
                Opacity = 0.5,
                RememberBounds = false,
                ClickThroughWhenUnfocused = true,
            });
            if (panel == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
            panel.PageLoaded += () => panelLoaded = true;
            panel.LoadHtml("<!doctype html><html><body style='margin:0;background:#204020'></body></html>");
            wait(() => panelLoaded, 25000);
            panel.SetBounds(220, 220, 500, 400);
            Thread.Sleep(1200);
            IntPtr panelWindow = Program.FindWindowByTitle("HudClickThroughPanel");
            var panelHud = new Hud { Overlay = panel, Title = "HudClickThroughPanel", Window = panelWindow, Dpr = 1 };
            Program.RECTP pr = Program.GetRect(panelWindow);
            SetWindowPos(backdrop, IntPtr.Zero, 150, 150, 900, 700, 0x0010);
            Thread.Sleep(200);
            Program.RaiseWithoutFocus(panelWindow);
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            long panelStart = ex(panelWindow);
            int alphaAsked = Program.LayeredAlpha(panelWindow);
            Func<bool> panelPasses = () => rootAt(new EarlyNative.POINT { x = (pr.left + pr.right) / 2, y = (pr.top + pr.bottom) / 2 }) == backdrop;
            Func<bool> panelTakes = () => rootAt(new EarlyNative.POINT { x = (pr.left + pr.right) / 2, y = (pr.top + pr.bottom) / 2 }) == panelWindow;
            check("CT60 the panel takes the mouse to begin with", panelTakes(), bits(panelStart) + ", alpha " + alphaAsked);

            panel.SetClickThrough(true);
            bool panelForced = settle(panelPasses);
            int alphaThrough = Program.LayeredAlpha(panelWindow);
            check("CT61 SetClickThrough(true) lets the mouse through a panel in front of everything, and the panel keeps its opacity",
                panelForced && has(ex(panelWindow), TRANSPARENT) && has(ex(panelWindow), LAYERED) && alphaThrough == alphaAsked && alphaAsked > 0 && alphaAsked < 255,
                bits(ex(panelWindow)) + ", alpha " + alphaAsked + " -> " + alphaThrough);
            panel.SetClickThrough(false);
            bool panelBack = settle(panelTakes);
            check("CT62 (false) with the cursor free: the panel takes the mouse again and is as it was",
                panelBack && Program.LayeredAlpha(panelWindow) == alphaAsked && !has(ex(panelWindow), TRANSPARENT),
                bits(ex(panelWindow)) + ", alpha " + Program.LayeredAlpha(panelWindow));

            // Its own option: something else in front and the game holding the mouse.
            Program.SetCursorCaptured(true);
            Program.Focus(backdrop);
            Program.RaiseWithoutFocus(panelWindow);
            Program.SettleClickThrough();
            bool byOption = settle(panelPasses);
            panel.SetClickThrough(true);
            Thread.Sleep(300);
            panel.SetClickThrough(false);
            Thread.Sleep(500);
            bool optionStays = panelPasses();
            check("CT63 ClickThroughWhenUnfocused still lets it through while the game holds the mouse, and (false) after a force does not undo that",
                byOption && optionStays, "by option " + byOption + ", after force and (false) " + optionStays);
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            bool optionOff = settle(panelTakes);
            panel.SetClickThrough(true);
            bool forcedFree = settle(panelPasses);
            panel.SetClickThrough(false);
            bool freeAgain = settle(panelTakes);
            check("CT64 cursor free: the option is off, a forced panel is through, and (false) gives the mouse back",
                optionOff && forcedFree && freeAgain, "option off -> " + optionOff + ", forced -> " + forcedFree + ", withdrawn -> " + freeAgain);
            panel.Dispose();
            Thread.Sleep(400);
            Program.DestroyProbeWindow(backdrop);
            Thread.Sleep(300);

            // ---------------------------------------------------------------
            // F. The HUD as a game has it: owned by a game window. In the parts
            // before, the HUDs had no owner and the probe's backdrop stood
            // right under them. An interactive HUD is not alone at its place:
            // the browser process keeps a top-level window of its own there,
            // which is not click-through. A click that goes through the HUD
            // must find the game, not that window.
            // ---------------------------------------------------------------
            gameWindow = Program.CreateBackdrop();
            PropertyInfo gameProperty = hostType().GetProperty("GameWindow", BindingFlags.NonPublic | BindingFlags.Static);
            gameProperty.SetValue(null, gameWindow);
            Program.Focus(gameWindow);
            Hud owned = open("HudClickThroughOwned", hudOptions());
            IntPtr owner = GetWindow(owned.Window, GW_OWNER);
            bool ownedTakes = takes(owned);
            check("CT70 an interactive HUD made while the library knows a game window is owned by it and takes the mouse",
                gameWindow != IntPtr.Zero && owner == gameWindow && ownedTakes,
                "owner: " + (owner == IntPtr.Zero ? "none" : owner == gameWindow ? "the game window" : describe(owner))
                    + ", under the point: " + who(lastRoot, owned, IntPtr.Zero));
            owned.Overlay.SetClickThrough(true);
            bool toGame = settle(() => (lastRoot = rootAt(pointIn(owned))) == gameWindow);
            check("CT71 SetClickThrough(true): the click finds the game window",
                gameWindow != IntPtr.Zero && toGame,
                who(lastRoot, owned, IntPtr.Zero) + "; at the point, front first: " + stackAt(pointIn(owned), owned, IntPtr.Zero));
            owned.Overlay.SetClickThrough(false);
            check("CT72 (false) takes it back", settle(() => takes(owned)), who(lastRoot, owned, IntPtr.Zero));
            owned.Overlay.Dispose();
            Thread.Sleep(500);
            gameProperty.SetValue(null, IntPtr.Zero);
            Program.DestroyProbeWindow(gameWindow);
            Thread.Sleep(300);
            gameWindow = IntPtr.Zero;

            // Not judged: what the click finds when the HUD has no owner and no
            // window of the probe stands under the point. It is the browser's
            // doing, and the reason for the three rows above.
            Hud bare = open("HudClickThroughBare", hudOptions());
            bare.Overlay.SetClickThrough(true);
            settle(() => !takes(bare));
            Console.WriteLine("MEASUREMENT CT73 an interactive HUD without an owner and with no window of the probe under the point, click-through on: the click finds ["
                + who(rootAt(pointIn(bare)), bare, IntPtr.Zero) + "]");
            bare.Overlay.Dispose();
            Thread.Sleep(400);

            if (inconclusive)
            {
                Console.WriteLine(failures == 0 ? "INCONCLUSIVE (no failures; the picture rows were not judged)" : failures + " FAILURES");
                Environment.Exit(failures == 0 ? 4 : 1);
            }
            finish();
        }

        private static long workQueued() =>
            (int)hostType().GetField("workQueued", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);

        private static void SetSeam(string name, bool on) =>
            hostType().GetField(name, BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, on);

        private static bool isBlue(System.Drawing.Color c) => c.B > 200 && c.R < 60 && c.G < 60;

        private static bool isGreen(System.Drawing.Color c) => c.G > 200 && c.R < 60 && c.B < 60;

        /// <summary>
        /// Opens an interactive HUD with the overlay thread held, calls
        /// SetClickThrough(first) and then, when asked, SetClickThrough(false)
        /// before the window can exist, and returns the window's style at the
        /// moment of the first show - read inside VisibilityChanged(true), on the
        /// overlay thread - and how often a thread polling from before Create saw
        /// the bit on the window while it was still hidden.
        /// </summary>
        private static void earlyOpen(string title, bool through, bool thenOff, out Hud hud, out long atFirstShow, out int hiddenSamples)
        {
            long first = -1;
            int hidden = 0;
            bool polling = true;
            stallOverlayThread(1000);
            var poller = new Thread(() =>
            {
                while (polling)
                {
                    IntPtr w = Program.FindWindowByTitle(title);
                    if (w != IntPtr.Zero && !EarlyNative.IsWindowVisible(w))
                    {
                        long s = ex(w);
                        if (has(s, TRANSPARENT) && !EarlyNative.IsWindowVisible(w))
                            Interlocked.Increment(ref hidden);
                    }
                }
            }) { IsBackground = true };
            poller.Start();
            var h = new Hud { Title = title };
            h.Overlay = WebOverlays.Create(title, hudOptions());
            if (h.Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
            bool loaded = false, failed = false;
            h.Overlay.Failed += () => failed = true;
            h.Overlay.PageLoaded += () => loaded = true;
            h.Overlay.MessageReceived += m => h.Messages.Enqueue(m);
            h.Overlay.VisibilityChanged += visible =>
            {
                if (visible && first == -1)
                {
                    IntPtr w = Program.FindWindowByTitle(title);
                    if (w != IntPtr.Zero)
                        first = ex(w);
                }
            };
            h.Overlay.SetClickThrough(through);
            if (thenOff)
                h.Overlay.SetClickThrough(false);
            h.Overlay.LoadHtml(page());
            wait(() => (loaded && h.Last("dpr=") != null) || failed, 25000);
            Thread.Sleep(700);
            polling = false;
            poller.Join();
            string dpr = h.Last("dpr=");
            if (dpr != null && double.TryParse(dpr.Substring(4), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double d))
                h.Dpr = d;
            h.Window = Program.FindWindowByTitle(title);
            FieldInfo field = h.Overlay.GetType().GetField("window", BindingFlags.NonPublic | BindingFlags.Instance);
            h.WindowObject = field?.GetValue(h.Overlay);
            hud = h;
            atFirstShow = first;
            hiddenSamples = hidden;
        }
    }
}

// hud-clickthrough-real: the same switch under the real mouse. This mode sends
// real input (SendInput through Program.SendRealClick, SetCursorPos) and needs
// a desktop that is being composited, so it is written for a person at a
// machine and must not be started from a script. It judges what the posted-
// message mode cannot: that a real click really reaches the window below, that
// the picture is still on screen in every state, and that the real pointer
// resting over the HUD is told it left.
internal static partial class NewApi
{
    internal static void HudClickThroughReal() => HudClickThroughRealProbe.Run();

    private static class HudClickThroughRealProbe
    {
        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        private static int downs;
        private static int enters;
        private static int leaves;

        internal static void Run()
        {
            IntPtr backdrop = Program.CreateBackdrop();
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            bool loaded = false, failed = false;
            var hud = WebOverlays.Create("HudClickThroughReal", new OverlayOptions
            {
                Transparent = true,
                Interactive = true,
                ClickThroughWhileGameHoldsMouse = true,
                Width = 700,
                Height = 400,
            });
            if (hud == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
            hud.Failed += () => failed = true;
            hud.PageLoaded += () => loaded = true;
            hud.MessageReceived += m =>
            {
                if (m == "down") Interlocked.Increment(ref downs);
                else if (m == "enter") Interlocked.Increment(ref enters);
                else if (m == "leave") Interlocked.Increment(ref leaves);
            };
            hud.LoadHtml("<!doctype html><html><body style='margin:0;background:transparent'>"
                + "<div id='box' style='position:absolute;left:0;top:0;width:300px;height:200px;background:#0000ff'></div>"
                + "<script>var b=document.getElementById('box');function s(t){window.chrome.webview.postMessage(t);}"
                + "b.addEventListener('mousedown',function(){s('down');});"
                + "b.addEventListener('mouseenter',function(){s('enter');});"
                + "b.addEventListener('mouseleave',function(){s('leave');});</script></body></html>");
            wait(() => loaded || failed, 25000);
            Thread.Sleep(1500);
            IntPtr window = Program.FindWindowByTitle("HudClickThroughReal");
            check("R1 the HUD came up", loaded && !failed && window != IntPtr.Zero, "window 0x" + window.ToString("X"));
            Program.RECTP r = Program.GetRect(window);
            SetWindowPos(backdrop, window, r.left - 40, r.top - 40, r.right - r.left + 80, r.bottom - r.top + 80, 0x0010);
            Thread.Sleep(300);
            int x = r.left + 80, y = r.top + 80;

            // Free cursor: the page takes the click.
            int before = downs, behind = Program.BackdropClicks;
            Program.SendRealClick(x, y);
            wait(() => downs > before, 3000);
            Program.PumpBackdrop(300);
            check("R2 cursor free: a real click lands on the page, not on the window below",
                downs > before && Program.BackdropClicks == behind, "page " + (downs - before) + ", below " + (Program.BackdropClicks - behind));
            bool shown = picture(r);
            if (!shown)
                Console.WriteLine("INCONCLUSIVE R-picture: the picture is not on screen to begin with; the picture rows are not judged");

            // The real pointer rests over the box; click-through must clear its hover.
            SetCursorPos(x, y);
            wait(() => enters > 0, 3000);
            int leavesBefore = leaves;
            hud.SetClickThrough(true);
            wait(() => leaves > leavesBefore, 3000);
            check("R3 the page was told the resting pointer left when the HUD turned click-through",
                enters > 0 && leaves > leavesBefore, "enters " + enters + ", leaves " + (leaves - leavesBefore));
            Thread.Sleep(400);
            before = downs;
            behind = Program.BackdropClicks;
            Program.SendRealClick(x, y);
            Program.PumpBackdrop(1000);
            check("R4 SetClickThrough(true): a real click lands on the window below and the page does not see it",
                Program.BackdropClicks > behind && downs == before, "below " + (Program.BackdropClicks - behind) + ", page " + (downs - before));
            if (shown)
                check("R5 the picture is still on screen while click-through", picture(r), "box and backdrop sampled");

            hud.SetClickThrough(false);
            Thread.Sleep(500);
            before = downs;
            Program.SendRealClick(x, y);
            wait(() => downs > before, 3000);
            check("R6 SetClickThrough(false): the page takes the click again", downs > before, "page " + (downs - before));
            if (shown)
                check("R7 and the picture is still on screen", picture(r), "box and backdrop sampled");

            // The option, with the game's answer set by hand.
            Program.SetCursorCaptured(true);
            Program.SettleClickThrough();
            Thread.Sleep(300);
            before = downs;
            behind = Program.BackdropClicks;
            Program.SendRealClick(x, y);
            Program.PumpBackdrop(1000);
            check("R8 the game holds the mouse: a real click goes through to the window below",
                Program.BackdropClicks > behind && downs == before, "below " + (Program.BackdropClicks - behind) + ", page " + (downs - before));
            Program.SetCursorCaptured(false);
            Program.SettleClickThrough();
            Thread.Sleep(300);
            before = downs;
            Program.SendRealClick(x, y);
            wait(() => downs > before, 3000);
            check("R9 the cursor is free again: the page takes the click", downs > before, "page " + (downs - before));

            hud.Dispose();
            Program.DestroyProbeWindow(backdrop);
            Thread.Sleep(300);
            finish();
        }

        private static bool picture(Program.RECTP r)
        {
            System.Drawing.Color box = Program.SampleScreenPublic(r.left + 80, r.top + 80);
            System.Drawing.Color rest = Program.SampleScreenPublic(r.left + 450, r.top + 300);
            return box.B > 200 && box.R < 60 && box.G < 60 && rest.G > 200 && rest.R < 60 && rest.B < 60;
        }

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    }
}
