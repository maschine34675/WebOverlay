using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using WebOverlay;

// The cursor of an interactive HUD. A composition-hosted window cannot let the
// browser set the cursor, so the window answers WM_SETCURSOR for it - and
// until 1.13.0 answered from the system cursor id alone, which is 0 for a CSS
// image cursor and for `cursor: none`, so both showed the arrow.
//
// cursor-image drives the page's cursor without real input: a WM_MOUSEMOVE
// posted to the overlay window is forwarded to the browser exactly as a real
// one is, and the page's `cursor` follows. What WM_SETCURSOR would set is read
// on the overlay thread - SendMessage from there runs the window procedure
// directly, and GetCursor() afterwards is the cursor that thread has. The
// cursor is primed with the arrow first, so a result can only come from the
// library. cursor-image-real is the same page under the real mouse and sends
// real input; it is written to be run by a person, never by an agent.
internal static partial class NewApi
{
    private static class CursorImageProbe
    {
        private const uint WM_MOUSEMOVE = 0x0200;
        private const uint WM_SETCURSOR = 0x0020;
        private const int HTCLIENT = 1;
        private const int HTCAPTION = 2;
        private const int IDC_ARROW = 32512;
        private const int IDC_HAND = 32649;

        // CSS pixels in the page; the page reports devicePixelRatio, and the
        // client coordinates of a posted move are CSS pixels times that.
        private static readonly int[] ImageA = { 20, 20, 120, 80 };
        private static readonly int[] ImageB = { 160, 20, 120, 80 };
        private static readonly int[] Hand = { 300, 20, 120, 80 };
        private static readonly int[] None = { 440, 20, 120, 80 };
        private static readonly int[] Plain = { 300, 200, 120, 80 };
        private static readonly int[] Ghost = { 20, 200, 120, 80 };

        private const int HotAX = 7, HotAY = 9, HotBX = 20, HotBY = 3, Size = 32;

        private static IntPtr window;
        private static object windowObject;
        private static double scale = 1.0;
        private static IntPtr composition;

        private sealed class Reading
        {
            internal IntPtr SlotHandle;
            internal bool SlotAlive;
            internal int SlotHr;
            internal uint SystemId;
            internal int SystemHr;
            internal IntPtr Applied;
            internal IntPtr Primed;
            internal int HotX, HotY, BitmapW, BitmapH;
            internal bool HasInfo;
            internal int Result;
        }

        private static string pageHtml()
        {
            string a = cursorPng(Color.FromArgb(230, 40, 40), HotAX, HotAY);
            string b = cursorPng(Color.FromArgb(40, 90, 230), HotBX, HotBY);
            return "<!doctype html><html><body style='margin:0;height:100vh;overflow:hidden;background:rgba(30,30,30,0.5)'>"
                + box("imga", ImageA, "cursor:url(data:image/png;base64," + a + ") " + HotAX + " " + HotAY + ",auto")
                + box("imgb", ImageB, "cursor:url(data:image/png;base64," + b + ") " + HotBX + " " + HotBY + ",auto")
                + box("hand", Hand, "cursor:pointer")
                + box("none", None, "cursor:none")
                + box("ghost", Ghost, "cursor:url(data:image/png;base64," + transparentPng() + ") 0 0,auto")
                + "<script>window.chrome.webview.postMessage('dpr=' + window.devicePixelRatio);</script>"
                + "</body></html>";
        }

        private static string box(string id, int[] r, string style) =>
            "<div id='" + id + "' style='position:absolute;left:" + r[0] + "px;top:" + r[1] + "px;width:" + r[2]
            + "px;height:" + r[3] + "px;background:#3a6a8a;" + style + "'></div>";

        /// <summary>A Size x Size PNG with an opaque body and a white mark at the hotspot.</summary>
        private static string cursorPng(Color body, int hx, int hy)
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

        /// <summary>A Size x Size PNG with every pixel fully transparent: the page's way to hide the cursor.</summary>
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

