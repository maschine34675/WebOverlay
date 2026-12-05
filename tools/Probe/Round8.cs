using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using WebOverlay;

// The popups of an interactive HUD. A select list, a colour or date picker,
// a tooltip, the context menu, a file dialog and DevTools are windows of
// their own, made by the browser process and not by the overlay thread, so
// they sit outside everything the keyboard guard looks after. The "popups"
// variant of hud-focus opens each from a HUD owned by the stand-in game and
// asks what the rest of the mode asks: who has the front and the keyboard,
// and where a key goes. The key is typed only while a window of this probe
// is in front; with a browser window in front nothing is typed at all.
//
// A popup that a click or a hover opens must leave the game the front and
// the keyboard, as the HUD itself does. A file dialog and DevTools are there
// to be typed into, so whether they take the front is measured, not judged.
// Judged for them is what comes after: once they are closed, the game has
// the front and the keyboard again.
//
// The probe closes what it opened. Lists, pickers, tooltips and the menu go
// with a click on an empty part of the HUD; the file dialog and DevTools get
// WM_CLOSE. Only windows of this probe or of a process it started, the
// browser it runs, are ever sent one.
internal static partial class NewApi
{
    private static partial class HudFocusProbe
    {
        // Page coordinates inside the HUD, next to the ones in Round7.cs.
        private const int ColorX = 80, ColorY = 80;
        private const int TipX = 205, TipY = 80;
        private const int FileX = 90, FileY = 145;
        private const int DateX = 140, DateY = 307;
        private const int EmptyX = 260, EmptyY = 20;

        private const string PopupPage = "<!doctype html><html><body style='margin:0;height:100vh;overflow:hidden;"
            + "background:rgba(20,40,90,0.55);font:15px sans-serif;color:#fff'>"
            + "<input id='color' type='color' style='position:absolute;left:30px;top:60px;width:100px;height:40px'>"
            + "<div id='tip' title='a tooltip of the HUD' style='position:absolute;left:150px;top:60px;width:110px;height:40px;"
            + "background:#6a4a2a;user-select:none'>tooltip</div>"
            + "<div id='pad' style='position:absolute;left:280px;top:60px;width:200px;height:120px;"
            + "background:#2a6a4a;user-select:none'>plain element</div>"
            + "<input id='file' type='file' style='position:absolute;left:30px;top:130px;width:220px;height:30px'>"
            + "<input id='field' style='position:absolute;left:30px;top:230px;width:220px;height:34px'>"
            + "<select id='choice' style='position:absolute;left:300px;top:230px;width:160px;height:30px'>"
            + "<option>one</option><option>two</option><option>three</option></select>"
            + "<input id='date' type='date' style='position:absolute;left:30px;top:290px;width:220px;height:34px'>"
            + "<script>"
            + "function s(t) { overlay.send('ev', t); }"
            + "function who(e) { return e && e.target ? (e.target.id || e.target.tagName) : '?'; }"
            + "window.addEventListener('focus', function () { s('window focus'); });"
            + "window.addEventListener('blur', function () { s('window blur'); });"
            + "document.addEventListener('focusin', function (e) { s('focusin ' + who(e)); });"
            + "document.addEventListener('mousedown', function (e) {"
            + "  s('mousedown ' + who(e) + ' button=' + e.button + ' hasFocus=' + document.hasFocus()); });"
            + "document.addEventListener('click', function (e) { s('click ' + who(e) + ' hasFocus=' + document.hasFocus()); });"
            + "document.addEventListener('contextmenu', function (e) { s('contextmenu ' + who(e)); });"
            + "document.addEventListener('keydown', function (e) { s('keydown ' + e.key); });"
            + "document.addEventListener('change', function (e) { s('change ' + who(e) + ' = ' + e.target.value); });"
            + "document.addEventListener('input', function (e) { s('input ' + who(e) + ' = ' + e.target.value); });"
            + "document.getElementById('tip').addEventListener('mouseenter', function () { s('mouseenter tip'); });"
            + "document.getElementById('file').addEventListener('cancel', function () { s('file cancel'); });"
            // A click into the middle of a date field only picks a segment;
            // showPicker opens the calendar from the click's activation.
            + "document.getElementById('date').addEventListener('click', function () {"
            + "  try { this.showPicker(); s('date showPicker called'); } catch (x) { s('date showPicker failed ' + x.name); } });"
            + "</script></body></html>";

