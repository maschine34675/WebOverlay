using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace GameTestDriver
{
    internal static class Clock
    {
        private static readonly Stopwatch sw = Stopwatch.StartNew();
        public static double Ms => sw.ElapsedTicks * 1000.0 / Stopwatch.Frequency;
    }

    // Reads the cursor the system really shows (GetCursorInfo) and names its kind.
    internal static class CursorReader
    {
        private static readonly Dictionary<long, CursorKind> system = BuildSystemMap();

        private static Dictionary<long, CursorKind> BuildSystemMap()
        {
            var m = new Dictionary<long, CursorKind>();
            void add(int id, CursorKind k)
            {
                IntPtr h = Native.LoadCursor(IntPtr.Zero, new IntPtr(id));
                if (h != IntPtr.Zero && !m.ContainsKey(h.ToInt64()))
                    m[h.ToInt64()] = k;
            }
            add(32512, CursorKind.Arrow);
            add(32513, CursorKind.IBeam);
            add(32514, CursorKind.Wait);
            add(32515, CursorKind.Cross);
            add(32516, CursorKind.UpArrow);
            add(32642, CursorKind.SizeNWSE);
            add(32643, CursorKind.SizeNESW);
            add(32644, CursorKind.SizeWE);
            add(32645, CursorKind.SizeNS);
            add(32646, CursorKind.SizeAll);
            add(32648, CursorKind.No);
            add(32649, CursorKind.Hand);
            add(32650, CursorKind.AppStarting);
            add(32651, CursorKind.Help);
            return m;
        }

        // FNV-1a over the pixels of a cursor bitmap read as 32-bit top-down, or "-" when that fails.
        private static string PixelHash(IntPtr hbm, int w, int h)
        {
            if (w <= 0 || h <= 0 || w > 256 || h > 512)
                return "-";
            IntPtr dc = Native.GetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero)
                return "-";
            try
            {
                var bmi = new Native.BITMAPINFOHEADER { biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER)), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
                var bits = new byte[w * h * 4];
                if (Native.GetDIBits(dc, hbm, 0, (uint)h, bits, ref bmi, 0) == 0)
                    return "-";
                uint hash = 2166136261;
                for (int i = 0; i < bits.Length; i++)
                    hash = (hash ^ bits[i]) * 16777619;
                return hash.ToString("x8");
            }
            finally { Native.ReleaseDC(IntPtr.Zero, dc); }
        }

        // "hot=16,16 size=32x32 px=1a2b3c4d" (px = hash of the colour bitmap, then of the mask
        // when there is a colour bitmap; two image cursors of equal size and hotspot differ
        // in it), or null when GetIconInfo fails. The bitmaps it returns are deleted.
        internal static string ReadSignature(long handle)
        {
            if (!Native.GetIconInfo(new IntPtr(handle), out Native.ICONINFO ii))
                return null;
            try
            {
                IntPtr bmp = ii.hbmColor != IntPtr.Zero ? ii.hbmColor : ii.hbmMask;
                if (bmp == IntPtr.Zero || Native.GetObject(bmp, Marshal.SizeOf(typeof(Native.BITMAP)), out Native.BITMAP b) == 0)
                    return "hot=" + ii.xHotspot + "," + ii.yHotspot + " size=?";
                // A monochrome cursor keeps its AND and XOR masks in one bitmap of double height.
                bool mono = ii.hbmColor == IntPtr.Zero;
                int h = mono ? b.bmHeight / 2 : b.bmHeight;
                string px = PixelHash(bmp, b.bmWidth, b.bmHeight);
                if (!mono && ii.hbmMask != IntPtr.Zero && Native.GetObject(ii.hbmMask, Marshal.SizeOf(typeof(Native.BITMAP)), out Native.BITMAP mb) != 0)
                    px += "/" + PixelHash(ii.hbmMask, mb.bmWidth, mb.bmHeight);
                return "hot=" + ii.xHotspot + "," + ii.yHotspot + " size=" + b.bmWidth + "x" + h + (mono ? " mono" : "") + " px=" + px;
            }
            finally
            {
                if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
                if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
            }
        }

        // False when GetCursorInfo fails (for instance on a secure desktop).
        internal static bool Read(SigCache cache, double ms, out Sample s)
        {
            s = new Sample { Ms = ms, Sig = -1, Region = -1 };
            var ci = new Native.CURSORINFO { cbSize = Marshal.SizeOf(typeof(Native.CURSORINFO)) };
            if (!Native.GetCursorInfo(ref ci))
                return false;
            s.X = ci.ptScreenPos.X;
            s.Y = ci.ptScreenPos.Y;
            s.Flags = (uint)ci.flags;
            s.Handle = ci.hCursor.ToInt64();
            if (s.Handle == 0)
                s.Kind = CursorKind.NoneNull;
            else if ((ci.flags & Native.CURSOR_SHOWING) == 0)
                s.Kind = CursorKind.NoneHidden;
            else if (system.TryGetValue(s.Handle, out CursorKind k))
                s.Kind = k;
            else
                cache.Lookup(s.Handle, ms, out s.Kind, out s.Sig);
            return true;
        }
    }

    internal sealed class ForegroundEvent
    {
        public double Ms;
        public IntPtr Hwnd;
        public string Class, Title, Process;
        public override string ToString() => "hwnd " + Native.Hex(Hwnd) + " class '" + Class + "' title '" + Title + "' process " + Process;

        internal static ForegroundEvent Read(double ms)
        {
            IntPtr h = Native.GetForegroundWindow();
            var e = new ForegroundEvent { Ms = ms, Hwnd = h, Class = "", Title = "", Process = "" };
            if (h != IntPtr.Zero)
            {
                e.Class = Native.ClassOf(h);
                e.Title = Native.TitleOf(h);
                Native.GetWindowThreadProcessId(h, out uint pid);
                e.Process = Native.ProcessNameOf(pid);
            }
            return e;
        }
    }

    // The sampler thread: about every millisecond one GetCursorInfo, stamped with the
    // walker's state at that moment. All samples are kept in memory.
    internal sealed class Sampler
    {
        public readonly List<Sample> Samples = new List<Sample>(1 << 18);
        public readonly SigTable Table = new SigTable();
        public readonly List<ForegroundEvent> Foreground = new List<ForegroundEvent>();
        public int ReadFailures;

        private readonly SigCache cache;
        private readonly object gate = new object();
        private int region = -1;
        private bool held;
        private double eventMs;
        private byte phase;
        private Sample latest;
        private bool haveLatest;
        private Thread thread;
        private volatile bool run;

        public Sampler()
        {
            cache = new SigCache(Table, CursorReader.ReadSignature);
        }

        public void Start()
        {
            run = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "sampler", Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        public void Stop()
        {
            run = false;
            if (thread != null && !thread.Join(3000))
                thread.Abort();
        }

        // The state changes below stamp EventMs, which the "settled" rule is measured from.
        // The walker calls them before it moves or sends, so that no sample taken after the
        // action carries the old state as settled.
        public void SetRegion(int r)
        {
            lock (gate)
            {
                if (r != region) { region = r; eventMs = Clock.Ms; }
            }
        }

        public void MarkHeld(bool h)
        {
            lock (gate) { held = h; eventMs = Clock.Ms; }
        }

        public void SetPhase(byte p)
        {
            lock (gate) phase = p;
        }

        public bool TryLatest(out Sample s)
        {
            lock (gate) { s = latest; return haveLatest; }
        }

        private void Loop()
        {
            int tick = 0;
            while (run)
            {
                double ms = Clock.Ms;
                if (CursorReader.Read(cache, ms, out Sample s))
                {
                    lock (gate)
                    {
                        s.Region = region;
                        s.Held = held;
                        s.EventMs = eventMs;
                        s.Phase = phase;
                        latest = s;
                        haveLatest = true;
                    }
                    Samples.Add(s);
                }
                else
                    ReadFailures++;
                if (tick++ % 8 == 0)
                {
                    IntPtr fg = Native.GetForegroundWindow();
                    if (Foreground.Count == 0 || Foreground[Foreground.Count - 1].Hwnd != fg)
                        Foreground.Add(ForegroundEvent.Read(ms));
                }
                // Sleep(1) lasts about a millisecond only where the system honours this
                // process's timer resolution (Native.HonourTimerResolution); where it does not,
                // it lasts a 15.6 ms tick and a cursor that is missing for one frame slips
                // between two samples. --spin samples every millisecond whatever the system
                // does, at the price of a busy core, which was seen to slow the browser of the
                // measured window down.
                if (!Spin)
                {
                    Thread.Sleep(1);
                    continue;
                }
                double next = ms + PeriodMs;
                while (run && Clock.Ms < next)
                    Thread.SpinWait(60);
            }
        }

        // The time between two samples when spinning.
        private const double PeriodMs = 1.0;

        /// <summary>Set before Start: wait for the next sample by spinning instead of sleeping.</summary>
        public static bool Spin;
    }
}