        /// <summary>
        /// Counts what a cursor would draw: pixels with a non-zero alpha and
        /// pixels with a non-zero colour, in the colour bitmap of its ICONINFO
        /// read as 32 bits per pixel. False when the bitmap cannot be read.
        /// </summary>
        private static bool pixelsOf(IntPtr cursor, out int width, out int height, out int alphaPixels, out int colourPixels)
        {
            width = height = alphaPixels = colourPixels = 0;
            if (cursor == IntPtr.Zero || !GetIconInfo(cursor, out ICONINFO info))
                return false;
            try
            {
                if (info.hbmColor == IntPtr.Zero)
                    return false;
                var bm = new BITMAP();
                if (GetObject(info.hbmColor, Marshal.SizeOf(typeof(BITMAP)), ref bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0)
                    return false;
                width = bm.bmWidth;
                height = bm.bmHeight;
                var header = new BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                };
                var data = new byte[width * height * 4];
                IntPtr dc = GetDC(IntPtr.Zero);
                int lines;
                try { lines = GetDIBits(dc, info.hbmColor, 0, (uint)height, data, ref header, 0); }
                finally { ReleaseDC(IntPtr.Zero, dc); }
                if (lines != height)
                    return false;
                for (int i = 0; i < data.Length; i += 4)
                {
                    if (data[i + 3] != 0) alphaPixels++;
                    if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 0) colourPixels++;
                }
                return true;
            }
            finally
            {
                if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
                if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
            }
        }