        private sealed class PopupResult
        {
            internal string Name;
            internal StepResult Opened;
            internal List<string> Windows = new List<string>();
            internal int WindowCount;
            internal bool FrontToPopup;
            internal bool Closed;
            internal StepResult After;
            // A click into the open popup itself, when one was asked for.
            internal StepResult Picked;
            internal string PickedOn;
        }

        // Where in an open popup to click, as a share of its width and height.
        private sealed class Pick
        {
            internal double X, Y;
            internal string Expect;
        }

        private static void runPopups(VariantResult r, IWebOverlay overlay, IntPtr window, uint overlayThread)
        {
            Program.RECTP box = Program.GetRect(window);

            focusGame();
            PopupResult select = popupStep("a <select> list", overlayThread, closeByMessage: false,
                () => clickAt(box.left + SelectX, box.top + SelectY), pick: new Pick { X = 0.5, Y = 0.5, Expect = "change choice" });
            judgePopup(r, "HP1", "a click on a <select> reaches the page", select,
                select.Opened.PageGot("mousedown choice"), "the click never reached the page");

            focusGame();
            PopupResult color = popupStep("a colour picker", overlayThread, closeByMessage: false,
                () => clickAt(box.left + ColorX, box.top + ColorY), pick: new Pick { X = 0.5, Y = 0.25, Expect = "input color" });
            judgePopup(r, "HP2", "a click on a colour field reaches the page", color,
                color.Opened.PageGot("mousedown color"), "the click never reached the page");

            focusGame();
            PopupResult date = popupStep("a date picker", overlayThread, closeByMessage: false,
                () => clickAt(box.left + DateX, box.top + DateY), pick: new Pick { X = 0.5, Y = 0.55, Expect = "change date" });
            judgePopup(r, "HP3", "a click on a date field opens its picker", date,
                date.Opened.PageGot("date showPicker called"), "the page did not open the picker");

            focusGame();
            PopupResult tip = tooltipStep(box, overlayThread);
            judgePopup(r, "HP4", "hovering over an element with a title shows a tooltip window", tip,
                tip.WindowCount > 0, "no tooltip window came up");

            focusGame();
            PopupResult menu = popupStep("the context menu", overlayThread, closeByMessage: false,
                () => clickAt(box.left + PadX, box.top + PadY, Button.Right));
            judgePopup(r, "HP5", "a right click with ContextMenu on reaches the page", menu,
                menu.Opened.PageGot("contextmenu pad"), "the right click never reached the page");

            focusGame();
            PopupResult file = popupStep("a file dialog", overlayThread, closeByMessage: true,
                () => clickAt(box.left + FileX, box.top + FileY), settle: 2500);
            judgeAfterClose(r, "HP6", "a file dialog", file);

            focusGame();
            PopupResult tools = popupStep("DevTools", overlayThread, closeByMessage: true,
                () => overlay.OpenDevTools(), settle: 4000);
            judgeAfterClose(r, "HP7", "DevTools", tools);

            focusGame();
            Console.WriteLine();
            Console.WriteLine("popup            windows | front to popup | game kept | key after open      | click inside: kept key | closed | after close: kept key");
            foreach (PopupResult p in new[] { select, color, date, tip, menu, file, tools })
            {
                Console.WriteLine(p.Name.PadRight(16) + " " + p.WindowCount.ToString().PadRight(7) + " | "
                    + yes(p.FrontToPopup).PadRight(14) + " | " + yes(p.Opened.GameKept).PadRight(9) + " | "
                    + (p.Opened.KeyWentTo ?? "-").PadRight(19) + " | "
                    + (p.Picked == null ? "-" : yes(p.Picked.GameKept) + " " + (p.Picked.KeyWentTo ?? "-")).PadRight(22) + " | "
                    + yes(p.Closed).PadRight(6) + " | "
                    + (p.After == null ? "-" : yes(p.After.GameKept) + " " + (p.After.KeyWentTo ?? "-")));
            }
        }

