using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using WebOverlay;

// cursor-churn: the mouse cursor of an interactive HUD while the page changes
// its CSS image cursor faster than the browser keeps the handles it names
// alive. In visual hosting the browser cannot set the cursor itself: it
// announces a change (CursorChanged), names an HCURSOR with get_Cursor and the
// window sets it. The browser frees that handle when it announces the next
// one, and for a while it can go on naming a freed one. Rows 340 and up of
// docs/FAULT-TESTS.md.
//
//   Probe.exe cursor-churn               every row that needs no real input, one line per row with a
//                                        stable id and PASS, FAIL or MEASUREMENT plus the numbers;
//                                        the exit code is the number of failed rows
//   Probe.exe cursor-churn win32         rows CC1-CC5, the Win32 facts the library's liveness test
//                                        rests on, with cursors the probe creates itself
//   Probe.exe cursor-churn freed         rows CC12-CC16, a freed handle the browser still names, alone
//   Probe.exe cursor-churn capture       rows CC25 and CC26, the cursor while the mouse capture is held and the pointer is outside
//   Probe.exe cursor-churn walk [--seconds 180] [--seed 31] [--no-freeze] [--old-sequence] [--no-recovery] [--bg-image]
//                                        the random walk of row CC15, longer, one line of numbers
//   Probe.exe cursor-churn recovery [--leg-seconds 240] [--rest-attempts 12]
//                                        rows CC27-CC48, the recovery from a browser that goes on naming a freed cursor
//
// No input of any kind is sent. A move is a WM_MOUSEMOVE posted to the probe's
// own overlay window, forwarded to the browser exactly as a real one is; what
// WM_SETCURSOR would set is read on the overlay thread, where SendMessage runs
// the window procedure directly and GetCursor afterwards is the cursor that
// thread has. The system's own WM_MOUSELEAVE is swallowed in a wrapper of the
// window procedure (the real pointer is not over the window, so the system
// would post one after every posted move, which no real pointer does).
//
// cursor-churn-real is the same page under the real pointer (SetCursorPos,
// GetCursorInfo sampled from a second thread). It refuses to run without
// --yes-real-input and is written for a person at a desktop; do not start it
// from a script:
//
//   Probe.exe cursor-churn-real --yes-real-input [--harvest 150] [--lifecycle 15] [--capture 10]
//                                [--clicks [--one-in 12] [--hold-min 3] [--hold-max 24]] [--bg-image] [--no-recovery]
//
// --clicks makes the harvest press the real left button (SendInput) now and then: with probability 1 in --one-in per
// tick on an image region it presses, holds it for --hold-min to --hold-max ticks (16 ms each), lets it go and takes the
// next region in the same tick, which is the order that provokes the browser's stuck cursor. The page then swaps the two
// image cursors while an image box is pressed (:active). --bg-image gives the plain page area image A as its cursor, so
// that every cursor is an image. --no-recovery creates the HUD with RecoverStuckCursor off (the counterproof). The
// page counts mouseleave and mouseenter on its root element, which is what a nudge of the library looks like to it.
//
// --capture N is the captured drag of rows CCR8 and CCR9: it presses and releases the real left button (SendInput), N
// times, and given alone it is the only part that runs.
//
// The mode reaches the library by reflection only and tolerates members that
// an older build does not have (the counters and the copy of the change), so
// the same probe runs against a build from before the change with only the
// DLL swapped. The rows that ask for the change then fail, which is what the
// counterproof is.
internal static partial class NewApi
{
    internal static void CursorChurn(string[] args) => CursorChurnProbe.Run(args);

    internal static void CursorChurnReal(string[] args) => CursorChurnProbe.RunReal(args);

    private static class CursorChurnProbe
    {
        private const uint WM_MOUSEMOVE = 0x0200;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_SETCURSOR = 0x0020;
        private const uint WM_MOUSELEAVE = 0x02A3;
        private const int HTCLIENT = 1;
        private const int HTCAPTION = 2;
        private const int IDC_ARROW = 32512;
        private const int IDC_HAND = 32649;
        private const int IDC_CROSS = 32515;
        private const long OwnLeave = 0x22;

        // CSS pixels in the page; the page reports devicePixelRatio and the
        // client coordinates of a posted move are CSS pixels times that.
        private static readonly int[] BoxA = { 20, 20, 120, 80 };
        private static readonly int[] BoxB = { 160, 20, 120, 80 };
        private static readonly int[] BoxHand = { 300, 20, 120, 80 };
        private static readonly int[] BoxNone = { 440, 20, 120, 80 };
        private static readonly int[] BoxGhost = { 20, 200, 120, 80 };
        private static readonly int[] BoxP = { 300, 200, 120, 80 };
        private const int HotAX = 2, HotAY = 2, HotBX = 7, HotBY = 6, Size = 32;

        private enum Kind { Null, Arrow, Hand, A, B, Other, Dead }

        private static IntPtr window, composition, arrowH, handH;
        private static object windowObject;
        private static IWebOverlay overlay;
        private static double scale = 1.0;
        private static int failedRows, inconclusiveRows;
        private static bool realMode;
        private static bool clickMode, bgImage, noRecovery;
        private static int clickOneIn = 12, clickHoldMin = 3, clickHoldMax = 24;
        // What the page reports about its root element (message "pe=leaves,enters,leavesWithAButtonDown"): the
        // browser sees a nudge of the library as one mouseleave and one mouseenter there.
        private static long pageLeaves, pageEnters, pageLeavesWithButtons;
        private static readonly Stopwatch clock = Stopwatch.StartNew();
        private static readonly Dictionary<IntPtr, Kind> known = new Dictionary<IntPtr, Kind>();

        // ---- rows ------------------------------------------------------------

        private static void row(string id, string verdict, string text, string detail)
        {
            if (verdict == "FAIL")
                failedRows++;
            else if (verdict == "INCONCLUSIVE")
                inconclusiveRows++;
            Console.WriteLine(verdict + " " + id + " " + text + " [" + detail + "]");
        }

        private static void row(string id, bool passed, string text, string detail) =>
            row(id, passed ? "PASS" : "FAIL", text, detail);

        // ---- the page --------------------------------------------------------

        private static string pageHtml()
        {
            string a = png(Color.FromArgb(230, 40, 40), HotAX, HotAY);
            string b = png(Color.FromArgb(40, 90, 230), HotBX, HotBY);
            string clickStyle = clickMode
                ? "<style>#imga:active{cursor:url(data:image/png;base64," + b + ") " + HotBX + " " + HotBY + ",auto !important}"
                    + "#imgb:active{cursor:url(data:image/png;base64," + a + ") " + HotAX + " " + HotAY + ",auto !important}</style>"
                : "";
            string bodyCursor = bgImage ? ";cursor:url(data:image/png;base64," + a + ") " + HotAX + " " + HotAY + ",auto" : "";
            return "<!doctype html><html><body style='margin:0;height:100vh;overflow:hidden;background:rgba(30,30,30,0.5)" + bodyCursor + "'>"
                + clickStyle
                + box("imga", BoxA, "cursor:url(data:image/png;base64," + a + ") " + HotAX + " " + HotAY + ",auto")
                + box("imgb", BoxB, "cursor:url(data:image/png;base64," + b + ") " + HotBX + " " + HotBY + ",auto")
                + box("hand", BoxHand, "cursor:pointer")
                + box("none", BoxNone, "cursor:none")
                + box("ghost", BoxGhost, "cursor:url(data:image/png;base64," + transparentPng() + ") 0 0,auto")
                + "<script>window.chrome.webview.postMessage('dpr=' + window.devicePixelRatio);"
                + "(function(){var l=0,e=0,b=0,r=document.documentElement;"
                + "function s(){window.chrome.webview.postMessage('pe='+l+','+e+','+b);}"
                + "r.addEventListener('mouseleave',function(ev){l++;if(ev.buttons!==0)b++;s();});"
                + "r.addEventListener('mouseenter',function(){e++;s();});document.addEventListener('mousemove',function(ev){if(window.__pm){window.chrome.webview.postMessage('pm='+ev.clientX+','+ev.clientY);}});})();</script></body></html>";
        }

        private static string box(string id, int[] r, string style) =>
            "<div id='" + id + "' style='position:absolute;left:" + r[0] + "px;top:" + r[1] + "px;width:" + r[2]
            + "px;height:" + r[3] + "px;background:#3a6a8a;" + style + "'></div>";

        private static string png(Color body, int hx, int hy)
        {
            using (var bitmap = new Bitmap(Size, Size, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bitmap))
                {
                    g.Clear(Color.Transparent);
                    using (var brush = new SolidBrush(body))
                        g.FillEllipse(brush, 2, 2, Size - 4, Size - 4);
                    g.FillRectangle(Brushes.White, hx - 1, hy - 1, 3, 3);
                }
                using (var stream = new MemoryStream())
                {
                    bitmap.Save(stream, ImageFormat.Png);
                    return Convert.ToBase64String(stream.ToArray());
                }
            }
        }

        private static string transparentPng()
        {
            using (var bitmap = new Bitmap(Size, Size, PixelFormat.Format32bppArgb))
            using (var stream = new MemoryStream())
            {
                using (Graphics g = Graphics.FromImage(bitmap))
                    g.Clear(Color.Transparent);
                bitmap.Save(stream, ImageFormat.Png);
                return Convert.ToBase64String(stream.ToArray());
            }
        }

        // ---- set-up ----------------------------------------------------------

