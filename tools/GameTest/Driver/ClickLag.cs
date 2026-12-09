using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace GameTestDriver
{
    /// <summary>
    /// Measures how long a press, a release and a move of the real pointer take to arrive at a
    /// window of this program. The window is this program's own, topmost and never activated, so
    /// the game stays the foreground program as it does under a HUD. It answers one question:
    /// when the input of an overlay arrives late while the game runs slowly, is all input on the
    /// machine late (something in the game process sits in front of every mouse event), or only
    /// the input of the windows that belong to the game's window?
    /// </summary>
    internal sealed class ClickLag
    {
        internal static readonly string[] ValueNames = { "--seconds", "--at", "--out" };
        internal static readonly string[] FlagNames = { "--yes-real-input" };

        private const int Width = 220, Height = 120;

        private sealed class Target : Form
        {
            public readonly ManualResetEvent Ready = new ManualResetEvent(false);
            public readonly AutoResetEvent Down = new AutoResetEvent(false);
            public readonly AutoResetEvent Up = new AutoResetEvent(false);
            public readonly AutoResetEvent Moved = new AutoResetEvent(false);
            public double DownAt, UpAt, MovedAt;
            public IntPtr Hwnd;

            public Target(int x, int y)
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                Location = new Point(x, y);
                Size = new Size(ClickLag.Width, ClickLag.Height);
                TopMost = true;
                ShowInTaskbar = false;
                BackColor = Color.FromArgb(40, 60, 90);
                Text = "GameTestDriver click lag target";
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams p = base.CreateParams;
                    // WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST
                    p.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008;
                    return p;
                }
            }

            protected override void OnShown(EventArgs e)
            {
                base.OnShown(e);
                Hwnd = Handle;
                Ready.Set();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                // Drawn, not a child control: a label would take the mouse messages.
                TextRenderer.DrawText(e.Graphics, "GameTestDriver\nclick lag target", Font,
                    new Rectangle(0, 0, ClickLag.Width, ClickLag.Height), Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            protected override void WndProc(ref Message m)
            {
                const int WM_MOUSEACTIVATE = 0x21, WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202;
                if (m.Msg == WM_MOUSEACTIVATE)
                {
                    m.Result = (IntPtr)3; // MA_NOACTIVATE
                    return;
                }
                if (m.Msg == WM_LBUTTONDOWN) { DownAt = Clock.Ms; Down.Set(); }
                else if (m.Msg == WM_LBUTTONUP) { UpAt = Clock.Ms; Up.Set(); }
                else if (m.Msg == WM_MOUSEMOVE) { MovedAt = Clock.Ms; Moved.Set(); }
                base.WndProc(ref m);
            }
        }

        private readonly double seconds;
        private readonly int atX = 1640, atY = 900;
        private readonly string outDir;
        private readonly string usageError;

        internal ClickLag(Options o)
        {
            if (!o.Has("--seconds") || !Options.TryDouble(o.Get("--seconds"), out seconds) || seconds <= 0 || seconds > 3600)
                usageError = "--seconds must be a number above 0 and at most 3600";
            if (o.Has("--at"))
            {
                string[] parts = (o.Get("--at") ?? "").Split(',');
                if (parts.Length != 2 || !Options.TryInt(parts[0], out atX) || !Options.TryInt(parts[1], out atY))
                    usageError = "--at must be <x>,<y> in screen pixels";
            }
            outDir = o.Get("--out") ?? Path.Combine(Directory.GetCurrentDirectory(), "clicklag-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            if (!o.Has("--yes-real-input"))
                usageError = usageError ?? "clicklag moves and presses the real pointer (on a window of its own); pass --yes-real-input to confirm";
        }

        internal int Run()
        {
            if (usageError != null)
            {
                Console.Error.WriteLine("error: " + usageError);
                return 2;
            }
            Directory.CreateDirectory(outDir);
            string timer = Native.HonourTimerResolution();
            Native.timeBeginPeriod(1);
            AppDomain.CurrentDomain.ProcessExit += (s, e) => Button.Up();
            Console.CancelKeyPress += (s, e) => Button.Up();

            Target form = null;
            var ui = new Thread(() =>
            {
                form = new Target(atX, atY);
                Application.Run(form);
            });
            ui.SetApartmentState(ApartmentState.STA);
            ui.IsBackground = true;
            ui.Start();
            for (int i = 0; i < 500 && form == null; i++)
                Thread.Sleep(10);
            if (form == null || !form.Ready.WaitOne(5000))
            {
                Console.Error.WriteLine("error: the target window did not come up");
                return 5;
            }
            IntPtr hwnd = form.Hwnd;
            string foregroundStart = ForegroundEvent.Read(Clock.Ms).ToString();
            var rows = new List<double[]>();
            int notOwn = 0, pressFailed = 0, round = 0;
            try
            {
                double end = Clock.Ms + seconds * 1000;
                while (Clock.Ms < end)
                {
                    // Two points inside the window in turn, so that every move is one.
                    int px = atX + 60 + (round % 2) * 100, py = atY + 60;
                    form.Moved.Reset();
                    double moveSent = Clock.Ms;
                    Native.SetCursorPos(px, py);
                    double moveLag = form.Moved.WaitOne(1000) ? form.MovedAt - moveSent : -1;

                    // A press is made on this program's own window and nowhere else.
                    if (!Native.GetCursorPos(out Native.POINT p)
                        || Native.GetAncestor(Native.WindowFromPoint(p), 2) != hwnd)
                    {
                        notOwn++;
                        Thread.Sleep(100);
                        round++;
                        continue;
                    }
                    form.Down.Reset();
                    double downSent = Clock.Ms;
                    if (!Button.Down())
                    {
                        pressFailed++;
                        Thread.Sleep(100);
                        round++;
                        continue;
                    }
                    double downLag = form.Down.WaitOne(2000) ? form.DownAt - downSent : -1;
                    Thread.Sleep(40);
                    form.Up.Reset();
                    double upSent = Clock.Ms;
                    Button.Up();
                    double upLag = form.Up.WaitOne(2000) ? form.UpAt - upSent : -1;
                    rows.Add(new[] { downSent, moveLag, downLag, upLag });
                    round++;
                    // Not in step with any frame time.
                    Thread.Sleep(130 + (round * 37) % 90);
                }
            }
            finally
            {
                Button.Up();
                Native.timeEndPeriod(1);
                try { form.Invoke((Action)(() => form.Close())); } catch { }
            }

            var l = new List<string>();
            l.Add("tool: GameTestDriver 1.0.0 clicklag");
            l.Add("target: this program's own window hwnd 0x" + hwnd.ToInt64().ToString("X") + " at " + atX + "," + atY + " " + Width + "x" + Height + ", topmost, never activated");
            l.Add("own timer resolution: " + timer);
            l.Add("foreground-start: " + foregroundStart);
            l.Add("foreground-end: " + ForegroundEvent.Read(Clock.Ms));
            l.Add("rounds: " + round + "; measured: " + rows.Count + "; pointer not over the own window: " + notOwn + "; press refused: " + pressFailed);
            l.Add(Stats("move-lag-ms", rows.Select(r => r[1])));
            l.Add(Stats("press-lag-ms", rows.Select(r => r[2])));
            l.Add(Stats("release-lag-ms", rows.Select(r => r[3])));
            l.Add(Button.SystemStateLine());
            File.WriteAllLines(Path.Combine(outDir, "summary.txt"), l);
            var csv = new List<string> { "sent_ms,move_lag_ms,press_lag_ms,release_lag_ms" };
            csv.AddRange(rows.Select(r => string.Join(",", r.Select(v => v.ToString("0.000", CultureInfo.InvariantCulture)))));
            File.WriteAllLines(Path.Combine(outDir, "clicks.csv"), csv);
            foreach (string s in l)
                Console.WriteLine(s);
            return 0;
        }

        // -1 marks a message that did not arrive within its wait.
        private static string Stats(string name, IEnumerable<double> values)
        {
            List<double> all = values.ToList();
            List<double> got = all.Where(v => v >= 0).OrderBy(v => v).ToList();
            int missing = all.Count - got.Count;
            if (got.Count == 0)
                return name + ": none arrived (" + missing + " not within the wait)";
            Func<double, double> at = q => got[(int)Math.Min(got.Count - 1, Math.Floor(q * got.Count))];
            return name + ": n=" + got.Count
                + " median=" + at(0.5).ToString("0.0", CultureInfo.InvariantCulture)
                + " mean=" + got.Average().ToString("0.0", CultureInfo.InvariantCulture)
                + " p95=" + at(0.95).ToString("0.0", CultureInfo.InvariantCulture)
                + " max=" + got[got.Count - 1].ToString("0.0", CultureInfo.InvariantCulture)
                + " over-20ms=" + got.Count(v => v > 20)
                + " over-100ms=" + got.Count(v => v > 100)
                + " not-within-the-wait=" + missing;
        }
    }
}