        /// <summary>
        /// A popup opened by a click or a hover: the game keeps the front and
        /// the keyboard while it is up and once it is gone. A popup that took
        /// the front fails regardless of whether its stimulus was confirmed.
        /// </summary>
        private static void judgePopup(VariantResult r, string id, string stimulusClaim, PopupResult p,
            bool stimulus, string missing)
        {
            StepResult o = p.Opened;
            bool kept = o.GameKept && o.KeyWentTo == "game";
            rowIfStimulus(r, id, stimulusClaim + ", and while " + p.Name + " is up the game keeps the front and the keyboard",
                stimulus, missing, !kept, kept,
                windowsDetail(p) + "; " + pageDetail(o) + "; " + keptDetail(o) + ", key to " + o.KeyWentTo);
            if (p.Picked != null)
            {
                bool pickKept = p.Picked.GameKept && p.Picked.KeyWentTo == "game";
                rowIfStimulus(r, id + "c", "a click inside " + p.Name + " reaches the page and leaves the game the front and the keyboard",
                    p.Picked.PageGot(p.PickedOn), "the page never saw '" + p.PickedOn + "'", !pickKept, pickKept,
                    pageDetail(p.Picked) + "; " + keptDetail(p.Picked) + ", key to " + p.Picked.KeyWentTo);
            }
            else if (p.PickedOn != null)
                Console.WriteLine("   (" + id + "c not judged: " + p.PickedOn + ")");
            if (p.After != null)
            {
                bool afterKept = p.After.GameKept && p.After.KeyWentTo == "game";
                rowIfStimulus(r, id + "b", "once " + p.Name + " is closed the game has the front and the keyboard",
                    p.WindowCount > 0 && p.Closed, p.WindowCount == 0 ? "no window came up" : "the probe could not close it",
                    !afterKept, afterKept, keptDetail(p.After) + ", key to " + p.After.KeyWentTo);
            }
        }

        /// <summary>
        /// A dialog the page or the mod opened on purpose. Whether it took the
        /// front is printed; judged is that the game has the front and the
        /// keyboard again once it is closed.
        /// </summary>
        private static void judgeAfterClose(VariantResult r, string id, string name, PopupResult p)
        {
            Console.WriteLine("   (" + name + " " + (p.WindowCount == 0 ? "brought up no window"
                : p.FrontToPopup ? "took the front, as a window meant for typing may" : "came up without taking the front") + ")");
            if (p.After == null)
                return;
            bool afterKept = p.After.GameKept && p.After.KeyWentTo == "game";
            rowIfStimulus(r, id, "once " + name + " is closed the game has the front and the keyboard",
                p.WindowCount > 0 && p.Closed, p.WindowCount == 0 ? "no window came up" : "the probe could not close it",
                !afterKept, afterKept, windowsDetail(p) + "; " + keptDetail(p.After) + ", key to " + p.After.KeyWentTo);
        }

        private static string windowsDetail(PopupResult p) =>
            p.WindowCount == 0 ? "no new window" : p.WindowCount + " new window(s), front to the popup " + yes(p.FrontToPopup);

        /// <summary>
        /// Opens one popup, looks at the front, the keyboard and the windows
        /// that came up, types the key only while a window of this probe is in
        /// front, closes the popup and looks again.
        /// </summary>
        private static PopupResult popupStep(string name, uint overlayThread, bool closeByMessage, Action open, int settle = 0,
            Pick pick = null)
        {
            var p = new PopupResult { Name = name };
            var before = new HashSet<IntPtr>(popupWindows());
            takeAll();
            long at = Clock.ElapsedMilliseconds;
            open();
            if (settle > 0)
                Thread.Sleep(settle);
            p.Opened = observe("opening " + name + " @" + at, overlayThread, typeAfter: false);
            List<IntPtr> fresh = popupWindows().FindAll(w => !before.Contains(w));
            noteWindows(p, fresh);
            p.Opened.KeyWentTo = typeIfOurs(p);
            if (pick != null)
                pickInside(p, fresh, pick, overlayThread);
            closePopup(p, fresh, closeByMessage);
            return p;
        }

