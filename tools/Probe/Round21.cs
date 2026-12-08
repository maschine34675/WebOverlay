using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using WebOverlay;

// shutdown-owner-blocked: the game quits and the game window's thread stops
// dispatching messages - the way Unity's does from PlayerMainWndProc on, where
// the runtime then waits for the overlay thread without a bound. Does the
// overlay thread still end by itself? Rows 327 and up of docs/FAULT-TESTS.md.
//
// The stand-in game is a window on a thread of its own. That thread calls the
// host's Shutdown from inside its window procedure (as the plugin's OnDestroy
// does) and then, still inside the procedure and without dispatching
// anything, WAITS for the overlay thread to end, the way Mono waits for a
// background thread. PASS means the overlay thread ended while the stand-in
// thread was not dispatching. A wait that runs out is the bug: the stand-in
// then dispatches (the bound a real game does not have) and the row records
// that the overlay thread only ended after it.
//
// Each scenario runs in a process of its own, because the host's "stopping"
// state is one way:
//
//   Probe.exe shutdown-owner-blocked                 the whole suite: starts itself once per
//                                                    scenario, one line per row, exit code =
//                                                    number of failed rows
//   Probe.exe shutdown-owner-blocked scenario=SOB1   one scenario, as the suite starts it;
//                                                    prints its measurements and a
//                                                    SOBRESULT line, no verdict
//
// Every scenario asserts its precondition before the shutdown (which window
// is the active window of the shared input state, how many overlay windows
// exist, that they are owned by the stand-in game window). A scenario whose
// precondition does not hold reports INVALID, and the suite counts that as a
// failure, so no row can pass without the situation it is about.
//
// The mode reaches the host by reflection and tolerates members that do not
// exist in an older build, so the same probe runs against a build from before
// the change: only the DLL beside it is swapped.
internal static partial class NewApi
{
    internal static void ShutdownOwnerBlocked(string[] args) => ShutdownOwnerBlockedProbe.Run(args);

    private static class ShutdownOwnerBlockedProbe
    {
        private sealed class Scenario
        {
            public string Id;
            public string Layout;     // '+' joined: panel, hud (display-only), ihud (interactive)
            public string Active;     // panel | ihud (the stand-in game thread activates it) | none
            public string Owner;      // blocked | pumping | normal-dispose | dispose-first | dispose-late
            public string Title;
            public bool Judged = true;
        }

        private static readonly Scenario[] Scenarios =
        {
            new Scenario { Id = "SOB1", Layout = "panel+hud", Active = "panel", Owner = "blocked",
                Title = "a shown panel (active) and a HUD" },
            new Scenario { Id = "SOB2", Layout = "hud+panel", Active = "panel", Owner = "blocked",
                Title = "a HUD, then a shown panel (active)" },
            new Scenario { Id = "SOB3", Layout = "ihud+hud", Active = "ihud", Owner = "blocked",
                Title = "an interactive HUD the game thread made active, and a second HUD" },
            new Scenario { Id = "SOB4", Layout = "hud+hud", Active = "none", Owner = "blocked",
                Title = "two HUDs, no overlay window active" },
            new Scenario { Id = "SOB7", Layout = "panel+hud", Active = "panel", Owner = "pumping",
                Title = "healthy teardown, the stand-in game dispatches" },
            new Scenario { Id = "SOB8", Layout = "panel+hud", Active = "panel", Owner = "normal-dispose",
                Title = "not stopping: Dispose of the active panel during normal play" },
            new Scenario { Id = "SOB9", Layout = "panel", Active = "panel", Owner = "blocked",
                Title = "a shown panel (active) alone" },
            new Scenario { Id = "SOB12", Layout = "hud+panel+hud", Active = "panel", Owner = "blocked",
                Title = "a HUD, a shown panel (active) in the middle, a second HUD" },
            new Scenario { Id = "SOB13", Layout = "panel+hud", Active = "panel", Owner = "ops-blocked",
                Title = "SetBounds, SetShape and SetClickThrough on the active panel while the owner is blocked (not stopping)" },
            new Scenario { Id = "SOB14", Layout = "ihud+hud", Active = "ihud", Owner = "calls-blocked",
                Title = "cursor and capture calls on the overlay thread while the owner is blocked (not stopping), an interactive HUD active and a second HUD (this measures the Win32 premise; the library's own use of these calls while stopping is judged by SOB15 and SOB16)" },
            new Scenario { Id = "SOB15", Layout = "ihud+hud", Active = "ihud", Owner = "blocked",
                Title = "the interactive HUD's own cursor copy is the thread's cursor when Shutdown() arrives, and a second HUD" },
            new Scenario { Id = "SOB16", Layout = "ihud+hud", Active = "ihud", Owner = "blocked",
                Title = "the interactive HUD holds the mouse capture when Shutdown() arrives, and a second HUD" },
            new Scenario { Id = "SOB17", Layout = "ihud+hud", Active = "ihud", Owner = "describe",
                Title = "OverlayHost.DescribeInputState() called on the game's thread, an interactive HUD active (not blocked, not stopping)" },
            new Scenario { Id = "SOB10", Layout = "panel+hud", Active = "panel", Owner = "dispose-first", Judged = false,
                Title = "the consumer disposes the active panel, Shutdown follows at once" },
            new Scenario { Id = "SOB11", Layout = "panel+hud", Active = "panel", Owner = "dispose-late", Judged = false,
                Title = "the consumer disposes the active panel, Shutdown only 300 ms later" },
        };

        // Rows judged on the scenarios above. A row either has its own scenario
        // or is derived from the result of several.
        private const int WithinMs = 1500;     // an overlay thread that ends in this time was not held up
        private const int OwnerWaitMs = 3000;  // how long the stand-in waits before it dispatches
        private const int HealthyLimitMs = 3000;

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private const int WM_APP = 0x8000;
        private const uint PM_REMOVE = 1;
        private const uint QS_SENDMESSAGE = 0x40;
        private const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000;
        private const int GW_OWNER = 4;

        // child state
        private static Scenario scenario;
        private static IntPtr gameWindow;
        private static uint gameThreadId;
        private static WndProcDelegate gameProc;
        private static readonly ManualResetEventSlim ownerReady = new ManualResetEventSlim(false);
        private static readonly Queue<Action> ownerQueue = new Queue<Action>();
        private static volatile bool ownerDone;
        private static volatile string phase = "pump";
        private static volatile bool counting;
        private static Type hostType;
        private static Thread overlayThread;
        private static readonly List<IWebOverlay> overlays = new List<IWebOverlay>();
        private static readonly List<string> titles = new List<string>();
        private static readonly List<IntPtr> overlayWindows = new List<IntPtr>();

        // measurements
        private static long shutdownAt = -1, endedAt = -1;
        private static string endedWhile = "never";
        private static int windowsAfter150 = -1, windowsAfter400 = -1;
        private static bool sentSeen;
        // A sent message that is pending while the overlay thread still lives is one
        // its teardown may be waiting on. One that appears after the thread ended is
        // not: on a desktop with a real foreground window other processes ask the
        // stand-in things once the foreground window has gone with its thread.
        private static bool sentSeenWhileAlive;
        private static long sentSeenAt = -1;
        private static int sentActivation, postedActivation;
        // Every message another thread or process sent to a window of the stand-in's
        // thread, read by a hook of that thread as the message is delivered.
        private static int foreignSent;
        private static readonly List<string> foreignSentOrder = new List<string>();
        private static readonly Dictionary<string, int> foreignSentCount = new Dictionary<string, int>();
        private static readonly HookProc callWndHook = onCallWnd;
        private static IntPtr callWndHookHandle;
        private static readonly List<string> ownerLog = new List<string>();
        private static readonly Dictionary<string, string> facts = new Dictionary<string, string>();

        private static void Say(string text) =>
            Console.WriteLine("[sob " + Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture).PadLeft(6) + "] " + text);

        // ------------------------------------------------------------------
        // entry
        // ------------------------------------------------------------------

        internal static void Run(string[] args)
        {
            string only = null;
            for (int i = 1; i < args.Length; i++)
                if (args[i].StartsWith("scenario=", StringComparison.Ordinal))
                    only = args[i].Substring("scenario=".Length);
            if (only == null)
            {
                Environment.Exit(RunSuite(args));
                return;
            }
            Scenario found = Array.Find(Scenarios, s => s.Id == only);
            if (found == null)
            {
                Console.WriteLine("FAIL unknown scenario '" + only + "'");
                Environment.Exit(2);
            }
            RunScenario(found);
        }