        /// <summary>
        /// Draws the cursor with DrawIconEx onto a bitmap filled with a known
        /// colour and counts the pixels that differ. This is what decides
        /// whether a cursor is invisible: reading the colour bitmap alone is
        /// not enough, because Windows treats a 32 bit cursor whose alpha is
        /// all zero as having no alpha channel and falls back to the AND mask,
        /// which can show as an opaque square. False when it cannot be drawn.
        /// </summary>
        private static bool drawnPixels(IntPtr cursor, out int width, out int height, out int changed)
        {
            width = height = changed = 0;
            if (cursor == IntPtr.Zero)
                return false;
            width = GetSystemMetrics(SM_CXCURSOR);
            height = GetSystemMetrics(SM_CYCURSOR);
            if (width <= 0 || height <= 0)
                return false;
            IntPtr screen = GetDC(IntPtr.Zero);
            IntPtr dc = CreateCompatibleDC(screen);
            IntPtr bitmap = CreateCompatibleBitmap(screen, width, height);
            ReleaseDC(IntPtr.Zero, screen);
            IntPtr brush = CreateSolidBrush(0x00FF00FF);
            try
            {
                if (dc == IntPtr.Zero || bitmap == IntPtr.Zero)
                    return false;
                IntPtr old = SelectObject(dc, bitmap);
                var all = new RECT { left = 0, top = 0, right = width, bottom = height };
                FillRect(dc, ref all, brush);
                bool drawn = DrawIconEx(dc, 0, 0, cursor, width, height, 0, IntPtr.Zero, 3);
                SelectObject(dc, old);
                if (!drawn)
                    return false;
                var header = new BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                };
                var data = new byte[width * height * 4];
                IntPtr dc2 = GetDC(IntPtr.Zero);
                int lines;
                try { lines = GetDIBits(dc2, bitmap, 0, (uint)height, data, ref header, 0); }
                finally { ReleaseDC(IntPtr.Zero, dc2); }
                if (lines != height)
                    return false;
                for (int i = 0; i < data.Length; i += 4)
                    if (data[i] != 0xFF || data[i + 1] != 0x00 || data[i + 2] != 0xFF)
                        changed++;
                return true;
            }
            finally
            {
                if (brush != IntPtr.Zero) DeleteObject(brush);
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                if (dc != IntPtr.Zero) DeleteDC(dc);
            }
        }

        private static OverlayOptions options() => new OverlayOptions
        {
            Transparent = true,
            Interactive = true,
            Width = 600,
            Height = 340,
        };

        private static bool bringUp(string title, out IWebOverlay overlay)
        {
            overlay = WebOverlays.Create(title, options());
            if (overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
            bool loaded = false, failed = false;
            double dpr = 0;
            overlay.Failed += () => failed = true;
            overlay.PageLoaded += () => loaded = true;
            overlay.MessageReceived += m =>
            {
                if (m.StartsWith("dpr=") && double.TryParse(m.Substring(4), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double d))
                    dpr = d;
            };
            overlay.LoadHtml(pageHtml());
            wait(() => (loaded && dpr > 0) || failed, 25000);
            check("CI1 the interactive HUD came up and reported its pixel ratio", loaded && !failed && dpr > 0,
                "loaded=" + loaded + " failed=" + failed + " devicePixelRatio=" + dpr);
            if (!loaded || failed || dpr <= 0)
                return false;
            scale = dpr;
            Thread.Sleep(800);
            window = Program.FindWindowByTitle(title);
            check("CI2 the overlay window was found", window != IntPtr.Zero, window.ToString("X"));
            if (window == IntPtr.Zero)
                return false;

            // The handle holds the window object, the window object the
            // composition controller: the same private fields a consumer reads.
            FieldInfo windowField = overlay.GetType().GetField("window", BindingFlags.NonPublic | BindingFlags.Instance);
            windowObject = windowField?.GetValue(overlay);
            FieldInfo comp = windowObject?.GetType().GetField("compositionController", BindingFlags.NonPublic | BindingFlags.Instance);
            composition = comp == null ? IntPtr.Zero : (IntPtr)comp.GetValue(windowObject);
            check("CI3 the window object and its composition controller are reachable", composition != IntPtr.Zero,
                "controller 0x" + composition.ToString("X"));
            return composition != IntPtr.Zero;
        }

        private static int changes()
        {
            FieldInfo f = windowObject.GetType().GetField("cursorChanges", BindingFlags.NonPublic | BindingFlags.Instance);
            return f == null ? -1 : (int)f.GetValue(windowObject);
        }

        private static IntPtr moveLParam(int[] box)
        {
            int x = (int)Math.Round((box[0] + box[2] / 2.0) * scale);
            int y = (int)Math.Round((box[1] + box[3] / 2.0) * scale);
            return (IntPtr)((y << 16) | (x & 0xFFFF));
        }

        /// <summary>Moves "the mouse" to the middle of a box by posting the message a real move produces.</summary>
        private static void moveTo(int[] box) => PostMessage(window, WM_MOUSEMOVE, IntPtr.Zero, moveLParam(box));

        /// <summary>One move near the middle of a box; n walks it a few pixels so no two are alike.</summary>
        private static void jiggle(int[] box, int n)
        {
            int x = (int)Math.Round((box[0] + box[2] / 2.0 + (n % 5) * 3) * scale);
            int y = (int)Math.Round((box[1] + box[3] / 2.0 + (n % 3) * 2) * scale);
            PostMessage(window, WM_MOUSEMOVE, IntPtr.Zero, (IntPtr)((y << 16) | (x & 0xFFFF)));
        }

        private enum Want { Image, None, Hand, Arrow }

        /// <summary>The browser's own answer, read on the overlay thread: handle, system id, whether the handle is alive, its hotspot.</summary>
        private static void poll(out IntPtr handle, out uint id, out bool alive, out int hotX, out int hotY)
        {
            IntPtr hh = IntPtr.Zero; uint ii = 0; bool al = false; int hx = -1, hy = -1;
            onOverlayThread(() =>
            {
                slot<GetPointer>(7)(composition, out hh);
                slot<GetUInt>(8)(composition, out ii);
                if (hh != IntPtr.Zero && GetIconInfo(hh, out ICONINFO info))
                {
                    al = true; hx = info.xHotspot; hy = info.yHotspot;
                    if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
                    if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
                }
            });
            handle = hh; id = ii; alive = al; hotX = hx; hotY = hy;
        }

        private static bool matches(Want want, int hotspotX, int hotspotY, IntPtr handle, uint id, bool alive, int hotX, int hotY)
        {
            switch (want)
            {
                case Want.Image: return alive && id == 0 && hotX == hotspotX && hotY == hotspotY;
                case Want.None: return handle == IntPtr.Zero && id == 0;
                case Want.Hand: return id == IDC_HAND;
                default: return id == IDC_ARROW;
            }
        }

        /// <summary>
        /// Posts moves into a box, the way a mouse keeps sending them, until
        /// the browser's answer is the one the element asks for and has held
        /// it for a moment; false if it never did. Measured on runtime 158:
        /// an update takes about 350 ms to arrive, an image cursor is
        /// announced twice (the second with a new handle, the first freed),
        /// and a few transitions are not reported at all - after a CSS image
        /// cursor or `none`, a move onto a system cursor was sometimes never
        /// followed by a CursorChanged. A step that did not arrive is counted
        /// and reported, never passed over silently.
        /// </summary>
        private static bool moveAndWait(int[] box, Want want, int hotspotX = 0, int hotspotY = 0, int timeoutMs = 5000)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            int sent = 0, stable = 0;
            while (Environment.TickCount64 < deadline)
            {
                if (sent % 4 == 0)
                    jiggle(box, sent);
                sent++;
                Thread.Sleep(70);
                poll(out IntPtr handle, out uint id, out bool alive, out int hx, out int hy);
                stable = matches(want, hotspotX, hotspotY, handle, id, alive, hx, hy) ? stable + 1 : 0;
                if (stable >= 4)
                    return true;
            }
            return false;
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

        private static T slot<T>(int index) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(composition);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, index * IntPtr.Size), typeof(T)) as T;
        }

        /// <summary>
        /// On the overlay thread: the browser's two getters, bound here by the
        /// probe's own slot numbers, then the arrow (or primeId) set as the thread's cursor,
        /// WM_SETCURSOR run through the window procedure, and what is left.
        /// </summary>
        private static Reading read(int hitTest = HTCLIENT, bool describe = false, int primeId = IDC_ARROW)
        {
            var r = new Reading();
            bool ran = onOverlayThread(() =>
            {
                r.SlotHr = slot<GetPointer>(7)(composition, out r.SlotHandle);
                r.SystemHr = slot<GetUInt>(8)(composition, out r.SystemId);
                if (r.SlotHandle != IntPtr.Zero && GetIconInfo(r.SlotHandle, out ICONINFO alive))
                {
                    r.SlotAlive = true;
                    if (alive.hbmColor != IntPtr.Zero) DeleteObject(alive.hbmColor);
                    if (alive.hbmMask != IntPtr.Zero) DeleteObject(alive.hbmMask);
                }
                r.Primed = LoadCursor(IntPtr.Zero, (IntPtr)primeId);
                SetCursor(r.Primed);
                r.Result = (int)SendMessage(window, WM_SETCURSOR, window, (IntPtr)(hitTest | ((int)WM_MOUSEMOVE << 16)));
                r.Applied = GetCursor();
                if (describe && r.Applied != IntPtr.Zero && GetIconInfo(r.Applied, out ICONINFO info))
                {
                    r.HasInfo = true;
                    r.HotX = info.xHotspot;
                    r.HotY = info.yHotspot;
                    var bm = new BITMAP();
                    IntPtr shape = info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask;
                    if (GetObject(shape, Marshal.SizeOf(typeof(BITMAP)), ref bm) != 0)
                    {
                        r.BitmapW = bm.bmWidth;
                        r.BitmapH = bm.bmHeight;
                    }
                    if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
                    if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
                }
            });
            if (!ran)
                r.Result = -1;
            return r;
        }

        private static string h(IntPtr p) => "0x" + p.ToString("X");

        private static string show(Reading r) =>
            "get_Cursor hr=0x" + r.SlotHr.ToString("X8") + " " + h(r.SlotHandle) + ", system id " + r.SystemId
            + ", applied " + h(r.Applied) + " (answered " + r.Result + ")";

        internal static void Run()
        {
            if (!bringUp("CursorImageProbe", out IWebOverlay overlay))
                finish();
            IntPtr arrow = IntPtr.Zero, hand = IntPtr.Zero;
            onOverlayThread(() =>
            {
                arrow = LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW);
                hand = LoadCursor(IntPtr.Zero, (IntPtr)IDC_HAND);
            });
            Console.WriteLine("   (" + (changes() >= 0 ? "waiting on the library's CursorChanged count" : "this build has no CursorChanged count: fixed waits")
                + "; scale " + scale + ", system arrow " + h(arrow) + ", hand " + h(hand) + ")");

            // Every element is entered from the plain page and left to it, and
            // that is not tidiness: measured on runtime 158 with posted moves,
            // a move straight from a CSS image cursor to `none` or to a system
            // cursor was not always reported - no CursorChanged, and get_Cursor
            // went on returning a handle the browser had already freed. How
            // the browser behaves under a real mouse is the real-input
            // variant's question (cursor-image-real).
            bool moved = moveAndWait(Plain, Want.Arrow);
            Reading plain = read();
            Console.WriteLine("   plain: " + show(plain) + " (CursorChanged: " + moved + ")");

            // ---- an image cursor -------------------------------------------
            bool changedA = moveAndWait(ImageA, Want.Image, HotAX, HotAY);
            Reading a = read(describe: true);
            Console.WriteLine("   image A: " + show(a) + ", hotspot " + a.HotX + "," + a.HotY + ", bitmap " + a.BitmapW + "x" + a.BitmapH);
            check("CI4 get_Cursor (slot 7) hands back a live handle for the page's image cursor, not the arrow or the hand, with system id 0",
                changedA && a.SlotHr == 0 && a.SlotAlive && a.SlotHandle != arrow && a.SlotHandle != hand
                && a.SystemId == 0 && a.SystemHr == 0,
                "CursorChanged=" + changedA + ", alive=" + a.SlotAlive + ", " + show(a));
            bool shapeOk = a.HasInfo && a.BitmapW >= Size && a.BitmapW == a.BitmapH
                && Math.Abs(a.HotX - HotAX * (double)a.BitmapW / Size) <= 1 && Math.Abs(a.HotY - HotAY * (double)a.BitmapH / Size) <= 1;
            check("CI5 that handle is the page's image: hotspot " + HotAX + "," + HotAY + " and size " + Size + " of the PNG",
                shapeOk, "hotspot " + a.HotX + "," + a.HotY + ", bitmap " + a.BitmapW + "x" + a.BitmapH + ", scale " + scale);
            check("CI6 WM_SETCURSOR over the client area sets that image cursor, on a thread whose cursor was the arrow",
                a.Result == 1 && a.Applied == a.SlotHandle && a.Applied != a.Primed && a.Applied != IntPtr.Zero,
                "message answered " + a.Result + ", primed " + h(a.Primed) + ", " + show(a));

            bool backA = moveAndWait(Plain, Want.Arrow);
            Console.WriteLine("   (back to the plain page after the image: reported " + backA + ")");

            // ---- cursor: none ----------------------------------------------
            bool changedN = moveAndWait(None, Want.None);
            // Primed with the hand, not the arrow: the arrow can only come from the library.
            Reading n = read(primeId: IDC_HAND);
            Console.WriteLine("   none: " + show(n));
            check("CI9 `cursor: none` is not honoured: the browser names no handle and system id 0, and the window answers with the arrow, never a hidden cursor",
                changedN && n.SlotHr == 0 && n.SlotHandle == IntPtr.Zero && n.SystemId == 0 && n.Result == 1
                && n.Primed != IntPtr.Zero && n.Primed != arrow && n.Applied == arrow,
                "CursorChanged=" + changedN + ", primed " + h(n.Primed) + ", system arrow " + h(arrow) + ", " + show(n));

            bool backN = moveAndWait(Plain, Want.Arrow);
            Reading afterN = read();
            Console.WriteLine("   (back to the plain page after none: reported " + backN + ")");
            // The reason `none` is not honoured, kept on record: with a real
            // mouse the browser went on answering "no handle, id 0" here
            // (row 140, CIR4). With posted moves it usually does follow.
            Console.WriteLine("   measurement: after none the browser answers get_Cursor " + h(afterN.SlotHandle) + ", system id "
                + afterN.SystemId + " (" + (afterN.SlotHandle == IntPtr.Zero && afterN.SystemId == 0 ? "the stale answer of `none`" : "the arrow's answer, as it should") + ")");
            check("CI9b leaving `none` for the plain page gives the arrow, whatever the browser still reports",
                afterN.Result == 1 && afterN.Applied == arrow, show(afterN));

            // ---- a fully transparent image cursor -----------------------------
            bool changedG = moveAndWait(Ghost, Want.Image, 0, 0);
            Reading g = read(describe: true);
            bool gotPixels = pixelsOf(g.Applied, out int gw, out int gh, out int gAlpha, out int gColour);
            Console.WriteLine("   transparent image: " + show(g) + ", hotspot " + g.HotX + "," + g.HotY + ", bitmap " + gw + "x" + gh
                + ", pixels with alpha " + gAlpha + ", with colour " + gColour);
            check("CI14 a fully transparent image cursor reaches the window as a live handle (system id 0), which WM_SETCURSOR sets",
                changedG && g.SlotHr == 0 && g.SlotAlive && g.SystemId == 0 && g.Result == 1
                && g.Applied == g.SlotHandle && g.Applied != IntPtr.Zero && g.Applied != arrow,
                "CursorChanged=" + changedG + ", " + show(g));
            bool gDrawn = drawnPixels(g.Applied, out int dw, out int dh, out int gChanged);
            check("CI15 what is set draws nothing: drawn onto a magenta bitmap with DrawIconEx not one pixel changes (the colour bitmap has no alpha or colour either), hotspot 0,0",
                gDrawn && gotPixels && gw >= Size && gAlpha == 0 && gColour == 0 && gChanged == 0 && g.HasInfo && g.HotX == 0 && g.HotY == 0,
                "drawable=" + gDrawn + ", " + dw + "x" + dh + ", changed pixels " + gChanged + ", readable=" + gotPixels + ", " + gw + "x" + gh
                + ", alpha pixels " + gAlpha + ", colour pixels " + gColour + ", hotspot " + g.HotX + "," + g.HotY);
            // Read the handle again a moment later: the first row of a plain
            // image cursor showed the browser freeing a handle it had named.
            Thread.Sleep(600);
            Reading g2 = read();
            check("CI16 the transparent cursor stays the answer and its handle stays alive (the page keeps hiding the cursor)",
                g2.SlotAlive && g2.Applied == g2.SlotHandle && g2.Applied != arrow,
                show(g2) + ", alive " + g2.SlotAlive);
            bool backG = moveAndWait(Plain, Want.Arrow);
            Reading afterG = read();
            Console.WriteLine("   (back to the plain page after the transparent image: reported " + backG + ")");
            // Whether the browser announces the way back is a measurement, not
            // a check: posted moves did not always get it announced (row 136),
            // and a real mouse is the judge of the way back (CIR7).
            Console.WriteLine("   measurement: the browser's report of the way back from the transparent image: " + backG
                + ", system id " + afterG.SystemId + ", handle " + h(afterG.SlotHandle));
            check("CI17 with the browser's answer for the plain page the window sets the arrow (a posted move may not be announced; CIR7 judges the way back)",
                backG ? afterG.SystemId == IDC_ARROW && afterG.Applied == arrow : true,
                "CursorChanged=" + backG + ", " + show(afterG));

            // ---- a system cursor -------------------------------------------
            bool changedH = moveAndWait(Hand, Want.Hand);
            Reading p = read();
            Console.WriteLine("   pointer: " + show(p));
            check("CI8 a system cursor (pointer) is still the hand: system id " + IDC_HAND + ", set from the browser's handle",
                changedH && p.SystemId == IDC_HAND && p.Applied != IntPtr.Zero && p.Applied != arrow
                && (p.Applied == p.SlotHandle || p.Applied == hand),
                "CursorChanged=" + changedH + ", " + show(p) + ", LoadCursor hand " + h(hand));

            // ---- back to the default ------------------------------------------
            bool changedP = moveAndWait(Plain, Want.Arrow);
            Reading back = read();
            check("CI10 leaving the elements for the plain page brings the arrow back",
                changedP && back.SystemId == IDC_ARROW && back.Applied != IntPtr.Zero
                && (back.Applied == back.SlotHandle || back.Applied == arrow),
                "CursorChanged=" + changedP + ", " + show(back));

            // ---- a second image: another cursor, its own hotspot ----------------
            bool changedB = moveAndWait(ImageB, Want.Image, HotBX, HotBY);
            Reading b = read(describe: true);
            Console.WriteLine("   image B: " + show(b) + ", hotspot " + b.HotX + "," + b.HotY);
            check("CI7 a second image cursor is another handle with its own hotspot, " + HotBX + "," + HotBY,
                changedB && b.SlotAlive && b.Applied == b.SlotHandle && b.SlotHandle != a.SlotHandle && b.HasInfo
                && Math.Abs(b.HotX - HotBX * (double)b.BitmapW / Size) <= 1 && Math.Abs(b.HotY - HotBY * (double)b.BitmapH / Size) <= 1,
                "CursorChanged=" + changedB + ", hotspot " + b.HotX + "," + b.HotY + ", " + show(b) + ", first image " + h(a.SlotHandle));

            // ---- the client-area rule --------------------------------------
            Reading caption = read(HTCAPTION);
            check("CI11 WM_SETCURSOR over anything but the client area is left to the system, not answered with the page's cursor",
                caption.Result == 0 && caption.Applied != caption.SlotHandle,
                "message answered " + caption.Result + ", " + show(caption));

            // ---- no handle leak over a few hundred changes -------------------
            churn();

            overlay.Dispose();
            Thread.Sleep(300);
            finish();
        }

        private static void churn()
        {
            // Each element is entered from the plain page and left to it: the
            // transitions the browser reports (see Run).
            var walk = new (int[] Box, Want Want, int HotX, int HotY)[]
            {
                (ImageA, Want.Image, HotAX, HotAY), (Plain, Want.Arrow, 0, 0), (None, Want.None, 0, 0), (Plain, Want.Arrow, 0, 0),
                (Hand, Want.Hand, 0, 0), (Plain, Want.Arrow, 0, 0), (ImageB, Want.Image, HotBX, HotBY), (Plain, Want.Arrow, 0, 0),
            };
            int missed = 0;
            // One lap first: the browser and the process allocate what they
            // keep (caches, a first cursor) before anything is counted.
            foreach (var step in walk)
            {
                if (!moveAndWait(step.Box, step.Want, step.HotX, step.HotY)) missed++;
                read();
            }
            Thread.Sleep(300);
            uint gdiBefore = GetGuiResources(GetCurrentProcess(), 0), userBefore = GetGuiResources(GetCurrentProcess(), 1);
            int startChanges = changes();
            const int laps = 20;
            int hidden = 0, dead = 0, reads = 0, shown = 0;
            for (int i = 0; i < laps; i++)
                foreach (var step in walk)
                {
                    if (!moveAndWait(step.Box, step.Want, step.HotX, step.HotY, 2500)) missed++;
                    // Three answers to WM_SETCURSOR per step, as the mouse's
                    // own moves would ask for.
                    for (int k = 0; k < 3; k++)
                    {
                        Reading r = read();
                        reads++;
                        if (r.SlotHandle != IntPtr.Zero && !r.SlotAlive) dead++;
                        // None of them may leave the thread without a cursor:
                        // `cursor: none` is answered with the arrow too.
                        if (r.Applied != IntPtr.Zero) shown++;
                        else hidden++;
                    }
                }
            Thread.Sleep(300);
            uint gdiAfter = GetGuiResources(GetCurrentProcess(), 0), userAfter = GetGuiResources(GetCurrentProcess(), 1);
            int events = changes() < 0 ? -1 : changes() - startChanges;
            int moves = laps * walk.Length;
            long gdi = (long)gdiAfter - gdiBefore, user = (long)userAfter - userBefore;
            check("CI12 " + moves + " cursor changes, " + moves * 3 + " answers to WM_SETCURSOR, leave no GDI or USER object behind",
                gdi <= 5 && user <= 5 && (events < 0 || events >= moves / 2),
                "GDI " + gdiBefore + " -> " + gdiAfter + " (" + (gdi >= 0 ? "+" : "") + gdi + "), USER " + userBefore + " -> " + userAfter
                + " (" + (user >= 0 ? "+" : "") + user + "), CursorChanged events " + events + " of " + moves + " steps, "
                + missed + " steps without an event");
            check("CI13 no answer to WM_SETCURSOR leaves the thread without a cursor - a handle the browser names, dead or alive, and `cursor: none` alike",
                hidden == 0,
                hidden + " of " + reads + " reads left no cursor; " + dead + " named a handle that was already dead, "
                + shown + " set a cursor");
        }

        // ---- the same page under the real mouse ---------------------------

        /// <summary>
        /// NEEDS REAL INPUT - written, to be run by a person at a desktop, never
        /// by an agent. Puts the real pointer over the page's elements with
        /// SetCursorPos and reads the system's own answer (GetCursorInfo): the
        /// cursor actually shown, and whether there is one at all. Touch the
        /// mouse during the run and the rows fail. The HUD sits where the
        /// library puts it; nothing may cover it.
        ///
        /// It asks what the posted-move probe cannot: whether, under a real
        /// mouse, the browser reports the move from an image cursor or from
        /// `none` back to the plain page (rows CIR2 and CIR4) - posted moves
        /// did not get that answer - and whether the cursor the player sees
        /// is the one the library set (CIR1, CIR3, CIR5) - and whether a fully
        /// transparent image cursor hides the cursor where `cursor: none`
        /// could not be used (CIR6, CIR7).
        /// </summary>
        internal static void RunReal()
        {
            if (!bringUp("CursorImageRealProbe", out IWebOverlay overlay))
                finish();
            GetWindowRect(window, out RECT rect);
            Point at(int[] box) => new Point(rect.left + (int)Math.Round((box[0] + box[2] / 2.0) * scale),
                                              rect.top + (int)Math.Round((box[1] + box[3] / 2.0) * scale));
            IntPtr arrow = IntPtr.Zero;
            onOverlayThread(() => arrow = LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW));

            CURSORINFO plain = realAt(at(Plain), out _, out _);
            CURSORINFO a = realAt(at(ImageA), out int hx, out int hy);
            check("CIR1 over the image cursor the player sees the page's image, hotspot " + HotAX + "," + HotAY,
                (a.flags & 1) != 0 && a.hCursor != IntPtr.Zero && a.hCursor != arrow
                && Math.Abs(hx - HotAX * scale) <= 1 && Math.Abs(hy - HotAY * scale) <= 1,
                "shown " + h(a.hCursor) + ", hotspot " + hx + "," + hy);
            CURSORINFO back = realAt(at(Plain), out _, out _);
            check("CIR2 leaving it for the plain page brings the arrow back",
                (back.flags & 1) != 0 && back.hCursor == arrow, "shown " + h(back.hCursor) + ", flags " + back.flags);
            CURSORINFO n = realAt(at(None), out _, out _);
            check("CIR3 over `cursor: none` the player still has the arrow (CURSOR_SHOWING set): none is not honoured",
                (n.flags & 1) != 0 && n.hCursor == arrow, "flags " + n.flags + ", shown " + h(n.hCursor));
            CURSORINFO backN = realAt(at(Plain), out _, out _);
            check("CIR4 leaving `none` for the plain page shows the arrow",
                (backN.flags & 1) != 0 && backN.hCursor == arrow, "shown " + h(backN.hCursor) + ", flags " + backN.flags);
            // Why `none` is not honoured: under the real mouse the browser
            // went on answering "no handle, id 0" after the pointer was back
            // on the plain page (runtime 158.0.4370.61, the first CIR4).
            poll(out IntPtr staleHandle, out uint staleId, out _, out _, out _);
            Console.WriteLine("   measurement: back on the plain page after none the browser answers get_Cursor " + h(staleHandle)
                + ", system id " + staleId + " (" + (staleHandle == IntPtr.Zero && staleId == 0 ? "the stale answer of `none`" : "the arrow's answer") + ")");
            CURSORINFO hand = realAt(at(Hand), out _, out _);
            check("CIR5 over a system cursor the system shows it, and not the arrow",
                (hand.flags & 1) != 0 && hand.hCursor != IntPtr.Zero && hand.hCursor != arrow, "shown " + h(hand.hCursor));
            CURSORINFO ghost = realAt(at(Ghost), out int ghx, out int ghy);
            bool seen = pixelsOf(ghost.hCursor, out int gw, out int gh, out int gAlpha, out int gColour);
            bool gDrawn = drawnPixels(ghost.hCursor, out _, out _, out int gChanged);
            check("CIR6 over the fully transparent image cursor the shown cursor is that image: not the arrow, hotspot 0,0, and drawn onto a magenta bitmap it changes no pixel",
                (ghost.flags & 1) != 0 && ghost.hCursor != IntPtr.Zero && ghost.hCursor != arrow && ghx == 0 && ghy == 0
                && seen && gAlpha == 0 && gColour == 0 && gDrawn && gChanged == 0,
                "shown " + h(ghost.hCursor) + ", hotspot " + ghx + "," + ghy + ", " + gw + "x" + gh + ", readable=" + seen
                + ", alpha pixels " + gAlpha + ", colour pixels " + gColour + ", drawn=" + gDrawn + " changed pixels " + gChanged + ", flags " + ghost.flags);
            CURSORINFO backG = realAt(at(Plain), out _, out _);
            check("CIR7 leaving the transparent cursor for the plain page shows the arrow",
                (backG.flags & 1) != 0 && backG.hCursor == arrow, "shown " + h(backG.hCursor) + ", flags " + backG.flags);
            overlay.Dispose();
            Thread.Sleep(300);
            finish();
        }

        private static CURSORINFO realAt(Point p, out int hotX, out int hotY)
        {
            // Windows sends WM_SETCURSOR with each real move, and the browser
            // answers a move after it arrives; a second move makes sure one
            // WM_SETCURSOR comes after the answer.
            SetCursorPos(p.X, p.Y);
            Thread.Sleep(700);
            SetCursorPos(p.X + 2, p.Y + 1);
            Thread.Sleep(700);
            var info = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
            GetCursorInfo(ref info);
            hotX = hotY = -1;
            if (info.hCursor != IntPtr.Zero && GetIconInfo(info.hCursor, out ICONINFO icon))
            {
                hotX = icon.xHotspot;
                hotY = icon.yHotspot;
                if (icon.hbmColor != IntPtr.Zero) DeleteObject(icon.hbmColor);
                if (icon.hbmMask != IntPtr.Zero) DeleteObject(icon.hbmMask);
            }
            return info;
        }

        // ---- natives -------------------------------------------------------

        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO
        {
            public bool fIcon;
            public int xHotspot;
            public int yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAP
        {
            public int bmType, bmWidth, bmHeight, bmWidthBytes;
            public ushort bmPlanes, bmBitsPixel;
            public IntPtr bmBits;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CURSORINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hCursor;
            public int x, y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int left, top, right, bottom; }

        [DllImport("user32.dll", EntryPoint = "PostMessageW")]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetCursor();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetCursor(IntPtr cursor);

        [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
        private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);

        [DllImport("user32.dll")]
        private static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);

        [DllImport("gdi32.dll")]
        private static extern int GetObject(IntPtr handle, int size, ref BITMAP bitmap);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr handle);

        [DllImport("user32.dll")]
        private static extern uint GetGuiResources(IntPtr process, uint flags);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out RECT rect);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern bool GetCursorInfo(ref CURSORINFO info);

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        private const int SM_CXCURSOR = 13, SM_CYCURSOR = 14;

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int cx, int cy, uint step, IntPtr brush, uint flags);

        [DllImport("user32.dll")]
        private static extern int FillRect(IntPtr dc, ref RECT rect, IntPtr brush);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr dc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(int colour);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr dc);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr window);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr window, IntPtr dc);

        [DllImport("gdi32.dll")]
        private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER header, uint usage);
    }

    internal static void CursorImage() => CursorImageProbe.Run();

    internal static void CursorImageReal() => CursorImageProbe.RunReal();
}