        /// <summary>
        /// A click into the open popup, the way a player picks an entry. The
        /// popup is a pair of windows - one of this probe on the overlay
        /// thread, one of the browser - and the click goes to whichever is on
        /// top at that point, and only if that is one of the two. Its key is
        /// typed only while a window of this probe is in front.
        /// </summary>
        private static void pickInside(PopupResult p, List<IntPtr> fresh, Pick pick, uint overlayThread)
        {
            IntPtr biggest = IntPtr.Zero;
            long area = 0;
            foreach (IntPtr w in fresh)
            {
                if (!IsWindow(w) || !IsWindowVisible(w))
                    continue;
                Program.RECTP r = Program.GetRect(w);
                long a = (long)(r.right - r.left) * (r.bottom - r.top);
                if (a > area)
                {
                    area = a;
                    biggest = w;
                }
            }
            if (biggest == IntPtr.Zero)
            {
                p.PickedOn = "no popup window was open to click into";
                return;
            }
            Program.RECTP box = Program.GetRect(biggest);
            int x = box.left + (int)((box.right - box.left) * pick.X), y = box.top + (int)((box.bottom - box.top) * pick.Y);
            IntPtr under = WindowFromPoint(new POINT { x = x, y = y });
            IntPtr root = GetAncestor(under, GA_ROOT);
            GetWindowThreadProcessId(root, out uint process);
            Console.WriteLine("   at " + x + "," + y + " inside " + p.Name + " lies " + Describe(under) + " (top-level " + describePopup(root) + ")");
            if (process != OwnProcess && !browserProcesses().Contains(process))
            {
                p.PickedOn = "the window at " + x + "," + y + " belongs to process " + process + ", neither this probe nor its browser";
                return;
            }
            p.PickedOn = pick.Expect;
            takeAll();
            long at = Clock.ElapsedMilliseconds;
            clickIntoPopup(x, y);
            p.Picked = observe("a click inside " + p.Name + " at " + x + "," + y + " @" + at, overlayThread, typeAfter: false);
            p.Picked.KeyWentTo = typeIfOurs(p);
        }

        /// <summary>
        /// clickAt for a point inside a popup: the same guards, except that the
        /// window under the point may also belong to this probe's own browser.
        /// </summary>
        private static void clickIntoPopup(int x, int y)
        {
            refuseIfInputHeld();
            refuseUnlessProbeOrBrowser(x, y);
            GetCursorPos(out POINT before);
            bool pressed = false;
            try
            {
                if (!mouseTo(x, y))
                    throw notTaken("mouse move");
                Thread.Sleep(120);
                refuseUnlessProbeOrBrowser(x, y);
                refuseIfMoved(x, y);
                refuseIfInputHeld();
                press(Button.Left, down: true);
                pressed = true;
                Thread.Sleep(70);
                bool moved = !cursorAt(x, y);
                SetCursorPos(x, y);
                press(Button.Left, down: false);
                pressed = false;
                if (moved)
                    throw busy("the mouse moved while the probe held a button");
                Thread.Sleep(80);
            }
            finally
            {
                if (pressed)
                {
                    SetCursorPos(x, y);
                    press(Button.Left, down: false);
                }
                restoreCursor(before);
            }
        }

        private static void refuseUnlessProbeOrBrowser(int x, int y)
        {
            IntPtr root = GetAncestor(WindowFromPoint(new POINT { x = x, y = y }), GA_ROOT);
            GetWindowThreadProcessId(root, out uint process);
            if (root == IntPtr.Zero || (process != OwnProcess && !browserProcesses().Contains(process)))
                throw busy("refusing to click at " + x + "," + y + ": that point belongs to process " + process
                    + ", neither this probe nor its browser");
        }

