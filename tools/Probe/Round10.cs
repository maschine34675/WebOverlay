using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using WebOverlay;

// Two things a consumer does right after Create that 1.12.0 got wrong or made
// awkward (SatelliteOverlay: Create, SetShape with a zero-size rectangle,
// Hide).
//
// shape-early: a SetShape made before the window exists used to be dropped.
// Commands run before creations, so the call always landed in that gap. It is
// held now and applied the moment the window exists, which is before anything
// can show it. The overlay thread is held while the calls are made, as in
// bounds-early (rows 112-113): with the browser already up an idle thread
// creates the window at once and the call takes the live path instead, which
// never had the fault.
//
// start-hidden: OverlayOptions.StartHidden builds the window and loads the
// page and never shows the window before Show. Nothing here sends input; the
// only things asked of Windows are queries (IsWindowVisible, GetWindowLongPtr,
// GetWindowRgn, WindowFromPoint).
internal static partial class NewApi
{
    private static class EarlyNative
    {
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] internal static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
        [DllImport("user32.dll")] internal static extern int GetWindowRgn(IntPtr window, IntPtr region);
        [DllImport("user32.dll")] internal static extern IntPtr WindowFromPoint(POINT point);
        [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")] internal static extern int GetRgnBox(IntPtr region, out RECT rect);
        [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr handle);

        [StructLayout(LayoutKind.Sequential)] internal struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] internal struct RECT { public int left, top, right, bottom; }