        private static bool bringUp(string title)
        {
            var options = new OverlayOptions { Transparent = true, Interactive = true, Width = 600, Height = 340 };
            // Absent in a build from before the recovery: the probe then runs against it unchanged.
            typeof(OverlayOptions).GetProperty("RecoverStuckCursor")?.SetValue(options, !noRecovery);
            overlay = WebOverlays.Create(title, options);
            if (overlay == null)
            {
                Console.WriteLine("FAIL create returned null");
                return false;
            }
            bool loaded = false, failed = false;
            double dpr = 0;
            Interlocked.Exchange(ref pageLeaves, 0);
            Interlocked.Exchange(ref pageEnters, 0);
            Interlocked.Exchange(ref pageLeavesWithButtons, 0);
            overlay.Failed += () => failed = true;
            overlay.PageLoaded += () => loaded = true;
            overlay.MessageReceived += m =>
            {
                if (m.StartsWith("dpr=") && double.TryParse(m.Substring(4), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double d))
                    dpr = d;
                else if (m.StartsWith("pm=")) { string[] q = m.Substring(3).Split(','); if (q.Length == 2 && double.TryParse(q[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double px) && double.TryParse(q[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double py)) { lastPmX = px; lastPmY = py; } }
                else if (m.StartsWith("pe="))
                {
                    string[] parts = m.Substring(3).Split(',');
                    if (parts.Length == 3 && long.TryParse(parts[0], out long l) && long.TryParse(parts[1], out long e) && long.TryParse(parts[2], out long b))
                    {
                        Interlocked.Exchange(ref pageLeaves, l);
                        Interlocked.Exchange(ref pageEnters, e);
                        Interlocked.Exchange(ref pageLeavesWithButtons, b);
                    }
                }
            };
            overlay.LoadHtml(pageHtml());
            wait(() => (loaded && dpr > 0) || failed, 25000);
            if (!loaded || failed || dpr <= 0)
            {
                Console.WriteLine("FAIL the HUD did not come up (loaded=" + loaded + " failed=" + failed + " dpr=" + dpr + ")");
                return false;
            }
            scale = dpr;
            Thread.Sleep(800);
            window = Program.FindWindowByTitle(title);
            if (window == IntPtr.Zero)
            {
                Console.WriteLine("FAIL the overlay window was not found");
                return false;
            }
            // The handle holds the window object, the window object the
            // composition controller: the private fields a consumer reads.
            windowObject = overlay.GetType().GetField("window", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(overlay);
            FieldInfo cf = windowObject?.GetType().GetField("compositionController", BindingFlags.NonPublic | BindingFlags.Instance);
            composition = cf == null ? IntPtr.Zero : (IntPtr)cf.GetValue(windowObject);
            if (composition == IntPtr.Zero)
            {
                Console.WriteLine("FAIL no composition controller");
                return false;
            }
            onOverlayThread(() =>
            {
                arrowH = LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW);
                handH = LoadCursor(IntPtr.Zero, (IntPtr)IDC_HAND);
            });
            if (!realMode)
                installSubclass();
            return true;
        }

        // CC24: closing the overlay destroys the library's copy even when it is the thread's cursor, and leaves the thread's
        // cursor no destroyed object. The thread is the shared overlay thread, which outlives the overlay.
        private static void closeRow()
        {
            FieldInfo copyField = windowObject?.GetType().GetField("cursorCopy", BindingFlags.NonPublic | BindingFlags.Instance);
            if (copyField == null)
            {
                row("CC24", "FAIL", "closing the overlay while the library's copy is the thread's cursor leaves no destroyed cursor selected", "this build keeps no copy");
                tearDown();
                return;
            }
            IntPtr copy = IntPtr.Zero;
            bool shown = false;
            onOverlayThread(() => { SetCursor(handH); });
            announceAndRead(out IntPtr _, out bool ran);
            onOverlayThread(() =>
            {
                copy = (IntPtr)copyField.GetValue(windowObject);
                if (copy != IntPtr.Zero)
                {
                    SetCursor(copy);
                    shown = GetCursor() == copy;
                }
            });
            tearDown();
            Thread.Sleep(300);
            IntPtr after = IntPtr.Zero;
            bool alive = true;
            onOverlayThread(() => { after = GetCursor(); alive = info(copy).Alive; });
            row("CC24", ran && shown && !alive && after != copy,
                "closing the overlay while the library's copy is the thread's cursor: the copy is destroyed and the thread's cursor is not left on it (a destroyed cursor that stays selected keeps its object until another SetCursor on that thread)",
                "copy " + h(copy) + " shown " + shown + ", after the close it is " + (alive ? "alive" : "gone") + " and the thread's cursor is " + (after == copy ? "still the copy" : h(after) + " (" + resolveName(after) + ")"));
        }

        private static void tearDown()
        {
            try { overlay?.Dispose(); } catch { }
            Thread.Sleep(400);
        }

        // The wrapper of the window procedure, on the overlay thread. It swallows the system's own WM_MOUSELEAVE
        // (the real pointer is elsewhere, so the system would post one after every posted move) and lets through
        // only those the probe posts itself (lParam == OwnLeave). With OldSequence set it also runs, before the
        // library sees WM_SETCURSOR, the sequence 1.13.0 ran itself: if the thread's cursor is the handle the
        // browser names, set NULL first, then set the handle.
        private static WndProcDelegate subclass;
        private static IntPtr subclassOld;
        private static volatile bool oldSequence;
        private static long leavesSwallowed, oldClears;

        private static void installSubclass()
        {
            onOverlayThread(() =>
            {
                subclassOld = GetWindowLongPtr(window, -4);
                subclass = (hwnd, msg, wp, lpar) =>
                {
                    if (msg == WM_MOUSELEAVE && lpar.ToInt64() != OwnLeave)
                    {
                        Interlocked.Increment(ref leavesSwallowed);
                        return IntPtr.Zero;
                    }
                    if (msg == WM_SETCURSOR && oldSequence && (lpar.ToInt64() & 0xFFFF) == HTCLIENT)
                    {
                        int hr = slot<GetPointer>(7)(composition, out IntPtr named);
                        if (hr == 0 && named != IntPtr.Zero)
                        {
                            if (GetCursor() == named)
                            {
                                SetCursor(IntPtr.Zero);
                                Interlocked.Increment(ref oldClears);
                            }
                            SetCursor(named);
                        }
                    }
                    return CallWindowProc(subclassOld, hwnd, msg, wp, lpar);
                };
                SetWindowLongPtr(window, -4, Marshal.GetFunctionPointerForDelegate(subclass));
            });
        }

        private static bool onOverlayThread(Action action)
        {
            var done = new ManualResetEventSlim(false);
            Exception failure = null;
            MethodInfo post = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost")
                .GetMethod("Post", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Action) }, null);
            post.Invoke(null, new object[]
            {
                (Action)(() =>
                {
                    try { action(); }
                    catch (Exception ex) { failure = ex; }
                    finally { done.Set(); }
                }),
            });
            if (!done.Wait(5000))
            {
                Console.WriteLine("WARN the overlay thread did not run the probe's work within five seconds");
                return false;
            }
            if (failure != null)
                throw new InvalidOperationException("work on the overlay thread failed", failure);
            return true;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetPointer(IntPtr self, out IntPtr value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetUInt(IntPtr self, out uint value);

        // ICoreWebView2CompositionController: SendPointerInput 6, get_Cursor 7, get_SystemCursorId 8 (counted from
        // the header). The probe's own binding, not the library's.
        private static T slot<T>(int index) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(composition);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, index * IntPtr.Size), typeof(T)) as T;
        }

        // Private members of the window object, -1 when this build does not have them.
        private static int privateInt(string name)
        {
            FieldInfo f = windowObject?.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            return f == null ? -1 : (int)f.GetValue(windowObject);
        }

        private static int changes() => privateInt("cursorChanges");

        // The library's nudge counter: -1 in a build from before the recovery.
        private static int nudges() => privateInt("cursorNudges");

        // Switches the recovery on the live window (its options object is the window's own copy). False when this
        // build has no such option.
        private static bool setRecover(bool on)
        {
            object options = windowObject?.GetType().GetField("options", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(windowObject);
            PropertyInfo p = typeof(OverlayOptions).GetProperty("RecoverStuckCursor");
            if (options == null || p == null)
                return false;
            p.SetValue(options, on);
            return true;
        }

        private static long ms(long ticks) => ticks * 1000 / Stopwatch.Frequency;

        private static double msF(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        private static string f(double v) => double.IsNaN(v) ? "n/a" : v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

        private static string h(IntPtr p) => "0x" + p.ToString("X");

        // ---- moves -----------------------------------------------------------

        private static IntPtr lp(int x, int y) => (IntPtr)((y << 16) | (x & 0xFFFF));

        private static void moveIn(int[] box, int n)
        {
            int x = (int)Math.Round((box[0] + box[2] / 2.0 + (n % 5) * 3 - 6) * scale);
            int y = (int)Math.Round((box[1] + box[3] / 2.0 + (n % 3) * 2 - 2) * scale);
            PostMessage(window, WM_MOUSEMOVE, IntPtr.Zero, lp(x, y));
        }

        private static int[] boxOf(Kind k) => k == Kind.A ? BoxA : k == Kind.B ? BoxB : BoxP;

        private static void sleepUntil(long target)
        {
            while (true)
            {
                long left = target - Stopwatch.GetTimestamp();
                if (left <= 0)
                    return;
                if (msF(left) > 2.5)
                    Thread.Sleep(1);
                else
                    Thread.SpinWait(200);
            }
        }

        // The pointer rests on the plain page until the browser says arrow (or 1.5 s pass).
        private static void park(int ms = 1500)
        {
            long end = Stopwatch.GetTimestamp() + Stopwatch.Frequency * ms / 1000;
            for (int i = 0; Stopwatch.GetTimestamp() < end; i++)
            {
                moveIn(BoxP, i);
                Thread.Sleep(16);
            }
        }

        // ---- shared with the shutdown rows of Round21 ---------------------------------------------------------

        // Whether a cursor handle still exists (GetIconInfo succeeds on it).
        internal static bool IconAlive(IntPtr cursor) => info(cursor).Alive;

        // Points this class at an interactive HUD of another mode and stages the library's own copy of a freed
        // cursor image as the overlay thread's cursor (the staging of rows CC14 and CC24). False, with the reason in
        // detail, when the HUD or the build does not allow it or the copy is not the thread's cursor afterwards.
        internal static bool StageCopy(IWebOverlay hud, out IntPtr copy, out string detail)
        {
            copy = IntPtr.Zero;
            overlay = hud;
            windowObject = hud.GetType().GetField("window", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(hud);
            if (windowObject == null)
            {
                detail = "the HUD has no window object";
                return false;
            }
            FieldInfo windowField = windowObject.GetType().GetField("window", BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo controllerField = windowObject.GetType().GetField("compositionController", BindingFlags.NonPublic | BindingFlags.Instance);
            window = windowField == null ? IntPtr.Zero : (IntPtr)windowField.GetValue(windowObject);
            composition = controllerField == null ? IntPtr.Zero : (IntPtr)controllerField.GetValue(windowObject);
            if (window == IntPtr.Zero || composition == IntPtr.Zero)
            {
                detail = "no window or no composition controller";
                return false;
            }
            onOverlayThread(() =>
            {
                arrowH = LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW);
                handH = LoadCursor(IntPtr.Zero, (IntPtr)IDC_HAND);
            });
            Staged st = stage(false);
            if (!st.Ran)
            {
                detail = "the staging did not run (this build has no cursorChangedCallback)";
                return false;
            }
            ReadCopyState(out copy, out IntPtr cursor);
            detail = "staged handle " + h(st.Handle) + " announced, destroyed; cursorCopy " + h(copy) + ", the overlay thread's cursor " + h(cursor);
            return copy != IntPtr.Zero && cursor == copy;
        }

        // The HUD's private cursorCopy and the overlay thread's cursor, read on the overlay thread in one piece of work.
        internal static void ReadCopyState(out IntPtr copy, out IntPtr cursor)
        {
            IntPtr c = IntPtr.Zero, t = IntPtr.Zero;
            FieldInfo copyField = windowObject?.GetType().GetField("cursorCopy", BindingFlags.NonPublic | BindingFlags.Instance);
            onOverlayThread(() =>
            {
                c = copyField == null ? IntPtr.Zero : (IntPtr)copyField.GetValue(windowObject);
                t = GetCursor();
            });
            copy = c;
            cursor = t;
        }

        // ---- one read --------------------------------------------------------

        private struct Info { public bool Alive, FIcon; public int Hx, Hy, W, H, Blue; }

        private static Info info(IntPtr c)
        {
            var i = new Info { W = -1, H = -1, Hx = -1, Hy = -1, Blue = -1 };
            if (c == IntPtr.Zero || !GetIconInfo(c, out ICONINFO ii))
                return i;
            i.Alive = true;
            i.FIcon = ii.fIcon;
            i.Hx = ii.xHotspot;
            i.Hy = ii.yHotspot;
            var bm = new BITMAP();
            IntPtr shape = ii.hbmColor != IntPtr.Zero ? ii.hbmColor : ii.hbmMask;
            if (shape != IntPtr.Zero && GetObject(shape, Marshal.SizeOf(typeof(BITMAP)), ref bm) != 0)
            {
                i.W = bm.bmWidth;
                i.H = bm.bmHeight;
            }
            if (ii.hbmColor != IntPtr.Zero)
            {
                // The first pixel's blue byte: the shade makeCursor gave the image, which tells the copy from another image
                // of the same hotspot and size.
                byte[] px = new byte[4];
                if (GetBitmapBits(ii.hbmColor, 4, px) >= 4)
                    i.Blue = px[0];
            }
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            return i;
        }

        // What a handle is: the two system cursors the probe knows, or a live image of the page (A or B, told by its
        // hotspot), or a handle that no longer exists (Dead) - and a Dead one that was once seen alive keeps the kind it
        // had then in `known`, which is what the probe means by "a freed A".
        private static Kind classify(IntPtr c, out bool alive)
        {
            alive = false;
            if (c == IntPtr.Zero) return Kind.Null;
            if (c == arrowH) { alive = true; return Kind.Arrow; }
            if (c == handH) { alive = true; return Kind.Hand; }
            Info i = info(c);
            if (!i.Alive) return Kind.Dead;
            alive = true;
            int w = i.W > 0 ? i.W : 32;
            int hx = (int)Math.Round(i.Hx * 32.0 / w), hy = (int)Math.Round(i.Hy * 32.0 / w);
            Kind k = hx == HotAX && hy == HotAY ? Kind.A : hx == HotBX && hy == HotBY ? Kind.B : Kind.Other;
            if (k == Kind.A || k == Kind.B)
                lock (known) known[c] = k;
            return k;
        }

        // The kind of a handle that may be freed: its own, or the one it had when it was last seen alive.
        private static Kind resolve(Kind k, IntPtr c)
        {
            if (k != Kind.Dead) return k;
            lock (known) return known.TryGetValue(c, out Kind was) ? was : Kind.Dead;
        }

        private static bool isImage(Kind k) => k == Kind.A || k == Kind.B;

        private struct Rd
        {
            public long T;
            public Kind Wanted;
            public IntPtr Named, Before, After;
            public uint Sys;
            public bool Alive;
            public Kind NamedKind, BeforeKind, AfterKind;
            public int Hr, Result, Changes;
            public IntPtr Last;
        }

        // On the overlay thread: the browser's two getters, bound by the probe, then WM_SETCURSOR run through the
        // window procedure, and what the thread's cursor is afterwards. Everything in one dispatch, so nothing the
        // browser announces can come between the reads.
        private static Rd read(Kind wanted, int hitTest = HTCLIENT, IntPtr? prime = null)
        {
            var r = new Rd { Wanted = wanted };
            bool ran = onOverlayThread(() =>
            {
                if (prime.HasValue)
                    SetCursor(prime.Value);
                r.T = Stopwatch.GetTimestamp();
                r.Before = GetCursor();
                r.BeforeKind = classify(r.Before, out _);
                r.Hr = slot<GetPointer>(7)(composition, out r.Named);
                slot<GetUInt>(8)(composition, out r.Sys);
                r.NamedKind = classify(r.Named, out r.Alive);
                r.Last = lastAnnounced();
                r.Result = (int)SendMessage(window, WM_SETCURSOR, window, (IntPtr)(hitTest | ((int)WM_MOUSEMOVE << 16)));
                r.After = GetCursor();
                r.AfterKind = classify(r.After, out _);
            });
            if (!ran)
                r.Result = -1;
            r.Changes = changes();
            return r;
        }

        // Only what the browser names, no WM_SETCURSOR.
        private static Rd peek()
        {
            var r = new Rd();
            onOverlayThread(() =>
            {
                r.T = Stopwatch.GetTimestamp();
                r.Hr = slot<GetPointer>(7)(composition, out r.Named);
                slot<GetUInt>(8)(composition, out r.Sys);
                r.NamedKind = classify(r.Named, out r.Alive);
                r.Last = lastAnnounced();
                r.After = GetCursor();
                r.AfterKind = classify(r.After, out _);
            });
            r.Changes = changes();
            return r;
        }

        private static Kind threadCursorKind()
        {
            Kind k = Kind.Null;
            IntPtr c = IntPtr.Zero;
            onOverlayThread(() => { c = GetCursor(); k = classify(c, out _); });
            return resolve(k, c);
        }

        // Posts a move into a box now and then until the browser names a live handle of the wanted kind and has kept it
        // for a few polls; then no more moves, so that no new announcement frees it. False if that never happened.
        private static bool settleOn(Kind want, out IntPtr named, int timeoutMs = 6000)
        {
            named = IntPtr.Zero;
            long end = Environment.TickCount64 + timeoutMs;
            int stable = 0;
            for (int i = 0; Environment.TickCount64 < end; i++)
            {
                if (stable == 0 && i % 4 == 0)
                    moveIn(boxOf(want), i);
                Thread.Sleep(70);
                Rd p = peek();
                if (p.Alive && p.NamedKind == want)
                {
                    named = p.Named;
                    if (++stable >= 6)
                        return true;
                }
                else
                    stable = 0;
            }
            return false;
        }

        // ---- the statistics of a walk ------------------------------------------

        private sealed class Stat
        {
            public int NamedDeadLast, NamedDeadOlder, Reads, Correct, CorrectShown, NamedDead, NullAfter, ArrowForImage, LongestDeadRun, StuckEpisodes, LongestWrongReads;
            public double LongestDeadRunMs, LongestWrongMs, TotalMs;
            public int Changes;
        }

        private static Stat stat(List<Rd> rs)
        {
            var s = new Stat { Reads = rs.Count };
            if (rs.Count == 0) return s;
            s.TotalMs = msF(rs[rs.Count - 1].T - rs[0].T);
            int deadRun = 0, wrongRun = 0; long deadStart = 0, wrongStart = 0; IntPtr deadHandle = IntPtr.Zero;
            foreach (Rd r in rs)
            {
                Kind shown = resolve(r.AfterKind, r.After);
                if (r.AfterKind == r.Wanted) s.Correct++;
                if (shown == r.Wanted) s.CorrectShown++;
                if (r.AfterKind == Kind.Null) s.NullAfter++;
                if (isImage(r.Wanted) && r.AfterKind == Kind.Arrow) s.ArrowForImage++;
                if (r.NamedKind == Kind.Dead)
                {
                    s.NamedDead++;
                    if (r.Last != IntPtr.Zero && r.Last == r.Named) s.NamedDeadLast++;
                    else if (r.Last != IntPtr.Zero) s.NamedDeadOlder++;
                    if (deadRun == 0 || r.Named != deadHandle) { deadRun = 0; deadStart = r.T; deadHandle = r.Named; }
                    deadRun++;
                    s.LongestDeadRun = Math.Max(s.LongestDeadRun, deadRun);
                    s.LongestDeadRunMs = Math.Max(s.LongestDeadRunMs, msF(r.T - deadStart));
                }
                else
                    deadRun = 0;
                if (shown != r.Wanted)
                {
                    if (wrongRun == 0) wrongStart = r.T;
                    wrongRun++;
                    s.LongestWrongReads = Math.Max(s.LongestWrongReads, wrongRun);
                    s.LongestWrongMs = Math.Max(s.LongestWrongMs, msF(r.T - wrongStart));
                }
                else
                    wrongRun = 0;
            }
            // a stuck episode: the browser names the same freed handle for at least 500 ms
            IntPtr hd = IntPtr.Zero; long st = 0; bool counted = false;
            foreach (Rd r in rs)
            {
                if (r.NamedKind == Kind.Dead && r.Named == hd)
                {
                    if (!counted && msF(r.T - st) >= 500) { s.StuckEpisodes++; counted = true; }
                }
                else if (r.NamedKind == Kind.Dead) { hd = r.Named; st = r.T; counted = false; }
                else { hd = IntPtr.Zero; counted = false; }
            }
            s.Changes = rs[rs.Count - 1].Changes - rs[0].Changes;
            return s;
        }

        private static string line(Stat s) =>
            "reads " + s.Reads + " over " + f(s.TotalMs / 1000) + " s, CursorChanged +" + s.Changes
            + "; shown cursor was the page's " + s.CorrectShown + " (" + f(100.0 * s.CorrectShown / Math.Max(1, s.Reads)) + "%; "
            + s.Correct + " counting a freed handle on screen as wrong), longest wrong stretch " + s.LongestWrongReads + " reads / " + f(s.LongestWrongMs)
            + " ms; arrow shown for an image " + s.ArrowForImage + "; reads naming a freed handle " + s.NamedDead + " (longest run " + s.LongestDeadRun
            + " reads / " + f(s.LongestDeadRunMs) + " ms, stuck episodes of 500 ms or more " + s.StuckEpisodes + "); thread without a cursor " + s.NullAfter
            + "; of the freed names " + s.NamedDeadLast + " were the image announced last (the library keeps a copy of that one), " + s.NamedDeadOlder + " an older handle, " + (s.NamedDead - s.NamedDeadLast - s.NamedDeadOlder) + " with no image announced last";

        // ---- a random walk over A, B and the plain page ---------------------------

        private static readonly Kind[] Cycle = { Kind.A, Kind.B, Kind.A, Kind.Arrow, Kind.B, Kind.A, Kind.B, Kind.Arrow };

        // A new region every 20-400 ms, a read every 16 ms. With freeze the pointer stays where it is while the browser
        // names a freed handle (for 12 s at most), so that a stuck name is not cured by the next move, the way a
        // resting hand does not cure it either.
        private static List<Rd> walk(int seconds, int seed, bool freeze, Action<Rd> each = null, Func<bool> stop = null)
        {
            park();
            read(Kind.Arrow);
            var rnd = new Random(seed);
            var rs = new List<Rd>();
            Kind[] regions = { Kind.A, Kind.B, Kind.Arrow };
            Kind cur = Kind.Arrow;
            long t0 = Stopwatch.GetTimestamp(), end = t0 + Stopwatch.Frequency * seconds, step16 = Stopwatch.Frequency * 16 / 1000;
            long nextSwitch = t0; IntPtr deadH = IntPtr.Zero; long deadStart = 0;
            for (int k = 0; Stopwatch.GetTimestamp() < end; k++)
            {
                long now = Stopwatch.GetTimestamp();
                bool frozen = freeze && deadH != IntPtr.Zero && msF(now - deadStart) < 12000;
                if (now >= nextSwitch && !frozen)
                {
                    Kind nk; do nk = regions[rnd.Next(3)]; while (nk == cur);
                    cur = nk;
                    nextSwitch = now + Stopwatch.Frequency * rnd.Next(20, 401) / 1000;
                }
                moveIn(boxOf(cur), k);
                Rd r = read(cur);
                rs.Add(r);
                each?.Invoke(r);
                if (stop != null && stop())
                    break;
                if (r.NamedKind == Kind.Dead)
                {
                    if (deadH != r.Named) { deadH = r.Named; deadStart = r.T; }
                }
                else if (deadH != IntPtr.Zero)
                {
                    deadH = IntPtr.Zero;
                    nextSwitch = Math.Max(nextSwitch, now + Stopwatch.Frequency * 300 / 1000);
                }
                sleepUntil(t0 + (k + 1) * step16);
            }
            return rs;
        }

        // A step-by-step churn: one region per tick, one read per tick.
        private static List<Rd> churn(int steps, int tickMs)
        {
            var rs = new List<Rd>();
            long start = Stopwatch.GetTimestamp(), tick = Stopwatch.Frequency * tickMs / 1000;
            for (int i = 0; i < steps; i++)
            {
                Kind cur = Cycle[i % Cycle.Length];
                moveIn(boxOf(cur), i);
                rs.Add(read(cur));
                sleepUntil(start + (i + 1) * tick);
            }
            return rs;
        }

        // ---- watchdog, arguments ---------------------------------------------------

        private static string arg(string[] a, string name, string def)
        {
            for (int i = 0; i < a.Length - 1; i++)
                if (a[i] == name) return a[i + 1];
            return def;
        }

        private static bool flag(string[] a, string name) => a.Contains(name);

        private static void watchdog(int seconds)
        {
            var t = new Thread(() =>
            {
                Thread.Sleep(seconds * 1000);
                releaseButton();
                Console.WriteLine("WATCHDOG: the mode ran longer than " + seconds + " s; ending the process");
                Environment.Exit(9);
            }) { IsBackground = true, Name = "watchdog" };
            t.Start();
        }

        // ---- CC1-CC5: the Win32 facts the library's liveness test rests on --------------------------------

        internal static IntPtr makeCursor(int hx, int hy, byte shade, int size = 32)
        {
            byte[] color = new byte[size * size * 4];
            for (int i = 0; i < color.Length; i += 4) { color[i] = shade; color[i + 1] = 40; color[i + 2] = 200; color[i + 3] = 255; }
            IntPtr bmColor = CreateBitmap(size, size, 1, 32, color), bmMask = CreateBitmap(size, size, 1, 1, new byte[size * size / 8]);
            var ii = new ICONINFO { fIcon = false, xHotspot = hx, yHotspot = hy, hbmMask = bmMask, hbmColor = bmColor };
            IntPtr c = CreateIconIndirect(ref ii);
            DeleteObject(bmColor);
            DeleteObject(bmMask);
            return c;
        }

        // On a thread of its own with a window, so that it has an input queue and a cursor of its own; nothing of the
        // HUD is involved.
        private static void win32Rows()
        {
            Exception failure = null;
            var t = new Thread(() =>
            {
                try { win32RowsOnThread(); }
                catch (Exception e) { failure = e; }
            }) { Name = "cursor-churn-win32" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            if (!t.Join(30000))
            {
                Console.WriteLine("WATCHDOG the win32 rows did not end");
                Environment.Exit(9);
            }
            if (failure != null)
                row("CC1", "FAIL", "the Win32 rows ran", failure.ToString());
        }

        private static void win32RowsOnThread()
        {
            IntPtr wnd = CreateWindowEx(0, "Static", "cursor-churn-w32", 0x80000000, 0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            IntPtr arrow = LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW), hand = LoadCursor(IntPtr.Zero, (IntPtr)IDC_HAND);

            // CC1: a live handle that is already the thread's cursor.
            IntPtr x = makeCursor(3, 4, 10);
            SetCursor(arrow);
            SetCursor(x);
            IntPtr again = SetCursor(x);
            row("CC1", again == x && GetCursor() == x,
                "SetCursor on a live handle that is already the thread's cursor returns that handle and changes nothing",
                "returned " + h(again) + ", the handle " + h(x) + ", GetCursor afterwards " + h(GetCursor()));

            // CC2: destroyed while it is the thread's cursor.
            IntPtr y = makeCursor(5, 6, 90);
            SetCursor(y);
            bool destroyed = DestroyCursor(y);
            bool stillCurrent = GetCursor() == y;
            bool infoOk = GetIconInfo(y, out ICONINFO leftover);
            if (infoOk)
            {
                if (leftover.hbmColor != IntPtr.Zero) DeleteObject(leftover.hbmColor);
                if (leftover.hbmMask != IntPtr.Zero) DeleteObject(leftover.hbmMask);
            }
            Marshal.SetLastPInvokeError(0);
            IntPtr r2 = SetCursor(y);
            int e2 = Marshal.GetLastWin32Error();
            bool unchanged = GetCursor() == y;
            row("CC2", stillCurrent && !infoOk && r2 == IntPtr.Zero && unchanged,
                "a cursor destroyed while it is the thread's cursor is still returned by GetCursor, GetIconInfo fails on it, and SetCursor on it returns NULL and leaves the thread's cursor unchanged",
                "DestroyCursor returned " + destroyed + " (it does, for a cursor that is the thread's cursor, although the cursor is gone: row CC2b), GetCursor still the handle " + stillCurrent + ", GetIconInfo " + infoOk + ", SetCursor returned " + h(r2)
                + " (last error " + e2 + "), thread cursor unchanged " + unchanged);

            // CC2b: which of the two destroy calls works on a cursor made with CreateIconIndirect, and when.
            var how = new StringBuilder();
            foreach (string fn in new[] { "DestroyCursor", "DestroyIcon" })
                foreach (bool current in new[] { false, true })
                {
                    IntPtr q = makeCursor(1, 1, 5);
                    SetCursor(current ? q : arrow);
                    Marshal.SetLastPInvokeError(0);
                    bool okd = fn == "DestroyCursor" ? DestroyCursor(q) : DestroyIcon(q);
                    int ed = Marshal.GetLastWin32Error();
                    Info qi = info(q);
                    how.Append(fn + (current ? " while current" : " not current") + " -> " + okd + " (error " + ed + "), GetIconInfo afterwards " + qi.Alive + "; ");
                    SetCursor(arrow);
                    if (qi.Alive) { DestroyIcon(q); }
                }
            row("CC2b", "MEASUREMENT", "DestroyCursor and DestroyIcon on a cursor the probe made with CreateIconIndirect, destroyed while it is, or is not, the thread's cursor", how.ToString());

            // CC3: once another cursor has replaced it.
            SetCursor(hand);
            Marshal.SetLastPInvokeError(0);
            IntPtr r3 = SetCursor(y);
            int e3 = Marshal.GetLastWin32Error();
            row("CC3", r3 == IntPtr.Zero && GetCursor() == hand,
                "once another cursor has replaced it, SetCursor on the destroyed handle fails and leaves the other cursor",
                "returned " + h(r3) + " (last error " + e3 + "), thread cursor is the hand " + (GetCursor() == hand));

            // CC4: CopyIcon keeps hotspot and size.
            IntPtr z = makeCursor(7, 6, 170);
            Info zi = info(z);
            IntPtr copy = CopyIcon(z);
            Info ci = info(copy);
            IntPtr sysCopy = CopyIcon(arrow);
            Info ai = info(arrow), asi = info(sysCopy);
            DestroyCursor(z);
            Info afterSource = info(copy);
            row("CC4", copy != IntPtr.Zero && ci.Alive && !ci.FIcon && ci.Hx == zi.Hx && ci.Hy == zi.Hy && ci.W == zi.W && ci.H == zi.H
                && sysCopy != IntPtr.Zero && asi.Hx == ai.Hx && asi.Hy == ai.Hy && asi.W == ai.W && asi.H == ai.H && afterSource.Alive,
                "CopyIcon of a cursor gives a cursor with the same hotspot and size, and it outlives its source",
                "own cursor hotspot " + zi.Hx + "," + zi.Hy + " " + zi.W + "x" + zi.H + " -> copy " + ci.Hx + "," + ci.Hy + " " + ci.W + "x" + ci.H
                + " (cursor, not icon: " + !ci.FIcon + "); system arrow " + ai.Hx + "," + ai.Hy + " " + ai.W + "x" + ai.H + " -> copy " + asi.Hx + "," + asi.Hy + " " + asi.W + "x" + asi.H
                + "; the copy alive after its source was destroyed " + afterSource.Alive);
            DestroyIcon(copy);
            DestroyIcon(sysCopy);
            // The same at 200% scaling: a 64x64 image with its hotspot (14,12) scaled with it.
            IntPtr big = makeCursor(14, 12, 150, 64);
            Info bi = info(big);
            IntPtr bigCopy = CopyIcon(big);
            Info bci = info(bigCopy);
            row("CC4b", bigCopy != IntPtr.Zero && bi.W == 64 && bci.W == 64 && bci.H == 64 && bci.Hx == 14 && bci.Hy == 12 && bci.Blue == bi.Blue && bi.Blue == 150,
                "CopyIcon of a 64x64 cursor (what a browser hands over at 200% display scaling) keeps hotspot, size and first pixel",
                "cursor " + bi.W + "x" + bi.H + " hotspot " + bi.Hx + "," + bi.Hy + " shade " + bi.Blue + " -> copy " + bci.W + "x" + bci.H + " hotspot " + bci.Hx + "," + bci.Hy + " shade " + bci.Blue);
            DestroyCursor(big);
            DestroyIcon(bigCopy);

            // CC5: a copy destroyed while it is the thread's cursor, then replaced: the object counts come back.
            IntPtr src = makeCursor(4, 4, 33);
            SetCursor(arrow);
            uint g0 = GetGuiResources(GetCurrentProcess(), 0), u0 = GetGuiResources(GetCurrentProcess(), 1);
            IntPtr c1 = CopyIcon(src);
            uint uCopy = GetGuiResources(GetCurrentProcess(), 1);
            SetCursor(c1);
            DestroyIcon(c1);
            uint uDestroyed = GetGuiResources(GetCurrentProcess(), 1);
            SetCursor(arrow);
            uint g1 = GetGuiResources(GetCurrentProcess(), 0), u1 = GetGuiResources(GetCurrentProcess(), 1);
            IntPtr kept = IntPtr.Zero;
            int made = 0;
            for (int i = 0; i < 600; i++)
            {
                IntPtr c = CopyIcon(src);
                if (c == IntPtr.Zero) continue;
                made++;
                SetCursor(c);
                if (kept != IntPtr.Zero) DestroyIcon(kept);
                kept = c;
            }
            SetCursor(arrow);
            if (kept != IntPtr.Zero) DestroyIcon(kept);
            uint g2 = GetGuiResources(GetCurrentProcess(), 0), u2 = GetGuiResources(GetCurrentProcess(), 1);
            row("CC5", u1 == u0 && g1 == g0 && u2 == u0 && g2 == g0 && made == 600,
                "destroying a copy that is the thread's cursor and then replacing it leaves the process's USER and GDI object counts where they were, also over 600 replacements",
                "USER " + u0 + " -> copy made " + uCopy + " -> destroyed while current " + uDestroyed + " -> replaced " + u1 + "; GDI " + g0 + " -> " + g1
                + "; after " + made + " copies, each set and destroyed in turn: USER " + u2 + ", GDI " + g2);
            DestroyCursor(src);
            DestroyWindow(wnd);
        }

        // ---- the rows that need the HUD ------------------------------------------------------------------

        // The handle the library made its copy from (the image announced last), IntPtr.Zero when none or when this
        // build keeps no copy.
        private static FieldInfo copySourceField;

        private static IntPtr lastAnnounced()
        {
            if (copySourceField == null)
                copySourceField = windowObject?.GetType().GetField("cursorCopySource", BindingFlags.NonPublic | BindingFlags.Instance);
            return copySourceField == null ? IntPtr.Zero : (IntPtr)copySourceField.GetValue(windowObject);
        }

        private static string pct(Stat s) => f(100.0 * s.CorrectShown / Math.Max(1, s.Reads)) + "%";

        // CC7 and CC8: one churn, two rows.
        private static void churnRows()
        {
            park();
            churn(32, 150);
            Thread.Sleep(500);
            uint g0 = GetGuiResources(GetCurrentProcess(), 0), u0 = GetGuiResources(GetCurrentProcess(), 1);
            int c0 = changes();
            List<Rd> rs = churn(320, 100);
            Thread.Sleep(500);
            uint g1 = GetGuiResources(GetCurrentProcess(), 0), u1 = GetGuiResources(GetCurrentProcess(), 1);
            Stat s = stat(rs);
            int events = changes() - c0;
            int beforeNull = rs.Count(r => r.BeforeKind == Kind.Null);
            row("CC7", s.NullAfter == 0 && events >= 100,
                "no NULL: over a churn of 320 steps (A, B, plain, in turn, one read after each move) no answer to WM_SETCURSOR leaves the thread without a cursor. That the cursor is never NULL in between is only visible on a real display (CCR1) and in the code",
                "thread without a cursor after " + s.NullAfter + " of " + s.Reads + " answers (before the answer " + beforeNull + "); CursorChanged +" + events);
            row("CC8", Math.Abs((long)g1 - g0) <= 3 && Math.Abs((long)u1 - u0) <= 3 && events >= 100,
                "no leak: the same " + rs.Count + " steps with their CursorChanged events leave the process's GDI and USER object counts where they were (the copies are destroyed)",
                "GDI " + g0 + " -> " + g1 + ", USER " + u0 + " -> " + u1 + ", CursorChanged +" + events + " (at least 100 needed for the row to mean anything; up to 3 either way tolerated for unrelated allocations of the process)");
        }

        // CC9 and CC10: the page changes the cursor under a pointer that does not move.
        private static void applyAtOnceRows()
        {
            Kind[] seq = { Kind.A, Kind.B, Kind.Arrow, Kind.B, Kind.A, Kind.Arrow };
            int imgRight = 0, imgTotal = 0, arrowRight = 0, arrowTotal = 0, imgSilent = 0, arrowAnnounced = 0, arrowAnnouncedRight = 0;
            var wrong = new List<string>();
            for (int i = 0; i < 30; i++)
            {
                Kind want = seq[i % seq.Length];
                park(800);
                // The thread's cursor is what "the game" has just set: the arrow, and for a plain page the hand, so that
                // the arrow can only come from the library.
                onOverlayThread(() => SetCursor(want == Kind.Arrow ? handH : arrowH));
                int c0 = changes();
                moveIn(boxOf(want), i);
                Thread.Sleep(700);
                Kind got = threadCursorKind();
                bool announced = changes() > c0;
                // A case in which the browser announced nothing (it did not take the posted move for a hover) is not
                // a case of the library: nothing was there to apply. It is counted, and too many of them make the row
                // INCONCLUSIVE; an announced image that is not shown is a failure.
                if (isImage(want) && !announced) { imgSilent++; continue; }
                if (isImage(want)) { imgTotal++; if (got == want) imgRight++; else wrong.Add(want + "->" + got); }
                else
                {
                    arrowTotal++;
                    if (got == want) arrowRight++;
                    if (announced) { arrowAnnounced++; if (got == want) arrowAnnouncedRight++; }
                }
            }
            row("CC9", imgTotal < 14 ? "INCONCLUSIVE" : imgRight == imgTotal ? "PASS" : "FAIL",
                "apply at once: one posted move into an image element, then nothing - no more moves, no WM_SETCURSOR from the probe - and 700 ms later the thread's own cursor (GetCursor, read passively) is the page's image",
                "image cases announced by the browser and shown " + imgRight + " of " + imgTotal + " (cases in which the browser announced nothing, not judged: " + imgSilent + " of 20; fewer than 14 announced makes the row INCONCLUSIVE)" + (wrong.Count > 0 ? ", wrong: " + string.Join(" ", wrong.GroupBy(w => w).Select(g => g.Key + "x" + g.Count())) : "")
                + "; the plain page entered from the hand (not judged): shown " + arrowRight + " of " + arrowTotal + ", the browser announced the way back " + arrowAnnounced + " times and the arrow was shown after " + arrowAnnouncedRight + " of them (an announcement that is not shown would be the library's; no announcement is the browser's)"
                + "; measured before the change, counting all 30 with an arrow-primed thread: 10 of 30");

            awayRows();
        }

        // CC10: the pointer is not over the window, and the page's cursor changes. Each case first puts the hand on the
        // thread ("the game's"), then makes the library's own CursorChanged handler run through its COM callback (the
        // stand-in controller of the staged rows names a cursor of the probe's), and reads the thread's cursor in the same
        // piece of work. Kept: the window set nothing. The two controls - the pointer over the window - must show the
        // announced cursor, or the provocation shows nothing and the row is INCONCLUSIVE.
        private static bool announceAndRead(out IntPtr after, out bool handlerRan)
        {
            IntPtr afterCursor = IntPtr.Zero;
            bool ran = false;
            FieldInfo controllerField = windowObject.GetType().GetField("compositionController", BindingFlags.NonPublic | BindingFlags.Instance);
            object callback = windowObject.GetType().GetField("cursorChangedCallback", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(windowObject);
            FieldInfo pointerField = callback?.GetType().GetField("Pointer", BindingFlags.Public | BindingFlags.Instance);
            if (controllerField == null || pointerField == null)
            {
                after = IntPtr.Zero;
                handlerRan = false;
                return false;
            }
            IntPtr callbackPointer = (IntPtr)pointerField.GetValue(callback);
            Delegate invoke = Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(callbackPointer), 3 * IntPtr.Size), typeof(InvokeEvent));
            IntPtr fake = buildStandIn();
            int before = changes();
            onOverlayThread(() =>
            {
                IntPtr real = (IntPtr)controllerField.GetValue(windowObject);
                IntPtr cursor = makeCursor(HotAX, HotAY, 90);
                standInHandle = cursor;
                standInId = 0;
                controllerField.SetValue(windowObject, fake);
                try
                {
                    invoke.DynamicInvoke(callbackPointer, IntPtr.Zero, IntPtr.Zero);
                    afterCursor = GetCursor();
                    ran = true;
                }
                finally
                {
                    controllerField.SetValue(windowObject, real);
                    standInHandle = IntPtr.Zero;
                    // Not left as the thread's cursor when it was shown: the arrow replaces it, then it goes.
                    if (GetCursor() == cursor) SetCursor(arrowH);
                    DestroyIcon(cursor);
                }
            });
            after = afterCursor;
            handlerRan = ran && changes() > before;
            return ran;
        }

        private static void awayRows()
        {
            var parts = new List<string>();
            int kept = 0, trials = 0, controlsOk = 0, controls = 0;
            string[] cases = { "control: pointer over", "control: shown again, WM_SETCURSOR, no move", "WM_MOUSELEAVE", "click-through", "hidden", "button released outside after a leave", "move posted to a hidden window" };
            foreach (string how in cases)
            {
                bool control = how.StartsWith("control");
                int ok = 0, n = control ? 4 : 6, ranCount = 0;
                for (int i = 0; i < n; i++)
                {
                    park(800);
                    moveIn(BoxA, i);
                    Thread.Sleep(150);
                    if (how == "WM_MOUSELEAVE") PostMessage(window, WM_MOUSELEAVE, IntPtr.Zero, (IntPtr)OwnLeave);
                    else if (how == "click-through") overlay.SetClickThrough(true);
                    else if (how == "hidden") overlay.Hide();
                    else if (how == "button released outside after a leave")
                    {
                        PostMessage(window, WM_MOUSELEAVE, IntPtr.Zero, (IntPtr)OwnLeave);
                        Thread.Sleep(60);
                        PostMessage(window, WM_LBUTTONUP, IntPtr.Zero, lp((int)(900 * scale), (int)(700 * scale)));
                    }
                    else if (how == "move posted to a hidden window")
                    {
                        overlay.Hide();
                        Thread.Sleep(60);
                        moveIn(BoxA, i);
                    }
                    else if (how.StartsWith("control: shown again"))
                    {
                        overlay.Hide();
                        Thread.Sleep(150);
                        overlay.Show();
                        Thread.Sleep(300);
                        // what the system sends the window under a pointer that rests there
                        SendMessage(window, WM_SETCURSOR, window, (IntPtr)(HTCLIENT | ((int)WM_MOUSEMOVE << 16)));
                    }
                    Thread.Sleep(150);
                    // the real browser's announcements that the leave or the move caused have come by now; this is "the game's"
                    onOverlayThread(() => SetCursor(handH));
                    announceAndRead(out IntPtr after, out bool ran);
                    if (ran) ranCount++;
                    bool shownImage = after != handH && after != IntPtr.Zero;
                    if (control ? shownImage : after == handH) ok++;
                    if (how == "click-through") overlay.SetClickThrough(false);
                    else if (how == "hidden" || how == "move posted to a hidden window") { overlay.Show(); Thread.Sleep(400); }
                }
                if (control) { controlsOk += ok; controls += n; }
                else { kept += ok; trials += n; }
                parts.Add(how + " " + ok + " of " + n + (ranCount < n ? " (the handler ran in " + ranCount + ")" : ""));
            }
            string verdict = controlsOk < controls ? "INCONCLUSIVE" : kept == trials ? "PASS" : "FAIL";
            row("CC10", verdict,
                "the pointer is not over the window - the system reported WM_MOUSELEAVE, click-through was switched on, the window was hidden, a button was released outside after the leave, a move reached the hidden window - and the page's cursor then changes (the library's own CursorChanged handler is run, after the hand was put on the thread as \"the game's\"): the window sets nothing, the thread's cursor is still the hand. The controls - the pointer over the window, and a window shown again under a resting pointer that has been asked for its cursor by the system - must show the announced image, or the row is INCONCLUSIVE",
                "hand kept: " + string.Join("; ", parts) + " (controls showing the announced image " + controlsOk + " of " + controls + ")");
        }

        // The lParam of a posted mouse message at the same place moveIn would use in the box.
        private static IntPtr lpIn(int[] box, int n)
        {
            int x = (int)Math.Round((box[0] + box[2] / 2.0 + (n % 5) * 3 - 6) * scale);
            int y = (int)Math.Round((box[1] + box[3] / 2.0 + (n % 3) * 2 - 2) * scale);
            return lp(x, y);
        }

        // A point far outside the client area of the HUD.
        private static readonly IntPtr OutsideClient = lp(1500, 900);

        private static bool holdsCapture()
        {
            IntPtr c = IntPtr.Zero;
            onOverlayThread(() => c = GetCapture());
            return c == window;
        }

        private static bool libraryPointerOver()
        {
            FieldInfo f = windowObject?.GetType().GetField("pointerOver", BindingFlags.NonPublic | BindingFlags.Instance);
            return f != null && (bool)f.GetValue(windowObject);
        }

        // CC25: the window that holds the mouse capture gets the page's cursor from CursorChanged at once although the
        // pointer is not over it (the system is documented to ask nobody for a cursor while a capture is held). All with posted messages:
        // the press inside the client area makes the library take the capture, a move outside makes pointerOver false,
        // the hand is put on the thread as "the game's" cursor, and the library's own CursorChanged handler runs with an
        // announced live image (the stand-in of the staged rows). The control does the same without the press: the hand
        // must stay, or the row would also pass on a library that always applies. After a release outside there is no
        // capture any more.
        private static void captureRow()
        {
            int n = 5;
            int pressedShown = 0, pressedReady = 0, controlKept = 0, controlReady = 0, released = 0, handlerRan = 0;
            var parts = new List<string>();
            for (int pass = 0; pass < 2; pass++)
            {
                bool press = pass == 0;
                for (int i = 0; i < n; i++)
                {
                    park(500);
                    if (press)
                    {
                        PostMessage(window, WM_LBUTTONDOWN, (IntPtr)1, lpIn(BoxP, i));
                        Thread.Sleep(150);
                    }
                    PostMessage(window, WM_MOUSEMOVE, press ? (IntPtr)1 : IntPtr.Zero, OutsideClient);
                    Thread.Sleep(150);
                    bool held = holdsCapture();
                    bool over = libraryPointerOver();
                    onOverlayThread(() => SetCursor(handH));
                    announceAndRead(out IntPtr after, out bool ran);
                    if (ran) handlerRan++;
                    bool shownImage = after != handH && after != IntPtr.Zero;
                    bool ready = ran && over == false && held == press;
                    if (press)
                    {
                        if (ready) { pressedReady++; if (shownImage) pressedShown++; }
                        PostMessage(window, WM_LBUTTONUP, IntPtr.Zero, OutsideClient);
                        Thread.Sleep(150);
                        bool gone = !holdsCapture();
                        if (gone) released++;
                        parts.Add("press " + (i + 1) + ": capture held " + held + ", pointerOver " + over + ", thread cursor " + (shownImage ? "the announced image" : after == handH ? "the hand" : h(after)) + ", released outside: no capture " + gone);
                    }
                    else
                    {
                        if (ready) { controlReady++; if (after == handH) controlKept++; }
                        parts.Add("control " + (i + 1) + ": capture held " + held + ", pointerOver " + over + ", thread cursor " + (shownImage ? "the announced image" : after == handH ? "the hand" : h(after)));
                    }
                }
            }
            string detail = "with the press: " + pressedShown + " of " + n + " show the announced image (ready " + pressedReady + " of " + n + "), the button released outside ends the capture " + released + " of " + n
                + "; control without the press: the hand stays " + controlKept + " of " + n + " (ready " + controlReady + " of " + n + "); the handler ran " + handlerRan + " of " + 2 * n + "; " + string.Join("; ", parts);
            string verdict;
            string why = "";
            if (handlerRan < 2 * n)
            {
                verdict = "INCONCLUSIVE";
                why = " (the library's CursorChanged handler could not be run in every trial: this build has no handler to run)";
            }
            else if (pressedReady < n || controlReady < n)
            {
                verdict = "INCONCLUSIVE";
                why = " (a precondition did not hold: no capture after the press, a capture without it, or pointerOver not false)";
            }
            else if (controlKept < n)
            {
                verdict = "INCONCLUSIVE";
                why = " (the control shows the announced image too, so the row cannot tell a library that applies for the capture from one that always applies)";
            }
            else
                verdict = pressedShown == n && released == n ? "PASS" : "FAIL";
            row("CC25", verdict,
                "the window that holds the mouse capture shows the page's new cursor at once although the pointer is not over it: a posted press inside the client area (the library takes the capture), a posted move outside (pointerOver is false), the hand on the thread as \"the game's\", then the library's own CursorChanged handler with an announced live image: the thread's cursor is the announced image; without the press the hand stays; a posted release outside ends the capture",
                detail + why);
        }

        private static string kindText(Rd r) =>
            r.Named == IntPtr.Zero ? "nothing (NULL handle)" : r.NamedKind == Kind.A ? "A's image" : r.NamedKind == Kind.B ? "B's image" : r.NamedKind == Kind.Arrow ? "the arrow"
            : r.NamedKind == Kind.Hand ? "the hand" : r.NamedKind == Kind.Dead ? "a freed handle" : "another cursor";

        // CC26 (measurement): what the real browser does while the capture is held and the pointer is outside the HUD.
        // Part 1: press on A (posted), moves outside (posted): does CursorChanged fire, what do get_Cursor and
        // get_SystemCursorId name. Part 2: the same, then the page changes A's cursor by script, then one more move
        // outside: does CursorChanged fire.
        private static void realBrowserCaptureRow()
        {
            int reps = 10;
            var named1 = new Dictionary<string, int>();
            var named2 = new Dictionary<string, int>();
            int skipped = 0, fired1 = 0, firedAfterScript = 0, firedAfterMove = 0, held1 = 0, held2 = 0, ran1 = 0, ran2 = 0;
            string script = "(function(){var e=document.getElementById('imga');if(window.__c===undefined){window.__c=e.style.cursor;}e.style.cursor='pointer';return 1;})()";
            string restore = "(function(){var e=document.getElementById('imga');if(window.__c!==undefined){e.style.cursor=window.__c;}return 1;})()";
            void count(Dictionary<string, int> d, string key) { d.TryGetValue(key, out int c); d[key] = c + 1; }
            void runScript(string code)
            {
                bool done = false;
                overlay.ExecuteScript(code, v => done = true);
                wait(() => done, 3000);
            }
            for (int part = 1; part <= 2; part++)
            {
                for (int i = 0; i < reps; i++)
                {
                    park(500);
                    if (!settleOn(Kind.A, out _))
                    {
                        skipped++;
                        continue;
                    }
                    PostMessage(window, WM_LBUTTONDOWN, (IntPtr)1, lpIn(BoxA, 0));
                    Thread.Sleep(200);
                    bool held = holdsCapture();
                    int c0 = changes();
                    for (int k = 0; k < 3; k++)
                    {
                        PostMessage(window, WM_MOUSEMOVE, (IntPtr)1, lp(1500 + 10 * k, 900));
                        Thread.Sleep(100);
                    }
                    Thread.Sleep(300);
                    int c1 = changes();
                    Rd r1 = peek();
                    if (part == 1)
                    {
                        if (held) held1++;
                        if (c1 > c0) fired1++;
                        count(named1, kindText(r1) + (r1.Sys != 0 ? ", system id " + r1.Sys : ", system id 0"));
                    }
                    else
                    {
                        if (held) held2++;
                        runScript(script);
                        Thread.Sleep(300);
                        int c2 = changes();
                        if (c2 > c1) firedAfterScript++;
                        PostMessage(window, WM_MOUSEMOVE, (IntPtr)1, lp(1520, 910));
                        Thread.Sleep(400);
                        int c3 = changes();
                        if (c3 > c2) firedAfterMove++;
                        Rd r2 = peek();
                        count(named2, kindText(r2) + (r2.Sys != 0 ? ", system id " + r2.Sys : ", system id 0"));
                        runScript(restore);
                    }
                    PostMessage(window, WM_LBUTTONUP, IntPtr.Zero, OutsideClient);
                    Thread.Sleep(200);
                    if (part == 1) ran1++; else ran2++;
                }
            }
            string hist(Dictionary<string, int> d) => d.Count == 0 ? "none" : string.Join(", ", d.Select(kv => kv.Key + " x" + kv.Value));
            row("CC26", "MEASUREMENT",
                "the real browser while the capture is held and the pointer is outside the HUD (posted press on A, posted moves outside): does CursorChanged fire, what do get_Cursor and get_SystemCursorId name, and after the page changes the pressed element's cursor by script and one more posted move outside, does CursorChanged fire (" + reps + " repetitions each)",
                "press and moves outside: " + ran1 + " of " + reps + " repetitions ran (capture held in " + held1 + "), CursorChanged fired in " + fired1 + "; named afterwards: " + hist(named1)
                + "; with the script change: " + ran2 + " of " + reps + " ran (capture held in " + held2 + "), CursorChanged fired right after the script in " + firedAfterScript + " and after the one more move in " + firedAfterMove
                + "; named afterwards: " + hist(named2) + "; skipped because the browser did not name A's image: " + skipped);
        }

        // Waits until neither the library's nudge counter nor the page's leave and enter counts have changed for 700 ms
        // (a retry timer of the library may still be running when a walk ends, and the page's reports arrive late).
        private static void settleCounters()
        {
            long deadline = Environment.TickCount64 + 6000, lastChange = Environment.TickCount64;
            long prevPage = -1; int prevNudges = -2;
            while (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(50);
                long page = Interlocked.Read(ref pageLeaves) * 1000003 + Interlocked.Read(ref pageEnters);
                int n = nudges();
                if (page != prevPage || n != prevNudges)
                {
                    prevPage = page;
                    prevNudges = n;
                    lastChange = Environment.TickCount64;
                }
                else if (Environment.TickCount64 - lastChange >= 700)
                    return;
            }
        }

        // What the library and the page counted between two points of a run.
        private struct Counts
        {
            public int Nudges, Freed;
            public long Leaves, Enters, LeavesWithButtons;
        }

        private static Counts countsNow() => new Counts
        {
            Nudges = nudges(),
            Freed = privateInt("cursorFreedNames"),
            Leaves = Interlocked.Read(ref pageLeaves),
            Enters = Interlocked.Read(ref pageEnters),
            LeavesWithButtons = Interlocked.Read(ref pageLeavesWithButtons),
        };

        private static Counts since(Counts a)
        {
            Counts b = countsNow();
            return new Counts { Nudges = a.Nudges < 0 || b.Nudges < 0 ? -1 : b.Nudges - a.Nudges, Freed = a.Freed < 0 || b.Freed < 0 ? -1 : b.Freed - a.Freed, Leaves = b.Leaves - a.Leaves, Enters = b.Enters - a.Enters, LeavesWithButtons = b.LeavesWithButtons - a.LeavesWithButtons };
        }

        private static string countsText(Counts c) =>
            "library nudges " + (c.Nudges < 0 ? "n/a (this build has no recovery)" : c.Nudges.ToString()) + ", page mouseleave " + c.Leaves + " (with a button down " + c.LeavesWithButtons + "), page mouseenter " + c.Enters
            + ", freed-name answers of the library " + (c.Freed < 0 ? "n/a" : c.Freed.ToString());

        // CC11 and CC29: the random walk, without the wrapper, so the healthy library. The stuck state of the browser (a
        // freed handle named for seconds) is what CC11 is about. CC29 is the other side of the recovery: a healthy browser
        // names a freed handle for a moment too (the handle is freed shortly before the next announcement arrives), and a
        // recovery that acts on those would send the page a mouseleave and a mouseenter for nothing.
        private static void walkRow(int seconds)
        {
            long gdi0 = GetGuiResources(GetCurrentProcess(), 0), user0 = GetGuiResources(GetCurrentProcess(), 1);
            Counts c0 = countsNow();
            List<Rd> rs = walk(seconds, 31, true);
            Stat s = stat(rs);
            settleCounters();
            Counts c = since(c0);
            row("CC11", s.StuckEpisodes == 0 && s.NullAfter == 0 && 100.0 * s.CorrectShown / Math.Max(1, s.Reads) >= 80 && s.LongestWrongMs <= 2000,
                "random walk over A, B and the plain page (a new region every 20-400 ms, a read every 16 ms, the pointer frozen while the browser names a freed handle): no stuck episode (the same freed handle named for 500 ms or more), no answer without a cursor, the shown cursor is the page's in at least 80% of the reads and no wrong stretch lasts longer than 2 s. Without the wrapper this walk does not provoke the stuck state on every machine (it showed none in 60 s on the development machine with the recovery off and with 1.13.0); the provoked walk is CC27/CC28, and this row guards the healthy case",
                line(s) + "; GDI " + gdi0 + " -> " + GetGuiResources(GetCurrentProcess(), 0) + ", USER " + user0 + " -> " + GetGuiResources(GetCurrentProcess(), 1));
            int freedSeen = s.NamedDead;
            string verdict = c.Leaves != 0 || c.Nudges > 0 ? "FAIL" : freedSeen == 0 && c.Freed <= 0 ? "INCONCLUSIVE" : "PASS";
            row("CC29", verdict,
                "the same walk without the wrapper (the healthy browser): the recovery sends no nudge and the page sees no mouseleave, while freed names do occur for a moment. The row can only fail a threshold that is too short if the walk met at least one freed name (a read naming one, or one the library counted), otherwise it is INCONCLUSIVE",
                "reads naming a freed handle " + freedSeen + " of " + s.Reads + " (longest run " + f(s.LongestDeadRunMs) + " ms), " + countsText(c));
        }

        // CC12: whether the browser's own handle can be destroyed from here. It cannot (measured), so the freed state of
        // rows CC13-CC16 is staged with a stand-in for the browser's answer instead.
        private static void destroyabilityRow()
        {
            string detail = null;
            for (int attempt = 0; attempt < 4 && detail == null; attempt++)
            {
                park(700);
                if (!settleOn(Kind.A, out _))
                    continue;
                onOverlayThread(() =>
                {
                    slot<GetPointer>(7)(composition, out IntPtr named);
                    Info ni = info(named);
                    if (!ni.Alive)
                        return;
                    Marshal.SetLastPInvokeError(0);
                    bool returned = DestroyCursor(named);
                    int error = Marshal.GetLastWin32Error();
                    bool gone = !info(named).Alive;
                    detail = "DestroyCursor on the handle get_Cursor names (" + h(named) + ", an image of " + ni.W + "x" + ni.H + ", hotspot " + ni.Hx + "," + ni.Hy + ", the thread's cursor: "
                        + (GetCursor() == named) + ") returned " + returned + ", last error " + error + ", and the handle is " + (gone ? "gone" : "still alive")
                        + (gone ? ": this process can destroy the browser's handles" : ": the browser's handles cannot be destroyed from here (they belong to another process), so rows CC13-CC16 stage the freed handle with a stand-in for the browser's answer");
                });
            }
            row("CC12", "MEASUREMENT", "can the probe destroy the handle the browser names? DestroyCursor from the overlay thread on the HCURSOR of get_Cursor",
                detail ?? "the browser never named a live image handle for A in four attempts");
        }

        private static string spread(long[] ticks)
        {
            Array.Sort(ticks);
            Func<long, string> us = t => (t * 1000000.0 / Stopwatch.Frequency).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            return "min " + us(ticks[0]) + ", median " + us(ticks[ticks.Length / 2]) + ", 99th " + us(ticks[ticks.Length * 99 / 100]) + ", max " + us(ticks[ticks.Length - 1]) + " us over " + ticks.Length + " calls";
        }

        // CC12b: what the two getters cost. A getter that answers from a value the client library holds in this process
        // takes well under a microsecond; one that asked the browser process would take tens of microseconds.
        private static void getterCostRow()
        {
            park(700);
            settleOn(Kind.A, out _);
            long[] a = new long[4000], b = new long[4000];
            IntPtr named = IntPtr.Zero;
            uint sys = 0;
            onOverlayThread(() =>
            {
                GetPointer getCursor = slot<GetPointer>(7);
                GetUInt getId = slot<GetUInt>(8);
                for (int i = 0; i < a.Length; i++)
                {
                    long t = Stopwatch.GetTimestamp();
                    getCursor(composition, out named);
                    a[i] = Stopwatch.GetTimestamp() - t;
                }
                for (int i = 0; i < b.Length; i++)
                {
                    long t = Stopwatch.GetTimestamp();
                    getId(composition, out sys);
                    b[i] = Stopwatch.GetTimestamp() - t;
                }
            });
            row("CC12b", "MEASUREMENT", "what get_Cursor and get_SystemCursorId cost on the overlay's thread, the pointer resting on an image box (well under a microsecond: answered from what the client library holds in this process, not by a call into the browser process)",
                "get_Cursor: " + spread(a) + "; get_SystemCursorId: " + spread(b) + "; named " + h(named) + ", system id " + sys);
        }

        // A stand-in for the browser's answer: a COM object of the probe's own with the two getters of the composition
        // controller. For the length of one piece of work on the overlay thread - where CursorChanged is delivered and no
        // real announcement can come between two calls - it takes the place of the controller in the library's field,
        // names a cursor the probe made (and can destroy), and the library's own CursorChanged handler is invoked through
        // its COM callback, so that it makes its copy exactly as it does for the browser. Then the probe destroys the
        // cursor - the browser's handle freed, and still named - and answers WM_SETCURSOR.
        private delegate int NotImplemented(IntPtr self);

        private delegate int InvokeEvent(IntPtr self, IntPtr sender, IntPtr args);

        private static Delegate standInGetCursor, standInGetId;
        private static NotImplemented standInStub;
        private static IntPtr standIn, standInHandle;
        private static uint standInId;

        private static int standInNamedHandle(IntPtr self, out IntPtr value) { value = standInHandle; standInReads++; return 0; }

        private static int standInNamedId(IntPtr self, out uint value) { value = standInId; return 0; }

        private static IntPtr buildStandIn()
        {
            if (standIn != IntPtr.Zero)
                return standIn;
            standInStub = self => unchecked((int)0x80004001);
            // Delegates of the library's own types (made by reflection): the runtime hands back the managed delegate a
            // function pointer came from, and the library asks for one of its own types.
            Assembly library = typeof(WebOverlays).Assembly;
            BindingFlags own = BindingFlags.NonPublic | BindingFlags.Static;
            standInGetCursor = Delegate.CreateDelegate(library.GetType("WebOverlay.Interop.WebView2Api+GetPointerDelegate"), typeof(CursorChurnProbe).GetMethod(nameof(standInNamedHandle), own));
            standInGetId = Delegate.CreateDelegate(library.GetType("WebOverlay.Interop.WebView2Api+GetUIntDelegate"), typeof(CursorChurnProbe).GetMethod(nameof(standInNamedId), own));
            IntPtr vtable = Marshal.AllocHGlobal(64 * IntPtr.Size);
            for (int i = 0; i < 64; i++)
                Marshal.WriteIntPtr(vtable, i * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(standInStub));
            Marshal.WriteIntPtr(vtable, 7 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(standInGetCursor));
            Marshal.WriteIntPtr(vtable, 8 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(standInGetId));
            standIn = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(standIn, vtable);
            return standIn;
        }

        private sealed class Staged
        {
            public bool Ran, Gone;
            public IntPtr Handle, After;
            public Info Source, AfterInfo;
            public int Result, FreedBefore = -1, CopiesBefore = -1, FreedAfter = -1, CopiesAfter = -1;
        }

        // onScreen: the freed handle is still the thread's cursor when WM_SETCURSOR is answered; otherwise the arrow is.
        private static Staged stage(bool onScreen, int answers = 1, uint systemId = 0)
        {
            var st = new Staged();
            FieldInfo controllerField = windowObject.GetType().GetField("compositionController", BindingFlags.NonPublic | BindingFlags.Instance);
            object callback = windowObject.GetType().GetField("cursorChangedCallback", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(windowObject);
            FieldInfo pointerField = callback?.GetType().GetField("Pointer", BindingFlags.Public | BindingFlags.Instance);
            if (controllerField == null || pointerField == null)
                return st;
            IntPtr callbackPointer = (IntPtr)pointerField.GetValue(callback);
            // The runtime hands back the managed delegate the library made the pointer from, whatever type is asked for.
            Delegate invoke = Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(callbackPointer), 3 * IntPtr.Size), typeof(InvokeEvent));
            IntPtr fake = buildStandIn();
            st.FreedBefore = privateInt("cursorFreedNames");
            st.CopiesBefore = privateInt("cursorCopiesShown");
            onOverlayThread(() =>
            {
                IntPtr real = (IntPtr)controllerField.GetValue(windowObject);
                IntPtr cursor = makeCursor(HotAX, HotAY, 200);
                st.Handle = cursor;
                st.Source = info(cursor);
                standInHandle = cursor;
                standInId = systemId;
                controllerField.SetValue(windowObject, fake);
                try
                {
                    invoke.DynamicInvoke(callbackPointer, IntPtr.Zero, IntPtr.Zero);   // the browser announces it
                    SetCursor(onScreen ? cursor : arrowH);
                    DestroyIcon(cursor);                                  // the browser frees it, and goes on naming it
                    st.Gone = !info(cursor).Alive;
                    for (int i = 0; i < answers; i++)
                        st.Result = (int)SendMessage(window, WM_SETCURSOR, window, (IntPtr)(HTCLIENT | ((int)WM_MOUSEMOVE << 16)));
                    st.After = GetCursor();
                    st.AfterInfo = info(st.After);
                    st.Ran = true;
                }
                finally
                {
                    controllerField.SetValue(windowObject, real);
                    standInHandle = IntPtr.Zero;
                }
            });
            st.FreedAfter = privateInt("cursorFreedNames");
            st.CopiesAfter = privateInt("cursorCopiesShown");
            return st;
        }

        private static string resolveName(IntPtr c)
        {
            if (c == IntPtr.Zero) return "NULL";
            if (c == arrowH) return "the arrow";
            if (c == handH) return "the hand";
            lock (known) return known.TryGetValue(c, out Kind k) ? "a freed " + k : "another cursor";
        }

        // CC13-CC16: a freed handle the browser still names, staged.
        private static void freedRows()
        {
            // CC13: freed while it is the thread's cursor (still on screen): it stays.
            int ok13 = 0, n13 = 4;
            var d13 = new List<string>();
            for (int i = 0; i < n13; i++)
            {
                Staged st = stage(true);
                bool good = st.Ran && st.Gone && st.Result == 1 && st.After == st.Handle && st.After != arrowH && st.After != IntPtr.Zero;
                if (good) ok13++;
                d13.Add((good ? "ok" : "WRONG") + " (thread cursor " + (st.After == st.Handle ? "the freed handle" : h(st.After) + " " + (st.AfterInfo.Alive ? "alive, hotspot " + st.AfterInfo.Hx + "," + st.AfterInfo.Hy : resolveName(st.After)))
                    + ", answered " + st.Result + ", the cursor really gone " + st.Gone + ")");
            }
            row("CC13", ok13 == n13,
                "a freed handle the browser still names (staged: the probe's cursor, announced to the library's CursorChanged handler, then destroyed while it is the thread's cursor, so it is still on screen): WM_SETCURSOR is answered and the thread's cursor is unchanged - not the arrow, not NULL",
                ok13 + " of " + n13 + ": " + string.Join("; ", d13));

            // CC14: freed and no longer on the thread (the arrow was set): the library's copy.
            int ok14 = 0, n14 = 4;
            var d14 = new List<string>();
            for (int i = 0; i < n14; i++)
            {
                Staged st = stage(false);
                bool good = st.Ran && st.Gone && st.Result == 1 && st.After != IntPtr.Zero && st.After != st.Handle && st.After != arrowH && st.AfterInfo.Alive
                    && st.AfterInfo.Hx == st.Source.Hx && st.AfterInfo.Hy == st.Source.Hy && st.AfterInfo.W == st.Source.W && st.AfterInfo.H == st.Source.H
                    && st.AfterInfo.Blue == st.Source.Blue && st.Source.Blue >= 0;
                if (good) ok14++;
                d14.Add((good ? "ok" : "WRONG") + " (thread cursor " + h(st.After) + (st.AfterInfo.Alive ? " alive, hotspot " + st.AfterInfo.Hx + "," + st.AfterInfo.Hy + " " + st.AfterInfo.W + "x" + st.AfterInfo.H : " " + resolveName(st.After))
                    + ", shade " + st.AfterInfo.Blue + "; announced " + st.Source.Hx + "," + st.Source.Hy + " " + st.Source.W + "x" + st.Source.H + ", shade " + st.Source.Blue + ")");
            }
            row("CC14", ok14 == n14,
                "a freed handle the browser still names (staged as above, the arrow set on the thread after the cursor was destroyed): WM_SETCURSOR is answered with a live image that has the hotspot, size and first pixel of the announced one - the library's own copy - not the arrow, not NULL",
                ok14 + " of " + n14 + ": " + string.Join("; ", d14));

            // CC15: a freed handle with a system id: the system cursor, which is fresh.
            Staged sys = stage(false, 1, IDC_HAND);
            row("CC15", sys.Ran && sys.Gone && sys.Result == 1 && sys.After == handH,
                "a freed handle the browser still names together with a system cursor id (staged: the hand's id): the system cursor wins, the thread's cursor is the hand",
                "thread cursor " + h(sys.After) + " (hand " + h(handH) + "), answered " + sys.Result);
        }

        // CC16: the two counters and the one diagnostic line per handle.
        private static void counterRow()
        {
            Type host = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost");
            FieldInfo diagnose = host?.GetField("Diagnose", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo logInfo = host?.GetField("LogInfo", BindingFlags.NonPublic | BindingFlags.Static);
            if (diagnose == null || logInfo == null)
            {
                row("CC16", "FAIL", "the counters and the diagnostic line", "this build has no OverlayHost.Diagnose or LogInfo");
                return;
            }
            var lines = new List<string>();
            var previous = (Action<string>)logInfo.GetValue(null);
            logInfo.SetValue(null, (Action<string>)(s => { lock (lines) lines.Add(s); previous?.Invoke(s); }));
            diagnose.SetValue(null, true);
            Staged first, second;
            string[] mine;
            try
            {
                first = stage(false, 5);
                string[] afterFirst;
                lock (lines) afterFirst = lines.Where(l => l.IndexOf("own copy", StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
                second = stage(false, 3);
                lock (lines) mine = lines.Where(l => l.IndexOf("own copy", StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
                bool oneEach = afterFirst.Length == 1 && mine.Length == 2;
                bool counted = first.FreedBefore >= 0 && first.FreedAfter - first.FreedBefore == 5 && first.CopiesAfter - first.CopiesBefore == 5
                    && second.FreedAfter - second.FreedBefore == 3 && second.CopiesAfter - second.CopiesBefore == 3;
                row("CC16", first.Ran && second.Ran && counted && oneEach,
                    "the two private counters (answers that found the browser naming a freed handle, answers that showed the library's copy) count every answer, and the diagnostic line about the copy is written once for the handle, not once per answer - five answers to one freed handle, then three to the next",
                    "freed-name counter +" + (first.FreedAfter - first.FreedBefore) + " and +" + (second.FreedAfter - second.FreedBefore) + ", copy counter +" + (first.CopiesAfter - first.CopiesBefore) + " and +"
                    + (second.CopiesAfter - second.CopiesBefore) + "; diagnostic lines naming the copy: " + afterFirst.Length + " after the first handle, " + mine.Length + " after the second"
                    + (mine.Length > 0 ? " (\"" + mine[0] + "\")" : ""));
            }
            finally
            {
                diagnose.SetValue(null, false);
                logInfo.SetValue(null, previous);
            }
        }

        // CC17-CC21: what did not change - a system cursor, `none`, a fully transparent image, the plain page, a hit-test other than the client area.
        private static Rd settleRead(int[] box, Func<Rd, bool> done, IntPtr prime, int hitTest = HTCLIENT, int timeoutMs = 6000)
        {
            Rd last = default;
            long end = Environment.TickCount64 + timeoutMs;
            for (int i = 0; Environment.TickCount64 < end; i++)
            {
                moveIn(box, i);
                Thread.Sleep(40);
                last = read(Kind.Null, hitTest, prime);
                if (done(last))
                    return last;
                Thread.Sleep(30);
            }
            return last;
        }

        private static void regressionRows()
        {
            Rd p0 = settleRead(BoxP, r => r.After == arrowH, handH);
            Rd hd = settleRead(BoxHand, r => r.After == handH && r.Sys == IDC_HAND, arrowH);
            row("CC17", hd.After == handH && hd.Sys == IDC_HAND,
                "a system cursor (`cursor: pointer`) is still the hand: system id " + IDC_HAND + ", set from the browser's handle",
                "named " + h(hd.Named) + " system id " + hd.Sys + ", thread cursor " + h(hd.After) + " (hand " + h(handH) + "), answered " + hd.Result);
            settleRead(BoxP, r => r.After == arrowH, handH);
            Rd nn = settleRead(BoxNone, r => r.Named == IntPtr.Zero && r.Sys == 0 && r.Hr == 0, handH);
            row("CC18", nn.Named == IntPtr.Zero && nn.Sys == 0 && nn.Result == 1 && nn.After == arrowH,
                "`cursor: none` is answered with the arrow (not a hidden cursor), on a thread primed with the hand",
                "named " + h(nn.Named) + " system id " + nn.Sys + ", thread cursor " + h(nn.After) + " (arrow " + h(arrowH) + "), answered " + nn.Result);
            settleRead(BoxP, r => r.After == arrowH, handH);
            Rd gh = settleRead(BoxGhost, r => r.Named == IntPtr.Zero && r.Sys == 0 && r.Hr == 0, handH);
            row("CC19", gh.Named == IntPtr.Zero && gh.Sys == 0 && gh.Result == 1 && gh.After == arrowH,
                "a fully transparent image cursor is reported like `none` (no handle, system id 0) and answered with the arrow, on a thread primed with the hand",
                "named " + h(gh.Named) + " system id " + gh.Sys + ", thread cursor " + h(gh.After) + ", answered " + gh.Result);
            Rd pl = settleRead(BoxP, r => r.After == arrowH && r.Sys == IDC_ARROW, handH);
            row("CC20", pl.After == arrowH && pl.Result == 1,
                "the plain page after those: the arrow is set, on a thread primed with the hand",
                "named " + h(pl.Named) + " system id " + pl.Sys + ", thread cursor " + h(pl.After) + ", answered " + pl.Result);
            // WM_SETCURSOR over anything but the client area is left to the system: with the browser naming an image,
            // the answer is 0 and the thread's cursor is not that image (primed with the hand, so that an arrow
            // named by the browser could not make the row pass or fail for the wrong reason).
            if (!settleOn(Kind.A, out IntPtr named))
            {
                row("CC21", "FAIL", "WM_SETCURSOR with HTCAPTION is left to the system", "the browser never named an image handle to compare with");
                return;
            }
            Rd cap = read(Kind.Null, HTCAPTION, handH);
            row("CC21", cap.Result == 0 && cap.After != cap.Named && cap.NamedKind == Kind.A,
                "WM_SETCURSOR with HTCAPTION, the browser naming A's image, is left to the system: answered 0 and the page's image is not set",
                "answered " + cap.Result + ", named " + h(cap.Named) + " (" + cap.NamedKind + "), thread cursor " + h(cap.After) + " (" + cap.AfterKind + ")");
        }

        // CC22: the provocation of 1.13.0. A wrapper of the probe's before the library's WM_SETCURSOR runs the old sequence
        // itself (if the thread's cursor is the named handle: SetCursor(NULL), then SetCursor(named)).
        private static void provocationRows(int seconds)
        {
            // The recovery is off for these two rows: they are about how a freed name is displayed, and the recovery
            // would end the very state they look at (CC27-CC48 are about the recovery).
            bool hadOption = setRecover(false);
            oldSequence = true;
            Interlocked.Exchange(ref oldClears, 0);
            int freed = 0, nulls = 0, arrowForImage = 0, mismatch = 0, imagesNamed = 0;
            var notes = new List<string>();
            int freed0 = privateInt("cursorFreedNames"), copies0 = privateInt("cursorCopiesShown");
            var rs = new List<Rd>();
            int rounds = 0;
            try
            {
                // Rounds of the walk until the provocation has produced enough freed names (the browser decides how
                // often; 4 to 900 were seen in 40 s), at most five.
                while (rounds < 5 && (rounds < 2 || freed < 20))
                {
                    rs.AddRange(walk(Math.Max(10, seconds / 2), 7 + rounds, true, r =>
                    {
                    Kind named = resolve(r.NamedKind, r.Named);
                    Kind shown = resolve(r.AfterKind, r.After);
                    if (r.NamedKind == Kind.Dead) freed++;
                    if (r.AfterKind == Kind.Null) nulls++;
                    bool image = isImage(named) || named == Kind.Dead;
                    if (image)
                    {
                        imagesNamed++;
                        string bad = null;
                        if (r.AfterKind == Kind.Arrow) { arrowForImage++; bad = "arrow for " + named; }
                        else if (r.AfterKind != Kind.Null && ((isImage(named) && shown != named) || (named == Kind.Dead && !isImage(shown)))) { mismatch++; bad = "shown " + shown + " for " + named; }
                        if (bad != null && notes.Count < 6)
                            notes.Add(bad + " (named " + h(r.Named) + ", thread cursor " + h(r.After) + ")");
                    }
                    else if ((named == Kind.Arrow || named == Kind.Hand) && shown != named)
                    {
                        mismatch++;
                        if (notes.Count < 6) notes.Add("named " + named + ", shown " + shown);
                    }
                    }));
                    rounds++;
                }
            }
            finally { oldSequence = false; if (hadOption) setRecover(true); }
            Stat s = stat(rs);
            long clears = Interlocked.Read(ref oldClears);
            row("CC22", clears < 1000 || imagesNamed < 1000 ? "INCONCLUSIVE" : nulls == 0 && arrowForImage == 0 && mismatch == 0 ? "PASS" : "FAIL",
                "with the recovery off, the way 1.13.0 provoked it: the probe's wrapper runs the old sequence (SetCursor(NULL) when the thread's cursor is the named handle, then SetCursor(named)) before the library answers WM_SETCURSOR, in the random walk, the pointer frozen while a freed handle is named. After every answer the thread's cursor is never NULL, never the arrow while the browser named an image, and is an image of the kind the browser named (a freed one still on screen counts, by the kind it had when it was seen alive). Judged when the wrapper ran the old sequence (cleared the thread's cursor) at least 1,000 times and at least 1,000 answers named an image, otherwise it provoked too little and the row is INCONCLUSIVE; the freed handle itself is judged by the staged rows CC13-CC16",
                rounds + " rounds of the walk; answers naming a freed handle " + freed + " of " + imagesNamed + " naming an image; the wrapper cleared the thread cursor " + Interlocked.Read(ref oldClears) + " times; after the answer: NULL " + nulls
                + ", arrow for an image " + arrowForImage + ", wrong kind " + mismatch + (notes.Count > 0 ? "; first: " + string.Join("; ", notes) : "") + "; " + line(s));
            int freed1 = privateInt("cursorFreedNames"), copies1 = privateInt("cursorCopiesShown");
            row("CC23", "MEASUREMENT",
                "the library's two counters over that run: answers that found the browser naming a freed handle, and answers that showed the library's copy",
                freed1 < 0 ? "this build has no counters" : "freed-name answers +" + (freed1 - freed0) + " (the probe counted " + freed + "), copy shown +" + (copies1 - copies0));
        }

        // ---- CC27-CC31: the recovery from a browser that goes on naming a freed cursor -----------------------------------

        private sealed class Leg
        {
            public Stat S;
            public Counts C;
            public long Clears;
            public bool HasOption;
            public int Seconds;
        }

        // One walk with the probe's wrapper (the old sequence of 1.13.0, which provokes the stuck state) and the recovery
        // switched on or off on the live window.
        // The stuck state starts by chance (control legs on the development VM met their first episode after 30 to 180 s, one of seven none in 240 s), so a leg is walked in rounds of 30 s
        // until it has what it is for: the control until it has an episode, the recovery leg until it has three nudges or
        // an episode, at most maxSeconds. The length is part of the numbers the row reports.
        private static Leg legRun(bool wrapper, bool recover, int maxSeconds, int seed, Func<Stat, int, bool> enough)
        {
            var leg = new Leg { HasOption = setRecover(recover) };
            Thread.Sleep(300);
            Interlocked.Exchange(ref oldClears, 0);
            Counts c0 = countsNow();
            oldSequence = wrapper;
            var rs = new List<Rd>();
            try
            {
                for (int round = 0; leg.Seconds < maxSeconds; round++)
                {
                    rs.AddRange(walk(30, seed + round, true));
                    leg.Seconds += 30;
                    if (enough(stat(rs), nudges()))
                        break;
                }
            }
            finally { oldSequence = false; }
            leg.S = stat(rs);
            settleCounters();
            leg.C = since(c0);
            leg.Clears = Interlocked.Read(ref oldClears);
            setRecover(true);
            return leg;
        }

        private static string legText(Leg l) =>
            l.Seconds + " s, the wrapper cleared the thread's cursor " + l.Clears + " times; " + countsText(l.C) + "; " + line(l.S);

        // CC27 and CC28: the same provoked walk with the recovery off (the control) and on. The control decides whether the
        // recovery row can be judged: a walk that provoked no stuck episode shows nothing.
        private static void recoveryRows(int seconds)
        {
            Leg off = legRun(true, false, seconds, 7, (s, n) => s.StuckEpisodes >= 1);
            int nudges0 = nudges();
            Leg on = legRun(true, true, seconds, 8, (s, n) => s.StuckEpisodes >= 1 || n - nudges0 >= 3);
            int offNudges = Math.Max(0, off.C.Nudges), onNudges = Math.Max(0, on.C.Nudges);
            string offVerdict = off.C.Leaves != 0 || offNudges != 0 ? "FAIL" : off.S.StuckEpisodes >= 1 ? "PASS" : "INCONCLUSIVE";
            row("CC28", offVerdict,
                "control for CC27, the same provoked walk (the probe's wrapper runs 1.13.0's old sequence; the pointer is frozen while a freed handle is named, up to 12 s) with RecoverStuckCursor switched off: at least one stuck episode (the same freed handle named for 500 ms or more), no nudge and no mouseleave on the page. Without an episode the walk provoked nothing and CC27 cannot be judged"
                + (off.HasOption ? "" : " (this build has no such option: the walk runs as it is)"),
                legText(off));
            string onVerdict;
            string why = "";
            if (!on.HasOption)
            {
                onVerdict = "FAIL";
                why = "this build has no recovery; ";
            }
            else if (off.S.StuckEpisodes < 1)
            {
                onVerdict = "INCONCLUSIVE";
                why = "the control (CC28) showed no stuck episode, so this walk provoked nothing; ";
            }
            else if (on.S.StuckEpisodes >= 1)
                onVerdict = "FAIL";
            else if (onNudges < 1)
            {
                onVerdict = "INCONCLUSIVE";
                why = "the walk with the recovery on met no stuck state that lasted 100 ms, so there was nothing to recover; ";
            }
            else
                onVerdict = on.C.Leaves == onNudges && on.C.LeavesWithButtons == 0 ? "PASS" : "FAIL";
            row("CC27", onVerdict,
                "the same provoked walk with the recovery on (the default): no stuck episode of 500 ms or more, at least one nudge, exactly as many mouseleave events on the page as nudges, and every one of them with no button down. Judged only when the control CC28 shows an episode"
                + (on.HasOption ? "" : " (this build has no recovery; against it this row fails, which is the counterproof)"),
                why + legText(on));
        }

        // CC30: a pointer at rest. A stuck name is provoked with the wrapper, then the probe stops: no posted move and no
        // WM_SETCURSOR, only peeks at what the browser names. The library's own timer has to find the freed name and nudge.
        private static void restRow(int attempts)
        {
            bool has = setRecover(true);
            int recovered = 0, transient = 0, failed = 0, unexplained = 0, noOnset = 0;
            var notes = new List<string>();
            for (int a = 0; a < attempts && recovered < 2; a++)
            {
                bool found = false;
                Rd seen = default;
                Interlocked.Exchange(ref oldClears, 0);
                oldSequence = true;
                try
                {
                    // The walk stops once the same freed handle has been named for 40 ms of reads: most freed names are gone
                    // within a millisecond and say nothing about a stuck state.
                    IntPtr deadNow = IntPtr.Zero; long deadSince = 0;
                    walk(30, 41 + a, true, r =>
                    {
                        if (r.NamedKind != Kind.Dead) { deadNow = IntPtr.Zero; return; }
                        if (r.Named != deadNow) { deadNow = r.Named; deadSince = r.T; }
                        if (!found && msF(r.T - deadSince) >= 40) { found = true; seen = r; oldSequence = false; }
                    }, () => found);
                }
                finally { oldSequence = false; }
                if (!found)
                {
                    noOnset++;
                    continue;
                }
                Counts cs0 = countsNow();
                int n0 = nudges();
                long t0 = seen.T;
                bool live = false;
                double liveAt = double.NaN;
                for (; msF(Stopwatch.GetTimestamp() - t0) < 450; )
                {
                    Rd p = peek();
                    if (p.NamedKind != Kind.Dead)
                    {
                        live = true;
                        liveAt = msF(p.T - t0);
                        break;
                    }
                    Thread.Sleep(5);
                }
                Thread.Sleep(150);
                settleCounters();
                int dn = nudges() - n0;
                Counts cd = since(cs0);
                string note = "attempt " + (a + 1) + ": freed name seen, " + (live ? "live again after " + f(liveAt) + " ms" : "still freed at 450 ms") + ", nudges +" + dn;
                if (live && dn == 0 && liveAt < 100) { transient++; note += " (a transient)"; }
                else if (live && dn == 1 && liveAt <= 400)
                {
                    // One nudge is one mouseleave and one mouseenter on the page. A move outside without the one back would
                    // still end the stuck name but leave the browser believing the pointer is outside.
                    note += ", page mouseleave " + cd.Leaves + " and mouseenter " + cd.Enters;
                    if (cd.Leaves == 1 && cd.Enters == 1) recovered++;
                    else { failed++; note += " (the nudge did not reach the page as one leave and one enter)"; }
                }
                else if (!live) { failed++; note += dn == 0 ? " (the timer did not complete the recovery)" : " (a nudge was sent and the name stayed freed)"; }
                else { unexplained++; note += " (unexplained)"; }
                if (notes.Count < 8) notes.Add(note);
                settleCounters();
                park();
            }
            string verdict = failed > 0 ? "FAIL" : recovered >= 1 && unexplained == 0 ? "PASS" : "INCONCLUSIVE";
            row("CC30", verdict,
                "a pointer at rest: a stuck name is provoked with the wrapper, then nothing is posted and no WM_SETCURSOR is sent (only peeks); within 400 ms the browser names a live handle again and the library's nudge counter rose by exactly one, so its own timer completed the recovery, and the page saw exactly one mouseleave and one mouseenter. The walk stops when the same freed handle has been named for 40 ms of reads (most freed names are gone within a millisecond); one that is gone within 100 ms without a nudge is still counted as a transient and not as a recovery; with no attempt that recovered by a nudge the row is INCONCLUSIVE. The row cannot tell the library's 50 ms look after an announced image from the 100 ms timer of a freed name it has seen: both end in the same nudge"
                + (has ? "" : " (this build has no recovery; against it a freed name is expected to stay)"),
                "recovered by the timer " + recovered + ", transients " + transient + ", not recovered " + failed + ", unexplained " + unexplained + ", attempts without a freed name in 30 s " + noOnset + "; " + string.Join("; ", notes));
        }

        // CC31: no nudge within 50 ms after a button went up. The library's nudge is called directly (the stuck state itself
        // cannot be made to order, and the real release that begins it is not posted here): right after a button-up the
        // call sends nothing, 80 ms later the same call sends. The second call is the control: it shows that nothing else
        // held the first one back.
        private static void quietRow()
        {
            MethodInfo nudge = windowObject?.GetType().GetMethod("nudgeStuckCursor", BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo clear = windowObject?.GetType().GetMethod("clearStuckRecord", BindingFlags.NonPublic | BindingFlags.Instance);
            if (nudge == null || clear == null)
            {
                row("CC31", "FAIL", "no nudge within 50 ms after a button went up", "this build has no recovery");
                return;
            }
            bool has = setRecover(true);
            park(600);
            int[] box = BoxP;
            int x = (int)Math.Round((box[0] + box[2] / 2.0) * scale), y = (int)Math.Round((box[1] + box[3] / 2.0) * scale);
            int n0 = nudges(), n1 = -1, n2 = -1;
            onOverlayThread(() =>
            {
                clear.Invoke(windowObject, null);
                SendMessage(window, WM_MOUSEMOVE, IntPtr.Zero, lp(x, y));
                SendMessage(window, WM_LBUTTONDOWN, (IntPtr)1, lp(x, y));
                SendMessage(window, WM_LBUTTONUP, IntPtr.Zero, lp(x, y));
                nudge.Invoke(windowObject, new object[] { Stopwatch.GetTimestamp(), 200L });
                n1 = nudges();
            });
            Thread.Sleep(80);
            onOverlayThread(() =>
            {
                nudge.Invoke(windowObject, new object[] { Stopwatch.GetTimestamp(), 200L });
                n2 = nudges();
                clear.Invoke(windowObject, null);
            });
            settleCounters();
            string verdict = n1 != n0 ? "FAIL" : n2 == n0 + 1 ? "PASS" : "INCONCLUSIVE";
            row("CC31", verdict,
                "no nudge within 50 ms after a button went up: the nudge asked for right after a posted press and release sends nothing, and the same ask 80 ms later sends one (the control: if that one is not sent either, something else holds the nudge back and the row is INCONCLUSIVE)",
                "nudges before " + n0 + ", right after the button-up " + n1 + ", 80 ms later " + n2 + (has ? "" : "; this build has no option"));
        }

        // ---- CC32-CC35: the library's rules, staged -------------------------------------------------------------------

        private static FieldInfo wf(string name) => windowObject?.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);

        private static MethodInfo wm(string name) => windowObject?.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance);

        // CC32 to CC34 call the library's own noteFreedName with a made-up freed handle while the overlay thread is held in
        // the probe's action, so no timer and no announcement of the browser runs between the calls and the times are the
        // probe's own. Each has a control that shows the nudge does go out when nothing is in its way.
        //   CC32: a name that has lasted 90 ms is not nudged, one that has lasted 130 ms is (the persistence time).
        //   CC33: nothing is sent while a button is held; the same record is nudged once the button is up (the control).
        //   CC34: two records in a row are not nudged less than 500 ms apart (the spacing belongs to the window, because the
        //   nudge itself makes the browser announce, which clears the record).
        private static void stagedRows()
        {
            MethodInfo note = wm("noteFreedName"), clear = wm("clearStuckRecord");
            FieldInfo lastNudge = wf("stuckLastNudge"), lastUp = wf("lastButtonUp");
            if (note == null || clear == null || lastNudge == null || lastUp == null)
            {
                foreach (string id in new[] { "CC32", "CC33", "CC34" })
                    row(id, "FAIL", "the library's nudge rules, staged", "this build has no recovery");
                return;
            }
            bool has = setRecover(true);
            park(600);
            int[] box = BoxP;
            int x = (int)Math.Round((box[0] + box[2] / 2.0) * scale), y = (int)Math.Round((box[1] + box[3] / 2.0) * scale);
            IntPtr dead = (IntPtr)0x7A57;
            object[] arg = { dead };
            // What earlier rows left behind is forgotten and the pointer is over the page.
            Action stage = () =>
            {
                clear.Invoke(windowObject, null);
                lastNudge.SetValue(windowObject, 0L);
                lastUp.SetValue(windowObject, 0L);
                SendMessage(window, WM_MOUSEMOVE, IntPtr.Zero, lp(x, y));
            };

            int a0 = -1, a1 = -1, a2 = -1;
            onOverlayThread(() =>
            {
                stage();
                a0 = nudges();
                note.Invoke(windowObject, arg);
                Thread.Sleep(90);
                note.Invoke(windowObject, arg);
                a1 = nudges();
                Thread.Sleep(40);
                note.Invoke(windowObject, arg);
                a2 = nudges();
                clear.Invoke(windowObject, null);
            });
            settleCounters();
            row("CC32", a1 != a0 ? "FAIL" : a2 == a0 + 1 ? "PASS" : "INCONCLUSIVE",
                "persistence time: a freed name the browser has gone on naming for 90 ms is not nudged, the same name at 130 ms is (the control: if that is not nudged either, something else holds the nudge back and the row is INCONCLUSIVE). A persistence time of 90 ms or less fails this row, one between 91 and 100 ms is not caught, one above 130 ms makes it INCONCLUSIVE",
                "nudges before " + a0 + ", at 90 ms " + a1 + ", at 130 ms " + a2 + (has ? "" : "; this build has no option"));

            int c0 = -1, c1 = -1, c2 = -1;
            onOverlayThread(() =>
            {
                stage();
                c0 = nudges();
                SendMessage(window, WM_LBUTTONDOWN, (IntPtr)1, lp(x, y));
                note.Invoke(windowObject, arg);
                Thread.Sleep(110);
                note.Invoke(windowObject, arg);
                c1 = nudges();
                SendMessage(window, WM_LBUTTONUP, IntPtr.Zero, lp(x, y));
                // The quiet time after a release is CC31's; here only the held button is under test.
                lastUp.SetValue(windowObject, 0L);
                note.Invoke(windowObject, arg);
                c2 = nudges();
                clear.Invoke(windowObject, null);
            });
            settleCounters();
            row("CC33", c1 != c0 ? "FAIL" : c2 == c0 + 1 ? "PASS" : "INCONCLUSIVE",
                "no nudge while a mouse button is held: a freed name that has lasted 110 ms with a posted button down is not nudged (under the capture the move outside does not help and would disturb a drag); the same record is nudged once the button is up (the control)",
                "nudges before " + c0 + ", with the button down " + c1 + ", after the button-up " + c2 + (has ? "" : "; this build has no option"));

            int b0 = -1, b1 = -1, b2 = -1, b3 = -1;
            onOverlayThread(() =>
            {
                stage();
                b0 = nudges();
                note.Invoke(windowObject, arg);
                Thread.Sleep(110);
                note.Invoke(windowObject, arg);
                b1 = nudges();
                // The announcement the nudge makes ends the record; the browser then names a dead handle again.
                clear.Invoke(windowObject, null);
                note.Invoke(windowObject, arg);
                Thread.Sleep(110);
                note.Invoke(windowObject, arg);
                b2 = nudges();
                Thread.Sleep(420);
                note.Invoke(windowObject, arg);
                b3 = nudges();
                clear.Invoke(windowObject, null);
            });
            settleCounters();
            string v34 = b1 != b0 + 1 ? "INCONCLUSIVE" : b2 != b1 ? "FAIL" : b3 == b1 + 1 ? "PASS" : "INCONCLUSIVE";
            row("CC34", v34,
                "spacing across records: a first nudge, then (the record cleared, as the browser's announcement does) a new freed name that has lasted 110 ms is not nudged 110 ms after the first nudge; the same record is nudged 530 ms after it (the control). Without the spacing a browser that goes dead again after every nudge is nudged every 150 ms",
                "nudges before " + b0 + ", first " + b1 + ", 110 ms after it " + b2 + ", 530 ms after it " + b3 + (has ? "" : "; this build has no option"));

            // The pointer is over the page and the page has reported it before the count starts.
            onOverlayThread(() => stage());
            settleCounters();
            Counts s0 = countsNow();
            int d0 = -1, d1 = -1;
            onOverlayThread(() =>
            {
                note.Invoke(windowObject, arg);
                Thread.Sleep(110);
                note.Invoke(windowObject, arg);
                d1 = nudges();
                clear.Invoke(windowObject, null);
            });
            d0 = s0.Nudges;
            settleCounters();
            Counts sd = since(s0);
            row("CC35", d1 != d0 + 1 ? "INCONCLUSIVE" : sd.Leaves == 1 && sd.Enters == 1 ? "PASS" : "FAIL",
                "what a nudge is to the page: one mouseleave and one mouseenter on its root element, so the pointer is inside for the browser again afterwards (a move outside without the one back leaves the browser believing the pointer is outside)",
                "nudges +" + (d1 - d0) + ", " + countsText(sd) + (has ? "" : "; this build has no option"));
        }

        // ---- CC36-CC48 and CC35b: what the staged rows leave open: the limits, the clearing, the wiring, the option, the position and what the page sees ----
        private static int standInReads;
        private static double lastPmX = -1, lastPmY = -1;

        // Runs a script in the page and waits for its result (JSON text), up to 3 s.
        private static string pageScript(string code)
        {
            bool done = false; string got = null;
            overlay.ExecuteScript(code, v => { got = v; done = true; });
            wait(() => done, 3000);
            return got;
        }

        private static void extraRows()
        {
            MethodInfo note = wm("noteFreedName"), clear = wm("clearStuckRecord");
            FieldInfo lastNudge = wf("stuckLastNudge"), lastUp = wf("lastButtonUp"), ptr = wf("pointerOver"), chg = wf("cursorChanges");
            if (note == null || clear == null || lastNudge == null || lastUp == null || ptr == null || chg == null)
            {
                row("CC36", "FAIL", "the library members the rows CC36-CC48 stage", "no members");
                return;
            }
            setRecover(true);
            park(600);
            int[] box = BoxP;
            int x = (int)Math.Round((box[0] + box[2] / 2.0) * scale), y = (int)Math.Round((box[1] + box[3] / 2.0) * scale);
            object[] arg = { (IntPtr)0x7A57 };
            Action stage = () =>
            {
                clear.Invoke(windowObject, null);
                lastNudge.SetValue(windowObject, 0L);
                lastUp.SetValue(windowObject, 0L);
                SendMessage(window, WM_MOUSEMOVE, IntPtr.Zero, lp(x, y));
            };
            // CC36: at most three nudges for one record
            int m0 = -1, m3 = -1, m4 = -1;
            onOverlayThread(() =>
            {
                stage();
                m0 = nudges();
                note.Invoke(windowObject, arg);
                Thread.Sleep(110); note.Invoke(windowObject, arg);
                Thread.Sleep(510); note.Invoke(windowObject, arg);
                Thread.Sleep(510); note.Invoke(windowObject, arg);
                m3 = nudges();
                Thread.Sleep(510); note.Invoke(windowObject, arg);
                m4 = nudges();
                clear.Invoke(windowObject, null);
            });
            settleCounters();
            row("CC36", m3 != m0 + 3 ? "INCONCLUSIVE" : m4 == m3 ? "PASS" : "FAIL", "at most three nudges for one record (the fourth ask, 510 ms after the third, sends nothing)",
                "nudges before " + m0 + ", after three asks " + m3 + ", after the fourth " + m4);
            // CC37: no nudge with the pointer not over the window
            int p0 = -1, p1 = -1, p2 = -1;
            onOverlayThread(() =>
            {
                stage();
                p0 = nudges();
                ptr.SetValue(windowObject, false);
                note.Invoke(windowObject, arg);
                Thread.Sleep(110); note.Invoke(windowObject, arg);
                p1 = nudges();
                ptr.SetValue(windowObject, true);
                note.Invoke(windowObject, arg);
                p2 = nudges();
                clear.Invoke(windowObject, null);
            });
            settleCounters();
            row("CC37", p1 != p0 ? "FAIL" : p2 == p0 + 1 ? "PASS" : "INCONCLUSIVE", "no nudge with the pointer not over the window; control: the same record is nudged once it is",
                "nudges before " + p0 + ", pointer away " + p1 + ", pointer back " + p2);
            // CC38: a newer announcement restarts the record
            int c0 = -1, c1 = -1, c2 = -1;
            onOverlayThread(() =>
            {
                stage();
                c0 = nudges();
                note.Invoke(windowObject, arg);
                Thread.Sleep(60);
                chg.SetValue(windowObject, (int)chg.GetValue(windowObject) + 1);
                note.Invoke(windowObject, arg);
                Thread.Sleep(60); note.Invoke(windowObject, arg);
                c1 = nudges();
                Thread.Sleep(60); note.Invoke(windowObject, arg);
                c2 = nudges();
                clear.Invoke(windowObject, null);
            });
            settleCounters();
            row("CC38", c1 != c0 ? "FAIL" : c2 == c0 + 1 ? "PASS" : "INCONCLUSIVE", "a newer announcement restarts the record: the same freed name 120 ms after the first sight but 60 ms after the announcement is not nudged; control 60 ms later is",
                "nudges before " + c0 + ", at 60 ms after the announcement " + c1 + ", at 120 ms " + c2);
            // CC42: releaseMouseForClickThrough clears the record
            MethodInfo rel = wm("releaseMouseForClickThrough");
            int k0 = -1, k1 = -1;
            onOverlayThread(() =>
            {
                stage();
                k0 = nudges();
                note.Invoke(windowObject, arg);
                Thread.Sleep(110);
                rel.Invoke(windowObject, null);
                SendMessage(window, WM_MOUSEMOVE, IntPtr.Zero, lp(x, y));
                note.Invoke(windowObject, arg);
                k1 = nudges();
                clear.Invoke(windowObject, null);
            });
            settleCounters();
            row("CC42", k1 == k0 ? "PASS" : "FAIL", "switching click-through on clears the record: a name first seen 110 ms before, then click-through on and the pointer back, is a new record, not nudged at once",
                "nudges before " + k0 + ", after " + k1);
            // CC43: Hide clears the record
            MethodInfo hide = windowObject.GetType().GetMethod("Hide"), show = windowObject.GetType().GetMethod("Show");
            int h0 = -1, h1 = -1; bool vis = false;
            onOverlayThread(() =>
            {
                stage();
                h0 = nudges();
                note.Invoke(windowObject, arg);
                Thread.Sleep(110);
                hide.Invoke(windowObject, new object[] { null });
                show.Invoke(windowObject, new object[] { null });
                SendMessage(window, WM_MOUSEMOVE, IntPtr.Zero, lp(x, y));
                vis = (bool)wf("isVisible").GetValue(windowObject) && (bool)wf("pointerOver").GetValue(windowObject);
                note.Invoke(windowObject, arg);
                h1 = nudges();
                clear.Invoke(windowObject, null);
            });
            settleCounters();
            row("CC43", !vis ? "INCONCLUSIVE" : h1 == h0 ? "PASS" : "FAIL", "Hide clears the record: a name first seen 110 ms before, then Hide, Show and the pointer back, is a new record",
                "nudges before " + h0 + ", after " + h1 + ", visible and pointer over again: " + vis);
            // CC44: the second move of the nudge goes to where the pointer is. The page reports its mouse moves ("pm=")
            // only while a row asks for it (window.__pm): a message for every move of every walk would be work on the
            // overlay thread that those walks did not have when their numbers were measured.
            pageScript("window.__pm=true;1");
            lastPmX = -1; lastPmY = -1;
            int q0 = -1, q1 = -1;
            onOverlayThread(() =>
            {
                stage();
                q0 = nudges();
                note.Invoke(windowObject, arg);
                Thread.Sleep(110);
                note.Invoke(windowObject, arg);
                q1 = nudges();
                clear.Invoke(windowObject, null);
            });
            settleCounters();
            double ex = x / scale, ey = y / scale;
            row("CC44", q1 != q0 + 1 ? "INCONCLUSIVE" : Math.Abs(lastPmX - ex) <= 1.5 && Math.Abs(lastPmY - ey) <= 1.5 ? "PASS" : "FAIL", "the nudge's second move lands where the pointer is: the page's last mousemove is at the staged point",
                "expected " + f(ex) + "," + f(ey) + ", page's last mousemove " + f(lastPmX) + "," + f(lastPmY));

            // CC48: the system reports the pointer gone (WM_MOUSELEAVE) and the window forgets where the page last saw
            // it. What the pointer's return does first is WM_SETCURSOR, before any mouse move: a recovery that falls
            // due at that moment must not send the page back to the place the pointer had left. With no real pointer
            // over the HUD the library then finds no position and sends nothing. When the real pointer is over the HUD
            // (a real desktop), a nudge is right, and the page's last mousemove must be where the real pointer is.
            {
                FieldInfo have = wf("haveMouse");
                if (have == null)
                    row("CC48", "FAIL", "after WM_MOUSELEAVE the window has forgotten the last position sent to the page", "this build has no such field");
                else
                {
                    bool known = false, forgotten = false, realOver = false, moved = false;
                    int e0 = -1, e1 = -1;
                    double rx = -1, ry = -1;
                    lastPmX = -1; lastPmY = -1;
                    onOverlayThread(() =>
                    {
                        stage();
                        known = (bool)have.GetValue(windowObject);
                        SendMessage(window, WM_MOUSELEAVE, IntPtr.Zero, (IntPtr)OwnLeave);
                        forgotten = !(bool)have.GetValue(windowObject);
                        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
                        realOver = GetCursorInfo(ref ci) && WindowFromPoint(new Point(ci.x, ci.y)) == window;
                        if (realOver && GetWindowRect(window, out RECT wr))
                        {
                            rx = (ci.x - wr.left) / scale;
                            ry = (ci.y - wr.top) / scale;
                        }
                        // What WM_SETCURSOR for the client area does when the pointer is back, without the move that follows.
                        ptr.SetValue(windowObject, true);
                        e0 = nudges();
                        note.Invoke(windowObject, arg);
                        Thread.Sleep(110);
                        note.Invoke(windowObject, arg);
                        e1 = nudges();
                        clear.Invoke(windowObject, null);
                        ptr.SetValue(windowObject, false);
                        var cj = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
                        moved = !GetCursorInfo(ref cj) || cj.x != ci.x || cj.y != ci.y;
                    });
                    settleCounters();
                    bool atReal = Math.Abs(lastPmX - rx) <= 1.5 && Math.Abs(lastPmY - ry) <= 1.5;
                    string v48 = !known ? "INCONCLUSIVE" : !forgotten ? "FAIL"
                        : !realOver ? (e1 == e0 ? "PASS" : "FAIL")
                        : e1 != e0 + 1 || moved ? "INCONCLUSIVE" : atReal ? "PASS" : "FAIL";
                    row("CC48", v48,
                        "the system reports the pointer gone (WM_MOUSELEAVE): the window forgets the last position it sent to the page, and a recovery that falls due before the next mouse message (the pointer is back, WM_SETCURSOR came first, a freed name has lasted 110 ms) does not send the page back to the place the pointer had left. With no real pointer over the HUD it sends nothing; with the real pointer over it, the page's last mousemove is where the real pointer is (INCONCLUSIVE when the real pointer moved during the row)",
                        "position known before the leave " + known + ", forgotten after it " + forgotten + ", nudges " + e0 + " -> " + e1
                        + (realOver ? "; the real pointer is over the HUD at " + f(rx) + "," + f(ry) + " (the staged point is " + f(ex) + "," + f(ey) + "), the page's last mousemove " + f(lastPmX) + "," + f(lastPmY) + (moved ? ", the real pointer moved" : "")
                            : "; the real pointer is not over the HUD"));
                }
            }
            pageScript("window.__pm=false;1");

            // CC35b: what a nudge is to the page, counted in detail by listeners the probe adds for this row and removes
            // after it. Five nudges, each for a record of its own, the pointer resting on box A, an element of its own,
            // so the row also shows what the element under the pointer gets and how long the pointer is "outside" for
            // the page (from the root's mouseleave to its mouseenter).
            {
                const int Rounds = 5;
                int ax = (int)Math.Round((BoxA[0] + BoxA[2] / 2.0) * scale), ay = (int)Math.Round((BoxA[1] + BoxA[3] / 2.0) * scale);
                string install = "(function(){if(window.__px){return 0;}var c={rl:0,re:0,bl:0,be:0,pl:0,pe:0,mo:0,mv:0,mm:0,mx:0,last:'',tl:0,gaps:[],h:[]};window.__px=c;"
                    + "var r=document.documentElement,a=document.getElementById('imga');"
                    + "function on(t,n,f){t.addEventListener(n,f);c.h.push([t,n,f]);}"
                    + "on(r,'mouseleave',function(){c.rl++;c.tl=performance.now();});"
                    + "on(r,'mouseenter',function(){c.re++;if(c.tl){c.gaps.push(performance.now()-c.tl);c.tl=0;}});"
                    + "on(a,'mouseleave',function(){c.bl++;});on(a,'mouseenter',function(){c.be++;});"
                    + "on(r,'pointerleave',function(){c.pl++;});on(r,'pointerenter',function(){c.pe++;});"
                    + "on(document,'mouseout',function(){c.mo++;});on(document,'mouseover',function(){c.mv++;});"
                    + "on(document,'mousemove',function(e){c.mm++;if(e.clientX<0||e.clientY<0||e.clientX>=window.innerWidth||e.clientY>=window.innerHeight){c.mx++;c.last=e.clientX+' '+e.clientY;}});"
                    + "return 1;})()";
                string zero = "(function(){var c=window.__px;if(!c){return 0;}c.rl=c.re=c.bl=c.be=c.pl=c.pe=c.mo=c.mv=c.mm=c.mx=0;c.last='';c.tl=0;c.gaps=[];return 1;})()";
                string read = "(function(){var c=window.__px;if(!c){return '';}var g=c.gaps.slice().sort(function(p,q){return p-q;});"
                    + "function t(v){return v===undefined?'n/a':v.toFixed(2);}"
                    + "return [c.rl,c.re,c.bl,c.be,c.pl,c.pe,c.mo,c.mv,c.mm,c.mx,(document.querySelector('#imga:hover')?1:0),g.length,t(g[0]),t(g[Math.floor(g.length/2)]),t(g[g.length-1])].join(',')+';'+c.last;})()";
                string remove = "(function(){var c=window.__px;if(!c){return 0;}for(var i=0;i<c.h.length;i++){c.h[i][0].removeEventListener(c.h[i][1],c.h[i][2]);}window.__px=undefined;return 1;})()";
                pageScript(install);
                onOverlayThread(() =>
                {
                    clear.Invoke(windowObject, null);
                    lastNudge.SetValue(windowObject, 0L);
                    lastUp.SetValue(windowObject, 0L);
                    SendMessage(window, WM_MOUSEMOVE, IntPtr.Zero, lp(ax, ay));
                });
                Thread.Sleep(400);
                string before = (pageScript(read) ?? "").Trim('"');
                pageScript(zero);
                int g0 = nudges(), g1 = -1;
                for (int round = 0; round < Rounds; round++)
                {
                    onOverlayThread(() =>
                    {
                        clear.Invoke(windowObject, null);
                        lastNudge.SetValue(windowObject, 0L);
                        note.Invoke(windowObject, arg);
                        Thread.Sleep(110);
                        note.Invoke(windowObject, arg);
                        clear.Invoke(windowObject, null);
                    });
                    Thread.Sleep(150);
                }
                settleCounters();
                g1 = nudges();
                string got = (pageScript(read) ?? "").Trim('"');
                pageScript(remove);
                string[] halves = got.Split(';');
                string[] n = halves[0].Split(',');
                string[] nb = before.Split(';')[0].Split(',');
                string text = n.Length < 15
                    ? "the page did not report (" + got + ")"
                    : "on the root element mouseleave " + n[0] + " and mouseenter " + n[1] + ", pointerleave " + n[4] + " and pointerenter " + n[5]
                        + "; on the box under the pointer mouseleave " + n[2] + " and mouseenter " + n[3]
                        + "; on the document mouseout " + n[6] + " and mouseover " + n[7]
                        + "; mousemove " + n[8] + ", of them at a point outside the viewport " + n[9]
                        + (halves.Length > 1 && halves[1].Length > 0 ? " (clientX clientY " + halves[1] + ")" : "")
                        + "; the box matched :hover before the nudges " + (nb.Length >= 11 && nb[10] == "1" ? "yes" : "no") + " and after them " + (n[10] == "1" ? "yes" : "no")
                        + "; from the root's mouseleave to its mouseenter (the page's own clock, " + n[11] + " pairs): shortest " + n[12] + " ms, median " + n[13] + " ms, longest " + n[14] + " ms";
                row("CC35b", "MEASUREMENT",
                    "what a nudge is to the page in detail, " + Rounds + " nudges with the pointer resting on box A: the events on the root element, on the element under the pointer and on the document, counted by listeners added for this row, and the time the pointer is outside for the page",
                    "nudges +" + (g1 - g0) + "; " + text);
            }

            // CC45: the real5 fault's shape: the browser announces an image that is alive, frees it within a millisecond and names nothing
            // after that, the pointer rests (no WM_SETCURSOR). Only the library's own look 50 ms later finds the freed name.
            {
                FieldInfo cf5 = windowObject.GetType().GetField("compositionController", BindingFlags.NonPublic | BindingFlags.Instance);
                object callback = windowObject.GetType().GetField("cursorChangedCallback", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(windowObject);
                IntPtr callbackPointer = (IntPtr)callback.GetType().GetField("Pointer", BindingFlags.Public | BindingFlags.Instance).GetValue(callback);
                Delegate invoke = Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(callbackPointer), 3 * IntPtr.Size), typeof(InvokeEvent));
                IntPtr fake5 = buildStandIn();
                IntPtr real5 = IntPtr.Zero;
                int z0 = -1, z1 = -1;
                onOverlayThread(() =>
                {
                    stage();
                    real5 = (IntPtr)cf5.GetValue(windowObject);
                    IntPtr cur = makeCursor(HotAX, HotAY, 200);
                    standInHandle = cur; standInId = 0;
                    cf5.SetValue(windowObject, fake5);
                    z0 = nudges();
                    invoke.DynamicInvoke(callbackPointer, IntPtr.Zero, IntPtr.Zero);
                    SetCursor(arrowH);
                    DestroyIcon(cur);
                });
                Thread.Sleep(450);
                onOverlayThread(() => { z1 = nudges(); cf5.SetValue(windowObject, real5); standInHandle = IntPtr.Zero; clear.Invoke(windowObject, null); });
                settleCounters();
                row("CC45", z1 == z0 + 1 ? "PASS" : z1 == z0 ? "FAIL" : "INCONCLUSIVE", "an announced image that is freed at once and a pointer at rest: the library's own look finds it and nudges once",
                    "nudges +" + (z1 - z0));
            }

            // CC46: the cursor timer is one-shot: an announced live image is looked at once, 50 ms later, and not again
            {
                FieldInfo cf6 = windowObject.GetType().GetField("compositionController", BindingFlags.NonPublic | BindingFlags.Instance);
                object cb6 = windowObject.GetType().GetField("cursorChangedCallback", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(windowObject);
                IntPtr cp6 = (IntPtr)cb6.GetType().GetField("Pointer", BindingFlags.Public | BindingFlags.Instance).GetValue(cb6);
                Delegate inv6 = Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(cp6), 3 * IntPtr.Size), typeof(InvokeEvent));
                IntPtr fake6 = buildStandIn();
                IntPtr real6 = IntPtr.Zero, cur6 = IntPtr.Zero;
                int y1 = -1, y2 = -1;
                onOverlayThread(() =>
                {
                    stage();
                    real6 = (IntPtr)cf6.GetValue(windowObject);
                    cur6 = makeCursor(HotAX, HotAY, 200);
                    standInHandle = cur6; standInId = 0;
                    cf6.SetValue(windowObject, fake6);
                    standInReads = 0;
                    inv6.DynamicInvoke(cp6, IntPtr.Zero, IntPtr.Zero);
                });
                Thread.Sleep(250);
                onOverlayThread(() => { y1 = standInReads; });
                Thread.Sleep(400);
                onOverlayThread(() => { y2 = standInReads; cf6.SetValue(windowObject, real6); standInHandle = IntPtr.Zero; SetCursor(arrowH); DestroyIcon(cur6); clear.Invoke(windowObject, null); });
                settleCounters();
                row("CC46", y1 < 2 ? "INCONCLUSIVE" : y2 == y1 ? "PASS" : "FAIL", "the cursor timer is one-shot: after an announced live image the library looks once more and then no more",
                    "getter reads at 250 ms " + y1 + ", at 650 ms " + y2);
            }

            // CC47: the option a consumer sets reaches the window
            {
                var o47 = new OverlayOptions { Transparent = true, Interactive = true, Width = 200, Height = 150 };
                PropertyInfo p47 = typeof(OverlayOptions).GetProperty("RecoverStuckCursor");
                p47.SetValue(o47, false);
                IWebOverlay ov47 = WebOverlays.Create("CC47", o47);
                object w47 = ov47?.GetType().GetField("window", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ov47);
                object opts47 = w47?.GetType().GetField("options", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(w47);
                object v47 = opts47 == null ? null : p47.GetValue(opts47);
                try { ov47?.Dispose(); } catch { }
                row("CC47", v47 == null ? "INCONCLUSIVE" : (bool)v47 == false ? "PASS" : "FAIL", "RecoverStuckCursor=false given to Create reaches the window's own options", "window option " + (v47 ?? "n/a"));
            }

            // CC39-CC41 with the stand-in installed for a stretch in which the library's own timer runs
            wiring("CC39", 0, true, true, 450, arg, stage, 1);
            wiring("CC40", 32649, true, true, 450, arg, stage, 0);
            // CC41: timer message with the pointer away: no read of the getters
            FieldInfo controllerField = windowObject.GetType().GetField("compositionController", BindingFlags.NonPublic | BindingFlags.Instance);
            IntPtr fake = buildStandIn();
            IntPtr real = IntPtr.Zero;
            onOverlayThread(() => { stage(); real = (IntPtr)controllerField.GetValue(windowObject); standInHandle = (IntPtr)0x7A57; standInId = 0; controllerField.SetValue(windowObject, fake); ptr.SetValue(windowObject, false); standInReads = 0; });
            PostMessage(window, 0x0113, (IntPtr)2, IntPtr.Zero);
            Thread.Sleep(80);
            int r1 = standInReads;
            onOverlayThread(() => { ptr.SetValue(windowObject, true); });
            PostMessage(window, 0x0113, (IntPtr)2, IntPtr.Zero);
            Thread.Sleep(80);
            int r2 = standInReads;
            onOverlayThread(() => { controllerField.SetValue(windowObject, real); standInHandle = IntPtr.Zero; clear.Invoke(windowObject, null); });
            settleCounters();
            row("CC41", r1 != 0 ? "FAIL" : r2 > 0 ? "PASS" : "INCONCLUSIVE", "the cursor timer reads the browser only with the pointer over the window; control: with it over, the same timer message reads",
                "getter reads with the pointer away " + r1 + ", with it over " + r2);
        }

        private static void wiring(string id, uint sysId, bool a, bool b, int waitMs, object[] arg, Action stage, int expect)
        {
            FieldInfo controllerField = windowObject.GetType().GetField("compositionController", BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo clear = wm("clearStuckRecord");
            IntPtr fake = buildStandIn();
            IntPtr real = IntPtr.Zero;
            int n0 = -1, n1 = -1;
            onOverlayThread(() =>
            {
                stage();
                real = (IntPtr)controllerField.GetValue(windowObject);
                IntPtr cur = makeCursor(HotAX, HotAY, 200);
                DestroyIcon(cur);
                standInHandle = cur; standInId = sysId;
                controllerField.SetValue(windowObject, fake);
                n0 = nudges();
                SendMessage(window, WM_SETCURSOR, window, (IntPtr)(HTCLIENT | ((int)WM_MOUSEMOVE << 16)));
            });
            Thread.Sleep(waitMs);
            onOverlayThread(() => { n1 = nudges(); controllerField.SetValue(windowObject, real); standInHandle = IntPtr.Zero; standInId = 0; clear.Invoke(windowObject, null); });
            settleCounters();
            int d = n1 - n0;
            row(id, d == expect ? "PASS" : d > expect && expect == 0 ? "FAIL" : d == 0 ? "FAIL" : "INCONCLUSIVE",
                "the library's own wiring with a freed handle named by a stand-in for the browser for " + waitMs + " ms (system id " + sysId + "): " + (expect == 1 ? "its timer nudges once" : "a system cursor named alongside is no stuck name, no nudge"),
                "nudges +" + d);
        }


        // ---- entry -------------------------------------------------------------------------------------------

        internal static void Run(string[] args)
        {
            string sub = args.Length > 0 && !args[0].StartsWith("--") ? args[0] : "all";
            if (sub != "all" && sub != "win32" && sub != "walk" && sub != "freed" && sub != "away" && sub != "close" && sub != "capture" && sub != "recovery")
            {
                Console.WriteLine("FAIL unknown cursor-churn sub-mode '" + sub + "' (none, win32, walk, freed, away, close, capture, recovery)");
                Environment.Exit(2);
            }
            watchdog(int.Parse(arg(args, "--watchdog", sub == "all" ? "1800" : "1200")));
            noRecovery = flag(args, "--no-recovery");
            bgImage = flag(args, "--bg-image");
            timeBeginPeriod(1);
            Console.WriteLine("== cursor-churn " + sub + " (library " + typeof(WebOverlays).Assembly.GetName().Version + ")");
            if (sub == "win32")
                win32Rows();
            else if (sub == "freed")
            {
                if (!bringUp("CursorChurnFreed"))
                    Environment.Exit(1);
                destroyabilityRow();
                getterCostRow();
                freedRows();
                counterRow();
                tearDown();
            }
            else if (sub == "away")
            {
                if (!bringUp("CursorChurnAway"))
                    Environment.Exit(1);
                awayRows();
                tearDown();
            }
            else if (sub == "capture")
            {
                if (!bringUp("CursorChurnCapture"))
                    Environment.Exit(1);
                captureRow();
                realBrowserCaptureRow();
                tearDown();
            }
            else if (sub == "recovery")
            {
                if (!bringUp("CursorChurnRecovery"))
                    Environment.Exit(1);
                recoveryRows(int.Parse(arg(args, "--leg-seconds", "240")));
                restRow(int.Parse(arg(args, "--rest-attempts", "12")));
                quietRow();
                stagedRows();
                extraRows();
                tearDown();
            }
            else if (sub == "close")
            {
                if (!bringUp("CursorChurnClose"))
                    Environment.Exit(1);
                closeRow();
            }
            else if (sub == "walk")
            {
                if (!bringUp("CursorChurnWalk"))
                    Environment.Exit(1);
                int seconds = int.Parse(arg(args, "--seconds", "180"));
                bool freeze = !flag(args, "--no-freeze");
                oldSequence = flag(args, "--old-sequence");
                Counts w0 = countsNow();
                List<Rd> rs = walk(seconds, int.Parse(arg(args, "--seed", "31")), freeze);
                oldSequence = false;
                settleCounters();
                row("CCW", "MEASUREMENT", "random walk, " + seconds + " s, pointer " + (freeze ? "frozen while a freed handle is named" : "never frozen")
                    + (oldSequence || flag(args, "--old-sequence") ? ", with the wrapper's old sequence" : "") + (noRecovery ? ", RecoverStuckCursor off" : ""),
                    line(stat(rs)) + "; " + countsText(since(w0)));
                tearDown();
            }
            else
            {
                win32Rows();
                if (!bringUp("CursorChurnProbe"))
                {
                    row("CC6", "FAIL", "the HUD came up", "see above");
                    Console.WriteLine(failedRows + " FAILURES");
                    Environment.Exit(Math.Min(failedRows, 100));
                }
                int counter = changes();
                row("CC6", counter >= 0, "set-up: an interactive HUD with a page of image cursors came up, its window and composition controller are reachable, and the library counts CursorChanged",
                    "scale " + scale + ", controller " + h(composition) + ", system arrow " + h(arrowH) + ", hand " + h(handH) + ", CursorChanged counter " + counter
                    + ", freed-name counter " + privateInt("cursorFreedNames") + ", copy counter " + privateInt("cursorCopiesShown") + " (-1: this build has none)");
                churnRows();
                applyAtOnceRows();
                captureRow();
                realBrowserCaptureRow();
                walkRow(int.Parse(arg(args, "--walk-seconds", "60")));
                destroyabilityRow();
                getterCostRow();
                freedRows();
                counterRow();
                regressionRows();
                provocationRows(int.Parse(arg(args, "--provoke-seconds", "40")));
                closeRow();
                // On a window of their own: after the rows above, in one process, the browser of the first window was
                // measured to stay out of the stuck state for 240 s of the provocation on the second machine (the control CC28
                // showed no episode and the rows were INCONCLUSIVE); a fresh window provoked it in most runs of the mode
                // "recovery", but the stuck state is a lottery and one such run met none in 240 s.
                if (!bringUp("CursorChurnRecovery"))
                    row("CC27", "FAIL", "the recovery rows' own HUD came up", "see above");
                else
                {
                    recoveryRows(int.Parse(arg(args, "--leg-seconds", "240")));
                    restRow(int.Parse(arg(args, "--rest-attempts", "12")));
                    quietRow();
                    stagedRows();
                    extraRows();
                    tearDown();
                }
            }
            finish();
        }

        // The exit code is the number of rows that failed or could not be judged: a run in which a provocation provoked
        // nothing is not a pass.
        private static void finish()
        {
            Console.WriteLine((failedRows == 0 ? (inconclusiveRows == 0 ? "ALL PASS" : "NO FAILURE") : failedRows + " FAILURES")
                + (inconclusiveRows > 0 ? ", " + inconclusiveRows + " INCONCLUSIVE (a row that could not be judged is not a pass, and counts in the exit code)" : "") + " (MEASUREMENT lines judge nothing)");
            Environment.Exit(Math.Min(failedRows + inconclusiveRows, 100));
        }

        // ---- the real-input variant: for a person at a desktop --------------------------------------------------------

        private static volatile bool samplerRun;
        private static readonly List<(long T, IntPtr H, int Flags)> shownChanges = new List<(long, IntPtr, int)>();
        private static long spyAnswers, spySameBefore, spyFreedNamed, spyNullAfter;
        private static WndProcDelegate spy, backdropProc;
        private static IntPtr spyOld, backdropOld;

        private static int noCursorSamples(List<(long T, IntPtr H, int Flags)> list) =>
            list.Count(x => x.H == IntPtr.Zero || (x.Flags & 1) == 0);

        private static void startSampler()
        {
            samplerRun = true;
            var t = new Thread(() =>
            {
                IntPtr lastH = new IntPtr(-1);
                int lastF = -1;
                while (samplerRun)
                {
                    var ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
                    GetCursorInfo(ref ci);
                    if (ci.hCursor != lastH || ci.flags != lastF)
                    {
                        lock (shownChanges) shownChanges.Add((Stopwatch.GetTimestamp(), ci.hCursor, ci.flags));
                        lastH = ci.hCursor;
                        lastF = ci.flags;
                    }
                    Thread.Sleep(1);
                }
            }) { IsBackground = true, Name = "CursorInfoSampler" };
            t.Start();
        }

        // The spy wraps the window procedure the way a consumer's diagnostic does: for every WM_SETCURSOR the system sends
        // it records whether the thread's cursor was already the named handle, whether the named handle was freed, and
        // what the thread's cursor is afterwards.
        private static void installSpy()
        {
            onOverlayThread(() =>
            {
                spyOld = GetWindowLongPtr(window, -4);
                spy = (hwnd, msg, wp, lpar) =>
                {
                    if (msg == WM_SETCURSOR)
                        spyHits.AddOrUpdate((int)(lpar.ToInt64() & 0xFFFF), 1, (k, v) => v + 1);
                    if (msg == WM_SETCURSOR && (lpar.ToInt64() & 0xFFFF) == HTCLIENT)
                    {
                        IntPtr before = GetCursor();
                        slot<GetPointer>(7)(composition, out IntPtr named);
                        Kind nk = classify(named, out _);
                        IntPtr ret = CallWindowProc(spyOld, hwnd, msg, wp, lpar);
                        Interlocked.Increment(ref spyAnswers);
                        if (named != IntPtr.Zero && before == named) Interlocked.Increment(ref spySameBefore);
                        if (nk == Kind.Dead) Interlocked.Increment(ref spyFreedNamed);
                        if (GetCursor() == IntPtr.Zero) Interlocked.Increment(ref spyNullAfter);
                        return ret;
                    }
                    return CallWindowProc(spyOld, hwnd, msg, wp, lpar);
                };
                SetWindowLongPtr(window, -4, Marshal.GetFunctionPointerForDelegate(spy));
            });
        }

        private static void resetSpy()
        {
            Interlocked.Exchange(ref spyAnswers, 0);
            Interlocked.Exchange(ref spySameBefore, 0);
            Interlocked.Exchange(ref spyFreedNamed, 0);
            Interlocked.Exchange(ref spyNullAfter, 0);
            spyHits.Clear();
            backdropHits.Clear();
            lock (shownChanges) shownChanges.Clear();
        }

        // The kind of a cursor the system shows, by name: the image's kind also when it is a freed one the probe saw alive.
        private static string kindName(IntPtr c, IntPtr cross)
        {
            if (c == IntPtr.Zero) return "Null";
            if (c == cross) return "Cross";
            Kind k = resolve(classify(c, out bool alive), c);
            return !alive && isImage(k) ? k + "(freed)" : k.ToString();
        }

        // The real left button, for the captured drag of --capture. buttonHeld says that this probe pressed it and has not
        // let it go; releaseButton is safe to call at any time and from any thread (an extra button-up with nothing held
        // does nothing), and is called in every place the probe can leave while the button is down.
        private static volatile bool buttonHeld;

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT { public uint type; public MOUSEINPUT mi; }

        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, ref INPUT input, int size);

        private static bool sendLeftButton(bool down)
        {
            var input = new INPUT { type = 0 /* INPUT_MOUSE */, mi = new MOUSEINPUT { dwFlags = down ? 0x0002u : 0x0004u } };
            return SendInput(1, ref input, Marshal.SizeOf(typeof(INPUT))) == 1;
        }

        private static readonly object buttonLock = new object();

        private static void releaseButton(bool quiet = false)
        {
            lock (buttonLock)
            {
                if (!buttonHeld)
                    return;
                bool sent = sendLeftButton(false);
                buttonHeld = false;
                // A planned release of the click harvest is not reported one by one; one that failed always is.
                if (!quiet || !sent)
                    Console.WriteLine("the left button was let go" + (sent ? "" : " (SendInput failed, release it by hand)"));
            }
        }

        // Whether the window under a screen point belongs to this process (the HUD or the backdrop).
        private static bool ownWindowAt(int x, int y, out IntPtr root, out uint pid)
        {
            IntPtr under = WindowFromPoint(new Point(x, y));
            root = under == IntPtr.Zero ? IntPtr.Zero : GetAncestor(under, 2);
            pid = 0;
            if (root != IntPtr.Zero)
                GetWindowThreadProcessId(root, out pid);
            return root != IntPtr.Zero && pid == (uint)Process.GetCurrentProcess().Id;
        }

        // The one place that moves the real pointer. The window under the target must belong to this process (the HUD or
        // the backdrop), or the probe stops before the move: nothing else is ever sent a pointer it did not ask for.
        private static void moveReal(int x, int y)
        {
            if (!ownWindowAt(x, y, out IntPtr root, out uint pid))
            {
                // A button the probe holds is let go before the process ends: a failed run never leaves it down.
                releaseButton();
                samplerRun = false;
                Console.WriteLine("STOP: the window under " + x + "," + y + " is " + h(root) + (root == IntPtr.Zero ? "" : " of process " + pid) + ", not a window of the probe. The pointer was not moved. Close what covers the probe's windows (or move them) and run again.");
                Environment.Exit(4);
            }
            SetCursorPos(x, y);
        }

        internal static void RunReal(string[] args)
        {
            if (!flag(args, "--yes-real-input"))
            {
                Console.WriteLine("cursor-churn-real drives the REAL pointer with SetCursorPos, for minutes. With --capture N, and with --clicks in the harvest, it also presses and releases the REAL left button with SendInput (N cycles of a drag that starts on the HUD and ends on a window beside it; or clicks on the HUD's image boxes). It is written for a person at a desktop that nobody else is using, and is not run by scripts.");
                Console.WriteLine("Switches: --harvest S (random walk, seconds), --lifecycle N (cycles of the HUD's life), --capture N (cycles of a captured drag; given alone, only that part runs), --clicks (the harvest presses and releases the REAL left button, with --one-in N, --hold-min T, --hold-max T), --bg-image, --no-recovery.");
                Console.WriteLine("Run it again with --yes-real-input to confirm. Before every move, and before every button press, the probe checks that the window under the target point belongs to its own process, and stops if it does not. A button the probe holds is let go again on every way out.");
                Environment.Exit(3);
            }
            realMode = true;
            clickMode = flag(args, "--clicks");
            bgImage = flag(args, "--bg-image");
            noRecovery = flag(args, "--no-recovery");
            clickOneIn = Math.Max(1, int.Parse(arg(args, "--one-in", "12")));
            clickHoldMin = Math.Max(1, int.Parse(arg(args, "--hold-min", "3")));
            clickHoldMax = Math.Max(clickHoldMin, int.Parse(arg(args, "--hold-max", "24")));
            int harvestSeconds = int.Parse(arg(args, "--harvest", "0"));
            int lifecycleCycles = int.Parse(arg(args, "--lifecycle", "0"));
            int captureCycles = int.Parse(arg(args, "--capture", "0"));
            if (harvestSeconds == 0 && lifecycleCycles == 0 && captureCycles == 0)
                harvestSeconds = 150;
            watchdog(int.Parse(arg(args, "--watchdog", (harvestSeconds + lifecycleCycles * 30 + captureCycles * 40 + 120).ToString())));
            // Every way out of the process lets the button go (Environment.Exit runs this; a crash is caught below).
            AppDomain.CurrentDomain.ProcessExit += (s, e) => releaseButton();
            AppDomain.CurrentDomain.UnhandledException += (s, e) => releaseButton();
            Console.CancelKeyPress += (s, e) => releaseButton();
            timeBeginPeriod(1);
            if (!bringUp("CursorChurnRealProbe"))
                Environment.Exit(1);
            GetWindowRect(window, out RECT rect);
            Point at(int[] b, int n) => new Point(rect.left + (int)Math.Round((b[0] + b[2] / 2.0 + (n % 5) * 3 - 6) * scale),
                rect.top + (int)Math.Round((b[1] + b[3] / 2.0 + (n % 3) * 2 - 2) * scale));
            installSpy();
            startSampler();
            Console.WriteLine("== cursor-churn-real (library " + typeof(WebOverlays).Assembly.GetName().Version + "): window " + h(window) + ", scale " + scale + ", rect "
                + rect.left + "," + rect.top + "," + rect.right + "," + rect.bottom);
            if (harvestSeconds > 0)
                realHarvest(harvestSeconds, at);
            if (lifecycleCycles > 0)
                realLifecycle(lifecycleCycles, rect, at);
            if (captureCycles > 0)
                realCapture(captureCycles, rect, at);
            releaseButton();
            samplerRun = false;
            Thread.Sleep(50);
            tearDown();
            finish();
        }

        // The random walk of CC11 under the real pointer: a new region every 20-400 ms, a read 8 ms after each move (the
        // system's own WM_SETCURSOR has been answered by then). The probe sends no WM_SETCURSOR. While the browser names a
        // freed handle the pointer stays in its region (up to 12 s), which is how a stuck name shows. The sampler asks the
        // system what is shown every millisecond, which is the only place a frame without a cursor can be seen.
        // With --clicks the real left button is pressed on an image region (1 in clickOneIn per tick), held for a few
        // ticks and let go, and the next region is taken in the same tick as the release. The press goes only through the
        // guarded helpers, with the own-window check directly before it, and every way out lets the button go. While it is
        // held the wanted cursor is the other image (the page swaps them for a pressed box), and the pointer stays in its
        // region. No grace window is applied around a press or a release: the wanted cursor flips at that instant and the
        // browser needs about 22 ms to announce the new one, so the share of right reads is lower with clicks.
        private static void realHarvest(int seconds, Func<int[], int, Point> at)
        {
            var rnd = new Random(31);
            Kind[] regions = { Kind.A, Kind.B, Kind.Arrow };
            Kind cur = Kind.Arrow;
            var rs = new List<Rd>();
            resetSpy();
            Counts counts0 = countsNow();
            int downs = 0, ups = 0, skipped = 0, holdLeft = 0; long pressedAt = 0;
            long t0 = Stopwatch.GetTimestamp(), end = t0 + Stopwatch.Frequency * seconds, step16 = Stopwatch.Frequency * 16 / 1000;
            long nextSwitch = t0; IntPtr deadH = IntPtr.Zero; long deadStart = 0;
            try
            {
                for (int k = 0; Stopwatch.GetTimestamp() < end; k++)
                {
                    long now = Stopwatch.GetTimestamp();
                    bool frozen = deadH != IntPtr.Zero && msF(now - deadStart) < 12000;
                    // The hold is counted in ticks, and also capped in time in case a tick stalls.
                    if (buttonHeld && (--holdLeft <= 0 || msF(now - pressedAt) >= 700))
                    {
                        releaseButton(true);
                        ups++;
                        // The next region in this very tick.
                        nextSwitch = now;
                    }
                    if (now >= nextSwitch && !frozen && !buttonHeld)
                    {
                        Kind nk; do nk = regions[rnd.Next(3)]; while (nk == cur);
                        cur = nk;
                        nextSwitch = now + Stopwatch.Frequency * rnd.Next(20, 401) / 1000;
                    }
                    Point p = at(boxOf(cur), k);
                    moveReal(p.X, p.Y);
                    if (clickMode && !buttonHeld && isImage(cur) && rnd.Next(clickOneIn) == 0)
                    {
                        // The own-window check right before the press, under the lock that guards the button.
                        bool pressed = false;
                        lock (buttonLock)
                        {
                            if (ownWindowAt(p.X, p.Y, out IntPtr pressRoot, out uint pressPid))
                            {
                                buttonHeld = true;
                                pressed = sendLeftButton(true);
                                if (!pressed)
                                    buttonHeld = false;
                            }
                        }
                        if (pressed)
                        {
                            downs++;
                            holdLeft = rnd.Next(clickHoldMin, clickHoldMax + 1);
                            pressedAt = Stopwatch.GetTimestamp();
                        }
                        else
                            skipped++;
                    }
                    Thread.Sleep(8);
                    Rd r = peek();
                    r.Wanted = buttonHeld && isImage(cur) ? (cur == Kind.A ? Kind.B : Kind.A) : bgImage && cur == Kind.Arrow ? Kind.A : cur;
                    r.Before = r.After;
                    r.BeforeKind = r.AfterKind;
                    rs.Add(r);
                    if (r.NamedKind == Kind.Dead)
                    {
                        if (deadH != r.Named) { deadH = r.Named; deadStart = r.T; }
                    }
                    else
                        deadH = IntPtr.Zero;
                    sleepUntil(t0 + (k + 1) * step16);
                }
            }
            finally
            {
                if (buttonHeld)
                {
                    releaseButton(true);
                    ups++;
                }
            }
            settleCounters();
            Counts counts = since(counts0);
            List<(long T, IntPtr H, int Flags)> shown;
            lock (shownChanges) shown = shownChanges.ToList();
            int nulls = noCursorSamples(shown);
            Stat s = stat(rs);
            double share = 100.0 * s.CorrectShown / Math.Max(1, s.Reads);
            if (clickMode)
                Console.WriteLine("  clicks: " + downs + " presses, " + ups + " releases, " + skipped + " skipped (hold " + clickHoldMin + "-" + clickHoldMax + " ticks of 16 ms, 1 in " + clickOneIn + " per tick on an image region)");
            row("CCR1", nulls == 0,
                "real pointer, random walk of " + seconds + " s" + (clickMode ? " with real clicks" : "") + ": the system never shows the HUD without a cursor - no 1 ms sample of GetCursorInfo has hCursor 0 or CURSOR_SHOWING clear (1.13.0, second machine: 167-289 such samples in 150 s without clicks and 19 and 21 with them, the NULL clear)",
                nulls + " samples of " + shown.Count + " changes of the shown cursor; thread cursor NULL after " + Interlocked.Read(ref spyNullAfter) + " of " + Interlocked.Read(ref spyAnswers) + " system answers");
            if (!clickMode)
            {
                row("CCR2", s.StuckEpisodes == 0,
                    "real pointer, random walk: no stuck episode (the browser naming the same freed handle for 500 ms or more)",
                    "stuck episodes " + s.StuckEpisodes + ", reads naming a freed handle " + s.NamedDead + " of " + s.Reads + ", longest run " + f(s.LongestDeadRunMs) + " ms");
                row("CCR3", share >= 90,
                    "real pointer, random walk: the cursor on the thread is the page's in at least 90% of the reads taken 8 ms after a move (the rest is the browser's own answer time; 96.1-96.4% on the second machine without clicks, 88.9% there with 1.13.0)",
                    f(share) + "%; " + line(s));
            }
            row("CCR4", "MEASUREMENT", "real pointer, random walk: what the window's own WM_SETCURSOR answers met",
                "system answers " + Interlocked.Read(ref spyAnswers) + ", of them the thread's cursor was already the named handle " + Interlocked.Read(ref spySameBefore)
                + ", the browser named a freed handle " + Interlocked.Read(ref spyFreedNamed) + " (1.13.0, second machine, without clicks: 0 to 3 freed names; with real clicks 5,578 of 6,207 and 4,462 of 5,293 answers)");
            if (!clickMode)
                return;
            // Rows of the click harvest. Reference numbers, second machine, 150 s of real clicks: 1.13.0 had 11 stuck episodes
            // in both runs (251 and 324 presses) and showed the arrow for an image in 5,494 and 7,347 of 9,375 reads; build
            // aa535a4 (no recovery) had 4 and 1 episodes (192 and 241 presses), the longest 12.0 s, and the arrow for an
            // image in 133 and 164 reads; the final library with RecoverStuckCursor off had 2 (207 presses), 2 (835) and 0
            // (247) episodes.
            row("CCR10", downs < 60 ? "INCONCLUSIVE" : s.StuckEpisodes == 0 ? "PASS" : "FAIL",
                "real pointer, random walk with real clicks (" + clickOneIn + "-in per tick on an image region, held " + clickHoldMin + "-" + clickHoldMax + " ticks, the next region in the tick of the release): no stuck episode (the browser naming the same freed handle for 500 ms or more). With fewer than 60 presses the walk provoked too little and the row is INCONCLUSIVE. Reference without the recovery, 150 s: build aa535a4 4 episodes (192 presses) and 1 (241), the longest 12.0 s; the final library with --no-recovery 2 (207), 2 (835) and 0 (247); 1.13.0 11 (251) and 11 (324)",
                "stuck episodes " + s.StuckEpisodes + ", " + downs + " presses, " + ups + " releases, reads naming a freed handle " + s.NamedDead + " of " + s.Reads + ", longest run " + s.LongestDeadRun + " reads / " + f(s.LongestDeadRunMs) + " ms" + (noRecovery ? "; RecoverStuckCursor was off" : ""));
            int nudgeCount = Math.Max(0, counts.Nudges);
            row("CCR11", counts.LeavesWithButtons == 0 && (counts.Nudges < 0 ? counts.Leaves == 0 : counts.Leaves == nudgeCount),
                "real pointer, the same walk: the page saw exactly as many mouseleave events on its root element as the library sent nudges, and none of them with a button down (a nudge is only sent with no button down; the pointer never leaves the HUD in this walk, so nothing else makes a leave)",
                countsText(counts));
            row("CCR12", "MEASUREMENT",
                "real pointer, the same walk: the share of reads in which the cursor on the thread is the one the page asks for, with the wanted cursor flipping at the press and at the release (no grace window is applied; the browser needs about 22 ms to announce the new cursor, so about 88% was measured in the 1-in-12 walks on the second machine, 66 to 79% with 1-in-3 clicks and 91% with image cursors everywhere)",
                f(share) + "%; " + line(s));
            row("CCR13", "MEASUREMENT",
                "real pointer, the same walk: the freed names and the wrong cursor",
                "reads naming a freed handle " + s.NamedDead + " of " + s.Reads + ", longest run " + s.LongestDeadRun + " reads / " + f(s.LongestDeadRunMs) + " ms (stuck episodes " + s.StuckEpisodes + "), arrow shown for an image " + s.ArrowForImage + " of " + s.Reads
                + " reads (1.13.0, second machine: 5,494 and 7,347 of 9,375; build aa535a4: 133 and 164), longest wrong stretch " + s.LongestWrongReads + " reads / " + f(s.LongestWrongMs) + " ms, nudges "
                + (counts.Nudges < 0 ? "n/a (this build has no recovery)" : counts.Nudges.ToString()) + ", page mouseleave " + counts.Leaves + " (with a button down " + counts.LeavesWithButtons + "), page mouseenter " + counts.Enters);
        }

        // A window of the probe on the overlay thread, under and beside the HUD, that answers hit tests and sets a cross
        // cursor, so that the pointer can leave the HUD without leaving the probe's windows. It counts the WM_SETCURSOR
        // messages it receives by hit-test code (backdropHits).
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> backdropHits = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> spyHits = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();

        private static string hitsText(System.Collections.Concurrent.ConcurrentDictionary<int, long> hits)
        {
            var list = hits.ToArray().OrderBy(kv => kv.Key).Select(kv => "hit-test " + kv.Key + (kv.Key == HTCLIENT ? " (client)" : "") + " x" + kv.Value).ToList();
            return list.Count == 0 ? "none" : string.Join(", ", list);
        }

        private static long hitsTotal(System.Collections.Concurrent.ConcurrentDictionary<int, long> hits) => hits.Values.Sum();

        private static IntPtr createBackdrop(RECT rect, out IntPtr crossH)
        {
            IntPtr cross = IntPtr.Zero, backdrop = IntPtr.Zero;
            int bw = (rect.right - rect.left) + 220, bh = (rect.bottom - rect.top) + 40;
            onOverlayThread(() =>
            {
                cross = LoadCursor(IntPtr.Zero, (IntPtr)IDC_CROSS);
                // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, a popup "Static" that answers hit tests and sets the cross
                backdrop = CreateWindowEx(0x08000080, "Static", "CursorChurnBackdrop", 0x80000000, rect.left - 20, rect.top - 20, bw, bh, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                backdropOld = GetWindowLongPtr(backdrop, -4);
                backdropProc = (hwnd, msg, wp, lpar) =>
                {
                    if (msg == 0x0084) return (IntPtr)1;   // WM_NCHITTEST: HTCLIENT
                    if (msg == WM_SETCURSOR)
                    {
                        backdropHits.AddOrUpdate((int)(lpar.ToInt64() & 0xFFFF), 1, (k, v) => v + 1);
                        SetCursor(cross);
                        return (IntPtr)1;
                    }
                    return CallWindowProc(backdropOld, hwnd, msg, wp, lpar);
                };
                SetWindowLongPtr(backdrop, -4, Marshal.GetFunctionPointerForDelegate(backdropProc));
                // just below the HUD in z-order, without activating anything
                SetWindowPos(backdrop, window, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
            });
            crossH = cross;
            return backdrop;
        }

        // What the browser names and what is shown after the events a HUD goes through in a game, under the real pointer:
        // hidden and shown again, the pointer leaving to another window of the same input queue and coming back, click-through
        // switched on and off. The pointer stays over windows of the probe: a backdrop window on the overlay thread lies
        // under and beside the HUD and sets a cross cursor.
        private static void realLifecycle(int cycles, RECT rect, Func<int[], int, Point> at)
        {
            IntPtr backdrop = createBackdrop(rect, out IntPtr crossH);
            Console.WriteLine("backdrop " + h(backdrop) + " (cross " + h(crossH) + ")");
            var tally = new Dictionary<string, int[]>();
            var order = new List<string>();
            var notes = new List<string>();
            int lastChanges = changes();
            resetSpy();
            void look(int cycle, string step, string wanted)
            {
                IntPtr named = IntPtr.Zero, thread = IntPtr.Zero; uint sys = 0;
                onOverlayThread(() =>
                {
                    slot<GetPointer>(7)(composition, out named);
                    slot<GetUInt>(8)(composition, out sys);
                    thread = GetCursor();
                });
                var ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
                GetCursorInfo(ref ci);
                string nk = kindName(named, crossH), tk = kindName(thread, crossH), sk = (ci.flags & 1) == 0 ? "Hidden" : kindName(ci.hCursor, crossH);
                int ch = changes();
                if (!tally.TryGetValue(step, out int[] t)) { t = new int[5]; tally[step] = t; order.Add(step); }
                t[0]++;
                bool namedFreed = nk.EndsWith("(freed)");
                if (namedFreed) t[1]++;
                bool shownOk = sk == wanted || sk == wanted + "(freed)";
                if (shownOk) t[2]++;
                if (tk == wanted || tk == wanted + "(freed)") t[3]++;
                if (ch != lastChanges) t[4]++;
                if (namedFreed || !shownOk)
                    notes.Add("cycle " + cycle + " [" + step + "] wanted " + wanted + ", browser names " + nk + " " + h(named) + " sys " + sys + ", thread cursor " + tk + " " + h(thread)
                        + ", shown " + sk + " " + h(ci.hCursor) + ", CursorChanged +" + (ch - lastChanges));
                lastChanges = ch;
            }
            void jiggle(int[] box, int ms0)
            {
                long end = Stopwatch.GetTimestamp() + Stopwatch.Frequency * ms0 / 1000;
                for (int k = 0; Stopwatch.GetTimestamp() < end; k++)
                {
                    Point p = at(box, k);
                    moveReal(p.X, p.Y);
                    Thread.Sleep(16);
                }
            }
            Point outside = new Point(rect.right + 100, rect.top + 100);
            for (int c = 1; c <= cycles; c++)
            {
                jiggle(BoxP, 300); look(c, "01 plain page", "Arrow");
                jiggle(BoxA, 500); look(c, "02 into A", "A");
                overlay.Hide(); Thread.Sleep(500); look(c, "03 hidden, pointer at rest", "Cross");
                overlay.Show(); Thread.Sleep(300); look(c, "04 shown again, pointer at rest over A", "A");
                jiggle(BoxA, 500); look(c, "05 shown again, pointer moving in A", "A");
                moveReal(outside.X, outside.Y); Thread.Sleep(100); moveReal(outside.X + 3, outside.Y + 2); Thread.Sleep(300);
                look(c, "06 pointer on the backdrop beside the HUD", "Cross");
                { Point p = at(BoxA, 0); moveReal(p.X, p.Y); }
                Thread.Sleep(300); look(c, "07 back in A, one move, then at rest", "A");
                jiggle(BoxA, 500); look(c, "08 back in A, moving", "A");
                overlay.SetClickThrough(true); Thread.Sleep(100); jiggle(BoxA, 300); look(c, "09 click-through on, pointer moving over A", "Cross");
                overlay.SetClickThrough(false); Thread.Sleep(300);
                // Known and not part of the change: with click-through switched off while the pointer rests over the HUD the
                // cursor stays what the window underneath had set until the pointer moves (15 of 15 in every configuration).
                look(c, "10 click-through off, pointer at rest (not judged)", "A");
                jiggle(BoxA, 500); look(c, "11 click-through off, pointer moving in A", "A");
                jiggle(BoxB, 400); look(c, "12 into B", "B");
                overlay.Hide(); Thread.Sleep(200); jiggle(BoxA, 200);
                overlay.Show(); Thread.Sleep(400); look(c, "13 hidden over B, shown with the pointer at rest over A", "A");
                jiggle(BoxA, 300); look(c, "14 then moving in A", "A");
            }
            List<(long T, IntPtr H, int Flags)> shown;
            lock (shownChanges) shown = shownChanges.ToList();
            int nulls = noCursorSamples(shown);
            int looks = 0, freedNames = 0;
            foreach (string step in order)
            {
                int[] t = tally[step];
                looks += t[0];
                freedNames += t[1];
                Console.WriteLine("  lifecycle [" + step + "] n=" + t[0] + ", browser named a freed handle " + t[1] + ", shown as wanted " + t[2] + ", thread cursor as wanted " + t[3] + ", CursorChanged since the look before " + t[4]);
            }
            foreach (string n in notes.Take(80)) Console.WriteLine("    " + n);
            if (notes.Count > 80) Console.WriteLine("    ... " + (notes.Count - 80) + " more");
            onOverlayThread(() => DestroyWindow(backdrop));
            int[] s04 = tally["04 shown again, pointer at rest over A"], s07 = tally["07 back in A, one move, then at rest"], s13 = tally["13 hidden over B, shown with the pointer at rest over A"];
            row("CCR5", s04[2] == s04[0] && s07[2] == s07[0] && s13[2] == s13[0],
                "real pointer, " + cycles + " cycles of the HUD's life: after Hide and Show with the pointer at rest over A (04), after the pointer left to the backdrop and came back with one move (07), and when the HUD was hidden over B and shown with the pointer resting where A is (13: 15 of 15 wrong without apply at once on the second machine), the system shows A's image - the browser announced a fresh handle and the window applied it at once",
                "04: " + s04[2] + " of " + s04[0] + ", 07: " + s07[2] + " of " + s07[0] + ", 13: " + s13[2] + " of " + s13[0]);
            row("CCR6", nulls == 0,
                "real pointer, the same cycles: the system never shows the HUD or its backdrop without a cursor",
                nulls + " samples of " + shown.Count + " changes of the shown cursor with hCursor 0 or CURSOR_SHOWING clear");
            row("CCR7", "MEASUREMENT", "real pointer, the same cycles: WM_SETCURSOR answers in which the browser named a freed handle (1.13.0 on the second machine: 0 to 35 of about 2740)",
                looks + " looks, the browser named a freed handle in " + freedNames + "; system answers " + Interlocked.Read(ref spyAnswers) + ", of them naming a freed handle " + Interlocked.Read(ref spyFreedNamed)
                + ", thread cursor NULL after " + Interlocked.Read(ref spyNullAfter));
        }

        // CCR8 and CCR9: a captured drag under the REAL pointer. The probe presses the real left button on A and holds it,
        // moves the pointer in a few steps to the backdrop beside the HUD (the HUD keeps the mouse capture, the pointer is
        // not over it), reads what the library and the system say, makes the page announce another cursor for the pressed
        // element (the pressed element's cursor style is changed by script to B's image, and the pointer moves by a pixel
        // or two on the backdrop), lets the button go, moves once more on the backdrop and reads again. The page is
        // restored after every cycle. The button is let go in a finally block, in moveReal before it ends the process, in
        // the watchdog and at process exit: a failure never leaves it held.
        private static string shownKind(IntPtr crossH)
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
            if (!GetCursorInfo(ref ci))
                return "unreadable";
            return (ci.flags & 1) == 0 ? "Hidden" : kindName(ci.hCursor, crossH);
        }

        // What the browser names right now, as the kind the window should show: the arrow when it names nothing.
        private static string namedKind(IntPtr crossH)
        {
            IntPtr named = IntPtr.Zero;
            onOverlayThread(() => slot<GetPointer>(7)(composition, out named));
            return named == IntPtr.Zero ? "Arrow" : kindName(named, crossH);
        }

        private static bool sameKind(string shown, string named) => shown == named || shown == named + "(freed)";

        private static bool isA(string kind) => kind == "A" || kind == "A(freed)";

        private static void realCapture(int cycles, RECT rect, Func<int[], int, Point> at)
        {
            IntPtr backdrop = createBackdrop(rect, out IntPtr crossH);
            Console.WriteLine("capture: backdrop " + h(backdrop) + " (cross " + h(crossH) + "), " + cycles + " cycles");
            string changeScript = "(function(){var a=document.getElementById('imga'),b=document.getElementById('imgb');if(window.__c===undefined){window.__c=a.style.cursor;}a.style.cursor=b.style.cursor;return 1;})()";
            string restoreScript = "(function(){var a=document.getElementById('imga');if(window.__c!==undefined){a.style.cursor=window.__c;}return 1;})()";
            void script(string code)
            {
                bool done = false;
                overlay.ExecuteScript(code, v => done = true);
                wait(() => done, 3000);
            }
            Point outside = new Point(rect.right + 100, rect.top + 100);
            int pageChangeAnnounced = 0, startedCycles = 0, valid = 0, validFollowed = 0, validCross = 0, validNotOver = 0, skipped = 0;
            int overWhileHeld = 0, notCapturedWhileHeld = 0;
            var hudTotal = new Dictionary<int, long>();
            var backdropTotal = new Dictionary<int, long>();
            var beforeChange = new Dictionary<string, int>();
            var afterChange = new Dictionary<string, int>();
            var followTimes = new List<long>();
            resetSpy();
            for (int c = 1; c <= cycles; c++)
            {
                startedCycles++;
                try
                {
                    // 1. the pointer to A, until the system shows A's image
                    string shown = "";
                    long giveUp = Environment.TickCount64 + 4000;
                    for (int k = 0; Environment.TickCount64 < giveUp; k++)
                    {
                        Point p = at(BoxA, k);
                        moveReal(p.X, p.Y);
                        Thread.Sleep(20);
                        shown = shownKind(crossH);
                        if (isA(shown))
                            break;
                    }
                    if (!isA(shown))
                    {
                        skipped++;
                        Console.WriteLine("  capture cycle " + c + ": skipped, A's image was never shown (last shown: " + shown + ")");
                        continue;
                    }
                    // 2. the press, only over a window of this process
                    Point press = at(BoxA, 0);
                    moveReal(press.X, press.Y);
                    Thread.Sleep(60);
                    if (!ownWindowAt(press.X, press.Y, out IntPtr pressRoot, out uint pressPid))
                    {
                        skipped++;
                        Console.WriteLine("  capture cycle " + c + ": skipped, the window under the pointer at the press is " + h(pressRoot) + " of process " + pressPid + ", not a window of the probe; no button was pressed");
                        continue;
                    }
                    bool pressed;
                    lock (buttonLock)
                    {
                        buttonHeld = true;
                        pressed = sendLeftButton(true);
                        if (!pressed)
                            buttonHeld = false;
                    }
                    if (!pressed)
                    {
                        skipped++;
                        Console.WriteLine("  capture cycle " + c + ": skipped, SendInput refused the button press");
                        continue;
                    }
                    Thread.Sleep(150);
                    bool capturedAtPress = holdsCapture();
                    spyHits.Clear();
                    backdropHits.Clear();
                    // 3. with the button held, in a few steps to the backdrop beside the HUD
                    const int steps = 6;
                    for (int s = 1; s <= steps; s++)
                    {
                        moveReal(press.X + (outside.X - press.X) * s / steps, press.Y + (outside.Y - press.Y) * s / steps);
                        Thread.Sleep(40);
                    }
                    Thread.Sleep(300);
                    // 4. held and outside
                    bool over = libraryPointerOver();
                    bool captured = holdsCapture();
                    string shownOutside = shownKind(crossH);
                    string namedOutside = namedKind(crossH);
                    string hudHits = hitsText(spyHits), backdropHitsHeld = hitsText(backdropHits);
                    // 5. the page announces another cursor for the pressed element, and the pointer moves a pixel or two
                    int changes0 = changes();
                    script(changeScript);
                    Thread.Sleep(100);
                    moveReal(outside.X + 1, outside.Y);
                    Thread.Sleep(20);
                    moveReal(outside.X + 2, outside.Y + 1);
                    long followStart = Stopwatch.GetTimestamp();
                    string shownAfter = shownKind(crossH);
                    string namedAfter = namedKind(crossH);
                    while (!sameKind(shownAfter, namedAfter) && ms(Stopwatch.GetTimestamp() - followStart) < 1500)
                    {
                        Thread.Sleep(2);
                        shownAfter = shownKind(crossH);
                        namedAfter = namedKind(crossH);
                    }
                    long followMs = ms(Stopwatch.GetTimestamp() - followStart);
                    int announced = changes() - changes0;
                    bool overAfter = libraryPointerOver();
                    bool capturedAfter = holdsCapture();
                    string hudHitsAfter = hitsText(spyHits), backdropHitsAfter = hitsText(backdropHits);
                    foreach (var kv in spyHits.ToArray()) { hudTotal.TryGetValue(kv.Key, out long v); hudTotal[kv.Key] = v + kv.Value; }
                    foreach (var kv in backdropHits.ToArray()) { backdropTotal.TryGetValue(kv.Key, out long v); backdropTotal[kv.Key] = v + kv.Value; }
                    // 6. the button up, one more move on the backdrop
                    releaseButton();
                    Thread.Sleep(100);
                    moveReal(outside.X + 3, outside.Y + 1);
                    Thread.Sleep(300);
                    string shownRelease = shownKind(crossH);
                    bool overRelease = libraryPointerOver();
                    bool capturedRelease = holdsCapture();

                    bool ready = capturedAtPress && captured && !over;
                    bool followed = sameKind(shownOutside, namedOutside) && sameKind(shownAfter, namedAfter);
                    bool cross = shownRelease == "Cross";
                    if (over) overWhileHeld++;
                    if (!captured) notCapturedWhileHeld++;
                    if (ready)
                    {
                        valid++;
                        if (followed) validFollowed++;
                        if (announced > 0) pageChangeAnnounced++;
                        if (cross) validCross++;
                        if (!overRelease && !capturedRelease) validNotOver++;
                    }
                    beforeChange.TryGetValue(shownOutside, out int b0); beforeChange[shownOutside] = b0 + 1;
                    afterChange.TryGetValue(shownAfter, out int b1); afterChange[shownAfter] = b1 + 1;
                    followTimes.Add(followMs);
                    Console.WriteLine("  capture cycle " + c + ": at the press capture=" + capturedAtPress + "; held and outside: pointerOver=" + over + ", capture=" + captured + ", shown=" + shownOutside + ", the browser names " + namedOutside
                        + ", WM_SETCURSOR to the HUD: " + hudHits + ", to the backdrop: " + backdropHitsHeld
                        + "; after the page's change to B's image and a pixel or two of movement: shown=" + shownAfter + ", the browser names " + namedAfter + ", agreeing after " + followMs + " ms (CursorChanged +" + announced + ", pointerOver=" + overAfter + ", capture=" + capturedAfter
                        + ", WM_SETCURSOR to the HUD in all: " + hudHitsAfter + ", to the backdrop: " + backdropHitsAfter + ")"
                        + "; after the release and one move: shown=" + shownRelease + ", pointerOver=" + overRelease + ", capture=" + capturedRelease + (ready ? "" : " [precondition not met]"));
                }
                finally
                {
                    releaseButton();
                    try { script(restoreScript); } catch { }
                }
            }
            List<(long T, IntPtr H, int Flags)> shownList;
            lock (shownChanges) shownList = shownChanges.ToList();
            int nulls = noCursorSamples(shownList);
            onOverlayThread(() => DestroyWindow(backdrop));
            string verdict = valid == 0 ? "INCONCLUSIVE"
                : validFollowed == valid && validCross == valid && validNotOver == valid && nulls == 0 ? (valid == cycles ? "PASS" : "INCONCLUSIVE")
                : "FAIL";
            string hist(Dictionary<string, int> d) => d.Count == 0 ? "none" : string.Join(", ", d.Select(kv => kv.Key + " x" + kv.Value));
            row("CCR8", verdict,
                "real pointer, " + cycles + " captured drags (the real left button pressed on A and held, the pointer moved to the backdrop beside the HUD): while the capture is held and the pointer is outside, the shown cursor is the one the browser names (get_Cursor and get_SystemCursorId; the browser names the arrow there when the pointer has left the page, in 10 of 10 posted drags), both right after the pointer arrived and after the page changed the pressed element's cursor to B's image by script and the pointer moved a pixel or two (in the posted drags the browser announced nothing for that change, so this judges that the shown cursor equals the one the browser names, not that B's image is followed; the number of cycles in which the change was announced is given); after the release and one move on the backdrop the cross is shown, the library's pointerOver is false and the capture is gone; no 1 ms sample of GetCursorInfo has hCursor 0 or CURSOR_SHOWING clear",
                "cycles started " + startedCycles + ", skipped " + skipped + ", valid (capture held, pointerOver false, pointer outside) " + valid + ", valid cycles in which the page's change was announced " + pageChangeAnnounced + "; shown cursor was the browser's " + validFollowed + " of " + valid + ", the cross after the release " + validCross + " of " + valid
                + ", pointerOver false and no capture after the release " + validNotOver + " of " + valid + "; samples without a cursor " + nulls + " of " + shownList.Count + " changes of the shown cursor"
                + (valid > 0 && valid < cycles && verdict != "FAIL" ? "; not every cycle was valid, so the row is INCONCLUSIVE" : ""));
            string codes(Dictionary<int, long> d) => d.Count == 0 ? "none" : string.Join(", ", d.OrderBy(kv => kv.Key).Select(kv => "hit-test " + kv.Key + (kv.Key == HTCLIENT ? " (client)" : "") + " x" + kv.Value));
            row("CCR9", "MEASUREMENT",
                "real pointer, the captured drags: how many WM_SETCURSOR the HUD's window and the backdrop received from the press to the end of the hold, by hit-test code; the library's pointerOver while the capture was held and the pointer outside; what the system showed before the page's change",
                "WM_SETCURSOR to the HUD's window: " + codes(hudTotal) + "; to the backdrop: " + codes(backdropTotal) + "; pointerOver true while held and outside in " + overWhileHeld + " cycles, capture missing in " + notCapturedWhileHeld
                + " cycles; shown while held and outside before the change: " + hist(beforeChange) + "; after the change: " + hist(afterChange)
                + (followTimes.Count > 0 ? "; B's image shown after " + string.Join(", ", followTimes) + " ms" : ""));
        }

        // ---- natives -----------------------------------------------------------------------------------------

        private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }

        [StructLayout(LayoutKind.Sequential)]
        private struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public int x, y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int left, top, right, bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

        [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool PostMessage(IntPtr w, uint m, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern IntPtr SendMessage(IntPtr w, uint m, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll")] private static extern IntPtr GetCursor();
        [DllImport("user32.dll")] private static extern IntPtr GetCapture();
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetCursor(IntPtr c);
        [DllImport("user32.dll", EntryPoint = "LoadCursorW")] private static extern IntPtr LoadCursor(IntPtr i, IntPtr n);
        [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CopyIcon(IntPtr icon);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool DestroyCursor(IntPtr cursor);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CreateIconIndirect(ref ICONINFO info);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bits, byte[] data);
        [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int size, ref BITMAP bm);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
        [DllImport("gdi32.dll")] private static extern int GetBitmapBits(IntPtr bitmap, int count, byte[] bits);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr w, out RECT r);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr w, uint flags);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);
        [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO ci);
        [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr process, uint flags);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr w, int i);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr w, int i, IntPtr v);
        [DllImport("user32.dll", EntryPoint = "CallWindowProcW")] private static extern IntPtr CallWindowProc(IntPtr proc, IntPtr w, uint m, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")]
        private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr w, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr w);
        [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    }
}
