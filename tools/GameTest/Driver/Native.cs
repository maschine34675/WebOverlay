using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace GameTestDriver
{
    // All the Win32 the driver touches. user32, kernel32 and winmm, plus two gdi32 calls
    // (GetObject, DeleteObject) that are unavoidable: GetIconInfo hands out two bitmaps that
    // the caller has to delete. The only input this program can ever send is the left button
    // going down or up (SendLeft); no other input flag exists anywhere in the code.
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CURSORINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hCursor;
            public POINT ptScreenPos;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ICONINFO
        {
            public bool fIcon;
            public uint xHotspot;
            public uint yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BITMAP
        {
            public int bmType, bmWidth, bmHeight, bmWidthBytes;
            public ushort bmPlanes, bmBitsPixel;
            public IntPtr bmBits;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public ushort biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct INPUT
        {
            public uint type;
            public MOUSEINPUT mi;
        }

        internal delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        internal delegate bool ConsoleCtrlHandler(uint ctrlType);

        internal const int CURSOR_SHOWING = 1;
        internal const uint GA_ROOT = 2;
        internal const int GWL_EXSTYLE = -20;
        internal const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        internal const uint MOUSEEVENTF_LEFTUP = 0x0004;
        internal const long WS_EX_TOPMOST = 0x00000008, WS_EX_TRANSPARENT = 0x00000020, WS_EX_NOACTIVATE = 0x08000000, WS_EX_LAYERED = 0x00080000;

        [DllImport("user32.dll")] internal static extern bool GetCursorInfo(ref CURSORINFO pci);
        [DllImport("user32.dll")] internal static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] internal static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] internal static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO info);
        [DllImport("user32.dll")] internal static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr name);
        [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetClassName(IntPtr hwnd, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
        [DllImport("user32.dll")] internal static extern bool GetClientRect(IntPtr hwnd, out RECT r);
        [DllImport("user32.dll")] internal static extern bool ClientToScreen(IntPtr hwnd, ref POINT p);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] internal static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll", SetLastError = true)] internal static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] internal static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] internal static extern bool SetProcessDpiAwarenessContext(IntPtr context);

        [DllImport("gdi32.dll")] internal static extern int GetObject(IntPtr h, int cb, out BITMAP bmp);
        [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr h);
        [DllImport("gdi32.dll")] internal static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bmi, uint usage);
        [DllImport("user32.dll")] internal static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

        [DllImport("kernel32.dll")] internal static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] internal static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern bool QueryFullProcessImageName(IntPtr proc, uint flags, StringBuilder sb, ref int size);
        [DllImport("kernel32.dll")] internal static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler handler, bool add);

        [DllImport("winmm.dll")] internal static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] internal static extern uint timeEndPeriod(uint ms);

        [StructLayout(LayoutKind.Sequential)]
        internal struct PROCESS_POWER_THROTTLING_STATE { public uint Version; public uint ControlMask; public uint StateMask; }
        [DllImport("kernel32.dll")] internal static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, uint size);

        /// <summary>
        /// Asks the system to honour this process's timer resolution and not to slow it down.
        /// A process without a visible window is otherwise left at the 15.6 ms timer tick
        /// whatever timeBeginPeriod asked for, and Sleep(1) then lasts a whole tick.
        /// Returns what happened, for the summary.
        /// </summary>
        internal static string HonourTimerResolution()
        {
            try
            {
                // ControlMask names what is decided here, StateMask 0 switches both off:
                // 0x1 execution speed throttling, 0x4 ignoring the timer resolution.
                var state = new PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = 0x1 | 0x4, StateMask = 0 };
                if (SetProcessInformation(GetCurrentProcess(), 4, ref state, (uint)Marshal.SizeOf(typeof(PROCESS_POWER_THROTTLING_STATE))))
                    return "asked for and granted";
                int both = Marshal.GetLastWin32Error();
                // A system that does not know the timer bit refuses the pair.
                state.ControlMask = 0x1;
                bool speed = SetProcessInformation(GetCurrentProcess(), 4, ref state, (uint)Marshal.SizeOf(typeof(PROCESS_POWER_THROTTLING_STATE)));
                return "refused (error " + both + "); execution speed alone " + (speed ? "granted" : "refused");
            }
            catch (Exception ex)
            {
                return "not available (" + ex.GetType().Name + ")";
            }
        }

        // Per-monitor v2 where the system has it, system DPI awareness otherwise: coordinates
        // must be physical pixels, or SetCursorPos and the window rectangles disagree.
        internal static void MakeDpiAware()
        {
            try
            {
                if (SetProcessDpiAwarenessContext(new IntPtr(-4)))
                    return;
            }
            catch (EntryPointNotFoundException) { }
            try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
        }

        // The one place where input leaves this program: the left button, down or up, at the
        // current pointer position. Returns whether the system accepted the event.
        internal static bool SendLeft(bool down)
        {
            var inputs = new INPUT[1];
            inputs[0].type = 0; // INPUT_MOUSE
            inputs[0].mi.dwFlags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
            return SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT))) == 1;
        }

        // What the system itself holds for the left button, whoever pressed it. SendInput
        // can report success for an event that does not arrive: it does not say when an
        // event is blocked because the target belongs to a process of higher integrity.
        // A lost release was seen once in the game test; that cause is likely there and
        // was not measured. So the count of sent releases is not proof that the button
        // is up.
        internal static bool LeftIsDown()
        {
            return (GetAsyncKeyState(1) & 0x8000) != 0; // VK_LBUTTON
        }

        internal static string ClassOf(IntPtr hwnd)
        {
            var sb = new StringBuilder(256);
            GetClassName(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        internal static string TitleOf(IntPtr hwnd)
        {
            var sb = new StringBuilder(512);
            GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static readonly Dictionary<uint, string> processNames = new Dictionary<uint, string>();

        // Image name without folder and without ".exe"; "?" when it cannot be read.
        internal static string ProcessNameOf(uint pid)
        {
            lock (processNames)
            {
                if (processNames.TryGetValue(pid, out string cached))
                    return cached;
            }
            string name = "?";
            IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (h != IntPtr.Zero)
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref size))
                {
                    name = System.IO.Path.GetFileNameWithoutExtension(sb.ToString());
                }
                CloseHandle(h);
            }
            if (name != "?")
                lock (processNames) processNames[pid] = name;
            return name;
        }

        internal static bool ProcessNameMatches(string actual, string wanted)
        {
            if (wanted.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                wanted = wanted.Substring(0, wanted.Length - 4);
            return string.Equals(actual, wanted, StringComparison.OrdinalIgnoreCase);
        }

        // ---- windows of the library -------------------------------------------------

        internal static bool IsOverlayClass(string cls) => cls == "WebOverlayWindow" || cls == "WebOverlayHudWindow";

        internal static Guard.Win ReadWindow(IntPtr hwnd)
        {
            var w = new Guard.Win { Hwnd = hwnd };
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
                return w;
            w.Exists = true;
            w.Visible = IsWindowVisible(hwnd);
            w.Class = ClassOf(hwnd);
            w.Title = TitleOf(hwnd);
            GetWindowThreadProcessId(hwnd, out w.Pid);
            GetWindowRect(hwnd, out RECT wr);
            w.Window = new Guard.Rc(wr.Left, wr.Top, wr.Right, wr.Bottom);
            GetClientRect(hwnd, out RECT cr);
            var origin = new POINT();
            ClientToScreen(hwnd, ref origin);
            w.Client = new Guard.Rc(origin.X, origin.Y, origin.X + cr.Right, origin.Y + cr.Bottom);
            w.ExStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            return w;
        }

        internal static List<IntPtr> TopLevelWindows()
        {
            var list = new List<IntPtr>();
            EnumWindowsProc cb = (h, l) => { list.Add(h); return true; };
            EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            return list;
        }

        // Overlay windows of the library that belong to a process of the given name.
        internal static List<Guard.Win> FindOverlayWindows(string processName)
        {
            var found = new List<Guard.Win>();
            foreach (IntPtr h in TopLevelWindows())
            {
                string cls = ClassOf(h);
                if (!IsOverlayClass(cls))
                    continue;
                GetWindowThreadProcessId(h, out uint pid);
                if (!ProcessNameMatches(ProcessNameOf(pid), processName))
                    continue;
                found.Add(ReadWindow(h));
            }
            return found;
        }

        internal static string ExStyleText(long ex)
        {
            var parts = new List<string>();
            if ((ex & WS_EX_TRANSPARENT) != 0) parts.Add("TRANSPARENT");
            if ((ex & WS_EX_NOACTIVATE) != 0) parts.Add("NOACTIVATE");
            if ((ex & WS_EX_LAYERED) != 0) parts.Add("LAYERED");
            if ((ex & WS_EX_TOPMOST) != 0) parts.Add("TOPMOST");
            return "0x" + ex.ToString("X") + " [" + string.Join(" ", parts) + "]";
        }

        internal static string Hex(IntPtr h) => "0x" + h.ToInt64().ToString("X");
    }
}
