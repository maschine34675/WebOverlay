using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace GameTestDriver
{
    // The left button of the real pointer. This is the only thing in the program that
    // presses anything; every way out of the process lets it go again.
    internal static class Button
    {
        private static readonly object gate = new object();
        private static bool held;
        public static int Downs, Ups, UpFailures;
        // Set by the exit hooks (under the same gate as Down/Up): no press after that.
        public static bool Exiting;

        public static bool Held { get { lock (gate) return held; } }

        public static bool Down()
        {
            lock (gate)
            {
                if (held || Exiting)
                    return false;
                if (!Native.SendLeft(true))
                    return false;
                held = true;
                Downs++;
                return true;
            }
        }

        public static void Up()
        {
            lock (gate)
            {
                if (!held)
                    return;
                bool sent = false;
                for (int i = 0; i < 3 && !sent; i++)
                    sent = Native.SendLeft(false);
                if (sent)
                {
                    held = false;
                    Ups++;
                }
                else
                {
                    // Stays "held" so that the next way out tries again.
                    UpFailures++;
                    Console.Error.WriteLine("warning: releasing the left button failed");
                }
            }
        }

        // For the summary: what the system says about the left button once this program
        // holds nothing. "True" after a sent release means the release did not take effect.
        public static string SystemStateLine()
        {
            bool down = Native.LeftIsDown();
            return "left-button-down-in-the-system-at-the-end: " + down
                + (down && !Held
                    ? " (a release was sent and the system still holds the button; a likely cause, not"
                      + " measured, is a window under the pointer that took no injected input, for"
                      + " example the window Windows shows for a program that does not respond; run"
                      + " clicklag for a few seconds to let the button go)"
                    : "");
        }

        public static void Exit()
        {
            lock (gate) Exiting = true;
            Up();
        }
    }

    // The measurement. Mirrors the real-pointer mode of the in-process probe (a random walk
    // over the regions in ticks of 16 ms, a region change every 20-400 ms, optional presses
    // on image regions held 3-24 ticks with the next region taken in the tick of the release)
    // but sees only what the system shows. It cannot see which handle the browser names or
    // whether that handle is freed; it can only see whether the cursor on screen is right.
    internal sealed class Harvest
    {
        private const int Margin = 12;       // physical pixels kept from a region's edge
        private const double TickMs = 16;

        private readonly Options o;
        private string processName, title, outDir;
        private double scale, seconds, calibrateSeconds;
        private int seed, oneIn, holdMin, holdMax;
        private bool clicks, freeze;
        private string timerResolution = "not asked";
        private List<Region> regions;
        private Guard.Win expected;
        private Guard.Rc[] screen;
        private readonly Sampler sampler = new Sampler();
        private Calibration cal = new Calibration();
        private readonly List<string> calNotes = new List<string>();
        private int skipped, walkTicks, freezeTicks, guardStops, movesNotTaken, pressesNotInRegion;
        private double walkStartMs;
        private string ended = "normal", guardReason, errorText;
        private int exitCode;
        private string startedUtc;

        internal static volatile bool Abort;
        private static volatile bool watchdogFired, outputsDone;
        private static Native.ConsoleCtrlHandler ctrlHandler;

        public Harvest(Options o) { this.o = o; }

        internal static readonly string[] ValueNames = { "--process", "--title", "--scale", "--regions", "--seconds", "--one-in", "--hold-min", "--hold-max", "--seed", "--calibrate-seconds", "--out" };
        internal static readonly string[] FlagNames = { "--clicks", "--yes-real-input", "--no-freeze", "--spin" };

        // Returns an error text, or null when the arguments are fine.
        private string ParseArguments()
        {
            processName = o.Get("--process");
            title = o.Get("--title");
            if (string.IsNullOrEmpty(processName)) return "--process is required";
            if (title == null) return "--title is required";
            if (!o.Has("--scale") || !Options.TryDouble(o.Get("--scale"), out scale) || scale <= 0 || scale > 16) return "--scale must be a number above 0 and at most 16";
            if (!o.Has("--seconds") || !Options.TryDouble(o.Get("--seconds"), out seconds) || seconds <= 0 || seconds > 36000) return "--seconds must be a number above 0";
            if (!o.Has("--regions")) return "--regions is required";
            regions = Regions.Parse(o.Get("--regions"), out string err);
            if (regions == null) return "--regions: " + err;
            if (regions.Count < 2) return "--regions needs at least two regions to walk between";
            clicks = o.Has("--clicks");
            freeze = !o.Has("--no-freeze");
            Sampler.Spin = o.Has("--spin");
            oneIn = 12; holdMin = 3; holdMax = 24; seed = 1; calibrateSeconds = 1.5;
            if (o.Has("--one-in") && (!Options.TryInt(o.Get("--one-in"), out oneIn) || oneIn < 1)) return "--one-in must be an integer of at least 1";
            if (o.Has("--hold-min") && (!Options.TryInt(o.Get("--hold-min"), out holdMin) || holdMin < 1)) return "--hold-min must be an integer of at least 1";
            if (o.Has("--hold-max") && (!Options.TryInt(o.Get("--hold-max"), out holdMax) || holdMax < 1)) return "--hold-max must be an integer of at least 1";
            if (holdMax < holdMin) return "--hold-max must not be below --hold-min";
            if (o.Has("--seed") && !Options.TryInt(o.Get("--seed"), out seed)) return "--seed must be an integer";
            if (o.Has("--calibrate-seconds") && (!Options.TryDouble(o.Get("--calibrate-seconds"), out calibrateSeconds) || calibrateSeconds <= 0 || calibrateSeconds > 30)) return "--calibrate-seconds must be a number above 0 and at most 30";
            outDir = o.Get("--out") ?? Path.Combine(Directory.GetCurrentDirectory(), "gametest-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            return null;
        }

        public int Run()
        {
            string bad = ParseArguments();
            if (bad != null)
            {
                Console.Error.WriteLine("error: " + bad);
                return 2;
            }
            if (!o.Has("--yes-real-input"))
            {
                PrintPlan();
                return 2;
            }

            // 1. the target
            List<Guard.Win> found = Native.FindOverlayWindows(processName)
                .Where(w => w.Visible && w.Title == title).ToList();
            if (found.Count != 1)
            {
                Console.WriteLine("target: found " + found.Count + " visible overlay window(s) of process '" + processName + "' with the title '" + title + "' (exactly one is required). Overlay windows of that process:");
                foreach (Guard.Win w in Native.FindOverlayWindows(processName))
                    Console.WriteLine("  " + w);
                return 4;
            }
            expected = found[0];

            // 2. the facts
            screen = new Guard.Rc[regions.Count];
            for (int i = 0; i < regions.Count; i++)
                screen[i] = Regions.ToScreen(regions[i], scale, expected.Client.L, expected.Client.T);
            var facts = new List<string>();
            facts.Add("target: " + expected);
            facts.Add("target-window-rect: " + expected.Window);
            facts.Add("target-client-rect: " + expected.Client + " (" + expected.Client.Width + "x" + expected.Client.Height + ")");
            facts.Add("target-ex-style: " + Native.ExStyleText(expected.ExStyle));
            facts.Add("foreground-now: " + ForegroundEvent.Read(0));
            facts.Add("scale: " + Judge.F(scale, 4));
            for (int i = 0; i < regions.Count; i++)
                facts.Add("region-" + (i + 1) + ": " + regions[i].Name + " " + Regions.WantName(regions[i].Kind) + " css=" + regions[i].X + "," + regions[i].Y + "," + regions[i].W + "," + regions[i].H + " screen=" + screen[i]);
            foreach (string f in facts) Console.WriteLine(f);
            for (int i = 0; i < regions.Count; i++)
            {
                if (!expected.Client.ContainsRc(screen[i]))
                {
                    Console.Error.WriteLine("error: region '" + regions[i].Name + "' " + screen[i] + " does not lie fully inside the target's client rectangle " + expected.Client);
                    return 2;
                }
            }

            if (!CursorReader.Read(new SigCache(new SigTable(), CursorReader.ReadSignature), 0, out _))
            {
                Console.Error.WriteLine("error: GetCursorInfo fails in this session (no interactive desktop?); nothing can be measured");
                return 5;
            }
            Directory.CreateDirectory(outDir);
            startedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            InstallExitHooks();
            timerResolution = Native.HonourTimerResolution();
            Native.timeBeginPeriod(1);
            StartWatchdog();
            sampler.Start();
            try
            {
                Calibrate();
                Walk();
            }
            catch (GuardStopException g)
            {
                ended = "guard-stop";
                guardReason = g.Message;
                guardStops++;
                exitCode = 3;
            }
            catch (OperationCanceledException)
            {
                ended = "aborted";
            }
            catch (Exception e)
            {
                ended = "error";
                errorText = e.ToString();
                exitCode = 5;
            }
            finally
            {
                if (Button.Held)
                {
                    sampler.MarkHeld(false);
                    Button.Up();
                }
                sampler.Stop();
                Native.timeEndPeriod(1);
            }
            if (watchdogFired)
            {
                ended = "watchdog (hard time limit reached)";
                exitCode = 5;
            }
            try
            {
                WriteOutputs();
                outputsDone = true;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("error while writing the outputs: " + e);
                return 5;
            }
            return exitCode;
        }

        private void PrintPlan()
        {
            Console.WriteLine("harvest refuses to run without --yes-real-input. It would:");
            Console.WriteLine("  - find exactly one visible window of class WebOverlayWindow or WebOverlayHudWindow titled '" + title + "' in process '" + processName + "'");
            Console.WriteLine("  - move the REAL pointer with SetCursorPos over " + regions.Count + " regions (" + string.Join(", ", regions.Select(r => r.Name + ":" + Regions.WantName(r.Kind))) + ") at scale " + Judge.F(scale, 4) + ", for " + Judge.F(seconds, 1) + " s after a calibration of up to a few seconds per image region");
            if (clicks)
                Console.WriteLine("  - press and release the REAL left button (SendInput) on image regions: 1 in " + oneIn + " per 16 ms tick, held " + holdMin + "-" + holdMax + " ticks");
            else
                Console.WriteLine("  - send no button input (no --clicks)");
            Console.WriteLine("  - before every press and every move check that the target is still the same window and that the pointer is over it; stop (exit 3) otherwise");
            Console.WriteLine("  - release the button on every way out; end by itself after at most " + Judge.F(HardLimitSeconds() + 8, 0) + " s (the hard limit of " + Judge.F(HardLimitSeconds(), 0) + " s, then up to 8 s to write the outputs)");
            Console.WriteLine("  - write summary.txt, changes.csv and stretches.csv to " + outDir);
            Console.WriteLine("Only run it on a machine whose desktop nobody is using. Add --yes-real-input to confirm.");
        }

        // ---- every way out lets the button go ----------------------------------------

        private void InstallExitHooks()
        {
            Console.CancelKeyPress += (s, e) => { Button.Exit(); Abort = true; e.Cancel = true; };
            ctrlHandler = type => { Button.Exit(); return false; };
            Native.SetConsoleCtrlHandler(ctrlHandler, true);
            AppDomain.CurrentDomain.ProcessExit += (s, e) => Button.Exit();
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Button.Exit();
        }

        // The hard limit in seconds: the walk, 30 s of slack, 2 s, and the calibration budget
        // (worst case three attempts of 0.4 s + 2 x --calibrate-seconds per image region),
        // because the limit is measured from the start of the program.
        private double HardLimitSeconds()
        {
            int imageRegions = regions.Count(r => Regions.IsImage(r.Kind));
            return seconds + 30 + imageRegions * 3 * (0.4 + 2 * calibrateSeconds) + 2;
        }

        // Whatever happens, the program ends after the hard limit, plus at most 8 s in
        // which the main thread may still write its outputs.
        private void StartWatchdog()
        {
            double limitMs = Clock.Ms + HardLimitSeconds() * 1000;
            var t = new Thread(() =>
            {
                while (Clock.Ms < limitMs)
                    Thread.Sleep(200);
                // First ask the main thread to stop and write its outputs; only if that does
                // not happen within 8 s does the process end hard.
                watchdogFired = true;
                Abort = true;
                for (int i = 0; i < 80 && !outputsDone; i++)
                    Thread.Sleep(100);
                Button.Exit();
                try { File.AppendAllText(Path.Combine(outDir, "summary.txt"), "ended: watchdog (hard time limit of " + Judge.F(limitMs / 1000, 0) + " s reached)" + Environment.NewLine); } catch { }
                Console.Error.WriteLine("watchdog: hard time limit reached");
                Environment.Exit(5);
            }) { IsBackground = true, Name = "watchdog" };
            t.Start();
        }

        // ---- moving, pressing, guarded -------------------------------------------------

        private Native.POINT Center(int idx)
        {
            Guard.Rc rc = screen[idx];
            return new Native.POINT { X = (rc.L + rc.R) / 2, Y = (rc.T + rc.B) / 2 };
        }

        // The probe aims at the middle of the box with a small jitter that changes every tick
        // (x by 3 px per step of 5, y by 2 px per step of 3). Here the same, kept at least
        // Margin pixels from the region's edge where the region is big enough for that.
        private Native.POINT PointIn(int idx, int k)
        {
            Guard.Rc rc = screen[idx];
            int x = (rc.L + rc.R) / 2 + (k % 5) * 3 - 6;
            int y = (rc.T + rc.B) / 2 + (k % 3) * 2 - 2;
            if (rc.Width - 1 >= 2 * Margin)
                x = Math.Max(rc.L + Margin, Math.Min(rc.R - 1 - Margin, x));
            else
                x = (rc.L + rc.R) / 2;
            if (rc.Height - 1 >= 2 * Margin)
                y = Math.Max(rc.T + Margin, Math.Min(rc.B - 1 - Margin, y));
            else
                y = (rc.T + rc.B) / 2;
            return new Native.POINT { X = x, Y = y };
        }

        private void MoveTo(Native.POINT p)
        {
            string why = Guard.CheckMove(expected, Native.ReadWindow(expected.Hwnd), p.X, p.Y);
            if (why != null)
                throw new GuardStopException("move: " + why);
            if (Button.Held)
            {
                // While the button is down, the window under the destination must still be
                // the target, so that the release does not land on something that covers it.
                IntPtr root = Native.GetAncestor(Native.WindowFromPoint(p), Native.GA_ROOT);
                if (root != expected.Hwnd)
                    throw new GuardStopException("move while the button is held: the window under " + p.X + "," + p.Y + " is " + Native.Hex(root) + ", not the target " + Native.Hex(expected.Hwnd));
            }
            Native.SetCursorPos(p.X, p.Y);
            // The pointer is not always where it was put: a move made in the tick of a release
            // was seen to be undone once in a first run. Read it back and say how often.
            if (Native.GetCursorPos(out Native.POINT at) && (at.X != p.X || at.Y != p.Y))
                movesNotTaken++;
        }

        private void GoTo(int idx, int k = -1)
        {
            sampler.SetRegion(idx);
            MoveTo(k < 0 ? Center(idx) : PointIn(idx, k));
        }

        // Presses the left button if, and only if, the pointer is over the region inside the target.
        private bool TryPress(int idx)
        {
            Native.GetCursorPos(out Native.POINT p);
            IntPtr root = Native.GetAncestor(Native.WindowFromPoint(p), Native.GA_ROOT);
            // A pointer that is not in the region (a move that did not take) is no reason to end
            // the run: nothing is pressed in this tick, and the next tick moves again. Every other
            // failed check still stops it.
            if (!screen[idx].Contains(p.X, p.Y))
            {
                pressesNotInRegion++;
                return false;
            }
            string why = Guard.CheckPress(expected, Native.ReadWindow(expected.Hwnd), screen[idx], p.X, p.Y, root);
            if (why != null)
                throw new GuardStopException("press: " + why);
            sampler.MarkHeld(true);
            if (Button.Down())
                return true;
            sampler.MarkHeld(false);
            skipped++;
            if (Button.Downs == 0 && skipped >= 5)
                throw new InvalidOperationException("SendInput refused the first " + skipped + " button presses (an elevated game window?); the click part of the test cannot be measured");
            return false;
        }

        private static void SleepUntil(double ms)
        {
            while (true)
            {
                double left = ms - Clock.Ms;
                if (left <= 0) return;
                // Sleep(1) may last a whole 15.6 ms timer tick (see the sampler), which is a tick
                // of this walk: with --spin, sleep only when there is room for that.
                if (left > (Sampler.Spin ? 40 : 2)) Thread.Sleep(1); else Thread.SpinWait(200);
            }
        }

        // ---- calibration ------------------------------------------------------------------

        private void Calibrate()
        {
            sampler.SetPhase(0);
            int arrowIdx = regions.FindIndex(r => r.Kind == Want.Arrow);
            bool failed = false;
            for (int i = 0; i < regions.Count; i++)
            {
                Want kind = regions[i].Kind;
                if (!Regions.IsImage(kind))
                    continue;
                string got = null;
                for (int attempt = 1; attempt <= 3 && got == null; attempt++)
                {
                    if (arrowIdx >= 0)
                    {
                        GoTo(arrowIdx);
                        WaitFor(400);
                    }
                    GoTo(i);
                    got = WaitStable(i, calibrateSeconds * 2000);
                    calNotes.Add(regions[i].Name + " attempt " + attempt + ": " + (got ?? "no custom cursor with a stable signature"));
                }
                if (got == null)
                    failed = true;
                else
                    (kind == Want.ImageA ? cal.SigsA : cal.SigsB).Add(got);
            }
            if (!failed && cal.SigsA.Overlaps(cal.SigsB))
            {
                failed = true;
                calNotes.Add("imageA and imageB show the same signature on this machine at this scale");
            }
            cal.Ok = !failed;
        }

        private void WaitFor(double ms)
        {
            double end = Clock.Ms + ms;
            while (Clock.Ms < end)
            {
                if (Abort) throw new OperationCanceledException();
                Thread.Sleep(5);
            }
        }

        // A custom cursor with the same signature in settled samples for 300 ms. The pointer
        // is nudged inside the region now and then, as the walk would.
        private string WaitStable(int idx, double timeoutMs)
        {
            double end = Clock.Ms + timeoutMs, nextNudge = Clock.Ms + 50;
            string cand = null; double since = 0; int k = 0;
            while (Clock.Ms < end)
            {
                if (Abort) throw new OperationCanceledException();
                if (sampler.TryLatest(out Sample s) && s.Region == idx && s.Settled(Judge.SettleMs) && s.Kind == CursorKind.Custom)
                {
                    string sig = sampler.Table.Name(s.Sig);
                    if (sig != cand) { cand = sig; since = s.Ms; }
                    else if (s.Ms - since >= 300) return cand;
                }
                else
                    cand = null;
                if (Clock.Ms >= nextNudge)
                {
                    MoveTo(PointIn(idx, ++k));
                    nextNudge = Clock.Ms + 50;
                }
                Thread.Sleep(3);
            }
            return null;
        }

        // ---- the walk ----------------------------------------------------------------------

        private void Walk()
        {
            var rnd = new Random(seed);
            int arrowIdx = regions.FindIndex(r => r.Kind == Want.Arrow);
            int cur = arrowIdx >= 0 ? arrowIdx : 0;
            GoTo(cur);
            WaitFor(200);
            sampler.SetPhase(1);
            double t0 = Clock.Ms, end = t0 + seconds * 1000, nextSwitch = t0, pressedAt = 0, wrongSince = 0;
            int holdLeft = 0;
            walkStartMs = t0;
            for (int k = 0; Clock.Ms < end && !Abort; k++)
            {
                double now = Clock.Ms;
                // Mirror of the probe's freeze: while the cursor on screen is wrong the pointer
                // stays in its region (12 s at most), so that the next move does not cure a
                // stuck cursor. The probe keys this on the browser naming a freed handle, which
                // cannot be seen from outside; here the trigger is a settled wrong sample.
                bool frozen = false;
                if (freeze && sampler.TryLatest(out Sample ls))
                {
                    Want w = Judge.Wanted(regions, ls.Region, ls.Held);
                    bool wrong = w != Want.None && ls.Settled(Judge.SettleMs) && !Judge.Matches(w, ls, cal, sampler.Table);
                    if (!wrong) wrongSince = 0;
                    else if (wrongSince == 0) wrongSince = now;
                    frozen = wrongSince != 0 && now - wrongSince < 12000;
                    if (frozen) freezeTicks++;
                }
                // The hold is counted in ticks and capped in time in case a tick stalls.
                if (Button.Held && (--holdLeft <= 0 || now - pressedAt >= 700))
                {
                    sampler.MarkHeld(false);
                    Button.Up();
                    nextSwitch = now;   // the next region in this very tick
                }
                if (now >= nextSwitch && !frozen && !Button.Held)
                {
                    int nk;
                    do nk = rnd.Next(regions.Count); while (nk == cur);
                    cur = nk;
                    nextSwitch = now + rnd.Next(20, 401);
                    sampler.SetRegion(cur);
                }
                MoveTo(PointIn(cur, k));
                if (clicks && !Button.Held && Regions.IsImage(regions[cur].Kind) && rnd.Next(oneIn) == 0)
                {
                    if (TryPress(cur))
                    {
                        holdLeft = rnd.Next(holdMin, holdMax + 1);
                        pressedAt = Clock.Ms;
                    }
                }
                walkTicks++;
                SleepUntil(t0 + (k + 1) * TickMs);
            }
            if (Abort)
                ended = "aborted";
        }

        // ---- outputs -------------------------------------------------------------------------

        private static string Csv(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

        private void WriteOutputs()
        {
            List<Sample> all = sampler.Samples;
            int first = all.FindIndex(s => s.Phase == 1);
            List<Sample> walk = first < 0 ? new List<Sample>() : all.GetRange(first, all.Count - first);
            Result r = Judge.Evaluate(walk, regions, cal, sampler.Table);

            var l = new List<string>();
            l.Add("tool: GameTestDriver 1.0.0");
            l.Add("started-utc: " + startedUtc);
            l.Add("ended: " + ended);
            l.Add("exit-code: " + exitCode);
            if (guardReason != null) l.Add("guard-stop-reason: " + guardReason);
            if (errorText != null) l.Add("error: " + errorText.Replace("\r", " ").Replace("\n", " | "));
            l.Add("command-line: " + Environment.CommandLine);
            l.Add("target: " + expected);
            l.Add("target-window-rect: " + expected.Window);
            l.Add("target-client-rect: " + expected.Client);
            l.Add("target-ex-style: " + Native.ExStyleText(expected.ExStyle));
            l.Add("scale: " + Judge.F(scale, 4));
            for (int i = 0; i < regions.Count; i++)
                l.Add("region-" + (i + 1) + ": " + regions[i].Name + " " + Regions.WantName(regions[i].Kind) + " css=" + regions[i].X + "," + regions[i].Y + "," + regions[i].W + "," + regions[i].H + " screen=" + screen[i]);
            l.Add("seed: " + seed);
            l.Add("clicks: " + (clicks ? "yes (1 in " + oneIn + " per tick, hold " + holdMin + "-" + holdMax + " ticks)" : "no"));
            l.Add("freeze-while-wrong: " + (freeze ? "yes" : "no"));
            l.Add("sampler: " + (Sampler.Spin ? "spin (a busy core)" : "sleep") + "; own timer resolution: " + timerResolution);
            l.Add("calibration: " + (cal.Ok ? "ok" : "calibration failed"));
            l.Add("calibration-imageA: " + (cal.SigsA.Count == 0 ? "none" : string.Join(" | ", cal.SigsA)));
            l.Add("calibration-imageB: " + (cal.SigsB.Count == 0 ? "none" : string.Join(" | ", cal.SigsB)));
            for (int i = 0; i < calNotes.Count; i++)
                l.Add("calibration-note-" + (i + 1) + ": " + calNotes[i]);
            l.Add("walk-start-s: " + Judge.F(walkStartMs / 1000.0, 3));
            l.Add("walk-ticks: " + walkTicks);
            l.Add("freeze-ticks: " + freezeTicks);
            l.Add("presses: " + Button.Downs);
            l.Add("releases: " + Button.Ups);
            l.Add("release-failures: " + Button.UpFailures);
            l.Add(Button.SystemStateLine());
            l.Add("presses-skipped: " + skipped);
            l.Add("presses-not-made-pointer-outside-region: " + pressesNotInRegion);
            l.Add("moves-not-taken: " + movesNotTaken + " (the pointer was read back elsewhere right after SetCursorPos)");
            l.Add("guard-stops: " + guardStops);
            l.Add("sampler-read-failures: " + sampler.ReadFailures);
            l.Add("samples-total-including-calibration: " + all.Count);
            l.AddRange(Judge.Lines(r, sampler.Table, 0));

            List<ForegroundEvent> fg = sampler.Foreground;
            if (fg.Count > 0)
            {
                l.Add("foreground-start: " + fg[0]);
                l.Add("foreground-end: " + fg[fg.Count - 1]);
                l.Add("foreground-changes: " + (fg.Count - 1));
                for (int i = 1; i < fg.Count; i++)
                    l.Add("foreground-change-" + i + ": t-s=" + Judge.F(fg[i].Ms / 1000.0, 3) + " " + fg[i]);
            }
            else
                l.Add("foreground-start: unknown");

            File.WriteAllLines(Path.Combine(outDir, "summary.txt"), l, new UTF8Encoding(false));
            foreach (string line in l) Console.WriteLine(line);

            var ch = new StringBuilder("ms,x,y,flags,handle,kind,signature,region,wanted,held,settled,phase\r\n");
            long lastHandle = -1; uint lastFlags = 0; Want lastWant = (Want)(-1); int lastRegion = -2, lastSig = -2; bool lastHeld = false; CursorKind lastKind = (CursorKind)(-1); byte lastPhase = 255;
            foreach (Sample s in all)
            {
                Want w = Judge.Wanted(regions, s.Region, s.Held);
                if (s.Handle == lastHandle && s.Flags == lastFlags && w == lastWant && s.Region == lastRegion && s.Held == lastHeld && s.Kind == lastKind && s.Sig == lastSig && s.Phase == lastPhase)
                    continue;
                lastHandle = s.Handle; lastFlags = s.Flags; lastWant = w; lastRegion = s.Region; lastHeld = s.Held; lastKind = s.Kind; lastSig = s.Sig; lastPhase = s.Phase;
                ch.Append(Judge.F(s.Ms, 3)).Append(',').Append(s.X).Append(',').Append(s.Y).Append(',').Append(s.Flags).Append(',')
                  .Append("0x").Append(s.Handle.ToString("X")).Append(',').Append(Judge.KindName(s.Kind)).Append(',').Append(Csv(s.Kind == CursorKind.Custom ? sampler.Table.Name(s.Sig) : ""))
                  .Append(',').Append(Csv(s.Region >= 0 ? regions[s.Region].Name : "")).Append(',').Append(Regions.WantName(w)).Append(',').Append(s.Held ? 1 : 0).Append(',')
                  .Append(s.Settled(Judge.SettleMs) ? 1 : 0).Append(',').Append(s.Phase == 1 ? "walk" : "calibration").Append("\r\n");
            }
            File.WriteAllText(Path.Combine(outDir, "changes.csv"), ch.ToString(), new UTF8Encoding(false));

            var st = new StringBuilder("start_ms,end_ms,duration_ms,wanted,shown,region,samples,settled_samples\r\n");
            foreach (Stretch x in r.Wrong.Where(x => x.Ms >= 50))
                st.Append(Judge.F(x.StartMs, 3)).Append(',').Append(Judge.F(x.EndMs, 3)).Append(',').Append(Judge.F(x.Ms, 3)).Append(',').Append(Regions.WantName(x.Wanted)).Append(',')
                  .Append(Csv(x.Shown)).Append(',').Append(Csv(x.Region >= 0 ? regions[x.Region].Name : "")).Append(',').Append(x.Count).Append(',').Append(x.SettledSamples).Append("\r\n");
            File.WriteAllText(Path.Combine(outDir, "stretches.csv"), st.ToString(), new UTF8Encoding(false));
        }
    }
}