        /// <summary>
        /// A tooltip shows while the mouse rests on the element, so the mouse
        /// stays there while the probe looks and types, and only then goes back.
        /// </summary>
        private static PopupResult tooltipStep(Program.RECTP box, uint overlayThread)
        {
            var p = new PopupResult { Name = "a tooltip" };
            int x = box.left + TipX, y = box.top + TipY;
            var before = new HashSet<IntPtr>(popupWindows());
            refuseIfInputHeld();
            Program.RefuseForeignTarget(x, y);
            GetCursorPos(out POINT home);
            List<IntPtr> fresh;
            try
            {
                takeAll();
                long at = Clock.ElapsedMilliseconds;
                if (!mouseTo(x, y))
                    throw notTaken("mouse move");
                Thread.Sleep(1600);
                p.Opened = observe("resting the mouse on an element with a title @" + at, overlayThread, typeAfter: false);
                fresh = popupWindows().FindAll(w => !before.Contains(w));
                noteWindows(p, fresh);
                p.Opened.KeyWentTo = typeIfOurs(p);
            }
            finally
            {
                restoreCursor(home);
            }
            closePopup(p, fresh, closeByMessage: false);
            return p;
        }

        private static void noteWindows(PopupResult p, List<IntPtr> fresh)
        {
            p.WindowCount = fresh.Count;
            IntPtr front = GetForegroundWindow();
            foreach (IntPtr w in fresh)
            {
                string line = describePopup(w);
                p.Windows.Add(line);
                Console.WriteLine("   new window: " + line);
                if (w == front || GetAncestor(front, GA_ROOT) == w)
                    p.FrontToPopup = true;
            }
            if (fresh.Count == 0)
                Console.WriteLine("   no new window of this probe or its browser came up");
        }

        /// <summary>The probe key, typed only while a window of this probe is in front.</summary>
        private static string typeIfOurs(PopupResult p)
        {
            IntPtr front = GetForegroundWindow();
            GetWindowThreadProcessId(GetAncestor(front, GA_ROOT), out uint owner);
            if (front != IntPtr.Zero && owner == OwnProcess)
                return typeAndSee();
            string why = "not typed: " + Describe(front) + " is in front";
            Console.WriteLine("   " + why);
            return why;
        }