        // ------------------------------------------------------------------
        // the suite: one child process per scenario
        // ------------------------------------------------------------------

        private sealed class ChildResult
        {
            public Scenario S;
            public Dictionary<string, string> F = new Dictionary<string, string>();
            public string Output = "";
            public bool TimedOut, NoResult;
            public string Get(string key) => F.TryGetValue(key, out string v) ? v : "";
            public long Num(string key) => long.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : -1;
            public bool Valid => !NoResult && Get("status") == "OK";
        }

        private static int RunSuite(string[] args)
        {
            bool verbose = Array.IndexOf(args, "--verbose") >= 0;
            string library = typeof(WebOverlays).Assembly.Location;
            string sha = "?";
            try
            {
                using (var stream = File.OpenRead(library))
                    sha = BitConverter.ToString(SHA256.HashData(stream)).Replace("-", "").ToLowerInvariant();
            }
            catch { }
            Console.WriteLine("shutdown-owner-blocked: library " + library + " sha256 " + sha);
            Console.WriteLine("WebView2 runtime " + RuntimeVersion());

            var results = new Dictionary<string, ChildResult>();
            foreach (Scenario s in Scenarios)
            {
                ChildResult r = RunChild(s);
                results[s.Id] = r;
                if (verbose)
                    foreach (string line in r.Output.Split('\n'))
                        if (line.Trim().Length > 0)
                            Console.WriteLine("    | " + line.TrimEnd());
            }

            var rows = new List<(string id, string verdict, string text)>();
            Func<string, ChildResult> res = id => results[id];

            // SOB1-4, 9, 12: the overlay thread ends while the stand-in game does not dispatch
            foreach (string id in new[] { "SOB1", "SOB2", "SOB3", "SOB4", "SOB9", "SOB12" })
                rows.Add(EndedRow(res(id)));

            // SOB5: nothing left over while the stand-in is still blocked
            {
                var bad = new List<string>();
                var seen = new List<string>();
                foreach (string id in new[] { "SOB1", "SOB2", "SOB3", "SOB12" })
                {
                    ChildResult r = res(id);
                    if (!r.Valid) { bad.Add(id + " invalid"); continue; }
                    if (r.Get("endedWhile") != "blocked") { bad.Add(id + " the overlay thread did not end while the owner was blocked"); continue; }
                    long left = r.Num("windowsAfter400");
                    seen.Add(id + " " + r.Num("windowsAfter150") + "/" + left + " of " + r.Num("windows") + " left at +150/+400 ms");
                    if (left != 0) bad.Add(id + " " + left + " window(s) left");
                }
                rows.Add(("SOB5", bad.Count == 0 ? "PASS" : "FAIL",
                    "no overlay window is left a bounded time after the overlay thread ended, the stand-in still blocked ("
                    + string.Join("; ", seen) + ")" + (bad.Count == 0 ? "" : " - " + string.Join("; ", bad))));
            }

            // SOB6: none of the activation messages reached the blocked stand-in
            {
                var bad = new List<string>();
                var seen = new List<string>();
                foreach (string id in new[] { "SOB1", "SOB2", "SOB3", "SOB12" })
                {
                    ChildResult r = res(id);
                    if (!r.Valid) { bad.Add(id + " invalid"); continue; }
                    // Judged: nothing was pending while the overlay thread lived, and none of
                    // the activation messages was delivered. Reported, not judged: what other
                    // senders left pending after the thread had ended.
                    string later = r.Get("sentSeen") == "True" && r.Get("sentSeenWhileAlive") == "False"
                        ? ", pending only after the thread ended (from " + r.Get("sentSeenAtMs") + " ms): " + r.Get("foreignSentLog")
                        : "";
                    seen.Add(id + " sent-flag while the overlay thread lived=" + r.Get("sentSeenWhileAlive") + " sent=" + r.Get("sentActivation") + later);
                    if (r.Get("sentSeenWhileAlive") != "False" || r.Num("sentActivation") != 0)
                        bad.Add(id + " a sent message reached or waited for the stand-in (" + r.Get("activationLog") + "; all sent by others: " + r.Get("foreignSentLog") + ")");
                }
                rows.Add(("SOB6", bad.Count == 0 ? "PASS" : "FAIL",
                    "no sent message waited for the blocked stand-in while the overlay thread lived, and no activation message was delivered afterwards ("
                    + string.Join("; ", seen) + ")" + (bad.Count == 0 ? "" : " - " + string.Join("; ", bad))));
            }

            rows.Add(HealthyRow(res("SOB7")));
            rows.Add(NormalDisposeRow(res("SOB8")));
            rows.Add(OpsRow(res("SOB13")));
            rows.Add(CallsRow(res("SOB14")));
            rows.Add(CopyRow(res("SOB15")));
            rows.Add(CaptureRow(res("SOB16")));
            rows.Add(DescribeRow(res("SOB17")));

            Console.WriteLine();
            int failed = 0;
            foreach (var row in rows)
            {
                if (row.verdict != "PASS")
                    failed++;
                Console.WriteLine(row.id + " " + row.verdict + " " + row.text);
            }
            {
                ChildResult r = res("SOB14");
                Console.WriteLine("SOB14b MEASUREMENT calls that touch the capture and the mouse tracking against a blocked owner, not judged (the library does not call SetCapture while stopping; these numbers only record what the calls do): "
                    + (r.Valid ? r.Get("measuredTimes") : "invalid (" + r.Get("reason") + ")"));
            }
            foreach (string id in new[] { "SOB10", "SOB11" })
            {
                ChildResult r = res(id);
                Console.WriteLine(id + " MEASURE " + r.S.Title + ": " + (r.Valid
                    ? "the overlay thread ended " + (r.Get("endedWhile") == "never" ? "never" : r.Num("endedMs") + " ms after Shutdown() while the stand-in was " + r.Get("endedWhile"))
                    : "invalid (" + r.Get("reason") + ")") + " (not judged: the plugin's quit signal is not in the probe)");
            }
            Console.WriteLine();
            Console.WriteLine("shutdown-owner-blocked: " + rows.Count + " rows, " + failed + " failed");
            return failed;
        }

        private static (string id, string verdict, string text) EndedRow(ChildResult r)
        {
            string head = r.S.Title + ", the owner blocked";
            if (!r.Valid)
                return (r.S.Id, "INVALID", head + ": " + (r.NoResult ? "no result (" + (r.TimedOut ? "timed out" : "child ended early") + ")" : r.Get("reason")));
            string pre = "active=" + r.Get("activeIs") + ", foreground=" + r.Get("foregroundIs") + ", " + r.Get("windows") + " window(s)";
            bool pass = r.Get("endedWhile") == "blocked" && r.Num("endedMs") <= WithinMs;
            string what = r.Get("endedWhile") == "blocked"
                ? "the overlay thread ended " + r.Num("endedMs") + " ms after Shutdown() while the owner did not dispatch"
                : r.Get("endedWhile") == "never"
                    ? "the overlay thread never ended"
                    : "the overlay thread was held for " + r.Num("endedMs") + " ms and only ended after the owner dispatched";
            return (r.S.Id, pass ? "PASS" : "FAIL", head + " (" + pre + "): " + what);
        }

        private static (string id, string verdict, string text) HealthyRow(ChildResult r)
        {
            string head = r.S.Title;
            if (!r.Valid)
                return (r.S.Id, "INVALID", head + ": " + (r.NoResult ? "no result" : r.Get("reason")));
            bool pass = r.Get("endedWhile") == "pumping" && r.Num("endedMs") <= HealthyLimitMs && r.Num("windowsAfter400") == 0;
            return (r.S.Id, pass ? "PASS" : "FAIL", head + " (active=" + r.Get("activeIs") + ", " + r.Get("windows")
                + " windows): the overlay thread ended " + r.Num("endedMs") + " ms after Shutdown(), " + r.Num("windowsAfter400") + " window(s) left at +400 ms");
        }