        internal const int GWL_STYLE = -16;
        internal const long WS_VISIBLE = 0x10000000L;
        internal const uint GA_ROOT = 2;
    }

    /// <summary>What a window's region looked like at one moment: GetWindowRgn's answer (0 none, 1 empty, 2 one rectangle, 3 several) and its bounding box.</summary>
    private sealed class RegionSnapshot
    {
        internal int Type;
        internal EarlyNative.RECT Box;
        internal bool Visible;
        internal bool StyleVisible;
        internal bool Taken;

        public override string ToString() => Taken
            ? "type=" + Type + " box=" + Box.left + "," + Box.top + "-" + Box.right + "," + Box.bottom
                + " visible=" + Visible + " WS_VISIBLE=" + StyleVisible
            : "not taken";
    }

    private static RegionSnapshot snapshotRegion(string title)
    {
        IntPtr window = Program.FindWindowByTitle(title);
        var result = new RegionSnapshot();
        if (window == IntPtr.Zero)
            return result;
        IntPtr region = EarlyNative.CreateRectRgn(0, 0, 0, 0);
        result.Type = EarlyNative.GetWindowRgn(window, region);
        EarlyNative.GetRgnBox(region, out result.Box);
        EarlyNative.DeleteObject(region);
        result.Visible = EarlyNative.IsWindowVisible(window);
        result.StyleVisible = (EarlyNative.GetWindowLongPtr(window, EarlyNative.GWL_STYLE).ToInt64() & EarlyNative.WS_VISIBLE) != 0;
        result.Taken = true;
        return result;
    }

    private static bool boxIs(RegionSnapshot s, int left, int top, int right, int bottom) =>
        s.Taken && s.Box.left == left && s.Box.top == top && s.Box.right == right && s.Box.bottom == bottom;

    private static void setLostEarlyShape(bool on) =>
        hostType().GetField("SimulateLostEarlyShape", BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, on);

    /// <summary>One browser start for the process, so the overlay thread exists to be held.</summary>
    private static void warmUp()
    {
        bool loaded = false, failed = false;
        var overlay = WebOverlays.Create("EarlyWarmUp", new OverlayOptions { Width = 300, Height = 200, Frame = false, RememberBounds = false });
        if (overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        overlay.Failed += () => failed = true;
        overlay.PageLoaded += () => loaded = true;
        overlay.LoadHtml("<p>warm</p>");
        wait(() => loaded || failed, 25000);
        overlay.Dispose();
        Thread.Sleep(400);
    }

    /// <summary>
    /// Opens an overlay with the overlay thread held, runs <paramref name="early"/>
    /// before its window can exist, and returns what the window's region was
    /// at the instant VisibilityChanged(true) ran - on the overlay thread,
    /// straight after ShowWindow, before any later message - and after the
    /// page has loaded.
    /// </summary>
    private static void openWithEarlyShape(string title, OverlayOptions options, Action<IWebOverlay> early,
        out IWebOverlay handle, out RegionSnapshot atFirstShow, out RegionSnapshot settled)
    {
        bool loaded = false, failed = false;
        RegionSnapshot first = null;
        stallOverlayThread(1000);
        // Samples taken from before Create: the window exists, is NOT visible
        // and already has a region. VisibilityChanged(true) alone cannot show
        // "before the show", it runs after ShowWindow; a shape applied late
        // inside the show would leave this count at zero. (A region read of a
        // window in the middle of its first show can fail transiently, so the
        // positive hidden sample is the stable evidence, not the absence of
        // an unshaped visible one.)
        hiddenShapedSamples = 0;
        bool polling = true;
        var poller = new Thread(() =>
        {
            while (polling)
            {
                IntPtr w = Program.FindWindowByTitle(title);
                if (w != IntPtr.Zero && !EarlyNative.IsWindowVisible(w))
                {
                    IntPtr r = EarlyNative.CreateRectRgn(0, 0, 0, 0);
                    int type = EarlyNative.GetWindowRgn(w, r);
                    EarlyNative.DeleteObject(r);
                    if (type != 0 && !EarlyNative.IsWindowVisible(w))
                        Interlocked.Increment(ref hiddenShapedSamples);
                }
            }
        }) { IsBackground = true };
        poller.Start();
        var overlay = WebOverlays.Create(title, options);
        if (overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        overlay.Failed += () => failed = true;
        overlay.PageLoaded += () => loaded = true;
        overlay.VisibilityChanged += visible =>
        {
            if (visible && first == null)
                first = snapshotRegion(title);
        };
        early(overlay);
        overlay.LoadHtml("<!doctype html><body style='margin:0;background:#345'><p>early shape</p>");
        wait(() => loaded || failed, 25000);
        Thread.Sleep(600);
        polling = false;
        poller.Join();
        handle = overlay;
        atFirstShow = first ?? new RegionSnapshot();
        settled = snapshotRegion(title);
    }

    private static int hiddenShapedSamples;

    private static OverlayOptions plainPanel() =>
        new OverlayOptions { Width = 500, Height = 400, Frame = false, RememberBounds = false };

    // ---- SetShape before the window (rows 141-146) -------------------------

    /// <summary>
    /// Counterproofs: with the early call dropped (the seam
    /// SimulateLostEarlyShape, which is what 1.12.0 did) E1 finds no region at
    /// the first show. The snapshot inside VisibilityChanged(true) runs after
    /// ShowWindow, so by itself it cannot tell a shape applied before the show
    /// from one applied just after it; the poll from before Create
    /// (hiddenShapedSamples) can: it needs the region on the window while the
    /// window is not yet visible. E7 is its counterproof - without the early
    /// path the count stays zero.
    /// </summary>
    internal static void ShapeEarly()
    {
        warmUp();

        // E1 a list of rectangles, asked for before the window exists.
        openWithEarlyShape("ShapeEarlyList", plainPanel(), o =>
            o.SetShape(new[] { new OverlayRegion(10, 20, 100, 50), new OverlayRegion(200, 100, 80, 60) }),
            out IWebOverlay list, out RegionSnapshot listFirst, out RegionSnapshot listSettled);
        check("E1 a list set before the window exists is in place at the first show",
            listFirst.Taken && listFirst.Type == 3 && boxIs(listFirst, 10, 20, 280, 160) && listFirst.Visible,
            listFirst.ToString());
        check("E1d the shape was on the window while it was still hidden (poll from before Create)",
            hiddenShapedSamples > 0, "hidden samples with a region: " + hiddenShapedSamples);
        check("E1b and it is still there once the page has loaded",
            listSettled.Type == 3 && boxIs(listSettled, 10, 20, 280, 160), listSettled.ToString());

        // E2 the shape survives Hide, Show and a navigation, as a live one does.
        // The control for the mouse checks that follow: inside the shape the
        // window is what the system finds, outside it is not.
        check("E1c inside the shape the window is under the point, outside it is not",
            underPoint("ShapeEarlyList", 50, 40) && !underPoint("ShapeEarlyList", 150, 150),
            "inside=" + underPoint("ShapeEarlyList", 50, 40) + " outside=" + underPoint("ShapeEarlyList", 150, 150));
        list.Hide();
        Thread.Sleep(400);
        list.Show();
        Thread.Sleep(600);
        RegionSnapshot afterShow = snapshotRegion("ShapeEarlyList");
        bool loadedAgain = false;
        list.PageLoaded += () => loadedAgain = true;
        list.LoadHtml("<!doctype html><body style='margin:0'><p>second page</p>");
        wait(() => loadedAgain, 15000);
        Thread.Sleep(400);
        RegionSnapshot afterNavigation = snapshotRegion("ShapeEarlyList");
        check("E2 the early shape survives Hide, Show and a navigation",
            afterShow.Type == 3 && boxIs(afterShow, 10, 20, 280, 160)
            && afterNavigation.Type == 3 && boxIs(afterNavigation, 10, 20, 280, 160),
            "after show " + afterShow + " / after navigation " + afterNavigation);
        // E2b a resize keeps the region as it was: nothing is scaled, which is
        // what API.md says a caller must do after a change of resolution.
        list.SetBounds(null, null, 400, 300);
        Thread.Sleep(600);
        RegionSnapshot afterResize = snapshotRegion("ShapeEarlyList");
        Program.RECTP resized = Program.GetRect(Program.FindWindowByTitle("ShapeEarlyList"));
        check("E2b the window resized, the shape keeps its pixels and is not scaled",
            rectWidth(resized) == 400 && rectHeight(resized) == 300 && afterResize.Type == 3 && boxIs(afterResize, 10, 20, 280, 160),
            describeRect(resized) + " " + afterResize);
        list.Dispose();
        Thread.Sleep(400);

        // E3 explicitly nothing: a rectangle without area is not "no shape".
        openWithEarlyShape("ShapeEarlyNothing", plainPanel(), o =>
            o.SetShape(new[] { new OverlayRegion(0, 0, 0, 0) }),
            out IWebOverlay nothing, out RegionSnapshot nothingFirst, out RegionSnapshot nothingSettled);
        check("E3 a zero-size rectangle set before the window exists leaves nothing shown at the first show",
            nothingFirst.Taken && nothingFirst.Type == 1 && boxIs(nothingFirst, 0, 0, 0, 0) && nothingFirst.Visible,
            nothingFirst.ToString());
        check("E3d and the empty region too",
            hiddenShapedSamples > 0, "hidden samples with a region: " + hiddenShapedSamples);
        check("E3b and the mouse passes through it: the window is not what lies under its own centre",
            !underPoint("ShapeEarlyNothing", 250, 200) && !underPoint("ShapeEarlyNothing", 5, 5),
            "settled " + nothingSettled);
        nothing.Hide();
        Thread.Sleep(300);
        nothing.Show();
        Thread.Sleep(500);
        RegionSnapshot nothingAgain = snapshotRegion("ShapeEarlyNothing");
        check("E3c and it survives Hide and Show", nothingAgain.Type == 1, nothingAgain.ToString());
        nothing.Dispose();
        Thread.Sleep(400);

        // E4 the last call wins: a list, then the whole window.
        openWithEarlyShape("ShapeEarlyCleared", plainPanel(), o =>
        {
            o.SetShape(new[] { new OverlayRegion(10, 20, 100, 50) });
            o.SetShape(null);
        }, out IWebOverlay cleared, out RegionSnapshot clearedFirst, out RegionSnapshot clearedSettled);
        check("E4 a list followed by null before the window exists leaves the whole window",
            clearedFirst.Taken && clearedFirst.Type == 0 && clearedSettled.Type == 0, clearedFirst.ToString());
        cleared.Dispose();
        Thread.Sleep(400);

        openWithEarlyShape("ShapeEarlyReplaced", plainPanel(), o =>
        {
            o.SetShape(new[] { new OverlayRegion(10, 20, 100, 50) });
            o.SetShape(new[] { new OverlayRegion(30, 40, 60, 70) });
        }, out IWebOverlay replaced, out RegionSnapshot replacedFirst, out RegionSnapshot _);
        check("E4b a second list replaces the first rather than adding to it",
            replacedFirst.Type == 2 && boxIs(replacedFirst, 30, 40, 90, 110), replacedFirst.ToString());
        replaced.Dispose();
        Thread.Sleep(400);

        // E5 the framed window measures from the page, early as live (Q8).
        openWithEarlyShape("ShapeEarlyFramed", new OverlayOptions { Width = 500, Height = 400, RememberBounds = false }, o =>
            o.SetShape(new[] { new OverlayRegion(0, 0, 200, 100) }),
            out IWebOverlay framed, out RegionSnapshot framedFirst, out RegionSnapshot _);
        check("E5 an early shape on a framed window starts below its title bar",
            framedFirst.Type == 2 && framedFirst.Box.top > 0 && framedFirst.Box.left > 0
            && framedFirst.Box.right - framedFirst.Box.left == 200 && framedFirst.Box.bottom - framedFirst.Box.top == 100,
            framedFirst.ToString());
        framed.Dispose();
        Thread.Sleep(400);

        // E6 a composed HUD takes the other creation path.
        openWithEarlyShape("ShapeEarlyHud", new OverlayOptions { Transparent = true, Interactive = true, Width = 600, Height = 400 }, o =>
            o.SetShape(new[] { new OverlayRegion(50, 80, 120, 60) }),
            out IWebOverlay hud, out RegionSnapshot hudFirst, out RegionSnapshot hudSettled);
        check("E6 an early shape on an interactive HUD is in place at the first show",
            hudFirst.Type == 2 && boxIs(hudFirst, 50, 80, 170, 140) && hudFirst.Visible, hudFirst.ToString());
        check("E6b and after the page has loaded", boxIs(hudSettled, 50, 80, 170, 140), hudSettled.ToString());
        hud.Dispose();
        Thread.Sleep(400);

        // E7 counterproof: the same call as E1 with the early path dropped,
        // which is what 1.12.0 did. Both the first show and the settled
        // window have no region, so E1 is not passing for another reason.
        setLostEarlyShape(true);
        try
        {
            openWithEarlyShape("ShapeEarlyLost", plainPanel(), o =>
                o.SetShape(new[] { new OverlayRegion(10, 20, 100, 50), new OverlayRegion(200, 100, 80, 60) }),
                out IWebOverlay lost, out RegionSnapshot lostFirst, out RegionSnapshot lostSettled);
            check("E7 counterproof: with the early call dropped, as before 1.13.0, no shape is in place",
                lostFirst.Taken && lostFirst.Type == 0 && lostSettled.Type == 0 && hiddenShapedSamples == 0,
                "first " + lostFirst + " / settled " + lostSettled + " / hidden shaped samples " + hiddenShapedSamples);
            lost.Dispose();
        }
        finally
        {
            setLostEarlyShape(false);
        }
        Thread.Sleep(400);

        // E8 and a call made after the window exists still takes the live path
        // and is unaffected - the early path did not replace it.
        bool liveLoaded = false;
        var live = WebOverlays.Create("ShapeEarlyLive", plainPanel());
        live.PageLoaded += () => liveLoaded = true;
        live.LoadHtml("<p>live</p>");
        wait(() => liveLoaded, 25000);
        Thread.Sleep(500);
        live.SetShape(new[] { new OverlayRegion(5, 6, 70, 80) });
        Thread.Sleep(500);
        RegionSnapshot liveShape = snapshotRegion("ShapeEarlyLive");
        check("E8 a call made once the window exists applies at once, as before",
            liveShape.Type == 2 && boxIs(liveShape, 5, 6, 75, 86), liveShape.ToString());
        live.Dispose();
        Thread.Sleep(300);
        finish();
    }

    /// <summary>Whether the window itself, or one of its children, is what the system finds at a point measured from the window's top-left corner. A query, not input.</summary>
    private static bool underPoint(string title, int dx, int dy)
    {
        IntPtr window = Program.FindWindowByTitle(title);
        Program.RECTP rect = Program.GetRect(window);
        var point = new EarlyNative.POINT { x = rect.left + dx, y = rect.top + dy };
        IntPtr found = EarlyNative.WindowFromPoint(point);
        if (found == IntPtr.Zero)
            return false;
        IntPtr root = EarlyNative.GetAncestor(found, EarlyNative.GA_ROOT);
        return (root == IntPtr.Zero ? found : root) == window;
    }
}