        /// <summary>
        /// Closes what came up and looks again. A click on an empty spot of the
        /// HUD for lists, pickers, tooltips and menus, tried twice; WM_CLOSE for
        /// dialogs - and only to windows of this probe or of its own browser.
        /// </summary>
        private static void closePopup(PopupResult p, List<IntPtr> fresh, bool closeByMessage)
        {
            uint overlayThread = GetWindowThreadProcessId(Volatile.Read(ref hudWindow), out _);
            HashSet<uint> mine = browserProcesses();
            Program.RECTP box = Program.GetRect(Volatile.Read(ref hudWindow));
            for (int attempt = 0; attempt < 2 && !allGone(fresh); attempt++)
            {
                if (closeByMessage)
                {
                    foreach (IntPtr w in fresh)
                    {
                        GetWindowThreadProcessId(w, out uint process);
                        // The probe's own windows and its browser's; a file
                        // dialog comes up in the probe's own process.
                        if (!IsWindow(w) || !IsWindowVisible(w) || !(process == OwnProcess || mine.Contains(process)))
                            continue;
                        // A dialog that ignored WM_CLOSE gets its Cancel button.
                        if (attempt == 1 && className(w) == "#32770")
                            PostMessage(w, WM_COMMAND, (IntPtr)IDCANCEL, IntPtr.Zero);
                        else
                            PostMessage(w, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    }
                    Thread.Sleep(1500);
                }
                else
                {
                    clickAt(box.left + EmptyX, box.top + EmptyY);
                    Thread.Sleep(700);
                }
            }
            p.Closed = allGone(fresh);
            if (fresh.Count > 0)
                Console.WriteLine("   " + p.Name + (p.Closed ? " is closed" : " is STILL OPEN after two attempts to close it"));
            if (fresh.Count == 0 && !closeByMessage)
            {
                // Nothing seen, but a click on the empty spot is harmless and
                // ends a list or menu the enumeration missed.
                clickAt(box.left + EmptyX, box.top + EmptyY);
                Thread.Sleep(500);
            }
            takeAll();
            long at = Clock.ElapsedMilliseconds;
            p.After = observe("closing " + p.Name + " @" + at, overlayThread, typeAfter: false);
            p.After.KeyWentTo = typeIfOurs(p);
        }

        private static bool allGone(List<IntPtr> windows) =>
            windows.TrueForAll(w => !IsWindow(w) || !IsWindowVisible(w));

        /// <summary>
        /// Visible top-level windows of this probe or of a browser process it
        /// started, other than the stand-in game and the overlays themselves.
        /// </summary>
        private static List<IntPtr> popupWindows()
        {
            HashSet<uint> mine = browserProcesses();
            mine.Add(OwnProcess);
            var found = new List<IntPtr>();
            IntPtr hud = Volatile.Read(ref hudWindow), panel = Volatile.Read(ref panelWindow);
            EnumWindows((w, unused) =>
            {
                if (!IsWindowVisible(w) || w == game.Handle || w == hud || w == panel)
                    return true;
                GetWindowThreadProcessId(w, out uint process);
                if (mine.Contains(process))
                    found.Add(w);
                return true;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>
        /// The WebView2 processes this probe started, directly or through the
        /// browser process: descendants by parent id whose image is
        /// msedgewebview2. The name check keeps a recycled process id from
        /// making a stranger's process look like the probe's.
        /// </summary>
        private static HashSet<uint> browserProcesses()
        {
            var parents = new Dictionary<uint, uint>();
            var names = new Dictionary<uint, string>();
            IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            var result = new HashSet<uint>();
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
                return result;
            try
            {
                var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
                for (bool more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
                {
                    parents[entry.th32ProcessID] = entry.th32ParentProcessID;
                    names[entry.th32ProcessID] = entry.szExeFile ?? "";
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (KeyValuePair<uint, uint> pair in parents)
                {
                    if (result.Contains(pair.Key) || pair.Key == OwnProcess)
                        continue;
                    if ((pair.Value == OwnProcess || result.Contains(pair.Value))
                        && names[pair.Key].StartsWith("msedgewebview2", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(pair.Key);
                        grew = true;
                    }
                }
            }
            return result;
        }

        private static string describePopup(IntPtr w)
        {
            GetWindowThreadProcessId(w, out uint process);
            Program.RECTP r = Program.GetRect(w);
            long ex = GetWindowLongPtr(w, GWL_EXSTYLE).ToInt64();
            var flags = new List<string>();
            if ((ex & 0x08000000) != 0) flags.Add("NOACTIVATE");
            if ((ex & 0x00000008) != 0) flags.Add("TOPMOST");
            if ((ex & 0x00000080) != 0) flags.Add("TOOLWINDOW");
            if ((ex & 0x00080000) != 0) flags.Add("LAYERED");
            if ((ex & 0x00000020) != 0) flags.Add("TRANSPARENT");
            var title = new StringBuilder(256);
            GetWindowText(w, title, title.Capacity);
            return "0x" + w.ToString("X") + " " + className(w)
                + (process == OwnProcess ? " of this probe on thread " + GetWindowThreadProcessId(w, out _) : " of browser process " + process)
                + ", owner " + Describe(GetWindow(w, GW_OWNER))
                + ", enabled " + yes(IsWindowEnabled(w))
                + ", ex-style 0x" + ex.ToString("X") + (flags.Count == 0 ? "" : " (" + string.Join(" ", flags) + ")")
                + ", at " + r.left + "," + r.top + " " + (r.right - r.left) + "x" + (r.bottom - r.top)
                + (title.Length == 0 ? "" : ", title '" + title + "'");
        }

        // ---- interop --------------------------------------------------------

        private const uint WM_CLOSE = 0x0010;
        private const uint WM_COMMAND = 0x0111;
        private const int IDCANCEL = 2;
        private const uint TH32CS_SNAPPROCESS = 0x00000002;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumProc callback, IntPtr param);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT point);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr window);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint process);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
        private static extern bool Process32First(IntPtr snapshot, ref PROCESSENTRY32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
        private static extern bool Process32Next(IntPtr snapshot, ref PROCESSENTRY32 entry);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