        private static (string id, string verdict, string text) OpsRow(ChildResult r)
        {
            string head = r.S.Title;
            if (!r.Valid)
                return (r.S.Id, "INVALID", head + ": " + (r.NoResult ? "no result" : r.Get("reason")));
            bool pass = r.Get("boundsApplied") == "True" && r.Get("shapeApplied") == "True" && r.Get("clickThroughApplied") == "True"
                && r.Get("sentSeen") == "False" && r.Num("sentActivation") == 0 && r.Get("threadAlive") == "True";
            return (r.S.Id, pass ? "PASS" : "FAIL", head + " (active=" + r.Get("activeIs") + "): bounds applied=" + r.Get("boundsApplied")
                + " shape applied=" + r.Get("shapeApplied") + " click-through applied=" + r.Get("clickThroughApplied")
                + " (" + r.Get("opsMs") + " ms), a sent message waited for the owner=" + r.Get("sentSeen") + ", sent activation messages="
                + r.Get("sentActivation"));
        }

        private static (string id, string verdict, string text) NormalDisposeRow(ChildResult r)
        {
            string head = r.S.Title;
            if (!r.Valid)
                return (r.S.Id, "INVALID", head + ": " + (r.NoResult ? "no result" : r.Get("reason")));
            bool pass = r.Get("destroyedWithin") == "True" && r.Get("threadAlive") == "True"
                && r.Get("secondExists") == "True" && r.Get("secondAnswers") == "True" && r.Get("stopping") == "False";
            return (r.S.Id, pass ? "PASS" : "FAIL", head + " (active=" + r.Get("activeIs") + "): the panel's window was gone after "
                + r.Get("destroyedMs") + " ms, overlay thread alive=" + r.Get("threadAlive") + ", the HUD's window exists=" + r.Get("secondExists")
                + " and answers a script=" + r.Get("secondAnswers") + ", host stopping=" + r.Get("stopping"));
        }

        private static (string id, string verdict, string text) NoResult(ChildResult r)
        {
            string head = r.S.Title;
            if (r.F.Count > 0 && r.Get("status") == "INCONCLUSIVE")
                return (r.S.Id, "INCONCLUSIVE", head + ": " + r.Get("reason"));
            return (r.S.Id, "INVALID", head + ": " + (r.NoResult ? "no result (" + (r.TimedOut ? "timed out" : "child ended early") + ")" : r.Get("reason")));
        }

        private static (string id, string verdict, string text) CallsRow(ChildResult r)
        {
            if (!r.Valid)
                return NoResult(r);
            string head = r.S.Title + " (active=" + r.Get("activeIs") + ")";
            string times = "GetCursor, both SetCursor, CopyIcon and both DestroyIcon: " + r.Get("judgedTimes");
            string controls = "control, a sent WM_NULL to the stand-in with a 300 ms limit from the overlay thread, before: " + r.Get("controlBefore") + ", after: " + r.Get("controlAfter");
            if (r.Get("failure").Length > 0)
                return (r.S.Id, "INCONCLUSIVE", head + ": the work on the overlay thread failed (" + r.Get("failure") + ")");
            if (r.Get("controlsTimedOut") != "True")
                return (r.S.Id, "INCONCLUSIVE", head + ": the stand-in did not stay blocked, a control did not time out; " + controls + "; " + times);
            bool pass = r.Get("judgedCount") == "6" && double.Parse(r.Get("worstMs"), CultureInfo.InvariantCulture) < 100.0;
            return (r.S.Id, pass ? "PASS" : "FAIL", head + ": each of the six calls returned within 100 ms while the owner did not dispatch (slowest " + r.Get("worstMs") + " ms); " + times + "; " + controls);
        }

        private static (string id, string verdict, string text) CopyRow(ChildResult r)
        {
            if (!r.Valid)
                return NoResult(r);
            string head = r.S.Title + ", the owner blocked (active=" + r.Get("activeIs") + ", " + r.Get("windows") + " window(s); " + r.Get("precondition") + ")";
            string ended = r.Get("endedWhile") == "blocked"
                ? "the overlay thread ended " + r.Num("endedMs") + " ms after Shutdown() while the owner did not dispatch"
                : r.Get("endedWhile") == "never" ? "the overlay thread never ended"
                : "the overlay thread was held for " + r.Num("endedMs") + " ms and only ended after the owner dispatched";
            bool pass = r.Get("endedWhile") == "blocked" && r.Num("endedMs") <= WithinMs && r.Get("copyAlive") == "False";
            return (r.S.Id, pass ? "PASS" : "FAIL", head + ": " + ended + ", and the copy " + r.Get("copy") + " is " + (r.Get("copyAlive") == "False" ? "destroyed" : "still alive") + " afterwards");
        }

        private static (string id, string verdict, string text) CaptureRow(ChildResult r)
        {
            if (!r.Valid)
                return NoResult(r);
            string head = r.S.Title + ", the owner blocked (active=" + r.Get("activeIs") + ", " + r.Get("windows") + " window(s), capture on the overlay thread " + r.Get("captureBefore") + ")";
            string ended = r.Get("endedWhile") == "blocked"
                ? "the overlay thread ended " + r.Num("endedMs") + " ms after Shutdown() while the owner did not dispatch"
                : r.Get("endedWhile") == "never" ? "the overlay thread never ended"
                : "the overlay thread was held for " + r.Num("endedMs") + " ms and only ended after the owner dispatched";
            bool pass = r.Get("endedWhile") == "blocked" && r.Num("endedMs") <= WithinMs;
            return (r.S.Id, pass ? "PASS" : "FAIL", head + ": " + ended + "; the stand-in's thread names " + r.Get("captureBeforeSeenByStandIn") + " as capture window before and "
                + r.Get("captureAfterEnd") + " right after the overlay thread ended and " + r.Get("captureAfter400") + " 400 ms later");
        }

        private static (string id, string verdict, string text) DescribeRow(ChildResult r)
        {
            if (!r.Valid)
                return NoResult(r);
            string head = r.S.Title;
            double idle = double.Parse(r.Get("firstMs"), CultureInfo.InvariantCulture), busy = double.Parse(r.Get("busyMs"), CultureInfo.InvariantCulture);
            double control = double.Parse(r.Get("controlBusyMs"), CultureInfo.InvariantCulture), controlIdle = double.Parse(r.Get("controlIdleMs"), CultureInfo.InvariantCulture);
            string detail = "text: " + r.Get("text") + "; idle call " + F1(idle) + " ms; while the overlay thread slept 1500 ms: " + F1(busy) + " ms; control, GetWindowText on the HUD's window from the same thread "
                + "while the overlay thread slept: " + F1(control) + " ms (idle: " + F1(controlIdle) + " ms)";
            if (r.Get("error").Length > 0 || r.Get("text").Length == 0)
                return (r.S.Id, "FAIL", head + ": the call failed (" + r.Get("error") + "); " + detail);
            if (busy >= 200)
                return (r.S.Id, "FAIL", head + ": the call waited for the busy overlay thread (" + F1(busy) + " ms), so it sends a message to an overlay window; " + detail);
            if (control < 500)
                return (r.S.Id, "INCONCLUSIVE", head + ": the control, a call that sends to an overlay window, was not held up by the busy overlay thread, so the method of proof does not show; " + detail);
            bool pass = r.Get("namesHudActive") == "True" && r.Get("namesGame") == "True" && idle < 200 && busy < 200;
            return (r.S.Id, pass ? "PASS" : "FAIL", head + ": names the HUD as active=" + r.Get("namesHudActive") + " and the game window=" + r.Get("namesGame")
                + ", returns within 200 ms when idle and while the overlay thread is busy (the call sends no message to an overlay window); " + detail);
        }

        private static ChildResult RunChild(Scenario s)
        {
            var r = new ChildResult { S = s };
            string exe = Environment.ProcessPath;
            var info = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            info.ArgumentList.Add("shutdown-owner-blocked");
            info.ArgumentList.Add("scenario=" + s.Id);
            var text = new StringBuilder();
            using (Process child = Process.Start(info))
            {
                child.OutputDataReceived += (o, e) => { if (e.Data != null) lock (text) text.AppendLine(e.Data); };
                child.ErrorDataReceived += (o, e) => { if (e.Data != null) lock (text) text.AppendLine("stderr: " + e.Data); };
                child.BeginOutputReadLine();
                child.BeginErrorReadLine();
                if (!child.WaitForExit(90000))
                {
                    r.TimedOut = true;
                    try { child.Kill(true); } catch { }
                }
                child.WaitForExit();
            }
            lock (text) r.Output = text.ToString();
            r.NoResult = true;
            foreach (string line in r.Output.Split('\n'))
            {
                string t = line.TrimEnd('\r');
                if (!t.StartsWith("SOBRESULT ", StringComparison.Ordinal))
                    continue;
                r.NoResult = false;
                foreach (string pair in t.Substring("SOBRESULT ".Length).Split('\u001f'))
                {
                    int eq = pair.IndexOf('=');
                    if (eq > 0)
                        r.F[pair.Substring(0, eq)] = pair.Substring(eq + 1);
                }
            }
            return r;
        }

        private static string RuntimeVersion()
        {
            foreach (string path in new[]
            {
                @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}",
                @"SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}",
            })
            {
                try
                {
                    using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path))
                    {
                        object v = key?.GetValue("pv");
                        if (v != null)
                            return v.ToString();
                    }
                }
                catch { }
            }
            return "unknown";
        }

        // ------------------------------------------------------------------
        // one scenario
        // ------------------------------------------------------------------

        private static void Finish(string status, string reason)
        {
            facts["status"] = status;
            facts["reason"] = reason ?? "";
            var sb = new StringBuilder("SOBRESULT ");
            bool first = true;
            foreach (var kv in facts)
            {
                if (!first) sb.Append('\u001f');
                first = false;
                sb.Append(kv.Key).Append('=').Append(kv.Value.Replace('\u001f', ' ').Replace('\r', ' ').Replace('\n', ' '));
            }
            Console.WriteLine(sb.ToString());
            Console.Out.Flush();
            Process.GetCurrentProcess().Kill();
        }

        private static void Invalid(string reason)
        {
            Say("INVALID " + reason);
            Finish("INVALID", reason);
        }

        private static void RunScenario(Scenario s)
        {
            scenario = s;
            Say("scenario " + s.Id + ": " + s.Title + " [layout " + s.Layout + ", active " + s.Active + ", owner " + s.Owner + "]");
            // The process always ends: this measures a hang.
            new Thread(() =>
            {
                Thread.Sleep(60000);
                Say("WATCHDOG: process killed");
                Console.Out.Flush();
                Process.GetCurrentProcess().Kill();
            }) { IsBackground = true, Name = "sob-watchdog" }.Start();

            hostType = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost");
            var gameThread = new Thread(ownerMain) { IsBackground = true, Name = "sob-game" };
            gameThread.Start();
            if (!ownerReady.Wait(5000) || gameWindow == IntPtr.Zero)
                Invalid("the stand-in game window could not be created");
            hostType.GetProperty("GameWindow", BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, gameWindow);

            int index = 0;
            foreach (string kind in s.Layout.Split('+'))
            {
                var options = new OverlayOptions { Width = 360, Height = 240, RememberBounds = false, CloseKeys = new int[0], Frame = false };
                if (kind == "hud") { options.Transparent = true; options.Interactive = false; }
                else if (kind == "ihud") { options.Transparent = true; options.Interactive = true; }
                else options.Transparent = false;
                string title = "SOB " + kind + " " + index;
                bool loaded = false, failed = false;
                IWebOverlay overlay = WebOverlays.Create(title, options);
                if (overlay == null)
                    Invalid("Create returned null for " + title);
                overlay.SetBounds(150 + 40 * index, 150 + 30 * index, null, null);
                overlay.Failed += () => failed = true;
                overlay.PageLoaded += () => loaded = true;
                overlay.LoadHtml("<!doctype html><body style='margin:0;background:rgba(30,60,120,0.5);color:#fff;font:14px sans-serif'>" + title + "</body>");
                SpinUntil(() => loaded || failed, 30000);
                if (!loaded || failed)
                    Invalid(title + " did not load (failed=" + failed + ")");
                if (!overlay.IsVisible)
                    overlay.Show();
                overlays.Add(overlay);
                titles.Add(title);
                index++;
            }
            Thread.Sleep(1000);

            // The windows owned by the stand-in game window, as the library made them.
            EnumWindows((h, _) =>
            {
                if (GetWindow(h, GW_OWNER) == gameWindow)
                {
                    var cls = new StringBuilder(64);
                    GetClassName(h, cls, 64);
                    if (cls.ToString().StartsWith("WebOverlay", StringComparison.Ordinal))
                        overlayWindows.Add(h);
                }
                return true;
            }, IntPtr.Zero);
            FieldInfo threadField = hostType.GetField("thread", BindingFlags.NonPublic | BindingFlags.Static);
            overlayThread = (Thread)threadField.GetValue(null);

            if (s.Active == "ihud")
            {
                IntPtr target = WindowByTitle("SOB ihud");
                if (target == IntPtr.Zero)
                    Invalid("no window titled 'SOB ihud' to activate");
                onOwner(() =>
                {
                    bool fg = SetForegroundWindow(target);
                    SetActiveWindow(target);
                    Say("the game thread activated the interactive HUD: SetForegroundWindow=" + fg);
                });
                Thread.Sleep(300);
            }

            checkPrecondition(s);
            if (s.Owner == "normal-dispose")
            {
                runNormalDispose();
                return;
            }
            if (s.Owner == "ops-blocked")
            {
                runOps();
                return;
            }
            if (s.Owner == "calls-blocked")
            {
                runCalls();
                return;
            }
            if (s.Owner == "describe")
            {
                runDescribe();
                return;
            }
            if (s.Id == "SOB15")
                prepareCopy();
            else if (s.Id == "SOB16")
                prepareCapture();
            runShutdown(s);
        }

        private static IntPtr WindowByTitle(string prefix)
        {
            foreach (IntPtr w in overlayWindows)
            {
                var t = new StringBuilder(128);
                GetWindowText(w, t, 128);
                if (t.ToString().StartsWith(prefix, StringComparison.Ordinal))
                    return w;
            }
            return IntPtr.Zero;
        }

        private static IntPtr ActiveWindow(uint threadId)
        {
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            return GetGUIThreadInfo(threadId, ref info) ? info.hwndActive : IntPtr.Zero;
        }

        private static string Name(IntPtr w)
        {
            if (w == IntPtr.Zero) return "none";
            if (w == gameWindow) return "game";
            var t = new StringBuilder(128);
            GetWindowText(w, t, 128);
            return overlayWindows.Contains(w) ? "'" + t + "'" : "other(0x" + w.ToString("X") + ")";
        }

        private static void checkPrecondition(Scenario s)
        {
            string[] kinds = s.Layout.Split('+');
            facts["windows"] = overlayWindows.Count.ToString(CultureInfo.InvariantCulture);
            if (overlayWindows.Count != kinds.Length)
                Invalid(overlayWindows.Count + " overlay windows owned by the stand-in game window, expected " + kinds.Length);
            uint overlayThreadNative = GetWindowThreadProcessId(overlayWindows[0], out uint pid);
            if (pid != (uint)Environment.ProcessId)
                Invalid("an overlay window belongs to another process");
            foreach (IntPtr w in overlayWindows)
            {
                if (GetWindowThreadProcessId(w, out _) != overlayThreadNative || overlayThreadNative == gameThreadId)
                    Invalid("the overlay windows do not share one thread that differs from the game thread");
                if (GetWindow(w, GW_OWNER) != gameWindow)
                    Invalid("an overlay window is not owned by the stand-in game window");
            }
            if (overlayThread == null || !overlayThread.IsAlive)
                Invalid("the host's overlay thread is not alive");

            IntPtr activeGame = ActiveWindow(gameThreadId);
            IntPtr activeOverlay = ActiveWindow(overlayThreadNative);
            IntPtr foreground = GetForegroundWindow();
            facts["activeIs"] = Name(activeGame);
            facts["foregroundIs"] = Name(foreground);
            Say("windows=" + overlayWindows.Count + " active(game thread)=" + Name(activeGame) + " active(overlay thread)=" + Name(activeOverlay)
                + " foreground=" + Name(foreground));
            if (activeGame != activeOverlay)
                Invalid("the two threads do not share one active window (" + Name(activeGame) + " / " + Name(activeOverlay) + ")");
            if (s.Active == "panel")
            {
                IntPtr panel = WindowByTitle("SOB panel");
                if (panel == IntPtr.Zero || activeGame != panel)
                    Invalid("the panel is not the active window (active is " + Name(activeGame) + ")");
            }
            else if (s.Active == "ihud")
            {
                IntPtr ihud = WindowByTitle("SOB ihud");
                if (ihud == IntPtr.Zero || activeGame != ihud)
                    Invalid("the interactive HUD is not the active window (active is " + Name(activeGame) + ")");
            }
            else if (overlayWindows.Contains(activeGame))
                Invalid("an overlay window is active (" + Name(activeGame) + ") where none should be");
            foreach (IntPtr w in overlayWindows)
                if (!IsWindowVisible(w))
                    Invalid(Name(w) + " is not visible");
        }

        private static int countWindows()
        {
            int n = 0;
            foreach (IntPtr w in overlayWindows)
                if (IsWindow(w))
                    n++;
            return n;
        }

        private static void runShutdown(Scenario s)
        {
            // The quit: a message to the stand-in game window; its procedure runs the sequence.
            PostMessage(gameWindow, WM_APP + 1, IntPtr.Zero, IntPtr.Zero);
            long start = Clock.ElapsedMilliseconds;
            while (!ownerDone && Clock.ElapsedMilliseconds - start < 25000)
                Thread.Sleep(5);
            if (!ownerDone)
                Invalid("the stand-in game thread did not finish its sequence");
            facts["endedWhile"] = endedWhile;
            facts["endedMs"] = (endedAt < 0 ? -1 : endedAt - shutdownAt).ToString(CultureInfo.InvariantCulture);
            facts["windowsAfter150"] = windowsAfter150.ToString(CultureInfo.InvariantCulture);
            facts["windowsAfter400"] = windowsAfter400.ToString(CultureInfo.InvariantCulture);
            facts["sentSeen"] = sentSeen.ToString();
            facts["sentSeenWhileAlive"] = sentSeenWhileAlive.ToString();
            facts["sentSeenAtMs"] = sentSeenAt.ToString(CultureInfo.InvariantCulture);
            facts["sentActivation"] = sentActivation.ToString(CultureInfo.InvariantCulture);
            facts["postedActivation"] = postedActivation.ToString(CultureInfo.InvariantCulture);
            facts["foreignSent"] = foreignSent.ToString(CultureInfo.InvariantCulture);
            lock (foreignSentCount)
            {
                var parts = new List<string>();
                foreach (string what in foreignSentOrder)
                    parts.Add(what + " x" + foreignSentCount[what].ToString(CultureInfo.InvariantCulture));
                facts["foreignSentLog"] = parts.Count == 0 ? "none" : string.Join(", ", parts);
            }
            lock (ownerLog)
                facts["activationLog"] = ownerLog.Count == 0 ? "none" : string.Join(",", ownerLog);
            if (stagedCopy != IntPtr.Zero)
                facts["copyAlive"] = CursorChurnProbe.IconAlive(stagedCopy).ToString();
            Say("RESULT endedWhile=" + endedWhile + " endedMs=" + facts["endedMs"] + " windowsAfter150/400=" + windowsAfter150 + "/" + windowsAfter400
                + " sentSeen=" + sentSeen + " (while the overlay thread lived=" + sentSeenWhileAlive + ", first at " + sentSeenAt + " ms)"
                + " sentActivation=" + sentActivation + " postedActivation=" + postedActivation + " log=" + facts["activationLog"]
                + " sent by others=" + foreignSent + " [" + facts["foreignSentLog"] + "]");
            Finish("OK", "");
        }

        private static volatile bool opsDone;

        // The calls reachable at shutdown that change a window
        // without activating it, made on the active panel while the stand-in
        // does not dispatch and the host is NOT stopping: none of them may
        // wait for the game's thread, so each must show on the window.
        private static void runOps()
        {
            IWebOverlay panel = overlays[titles.FindIndex(t => t.StartsWith("SOB panel", StringComparison.Ordinal))];
            IntPtr panelWindow = WindowByTitle("SOB panel");
            GetWindowRect(panelWindow, out RECT before);
            PostMessage(gameWindow, WM_APP + 1, IntPtr.Zero, IntPtr.Zero);
            Thread.Sleep(300);
            if (phase != "blocked")
                Invalid("the stand-in did not block");
            long t0 = Clock.ElapsedMilliseconds;
            panel.SetBounds(before.left + 60, before.top + 40, before.right - before.left + 20, before.bottom - before.top + 20);
            panel.SetShape(new[] { new OverlayRegion(0, 0, 100, 100) });
            panel.SetClickThrough(true);
            bool bounds = false, shape = false, through = false;
            SpinUntil(() =>
            {
                GetWindowRect(panelWindow, out RECT now);
                bounds = now.left == before.left + 60 && now.top == before.top + 40 && now.right - now.left == before.right - before.left + 20;
                shape = GetWindowRgn(panelWindow, CreateRectRgn(0, 0, 1, 1)) > 0;
                through = (GetWindowLongPtr(panelWindow, -20).ToInt64() & 0x20) != 0;
                return bounds && shape && through;
            }, 2000);
            facts["opsMs"] = (Clock.ElapsedMilliseconds - t0).ToString(CultureInfo.InvariantCulture);
            facts["boundsApplied"] = bounds.ToString();
            facts["shapeApplied"] = shape.ToString();
            facts["clickThroughApplied"] = through.ToString();
            facts["threadAlive"] = overlayThread.IsAlive.ToString();
            opsDone = true;
            long start = Clock.ElapsedMilliseconds;
            while (!ownerDone && Clock.ElapsedMilliseconds - start < 8000)
                Thread.Sleep(5);
            facts["sentSeen"] = sentSeen.ToString();
            facts["sentActivation"] = sentActivation.ToString(CultureInfo.InvariantCulture);
            Say("RESULT bounds=" + bounds + " shape=" + shape + " clickThrough=" + through + " in " + facts["opsMs"] + " ms; sentSeen=" + sentSeen
                + " sentActivation=" + sentActivation);
            Finish("OK", "");
        }

        private static void runNormalDispose()
        {
            IWebOverlay panel = overlays[titles.FindIndex(t => t.StartsWith("SOB panel", StringComparison.Ordinal))];
            IWebOverlay second = overlays[titles.FindIndex(t => t.StartsWith("SOB hud", StringComparison.Ordinal))];
            IntPtr panelWindow = WindowByTitle("SOB panel");
            IntPtr secondWindow = WindowByTitle("SOB hud");
            MethodInfo stoppingGetter = hostType.GetProperty("Stopping", BindingFlags.NonPublic | BindingFlags.Static)?.GetMethod;
            long t0 = Clock.ElapsedMilliseconds;
            panel.Dispose();
            bool gone = SpinUntil(() => !IsWindow(panelWindow), 3000);
            facts["destroyedMs"] = (Clock.ElapsedMilliseconds - t0).ToString(CultureInfo.InvariantCulture);
            facts["destroyedWithin"] = (gone && Clock.ElapsedMilliseconds - t0 <= WithinMs).ToString();
            facts["threadAlive"] = overlayThread.IsAlive.ToString();
            facts["secondExists"] = (IsWindow(secondWindow) && IsWindowVisible(secondWindow)).ToString();
            string answer = null;
            second.ExecuteScript("1+1", v => answer = v);
            SpinUntil(() => answer != null, 5000);
            facts["secondAnswers"] = (answer == "2").ToString();
            facts["stopping"] = stoppingGetter == null ? "False" : ((bool)stoppingGetter.Invoke(null, null)).ToString();
            Say("RESULT panel window gone after " + facts["destroyedMs"] + " ms, overlay thread alive=" + facts["threadAlive"]
                + ", second window exists=" + facts["secondExists"] + ", second answers=" + facts["secondAnswers"] + " (" + answer + "), stopping=" + facts["stopping"]);
            Finish("OK", "");
        }

        // ------------------------------------------------------------------
        // SOB14-SOB17: the cursor and capture calls, a cursor copy that is the thread's cursor,
        // a held capture, and the host's own description of the input state
        // ------------------------------------------------------------------

        private const int ErrorTimeout = 1460;
        private static IntPtr stagedCopy;

        private static string F1(double ms) => ms.ToString("0.0", CultureInfo.InvariantCulture);

        private static double MsOf(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        // Runs work on the host's overlay thread (OverlayHost.Post) and waits for it.
        private static void onOverlay(Action work)
        {
            var done = new ManualResetEventSlim(false);
            Exception failure = null;
            MethodInfo post = hostType.GetMethod("Post", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Action) }, null);
            post.Invoke(null, new object[]
            {
                (Action)(() =>
                {
                    try { work(); }
                    catch (Exception ex) { failure = ex; }
                    finally { done.Set(); }
                }),
            });
            if (!done.Wait(8000))
                throw new InvalidOperationException("the overlay thread did not run the probe's work within eight seconds");
            if (failure != null)
                throw new InvalidOperationException("work on the overlay thread failed", failure);
        }

        private static IntPtr CaptureWindow(uint threadId)
        {
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            return GetGUIThreadInfo(threadId, ref info) ? info.hwndCapture : IntPtr.Zero;
        }

        private static string CaptureName(IntPtr w)
        {
            if (w == IntPtr.Zero) return "none";
            string kind = w == gameWindow ? "game" : overlayWindows.Contains(w) ? "overlay" : "other";
            return "0x" + w.ToString("X") + "(" + kind + (IsWindow(w) ? "" : ", destroyed") + ")";
        }

        private static T Timed<T>(List<KeyValuePair<string, double>> log, string name, Func<T> call)
        {
            long t0 = Stopwatch.GetTimestamp();
            T result = call();
            long t1 = Stopwatch.GetTimestamp();
            if (log != null)
                log.Add(new KeyValuePair<string, double>(name, MsOf(t1 - t0)));
            return result;
        }

        // One sent message to the stand-in game window from the calling thread, with a limit. While the stand-in
        // does not dispatch it must run out; while it does, it returns at once.
        private static void Control(out double ms, out bool timedOut, out int error)
        {
            long t0 = Stopwatch.GetTimestamp();
            Marshal.SetLastPInvokeError(0);
            IntPtr result = SendMessageTimeout(gameWindow, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero, 0 /* SMTO_NORMAL */, 300, out _);
            error = Marshal.GetLastPInvokeError();
            ms = MsOf(Stopwatch.GetTimestamp() - t0);
            timedOut = result == IntPtr.Zero && error == ErrorTimeout;
        }

        // The calls of the overlay thread that touch the cursor and the capture, each timed. Run once untimed first
        // (the first call of a P/Invoke costs JIT time), then timed while the stand-in does not dispatch.
        private static void callSequence(List<KeyValuePair<string, double>> log, IntPtr hud, IntPtr image)
        {
            IntPtr arrow = LoadCursor(IntPtr.Zero, (IntPtr)32512);
            Timed(log, "GetCursor", () => GetCursor());
            Timed(log, "SetCursor(arrow)", () => SetCursor(arrow));
            Timed(log, "SetCursor(image)", () => SetCursor(image));
            IntPtr notCurrent = Timed(log, "CopyIcon(image)", () => CopyIcon(image));
            Timed(log, "DestroyIcon(copy, not the thread's cursor)", () => DestroyIcon(notCurrent));
            IntPtr current = CopyIcon(image);
            SetCursor(current);
            Timed(log, "DestroyIcon(copy, the thread's cursor)", () => DestroyIcon(current));
            // The destroyed one is still selected until another one replaces it.
            SetCursor(arrow);
            var track = new TRACKMOUSEEVENT { cbSize = Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = 2 /* TME_LEAVE */, hwndTrack = hud };
            Timed(log, "TrackMouseEvent(TME_LEAVE)", () => TrackMouseEvent(ref track));
            Timed(log, "GetCapture", () => GetCapture());
            Timed(log, "SetCapture(HUD)", () => SetCapture(hud));
            Timed(log, "ReleaseCapture", () => ReleaseCapture());
            DestroyIcon(image);
        }

        private static void runCalls()
        {
            IntPtr hud = WindowByTitle("SOB ihud");
            // Warm-up while the stand-in still dispatches: every call and every control once.
            onOverlay(() =>
            {
                callSequence(null, hud, CursorChurnProbe.makeCursor(2, 2, 90));
                Control(out _, out _, out _);
            });
            PostMessage(gameWindow, WM_APP + 1, IntPtr.Zero, IntPtr.Zero);
            Thread.Sleep(300);
            if (phase != "blocked")
                Invalid("the stand-in did not block");
            var log = new List<KeyValuePair<string, double>>();
            double beforeMs = -1, afterMs = -1;
            bool beforeTimedOut = false, afterTimedOut = false;
            int beforeError = 0, afterError = 0;
            string failure = null;
            try
            {
                onOverlay(() =>
                {
                    IntPtr image = CursorChurnProbe.makeCursor(2, 2, 90);
                    Control(out beforeMs, out beforeTimedOut, out beforeError);
                    callSequence(log, hud, image);
                    Control(out afterMs, out afterTimedOut, out afterError);
                });
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }
            opsDone = true;
            long start = Clock.ElapsedMilliseconds;
            while (!ownerDone && Clock.ElapsedMilliseconds - start < 8000)
                Thread.Sleep(5);
            var judged = new List<string>();
            var measured = new List<string>();
            double worst = 0;
            foreach (var entry in log)
            {
                bool isJudged = entry.Key.StartsWith("GetCursor", StringComparison.Ordinal) || entry.Key.StartsWith("SetCursor", StringComparison.Ordinal)
                    || entry.Key.StartsWith("CopyIcon", StringComparison.Ordinal) || entry.Key.StartsWith("DestroyIcon", StringComparison.Ordinal);
                (isJudged ? judged : measured).Add(entry.Key + " " + F1(entry.Value) + " ms");
                if (isJudged && entry.Value > worst)
                    worst = entry.Value;
            }
            facts["failure"] = failure ?? "";
            facts["judgedTimes"] = string.Join("; ", judged);
            facts["measuredTimes"] = string.Join("; ", measured);
            facts["worstMs"] = F1(worst);
            facts["judgedCount"] = judged.Count.ToString(CultureInfo.InvariantCulture);
            facts["controlBefore"] = F1(beforeMs) + " ms, timed out=" + beforeTimedOut + ", error " + beforeError;
            facts["controlAfter"] = F1(afterMs) + " ms, timed out=" + afterTimedOut + ", error " + afterError;
            facts["controlsTimedOut"] = (beforeTimedOut && afterTimedOut).ToString();
            Say("RESULT judged: " + facts["judgedTimes"]);
            Say("RESULT measured: " + facts["measuredTimes"]);
            Say("RESULT control before: " + facts["controlBefore"] + "; after: " + facts["controlAfter"]);
            Finish("OK", "");
        }

        // SOB15: stage the library's own copy of a cursor image as the thread's cursor, the way rows CC14 and CC24 do.
        private static void prepareCopy()
        {
            IWebOverlay hud = overlays[titles.FindIndex(t => t.StartsWith("SOB ihud", StringComparison.Ordinal))];
            if (!CursorChurnProbe.StageCopy(hud, out IntPtr copy, out string detail))
                Inconclusive("the copy could not be staged (" + detail + ")");
            stagedCopy = copy;
            facts["copy"] = "0x" + copy.ToString("X");
            Say("staged: " + detail);
            // Right before the stand-in blocks and Shutdown() is called: read again.
            CursorChurnProbe.ReadCopyState(out IntPtr again, out IntPtr cursor);
            Say("precondition: cursorCopy=0x" + again.ToString("X") + " GetCursor()=0x" + cursor.ToString("X"));
            facts["precondition"] = "cursorCopy 0x" + again.ToString("X") + ", GetCursor() 0x" + cursor.ToString("X");
            if (again == IntPtr.Zero || cursor != again || again != copy)
                Inconclusive("the HUD's cursor copy is not the overlay thread's cursor (" + facts["precondition"] + ")");
        }

        // SOB16: a posted left button press inside the HUD's client area makes the library take the capture.
        private static void prepareCapture()
        {
            IntPtr hud = WindowByTitle("SOB ihud");
            PostMessage(hud, 0x0201 /* WM_LBUTTONDOWN */, (IntPtr)1 /* MK_LBUTTON */, (IntPtr)((60 << 16) | 60));
            Thread.Sleep(300);
            IntPtr capture = IntPtr.Zero;
            onOverlay(() => capture = GetCapture());
            facts["captureBefore"] = CaptureName(capture);
            facts["captureBeforeSeenByStandIn"] = CaptureName(CaptureWindow(gameThreadId));
            Say("precondition: GetCapture() on the overlay thread = " + facts["captureBefore"] + ", the stand-in's thread names " + facts["captureBeforeSeenByStandIn"]
                + " as capture window; the HUD's window is 0x" + hud.ToString("X"));
            if (hud == IntPtr.Zero || capture != hud)
                Inconclusive("the HUD does not hold the capture after the posted press (" + facts["captureBefore"] + ")");
        }

        private static void Inconclusive(string reason)
        {
            Say("INCONCLUSIVE " + reason);
            Finish("INCONCLUSIVE", reason);
        }

        // SOB17: the host's description of the input state, called through reflection on the stand-in's thread.
        private static void runDescribe()
        {
            MethodInfo describe = hostType.GetMethod("DescribeInputState", BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (describe == null)
                Inconclusive("this build has no OverlayHost.DescribeInputState");
            IntPtr hud = WindowByTitle("SOB ihud");
            string text = null;
            string error = null;
            double firstMs = -1, busyMs = -1, controlIdleMs = -1, controlBusyMs = -1;
            // Warm-up on the stand-in's thread: the call itself, and the call the control makes.
            onOwner(() =>
            {
                try { describe.Invoke(null, null); } catch (Exception ex) { error = ex.GetBaseException().Message; }
                var warm = new StringBuilder(128);
                GetWindowText(hud, warm, 128);
            });
            onOwner(() =>
            {
                try
                {
                    long t0 = Stopwatch.GetTimestamp();
                    text = (string)describe.Invoke(null, null);
                    firstMs = MsOf(Stopwatch.GetTimestamp() - t0);
                }
                catch (Exception ex) { error = ex.GetBaseException().Message; }
            });
            Say("DescribeInputState() on the stand-in's thread, " + F1(firstMs) + " ms: " + text);
            // The overlay thread is busy for 1.5 s: a call that sent a message to one of its windows would wait.
            string busyText = null;
            string controlText = null;
            onOverlay(() => { }); // the queue is empty before the sleep is posted
            MethodInfo post = hostType.GetMethod("Post", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Action) }, null);
            post.Invoke(null, new object[] { (Action)(() => Thread.Sleep(1500)) });
            Thread.Sleep(150);
            onOwner(() =>
            {
                try
                {
                    long t0 = Stopwatch.GetTimestamp();
                    busyText = (string)describe.Invoke(null, null);
                    busyMs = MsOf(Stopwatch.GetTimestamp() - t0);
                }
                catch (Exception ex) { error = ex.GetBaseException().Message; }
            });
            Thread.Sleep(1700);
            // The control in a busy period of its own: a call that DOES send to an overlay window (WM_GETTEXT).
            onOverlay(() => { });
            post.Invoke(null, new object[] { (Action)(() => Thread.Sleep(1500)) });
            Thread.Sleep(150);
            onOwner(() =>
            {
                long t0 = Stopwatch.GetTimestamp();
                var sink = new StringBuilder(128);
                GetWindowText(hud, sink, 128);
                controlBusyMs = MsOf(Stopwatch.GetTimestamp() - t0);
                controlText = sink.ToString();
            });
            Thread.Sleep(1700);
            // The same control with the overlay thread idle, to show what the call costs when nothing is held up.
            onOwner(() =>
            {
                long t0 = Stopwatch.GetTimestamp();
                var sink = new StringBuilder(128);
                GetWindowText(hud, sink, 128);
                controlIdleMs = MsOf(Stopwatch.GetTimestamp() - t0);
            });
            string hudHex = hud.ToString("X"), gameHex = gameWindow.ToString("X");
            facts["text"] = text ?? "";
            facts["busyText"] = busyText ?? "";
            facts["error"] = error ?? "";
            facts["firstMs"] = F1(firstMs);
            facts["busyMs"] = F1(busyMs);
            facts["controlBusyMs"] = F1(controlBusyMs);
            facts["controlIdleMs"] = F1(controlIdleMs);
            facts["namesHudActive"] = (text != null && text.Contains("active=" + hudHex + "(")).ToString();
            facts["namesGame"] = (text != null && text.Contains("game=" + gameHex)).ToString();
            facts["controlText"] = controlText ?? "";
            Say("RESULT idle call " + F1(firstMs) + " ms, call during the busy period " + F1(busyMs) + " ms, control (GetWindowText) idle " + F1(controlIdleMs)
                + " ms and during the busy period " + F1(controlBusyMs) + " ms; names the HUD (0x" + hudHex + ") as active=" + facts["namesHudActive"] + ", names the game window (0x" + gameHex + ")=" + facts["namesGame"]);
            Finish("OK", "");
        }

        private static bool SpinUntil(Func<bool> condition, int timeoutMs)
        {
            long t0 = Clock.ElapsedMilliseconds;
            while (!condition())
            {
                if (Clock.ElapsedMilliseconds - t0 > timeoutMs)
                    return false;
                Thread.Sleep(5);
            }
            return true;
        }

        // ------------------------------------------------------------------
        // the stand-in game window and its thread
        // ------------------------------------------------------------------

        private static void onOwner(Action action)
        {
            var done = new ManualResetEventSlim(false);
            lock (ownerQueue)
                ownerQueue.Enqueue(() => { try { action(); } finally { done.Set(); } });
            PostMessage(gameWindow, WM_APP + 2, IntPtr.Zero, IntPtr.Zero);
            done.Wait(3000);
        }

        private static void ownerMain()
        {
            gameThreadId = GetCurrentThreadId();
            gameProc = ownerProc;
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(gameProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = "SobGame",
                hbrBackground = CreateSolidBrush(0x00284828),
            };
            RegisterClassEx(ref wc);
            gameWindow = CreateWindowEx(0, "SobGame", "SOB game", WS_POPUP | WS_VISIBLE, 100, 100, 700, 500,
                IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            ownerReady.Set();
            while (true)
            {
                pumpNow();
                Thread.Sleep(1);
            }
        }

        private static void pumpNow()
        {
            while (PeekMessage(out MSG m, IntPtr.Zero, 0, 0, PM_REMOVE))
            {
                TranslateMessage(ref m);
                DispatchMessage(ref m);
            }
        }

        private static void pumpFor(int ms)
        {
            long t0 = Clock.ElapsedMilliseconds;
            while (Clock.ElapsedMilliseconds - t0 < ms)
            {
                pumpNow();
                Thread.Sleep(1);
            }
        }

        private static bool isActivationMessage(uint m) =>
            m == 0x0046 || m == 0x0047 || m == 0x001C || m == 0x0086 || m == 0x0006 || m == 0x0281 || m == 0x0282 || m == 0x0007;

        private static string messageName(uint m)
        {
            switch (m)
            {
                case 0x0046: return "WM_WINDOWPOSCHANGING";
                case 0x0047: return "WM_WINDOWPOSCHANGED";
                case 0x001C: return "WM_ACTIVATEAPP";
                case 0x0086: return "WM_NCACTIVATE";
                case 0x0006: return "WM_ACTIVATE";
                case 0x0281: return "WM_IME_SETCONTEXT";
                case 0x0282: return "WM_IME_NOTIFY";
                case 0x0007: return "WM_SETFOCUS";
                case 0x0000: return "WM_NULL";
                case 0x000D: return "WM_GETTEXT";
                case 0x000E: return "WM_GETTEXTLENGTH";
                case 0x003D: return "WM_GETOBJECT";
                case 0x007F: return "WM_GETICON";
                default: return "0x" + m.ToString("X4");
            }
        }

        private static IntPtr ownerProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp)
        {
            if (hwnd == gameWindow)
            {
                if (msg == WM_APP + 1)
                {
                    ownerSequence();
                    return IntPtr.Zero;
                }
                if (msg == WM_APP + 2)
                {
                    while (true)
                    {
                        Action a;
                        lock (ownerQueue)
                        {
                            if (ownerQueue.Count == 0) break;
                            a = ownerQueue.Dequeue();
                        }
                        a();
                    }
                    return IntPtr.Zero;
                }
                if (counting && isActivationMessage(msg))
                {
                    bool sent = InSendMessage();
                    if (sent) sentActivation++; else postedActivation++;
                    lock (ownerLog)
                        if (ownerLog.Count < 40)
                            ownerLog.Add(messageName(msg) + (sent ? "(sent," : "(queued,") + phase + ")");
                }
            }
            return DefWindowProc(hwnd, msg, wp, lp);
        }

        private static void sampleQueue()
        {
            // Read first: a thread that ends between the two reads counts as alive,
            // which is the stricter reading.
            bool alive = overlayThread != null && overlayThread.IsAlive;
            if (((GetQueueStatus(QS_SENDMESSAGE) >> 16) & QS_SENDMESSAGE) == 0)
                return;
            if (!sentSeen && shutdownAt >= 0)
                sentSeenAt = Clock.ElapsedMilliseconds - shutdownAt;
            sentSeen = true;
            if (alive)
                sentSeenWhileAlive = true;
        }

        // WH_CALLWNDPROC on the stand-in's thread: wParam is zero for a message that
        // another thread sent. lParam points at a CWPSTRUCT (lParam, wParam, message,
        // hwnd). Posted messages do not pass here.
        private static IntPtr onCallWnd(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (code >= 0 && counting && wParam == IntPtr.Zero && lParam != IntPtr.Zero)
                {
                    uint message = (uint)Marshal.ReadInt32(lParam, 2 * IntPtr.Size);
                    IntPtr target = Marshal.ReadIntPtr(lParam, 3 * IntPtr.Size);
                    foreignSent++;
                    string to = "the game window";
                    if (target != gameWindow)
                    {
                        var cls = new StringBuilder(64);
                        GetClassName(target, cls, 64);
                        to = "a '" + cls + "' window";
                    }
                    string what = messageName(message) + " to " + to;
                    lock (foreignSentCount)
                    {
                        if (foreignSentCount.TryGetValue(what, out int n))
                            foreignSentCount[what] = n + 1;
                        else if (foreignSentOrder.Count < 16)
                        {
                            foreignSentOrder.Add(what);
                            foreignSentCount[what] = 1;
                        }
                    }
                }
            }
            catch
            {
            }
            return CallNextHookEx(callWndHookHandle, code, wParam, lParam);
        }

        private static void shutdownHost()
        {
            MethodInfo shutdown = hostType.GetMethod("Shutdown", BindingFlags.NonPublic | BindingFlags.Static);
            shutdown.Invoke(null, null);
        }

        // What the game's thread does from the quit on, inside its window procedure.
        private static void ownerSequence()
        {
            Scenario s = scenario;
            callWndHookHandle = SetWindowsHookEx(WH_CALLWNDPROC, callWndHook, IntPtr.Zero, GetCurrentThreadId());
            counting = true;
            if (s.Owner == "dispose-first" || s.Owner == "dispose-late")
            {
                // The consumer's OnDestroy ran first: its overlay is disposed while the
                // library has not heard of the quit yet.
                overlays[titles.FindIndex(t => t.StartsWith("SOB panel", StringComparison.Ordinal))].Dispose();
                if (s.Owner == "dispose-late")
                {
                    phase = "blocked";
                    long d0 = Clock.ElapsedMilliseconds;
                    while (Clock.ElapsedMilliseconds - d0 < 300)
                    {
                        sampleQueue();
                        Thread.Sleep(1);
                    }
                }
            }
            if (s.Owner == "ops-blocked" || s.Owner == "calls-blocked")
            {
                // No quit here: the stand-in only stops dispatching, while the test thread makes calls.
                phase = "blocked";
                long b0 = Clock.ElapsedMilliseconds;
                while (!opsDone && Clock.ElapsedMilliseconds - b0 < 6000)
                {
                    sampleQueue();
                    Thread.Sleep(1);
                }
                sampleQueue();
                phase = "drain";
                pumpFor(300);
                ownerDone = true;
                return;
            }
            bool pumping = s.Owner == "pumping";
            phase = pumping ? "pumping" : "blocked";
            shutdownAt = Clock.ElapsedMilliseconds;
            shutdownHost();
            Say("Shutdown() called by the stand-in game thread, phase " + phase);

            if (pumping)
            {
                long t0 = Clock.ElapsedMilliseconds;
                while (overlayThread.IsAlive && Clock.ElapsedMilliseconds - t0 < 5000)
                {
                    pumpNow();
                    Thread.Sleep(1);
                }
                if (!overlayThread.IsAlive)
                {
                    endedAt = Clock.ElapsedMilliseconds;
                    endedWhile = "pumping";
                    Say("overlay thread ended " + (endedAt - shutdownAt) + " ms after Shutdown(), stand-in pumping");
                }
                pumpFor(400);
                windowsAfter150 = windowsAfter400 = countWindows();
                phase = "drain";
                pumpFor(100);
                ownerDone = true;
                return;
            }

            // Blocked: no message of any kind is dispatched here. Thread.Join on a thread
            // without a message pump waits the way Mono's wait on a thread does; the
            // slices only look at the queue status, which dispatches nothing.
            long w0 = Clock.ElapsedMilliseconds;
            while (overlayThread.IsAlive && Clock.ElapsedMilliseconds - w0 < OwnerWaitMs)
            {
                sampleQueue();
                overlayThread.Join(1);
            }
            if (!overlayThread.IsAlive)
            {
                endedAt = Clock.ElapsedMilliseconds;
                endedWhile = "blocked";
                Say("overlay thread ended " + (endedAt - shutdownAt) + " ms after Shutdown(), stand-in still blocked");
                // What the input state of this thread names as capture window now that the overlay thread is gone.
                facts["captureAfterEnd"] = CaptureName(CaptureWindow(GetCurrentThreadId()));
                Say("capture window of the stand-in's thread after the overlay thread ended: " + facts["captureAfterEnd"]);
                // Still blocked: what is left of the windows, bounded time later.
                while (Clock.ElapsedMilliseconds - endedAt < 400)
                {
                    sampleQueue();
                    if (windowsAfter150 < 0 && Clock.ElapsedMilliseconds - endedAt >= 150)
                        windowsAfter150 = countWindows();
                    Thread.Sleep(1);
                }
                windowsAfter400 = countWindows();
                facts["captureAfter400"] = CaptureName(CaptureWindow(GetCurrentThreadId()));
                sampleQueue();
            }
            else
            {
                Say("the wait ran out after " + OwnerWaitMs + " ms: the overlay thread is still alive, sent-flag=" + sentSeen + "; the stand-in now dispatches");
                phase = "dispatching";
                long t0 = Clock.ElapsedMilliseconds;
                while (overlayThread.IsAlive && Clock.ElapsedMilliseconds - t0 < 8000)
                {
                    pumpNow();
                    Thread.Sleep(1);
                }
                endedAt = Clock.ElapsedMilliseconds;
                endedWhile = overlayThread.IsAlive ? "never" : "dispatching";
                if (!overlayThread.IsAlive)
                    Say("overlay thread ended " + (endedAt - shutdownAt) + " ms after Shutdown(), after the stand-in dispatched");
                pumpFor(400);
                windowsAfter150 = windowsAfter400 = countWindows();
            }
            // What reaches the stand-in once it dispatches again (a window destroyed with
            // the thread still sends nothing to it; anything sent in the block arrives now).
            phase = "drain";
            pumpFor(300);
            ownerDone = true;
        }

        // ------------------------------------------------------------------
        // native
        // ------------------------------------------------------------------

        private delegate IntPtr WndProcDelegate(IntPtr h, uint m, IntPtr w, IntPtr l);
        private delegate bool EnumProc(IntPtr h, IntPtr p);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int left, top, right, bottom; }

        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr h, int idx);
        [DllImport("user32.dll")] private static extern int GetWindowRgn(IntPtr h, IntPtr rgn);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int l, int t, int r, int b);

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct GUITHREADINFO
        {
            public int cbSize, flags;
            public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
            public int l, t, r, b;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm;
        }

        [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX c);
        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(uint ex, string cls, string nm, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
        [DllImport("user32.dll", EntryPoint = "PeekMessageW")] private static extern bool PeekMessage(out MSG m, IntPtr h, uint min, uint max, uint flags);
        [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG m);
        [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern IntPtr DispatchMessage(ref MSG m);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] private static extern uint GetQueueStatus(uint flags);
        [DllImport("user32.dll")] private static extern bool InSendMessage();
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, int cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint tid, ref GUITHREADINFO info);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        private const int WH_CALLWNDPROC = 4;
        [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint threadId);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string n);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint c);
        [StructLayout(LayoutKind.Sequential)]
        private struct TRACKMOUSEEVENT { public int cbSize; public uint dwFlags; public IntPtr hwndTrack; public uint dwHoverTime; }

        [DllImport("user32.dll")] private static extern IntPtr GetCursor();
        [DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr c);
        [DllImport("user32.dll", EntryPoint = "LoadCursorW")] private static extern IntPtr LoadCursor(IntPtr i, IntPtr n);
        [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr icon);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT e);
        [DllImport("user32.dll")] private static extern IntPtr GetCapture();
        [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr h);
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    }
}
