using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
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
// background thread. For SOB1 to SOB22 PASS means the overlay thread ended
// while the stand-in thread was not dispatching: they call Shutdown() only,
// never the quit's wait, so they keep guarding the thread's own teardown
// against an owner that never dispatches. A wait that runs out is the bug: the
// stand-in then dispatches (the bound a real game does not have) and the row
// records that the overlay thread only ended after it.
//
// SOB23 to SOB30 are about OverlayHost.WaitForEnd, the bounded wait the plugin
// makes after Shutdown(). The stand-in calls the library's own function from
// inside its window procedure. Their PASS has one exception to "the stand-in
// dispatches nothing": the wait's second stage may let the messages other
// threads SENT to the stand-in's thread through, and nothing else; the rows
// count every entry into the stand-in's window procedure, by sent and posted,
// and a posted message that was queued before the wait must be neither removed
// nor dispatched. The stand-in's thread is MTA and the rows assert it.
//
// Each scenario runs in a process of its own, because the host's "stopping"
// state is one way:
//
//   Probe.exe shutdown-owner-blocked                 the whole suite: starts itself once per
//                                                    scenario, one line per row, exit code =
//                                                    number of rows that failed or were
//                                                    not judged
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
            // For the counterproofs of SOB13: what else happens around the three calls.
            // other-process | other-thread | gave-up | uia-client (someone else sends
            // the owner a message) | overlay-waits (the overlay thread itself sends and
            // waits).
            public string Disturb = "";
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
            new Scenario { Id = "SOB18", Layout = "panel+hud", Active = "panel", Owner = "ops-blocked", Disturb = "other-process",
                Title = "counterproof for SOB13: the same three calls while another process asks the blocked owner for the length of its title and waits for the answer" },
            new Scenario { Id = "SOB19", Layout = "panel+hud", Active = "panel", Owner = "ops-blocked", Disturb = "overlay-waits",
                Title = "counterproof for SOB13: the same three calls, and then the overlay thread itself sends the blocked owner a message and waits" },
            new Scenario { Id = "SOB20", Layout = "panel+hud", Active = "panel", Owner = "ops-blocked", Disturb = "other-thread",
                Title = "counterproof for SOB13: the same three calls while another thread sends the blocked owner an application message and waits, and the owner sends itself one while it answers" },
            new Scenario { Id = "SOB21", Layout = "panel+hud", Active = "panel", Owner = "ops-blocked", Disturb = "gave-up",
                Title = "counterproof for SOB13: the same three calls after another process's send to the blocked owner ran into its own time limit" },
            new Scenario { Id = "SOB22", Layout = "panel+hud", Active = "panel", Owner = "ops-blocked", Disturb = "uia-client",
                Title = "counterproof for SOB13: the same three calls while a UI Automation client in another process asks for the blocked owner's element" },
            new Scenario { Id = "SOB10", Layout = "panel+hud", Active = "panel", Owner = "dispose-first", Judged = false,
                Title = "the consumer disposes the active panel, Shutdown follows at once" },
            new Scenario { Id = "SOB11", Layout = "panel+hud", Active = "panel", Owner = "dispose-late", Judged = false,
                Title = "the consumer disposes the active panel, Shutdown only 300 ms later" },
            // The quit's wait. Owner hs-*: the stand-in calls OverlayHost.WaitForEndAtQuit after Shutdown().
            new Scenario { Id = "SOB23", Layout = "panel+hud", Active = "panel", Owner = "hs-stuck",
                Title = "the consumer disposes the active panel, the stand-in blocks 300 ms, then Shutdown() and the wait (SOB11 with the wait)" },
            new Scenario { Id = "SOB24", Layout = "panel+hud", Active = "panel", Owner = "hs-nodeliver",
                Title = "counterproof for SOB23: the wait with a quiet stage as long as its bound, so nothing is delivered" },
            new Scenario { Id = "SOB25", Layout = "panel+hud", Active = "panel", Owner = "hs-healthy",
                Title = "nothing stuck (a panel active and a HUD): Shutdown() and the wait" },
            new Scenario { Id = "SOB26", Layout = "panel+hud", Active = "panel", Owner = "hs-pending",
                Title = "nothing stuck, and a message another thread sent to the stand-in's window is pending: Shutdown() and the wait" },
            new Scenario { Id = "SOB27", Layout = "panel+hud", Active = "panel", Owner = "hs-asleep",
                Title = "the overlay thread sleeps in a managed call that does not depend on the stand-in: Shutdown() and the wait" },
            new Scenario { Id = "SOB28", Layout = "", Active = "none", Owner = "hs-nothread",
                Title = "no overlay was ever created, so no overlay thread exists: Shutdown() and the wait" },
        };

        // Rows judged on the scenarios above. A row either has its own scenario
        // or is derived from the result of several.
        private const int WithinMs = 1500;     // an overlay thread that ends in this time was not held up
        private const int OwnerWaitMs = 3000;  // how long the stand-in waits before it dispatches
        private const int HealthyLimitMs = 3000;
        // SOB13: the three changes are on the window 7 to 17 ms after the calls, and the
        // overlay thread answers a posted call in a millisecond or two. A thread that
        // waits for the owner for longer than this limit shows in one of the two times.
        // A shorter wait shows in neither.
        private const int OverlayAnswerLimitMs = 500;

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
        // The probe's clock at the first sight of a pending sent message, whatever the scenario.
        private static long sentFirstSeenClock = -1;
        private static int sentActivation, postedActivation;
        // Every message another thread sent to a window of the stand-in's thread, of
        // this process or of another, read by a hook of that thread as the message is
        // delivered: how many, how many of them are what other programs ask a window
        // (isAskedByOthers) and how many are not. The second list is what the
        // stand-in's thread sent itself while it handled one of them.
        private static int foreignSent, foreignQuestions, foreignOthers, nestedSent;
        private static readonly List<string> nestedSentOrder = new List<string>();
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
            {
                if (args[i].StartsWith("scenario=", StringComparison.Ordinal))
                    only = args[i].Substring("scenario=".Length);
                else if (args[i].StartsWith("send=", StringComparison.Ordinal))
                {
                    // The counterproofs' stand-in for another program: one message to the
                    // stand-in game window of the scenario that started this process, sent
                    // with a time limit. send=<window>,<message>,<limit in ms>
                    string[] part = args[i].Substring("send=".Length).Split(',');
                    SendMessageTimeout(new IntPtr(long.Parse(part[0], CultureInfo.InvariantCulture)), uint.Parse(part[1], CultureInfo.InvariantCulture),
                        IntPtr.Zero, IntPtr.Zero, 0, uint.Parse(part[2], CultureInfo.InvariantCulture), out _);
                    Environment.Exit(0);
                }
                else if (args[i].StartsWith("uia=", StringComparison.Ordinal))
                {
                    // The counterproofs' accessibility client: asks UI Automation for the
                    // element of the stand-in game window and for its name, class and
                    // control type. uia=<window>
                    // The scenario may end, and its window with it, while a call is under way.
                    try
                    {
                        var automation = (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e")));
                        IUIAutomationElement element = automation.ElementFromHandle(
                            new IntPtr(long.Parse(args[i].Substring("uia=".Length), CultureInfo.InvariantCulture)));
                        element.GetCurrentPropertyValue(30005 /* UIA_NamePropertyId */);
                        element.GetCurrentPropertyValue(30012 /* UIA_ClassNamePropertyId */);
                        element.GetCurrentPropertyValue(30003 /* UIA_ControlTypePropertyId */);
                    }
                    catch (Exception)
                    {
                    }
                    Environment.Exit(0);
                }
            }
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
                        bad.Add(id + " a sent message reached or waited for the stand-in (" + r.Get("activationLog") + "; received from other threads: " + r.Get("foreignSentLog") + ")");
                }
                rows.Add(("SOB6", bad.Count == 0 ? "PASS" : "FAIL",
                    "no sent message waited for the blocked stand-in while the overlay thread lived, and no activation message was delivered afterwards ("
                    + string.Join("; ", seen) + ")" + (bad.Count == 0 ? "" : " - " + string.Join("; ", bad))));
            }

            rows.Add(HealthyRow(res("SOB7")));
            rows.Add(NormalDisposeRow(res("SOB8")));
            rows.Add(OpsRow(res("SOB13")));
            // SOB18, SOB20 and SOB22 are judged on the message each one staged, by name:
            // on a desktop where another program asks windows things, that program's
            // messages may be in the same run and must not stand in for the staged one.
            // SOB19 is judged on the overlay thread not running the posted call, SOB21
            // on nothing having been delivered.
            rows.Add(CounterRow(res("SOB18"), "PASS",
                r => r.Get("sentSeen") == "True" && fromOthers(r).Contains("WM_GETTEXTLENGTH to the game window (the sender waits)")
                    && r.Num("foreignOthers") == 0 && r.Get("overlayAnswered") == "True",
                "what another program asks a window is named and does not fail the row"));
            rows.Add(CounterRow(res("SOB19"), "FAIL", r => r.Get("overlayAnswered") == "False",
                "an overlay thread that waits for the owner fails the row"));
            rows.Add(CounterRow(res("SOB20"), "INCONCLUSIVE",
                r => r.Get("sentSeen") == "True" && fromOthers(r).Contains("0x804D to the game window (the sender waits) x1")
                    && sentItself(r).Contains("0x804E to the game window x1") && !fromOthers(r).Contains("0x804E")
                    && r.Get("overlayAnswered") == "True",
                "a waiting message that no other program asks a window is not passed over, and what the owner sent itself while answering is not counted as another's"));
            // Nothing may have been delivered here. When another program's messages
            // arrived in the same run, what the row read is not the staged case.
            rows.Add(CounterRow(res("SOB21"), "INCONCLUSIVE", r => r.Get("sentSeen") == "True" && r.Num("foreignSent") == 0,
                "a message that waited and was never delivered leaves the row not judged",
                r => r.Num("foreignSent") > 0
                    ? "messages from other threads were delivered in this run, so a wait of which nothing is delivered is not what the row read"
                    : null));
            rows.Add(CounterRow(res("SOB22"), "PASS",
                r => r.Get("sentSeen") == "True" && fromOthers(r).Contains("WM_GETOBJECT to the game window (the sender waits)")
                    && r.Num("foreignOthers") == 0 && r.Get("overlayAnswered") == "True",
                "what an accessibility client sends is named and does not fail the row"));
            rows.Add(CallsRow(res("SOB14")));
            rows.Add(CopyRow(res("SOB15")));
            rows.Add(CaptureRow(res("SOB16")));
            rows.Add(DescribeRow(res("SOB17")));

            rows.Add(StuckRow(res("SOB23"), res("SOB11")));
            rows.Add(NoDeliveryRow(res("SOB24")));
            rows.Add(QuietRow(res("SOB25")));
            rows.Add(QuietRow(res("SOB26")));
            rows.Add(AsleepRow(res("SOB27")));
            rows.Add(NoThreadRow(res("SOB28")));
            rows.Add(AgainRow(res("SOB23"), res("SOB25"), res("SOB27"), res("SOB28")));
            rows.Add(MarkerRow(res("SOB23"), res("SOB25"), res("SOB26")));

            Console.WriteLine();
            int failed = 0, notJudged = 0;
            foreach (var row in rows)
            {
                if (row.verdict == "INCONCLUSIVE")
                    notJudged++;
                else if (row.verdict != "PASS")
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
                    : "invalid (" + r.Get("reason") + ")") + " (no handshake called; not judged: the plugin's quit signal is not in the probe)");
            }
            Console.WriteLine();
            Console.WriteLine("shutdown-owner-blocked: " + rows.Count + " rows, " + failed + " failed"
                + (notJudged == 0 ? "" : ", " + notJudged + " inconclusive"));
            return failed + notJudged;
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

        // A counterproof passes when SOB13's reading of the disturbed run is the one
        // named, and for the reason the disturbance is about. notStaged names a run
        // in which the staged case was not what happened; such a run judges nothing,
        // whatever SOB13's reading of it is (the reading stays in the row's text).
        private static (string id, string verdict, string text) CounterRow(ChildResult r, string expected, Func<ChildResult, bool> reason, string shows,
            Func<ChildResult, string> notStaged = null)
        {
            if (!r.Valid)
                return (r.S.Id, "INVALID", r.S.Title + ": " + (r.NoResult ? "no result" : r.Get("reason")));
            var inner = OpsRow(r);
            string detail = " [" + inner.text.Substring(inner.text.IndexOf("): ", StringComparison.Ordinal) + 3) + "]";
            string spoiled = notStaged?.Invoke(r);
            if (spoiled != null)
                return (r.S.Id, "INCONCLUSIVE", r.S.Title + ": " + spoiled + detail);
            bool pass = inner.verdict == expected && reason(r);
            return (r.S.Id, pass ? "PASS" : "FAIL", r.S.Title + ": SOB13's reading of this run is " + inner.verdict + " (expected " + expected + ": " + shows
                + ")" + detail);
        }

        // The two halves of foreignLog's text: what other threads sent, and what the
        // stand-in's thread sent itself while it handled that.
        private const string SentItselfMark = "; handling them the stand-in's thread sent itself ";

        private static string fromOthers(ChildResult r)
        {
            string log = r.Get("foreignSentLog");
            int cut = log.IndexOf(SentItselfMark, StringComparison.Ordinal);
            return cut < 0 ? log : log.Substring(0, cut);
        }

        private static string sentItself(ChildResult r)
        {
            string log = r.Get("foreignSentLog");
            int cut = log.IndexOf(SentItselfMark, StringComparison.Ordinal);
            return cut < 0 ? "" : log.Substring(cut + SentItselfMark.Length);
        }

        // What the row is about is this process: the three changes reach the window
        // and the overlay thread runs a posted call while the stand-in does not
        // dispatch. Both are read directly. A sent message that waits for the
        // stand-in meanwhile used to fail the row, and on a desktop where another
        // program asks windows things it is not this process's. The hook cannot say
        // who sent a message, only that another thread did, so the row goes by the
        // overlay thread itself: the three changes are on the window within the
        // limit, and the thread runs a posted call at once. A thread that sent and
        // still waits cannot run it. With that established, what other programs ask
        // a window (isAskedByOthers) is named once the stand-in dispatches, and the
        // row passes. Any other message from another thread, or a wait of which
        // nothing was delivered, leaves the row not judged. What the row cannot
        // see: a wait of the overlay thread that is shorter than the limit and
        // whose message is one of those kinds, or was never delivered while such
        // messages of another program were.
        private static (string id, string verdict, string text) OpsRow(ChildResult r)
        {
            string head = r.S.Title;
            if (!r.Valid)
                return (r.S.Id, "INVALID", head + ": " + (r.NoResult ? "no result" : r.Get("reason")));
            bool applied = r.Get("boundsApplied") == "True" && r.Get("shapeApplied") == "True" && r.Get("clickThroughApplied") == "True"
                && r.Get("threadAlive") == "True";
            bool waited = r.Get("sentSeen") == "True";
            string answered = r.Get("overlayAnswered");
            // A build without OverlayHost.Post cannot be asked: the row then stands on
            // no message having waited at all, as it did before.
            bool free = (answered == "True" && r.Num("overlayAnswerMs") <= OverlayAnswerLimitMs) || (answered == "n/a" && !waited);
            // The changes themselves must not have taken long either: a wait inside one
            // of the three calls that is over before the posted call is measured shows here.
            bool quick = r.Num("opsMs") <= OverlayAnswerLimitMs;
            long questions = r.Num("foreignQuestions"), others = r.Num("foreignOthers");
            string verdict = !applied || !quick || !free || r.Num("sentActivation") != 0 ? "FAIL"
                : waited && (others > 0 || questions <= 0) ? "INCONCLUSIVE"
                : "PASS";
            string freeText = answered == "n/a"
                ? "the overlay thread could not be asked (no OverlayHost.Post in this build)"
                : "the overlay thread ran a posted call while the owner still did not dispatch=" + answered
                    + (answered == "True" ? " (" + r.Get("overlayAnswerMs") + " ms)" : "");
            long from = r.Num("sentSeenFromCallsMs");
            string waitedText = !waited ? ""
                : " (first seen " + Math.Abs(from) + " ms " + (from < 0 ? "before" : "after")
                    + " the three calls began; received from other threads once the owner dispatched: " + r.Get("foreignSentLog")
                    + (verdict == "PASS" ? "; only what other programs ask a window, and the overlay thread was not held meanwhile"
                        : verdict != "INCONCLUSIVE" ? ""
                        : others > 0 ? "; not only what other programs ask a window, and nothing says who sent the rest"
                        : "; nothing was delivered that says what waited") + ")";
            return (r.S.Id, verdict, head + " (active=" + r.Get("activeIs") + "): bounds applied=" + r.Get("boundsApplied")
                + " shape applied=" + r.Get("shapeApplied") + " click-through applied=" + r.Get("clickThroughApplied")
                + " (" + r.Get("opsMs") + " ms), " + freeText + ", a sent message waited for the owner=" + r.Get("sentSeen") + waitedText
                + ", sent activation messages=" + r.Get("sentActivation"));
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

        // ------------------------------------------------------------------
        // rows SOB23 to SOB30: the quit's wait (see the comment at the machinery)
        // ------------------------------------------------------------------

        private const int QuietCallLimitMs = 500;   // a wait that ends in its quiet stage takes 20 to 60 ms
        private const int BoundSlackMs = 250;       // how far the in-run counterproof (SOB24) may lie from its 1000 ms
        private const int BoundOverMs = 150;        // how far past the bound a wait may return (the library overshoots by 4 to 6 ms)
        private const int DeliverLimitMs = 400;     // stage 2 frees a stuck thread in about 20 ms; a slow poll would take far longer
        private const int ReturnAtOnceMs = 50;      // a call that finds nothing to wait for

        private static long entries(ChildResult r) => r.Num("entriesSent") + r.Num("entriesPosted");

        private static string waitText(ChildResult r) =>
            r.Get("result") + " after " + r.Get("waitMs") + " ms (" + r.Get("sinceShutdownMs") + " ms after Shutdown()), "
            + r.Get("wakeups") + " wake-ups for a message, thread alive at return=" + r.Get("aliveAfter") + ", entries into the stand-in's window procedure: "
            + r.Num("entriesSent") + " sent / " + r.Num("entriesPosted") + " posted [" + r.Get("entryLog") + "]";

        // The first test of every row: the build has the function, the scenario ran, the stand-in was MTA.
        private static (string id, string verdict, string text)? hsGate(ChildResult r)
        {
            if (!r.Valid)
                return NoResult(r);
            if (r.Get("standInApartment") != "MTA")
                return (r.S.Id, "INVALID", r.S.Title + ": the stand-in's thread is " + r.Get("standInApartment") + ", not MTA");
            // The rows read the library's own times; a constant moved out of its range would make them judge nothing.
            long bound = r.Num("bound"), quiet = r.Num("quiet");
            if (bound < 1000 || bound > 3000 || quiet < 150 || quiet > 500)
                return (r.S.Id, "FAIL", r.S.Title + ": the library's bound is " + bound + " ms and its quiet stage " + quiet
                    + " ms; the rows expect a bound of 1000 to 3000 ms and a quiet stage of 150 to 500 ms (a healthy teardown takes 15 to 105 ms)");
            return null;
        }

        // SOB23: the situation of SOB11 with the wait. SOB11 is the control: without the wait it hangs.
        private static (string id, string verdict, string text) StuckRow(ChildResult r, ChildResult control)
        {
            var gate = hsGate(r);
            if (gate != null)
                return gate.Value;
            bool hung = control.Valid && control.Get("endedWhile") != "blocked" && control.Num("endedMs") >= 2800;
            if (!hung)
                return (r.S.Id, "INCONCLUSIVE", r.S.Title + ": the control SOB11 did not hang in this suite (" + (control.Valid ? control.Get("endedWhile") + " after " + control.Num("endedMs") + " ms" : "invalid")
                    + "), so the situation this row is about did not arise");
            if (r.Get("stuckBefore") != "True")
                return (r.S.Id, "INCONCLUSIVE", r.S.Title + ": the overlay thread was not stuck before Shutdown() (a call posted to it ran, or the panel's window was gone, or the thread had ended)");
            bool dead = r.Get("aliveAfter") == "False";
            if (dead && r.Get("result") != "EndedWhileDelivering" && entries(r) == 0)
                return (r.S.Id, "INCONCLUSIVE", r.S.Title + ": the thread ended without a message being delivered, so nothing was stuck: " + waitText(r));
            bool nestedOk = r.Get("nestedResult") == "Repeated" && double.Parse(r.Get("nestedMs"), CultureInfo.InvariantCulture) < ReturnAtOnceMs;
            bool pass = dead && r.Get("result") == "EndedWhileDelivering" && r.Num("sinceShutdownMs") <= r.Num("quiet") + DeliverLimitMs && nestedOk
                && r.Num("entriesSent") >= 1 && r.Num("entriesPosted") == 0 && r.Num("entriesUnlisted") == 0
                && r.Get("markerPending") == "True" && r.Num("markerDuring") == 0 && r.Num("windowsAfter150") == 0;
            return (r.S.Id, pass ? "PASS" : "FAIL", r.S.Title + ": " + waitText(r) + "; unlisted entries=" + r.Num("entriesUnlisted")
                + ", marker still queued=" + r.Get("markerPending") + " and dispatched " + r.Num("markerDuring") + " times during the wait, windows left at return/+150 ms="
                + r.Get("windowsAtReturn") + "/" + r.Get("windowsAfter150") + ", a call made from inside the first delivered message gave " + r.Get("nestedResult")
                + " after " + r.Get("nestedMs") + " ms; SOB11 without the wait hung " + control.Num("endedMs") + " ms");
        }

        // SOB24: the same library function with a quiet stage as long as its bound: nothing is delivered, the thread stays stuck.
        private static (string id, string verdict, string text) NoDeliveryRow(ChildResult r)
        {
            var gate = hsGate(r);
            if (gate != null)
                return gate.Value;
            if (r.Get("stuckBefore") != "True")
                return (r.S.Id, "INCONCLUSIVE", r.S.Title + ": the overlay thread was not stuck before Shutdown()");
            double ms = double.Parse(r.Get("waitMs"), CultureInfo.InvariantCulture);
            bool pass = r.Get("result") == "GaveUp" && Math.Abs(ms - 1000) <= BoundSlackMs && r.Get("aliveAfter") == "True" && entries(r) == 0;
            return (r.S.Id, pass ? "PASS" : "FAIL", r.S.Title + ": " + waitText(r)
                + (r.Get("endedAfterDispatch") == "" ? "" : "; once the stand-in dispatched the thread ended after " + r.Get("endedAfterDispatchMs") + " ms (ended=" + r.Get("endedAfterDispatch") + ")"));
        }

        // SOB25 and SOB26: nothing is stuck, the thread ends in the quiet stage, nothing is delivered.
        private static (string id, string verdict, string text) QuietRow(ChildResult r)
        {
            var gate = hsGate(r);
            if (gate != null)
                return gate.Value;
            if (r.Get("result") == "EndedWhileDelivering")
            {
                // Stage 2 only starts once the quiet stage is over. One that ran earlier is a quiet stage that is too short.
                if (double.Parse(r.Get("waitMs"), CultureInfo.InvariantCulture) < r.Num("quiet"))
                    return (r.S.Id, "FAIL", r.S.Title + ": messages were let through before the quiet stage of " + r.Get("quiet") + " ms was over: " + waitText(r));
                return (r.S.Id, "INCONCLUSIVE", r.S.Title + ": the teardown took longer than the quiet stage, so stage 2 ran: " + waitText(r));
            }
            bool pass = r.Get("aliveAfter") == "False" && r.Get("result") == "EndedQuietly" && r.Num("sinceShutdownMs") <= QuietCallLimitMs
                && entries(r) == 0;
            string pending = "";
            if (r.S.Owner == "hs-healthy")
            {
                // A call made on the overlay thread itself must not wait on itself.
                pass = pass && r.Get("onThreadResult") == "OnOverlayThread";
                pending = "; a call made on the overlay thread itself gave " + r.Get("onThreadResult") + " (after " + r.Get("onThreadMs") + " ms)";
            }
            if (r.S.Owner == "hs-pending")
            {
                bool later = r.Num("pendingDuring") == 0 && r.Num("pendingAfterPump") >= 1;
                pass = pass && later;
                pending += "; the other thread's message was delivered " + r.Num("pendingDuring") + " times during the wait and " + r.Num("pendingAfterPump") + " times once the stand-in dispatched";
            }
            return (r.S.Id, pass ? "PASS" : "FAIL", r.S.Title + ": " + waitText(r) + pending);
        }

        // SOB27: a thread that sleeps; the bound is honoured and reported.
        private static (string id, string verdict, string text) AsleepRow(ChildResult r)
        {
            var gate = hsGate(r);
            if (gate != null)
                return gate.Value;
            long bound = r.Num("bound");
            double ms = double.Parse(r.Get("waitMs"), CultureInfo.InvariantCulture);
            bool pass = bound > 0 && r.Get("result") == "GaveUp" && ms >= bound - 50 && ms <= bound + BoundOverMs
                && r.Get("aliveAfter") == "True" && r.Num("entriesPosted") == 0;
            return (r.S.Id, pass ? "PASS" : "FAIL", r.S.Title + " (bound " + bound + " ms): " + waitText(r) + "; the thread ended by itself " + r.Get("endedAfterReturnMs")
                + " ms later (ended=" + r.Get("endedByItself") + ", reported, not judged)");
        }

        // SOB28: no overlay thread yet.
        private static (string id, string verdict, string text) NoThreadRow(ChildResult r)
        {
            var gate = hsGate(r);
            if (gate != null)
                return gate.Value;
            double ms = double.Parse(r.Get("waitMs"), CultureInfo.InvariantCulture);
            bool pass = r.Get("result") == "NotStarted" && ms < ReturnAtOnceMs && entries(r) == 0;
            return (r.S.Id, pass ? "PASS" : "FAIL", r.S.Title + ": " + waitText(r));
        }

        // SOB29, read off SOB23, SOB25, SOB27 and SOB28: a second and a third call.
        private static (string id, string verdict, string text) AgainRow(ChildResult stuck, ChildResult healthy, ChildResult asleep, ChildResult none)
        {
            const string id = "SOB29";
            const string title = "a second and a third call of the wait, as OnDestroy makes them after Application.quitting";
            foreach (ChildResult source in new[] { stuck, healthy, asleep, none })
            {
                var gate = hsGate(source);
                if (gate != null)
                    return (id, gate.Value.verdict, title + ": " + source.S.Id + " gave no reading (" + gate.Value.text + ")");
            }
            long bound = asleep.Num("bound");
            double firstAsleep = double.Parse(asleep.Get("waitMs"), CultureInfo.InvariantCulture);
            double againAsleep = double.Parse(asleep.Get("againMs"), CultureInfo.InvariantCulture);
            bool pass = true;
            var seen = new List<string>();
            foreach (var (source, names) in new[] { (stuck, "AlreadyEnded,AlreadyEnded"), (healthy, "AlreadyEnded,AlreadyEnded"), (none, "NotStarted,NotStarted") })
            {
                double again = double.Parse(source.Get("againMs"), CultureInfo.InvariantCulture);
                seen.Add(source.S.Id + " " + source.Get("againResults") + " in " + F1(again) + " ms, " + source.Num("againEntries") + " entries");
                pass &= again < ReturnAtOnceMs && source.Num("againEntries") == 0 && source.Get("againResults") == names;
            }
            seen.Add(asleep.S.Id + " " + asleep.Get("againResults") + " in " + F1(againAsleep) + " ms after a first call of " + F1(firstAsleep) + " ms, "
                + asleep.Num("againEntries") + " entries, together " + F1(firstAsleep + againAsleep) + " ms (bound " + bound + " ms)");
            pass &= bound > 0 && firstAsleep + againAsleep <= bound + BoundOverMs && asleep.Get("againResults") == "Repeated,Repeated";
            return (id, pass ? "PASS" : "FAIL", title + ": after the end both return within " + ReturnAtOnceMs + " ms without an entry; against the sleeping thread the calls together take at most the bound plus "
                + BoundOverMs + " ms (" + string.Join("; ", seen) + ")");
        }

        // SOB30, read off SOB23, SOB25 and SOB26: the posted marker.
        private static (string id, string verdict, string text) MarkerRow(ChildResult stuck, ChildResult healthy, ChildResult pending)
        {
            const string id = "SOB30";
            const string title = "a posted marker message in the stand-in's queue during the wait";
            bool pass = true;
            var seen = new List<string>();
            foreach (ChildResult source in new[] { stuck, healthy, pending })
            {
                var gate = hsGate(source);
                if (gate != null)
                    return (id, gate.Value.verdict, title + ": " + source.S.Id + " gave no reading (" + gate.Value.text + ")");
                seen.Add(source.S.Id + " pending=" + source.Get("markerPending") + " dispatched during=" + source.Num("markerDuring") + " after a later pump=" + source.Num("markerAfterPump"));
                pass &= source.Get("markerPending") == "True" && source.Num("markerDuring") == 0 && source.Num("markerAfterPump") == 1;
            }
            return (id, pass ? "PASS" : "FAIL", title + ": still queued after the wait, dispatched 0 times during it and once after a later pump (" + string.Join("; ", seen) + ")");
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
                // Also the end of the redirected output, which a process the scenario
                // started may still hold open: with a bound.
                using (var limit = new CancellationTokenSource(15000))
                {
                    try { child.WaitForExitAsync(limit.Token).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { }
                }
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

            if (isHandshakeScenario(s))
            {
                // A build without the function cannot be judged by these rows.
                if (waitMethod() == null || waitAtQuitMethod() == null || hostConstant("EndBoundMilliseconds") <= 0)
                    Inconclusive("this build has no OverlayHost.WaitForEnd");
                if (standInApartment != "MTA")
                    Invalid("the stand-in's thread is " + standInApartment + ", not MTA");
            }
            if (s.Layout.Length == 0)
            {
                FieldInfo noThread = hostType.GetField("thread", BindingFlags.NonPublic | BindingFlags.Static);
                if (noThread.GetValue(null) != null)
                    Invalid("the overlay thread exists before the first overlay");
                runHandshake(s);
                return;
            }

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
            if (isHandshakeScenario(s))
            {
                runHandshake(s);
                return;
            }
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

        // ------------------------------------------------------------------
        // the quit's wait (OverlayHost.WaitForEnd), SOB23 to SOB30
        // ------------------------------------------------------------------
        //
        // The stand-in calls the library's wait from inside its window procedure,
        // where the game's thread calls it from, and the probe counts every entry
        // into that procedure while the wait runs: whether it came as a sent or a
        // posted message, and its name. Only the game window counts; messages to
        // the IME windows of the thread are in the hook's list, which stays a second
        // reading. The stand-in's thread is MTA and the scenarios assert it: on an
        // STA thread the runtime's Thread.Join delivers sent messages by itself
        // (measured), which would free the stuck thread without the library doing
        // anything.

        private static volatile bool waiting;
        private static int entriesSent, entriesPosted, entriesUnlisted, markerDispatched, pendingDelivered;
        private static readonly List<string> entryLog = new List<string>();
        private static volatile bool stuckProbeRan;
        private static volatile string standInApartment = "?";
        private static volatile bool nestedWanted;
        private static int nestedDone;
        private static volatile string nestedResult = "none";
        private static double nestedMs = -1;
        private static volatile string onThreadResult = "none";
        private static volatile bool onThreadDone;

        private static bool isHandshakeScenario(Scenario s) => s.Owner.StartsWith("hs-", StringComparison.Ordinal);

        private static MethodInfo waitMethod() =>
            hostType.GetMethod("WaitForEnd", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(int), typeof(int), typeof(int).MakeByRefType() }, null);

        private static MethodInfo waitAtQuitMethod() =>
            hostType.GetMethod("WaitForEndAtQuit", BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);

        private static int hostConstant(string name)
        {
            FieldInfo f = hostType.GetField(name, BindingFlags.NonPublic | BindingFlags.Static);
            return f == null ? -1 : Convert.ToInt32(f.GetRawConstantValue(), CultureInfo.InvariantCulture);
        }

        // A value that is no outcome, so a call that threw (the library swallows it) cannot read as the last one's.
        private static void resetLastEndWait()
        {
            FieldInfo f = hostType.GetField("LastEndWait", BindingFlags.NonPublic | BindingFlags.Static);
            f.SetValue(null, Enum.ToObject(f.FieldType, 99));
        }

        private static string lastEndWait() =>
            hostType.GetField("LastEndWait", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null).ToString();

        private static int lastEndWaitDeliveries() =>
            Convert.ToInt32(hostType.GetField("LastEndWaitDeliveries", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null), CultureInfo.InvariantCulture);

        // One call of the quit's wait as the plugin makes it, timed by the probe's own clock.
        private static string callWaitAtQuit(out double ms, out int wakeups)
        {
            resetLastEndWait();
            long t0 = Stopwatch.GetTimestamp();
            waiting = true;
            waitAtQuitMethod().Invoke(null, null);
            waiting = false;
            ms = MsOf(Stopwatch.GetTimestamp() - t0);
            wakeups = lastEndWaitDeliveries();
            return lastEndWait();
        }

        // The parent side of SOB23 to SOB30: the stand-in runs the sequence, this thread collects.
        private static void runHandshake(Scenario s)
        {
            if (s.Layout.Length > 0)
                checkPrecondition(s);
            PostMessage(gameWindow, WM_APP + 1, IntPtr.Zero, IntPtr.Zero);
            long start = Clock.ElapsedMilliseconds;
            while (!ownerDone && Clock.ElapsedMilliseconds - start < 25000)
                Thread.Sleep(5);
            if (!ownerDone)
                Invalid("the stand-in game thread did not finish its sequence");
            facts["foreignSent"] = foreignSent.ToString(CultureInfo.InvariantCulture);
            facts["foreignSentLog"] = foreignLog();
            lock (entryLog)
                facts["entryLog"] = entryLog.Count == 0 ? "none" : string.Join(",", entryLog);
            Say("RESULT " + string.Join(" ", facts.Select(kv => kv.Key + "=" + kv.Value)));
            Finish("OK", "");
        }

        // What the game's thread does at the quit in these scenarios, inside its window procedure.
        private static void handshakeSequence(Scenario s)
        {
            MethodInfo post = hostType.GetMethod("Post", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Action) }, null);
            int bound = hostConstant("EndBoundMilliseconds");
            IntPtr panelWindow = s.Layout.Length > 0 ? WindowByTitle("SOB panel") : IntPtr.Zero;
            facts["scenario"] = s.Owner;
            facts["bound"] = bound.ToString(CultureInfo.InvariantCulture);
            facts["quiet"] = hostConstant("EndQuietMilliseconds").ToString(CultureInfo.InvariantCulture);
            facts["standInApartment"] = standInApartment;
            if (s.Owner == "hs-stuck" || s.Owner == "hs-nodeliver")
            {
                // The consumer disposes the active panel while the host is not stopping yet:
                // the overlay thread destroys it at once, and that waits for this thread.
                overlays[titles.FindIndex(t => t.StartsWith("SOB panel", StringComparison.Ordinal))].Dispose();
                phase = "blocked";
                long d0 = Clock.ElapsedMilliseconds;
                while (Clock.ElapsedMilliseconds - d0 < 300) { sampleQueue(); Thread.Sleep(1); }
                // Stuck means: a call posted now does not run, the panel's window still exists, the thread lives.
                post.Invoke(null, new object[] { (Action)(() => stuckProbeRan = true) });
                long d1 = Clock.ElapsedMilliseconds;
                while (Clock.ElapsedMilliseconds - d1 < 150) { sampleQueue(); Thread.Sleep(1); }
                facts["stuckBefore"] = (!stuckProbeRan && IsWindow(panelWindow) && overlayThread.IsAlive).ToString();
            }
            else if (s.Owner == "hs-asleep")
            {
                // Nothing that depends on this thread: the overlay thread sleeps in a managed call,
                // posted before Shutdown() because Post() refuses once the host is stopping.
                int sleepMs = bound + 2000;
                post.Invoke(null, new object[] { (Action)(() => Thread.Sleep(sleepMs)) });
                long d0 = Clock.ElapsedMilliseconds;
                while (Clock.ElapsedMilliseconds - d0 < 100) { sampleQueue(); Thread.Sleep(1); }
            }
            if (s.Owner == "hs-healthy")
            {
                // The wait called ON the overlay thread must refuse (a join on oneself never returns).
                // Short times, so a build without the refusal does not hold the thread for long.
                long o0 = Clock.ElapsedMilliseconds;
                post.Invoke(null, new object[] { (Action)(() =>
                {
                    try { onThreadResult = waitMethod().Invoke(null, new object[] { 50, 100, 0 }).ToString(); }
                    catch (Exception ex) { onThreadResult = "threw " + ex.GetType().Name; }
                    onThreadDone = true;
                }) });
                SpinUntil(() => { sampleQueue(); return onThreadDone; }, 3000);
                facts["onThreadResult"] = onThreadDone ? onThreadResult : "none";
                facts["onThreadMs"] = (Clock.ElapsedMilliseconds - o0).ToString(CultureInfo.InvariantCulture);
            }
            nestedWanted = s.Owner == "hs-stuck";
            // A posted message that nothing may remove or dispatch during the wait.
            PostMessage(gameWindow, WM_APP + 3, IntPtr.Zero, IntPtr.Zero);
            phase = "blocked";
            if (s.Owner == "hs-pending")
            {
                // Another thread's message, sent and waiting before Shutdown(): the quiet stage must leave it alone.
                new Thread(() => SendMessageTimeout(gameWindow, WM_APP + 79, IntPtr.Zero, IntPtr.Zero, 0, 8000, out _)) { IsBackground = true }.Start();
                bool staged = SpinUntil(() => { sampleQueue(); return sentSeen; }, 2000);
                facts["pendingStaged"] = staged.ToString();
                if (!staged)
                    Invalid("the other thread's message did not arrive");
            }
            shutdownAt = Clock.ElapsedMilliseconds;
            shutdownHost();

            string result;
            double ms;
            int wakeups = 0;
            long t0 = Stopwatch.GetTimestamp();
            if (s.Owner == "hs-nodeliver")
            {
                // The in-run counterproof: a quiet stage as long as the bound, so nothing is delivered.
                var args = new object[] { 1000, 1000, 0 };
                waiting = true;
                result = waitMethod().Invoke(null, args).ToString();
                waiting = false;
                ms = MsOf(Stopwatch.GetTimestamp() - t0);
            }
            else
                result = callWaitAtQuit(out ms, out wakeups);
            long returnedAt = Clock.ElapsedMilliseconds;
            bool aliveAfter = overlayThread != null && overlayThread.IsAlive;
            facts["result"] = result;
            facts["waitMs"] = F1(ms);
            facts["sinceShutdownMs"] = (returnedAt - shutdownAt).ToString(CultureInfo.InvariantCulture);
            facts["wakeups"] = wakeups.ToString(CultureInfo.InvariantCulture);
            facts["aliveAfter"] = aliveAfter.ToString();
            facts["entriesSent"] = entriesSent.ToString(CultureInfo.InvariantCulture);
            facts["entriesPosted"] = entriesPosted.ToString(CultureInfo.InvariantCulture);
            facts["entriesUnlisted"] = entriesUnlisted.ToString(CultureInfo.InvariantCulture);
            facts["markerDuring"] = markerDispatched.ToString(CultureInfo.InvariantCulture);
            facts["pendingDuring"] = pendingDelivered.ToString(CultureInfo.InvariantCulture);
            facts["windowsAtReturn"] = countWindows().ToString(CultureInfo.InvariantCulture);
            nestedWanted = false;
            facts["nestedResult"] = nestedResult;
            facts["nestedMs"] = F1(nestedMs);

            // A second and a third call in a row, as OnDestroy makes them after Application.quitting.
            if (s.Owner != "hs-nodeliver")
            {
                int sentBefore = entriesSent, postedBefore = entriesPosted;
                string second = callWaitAtQuit(out double secondMs, out _);
                string third = callWaitAtQuit(out double thirdMs, out _);
                facts["againResults"] = second + "," + third;
                facts["againMs"] = F1(secondMs + thirdMs);
                facts["againEntries"] = ((entriesSent - sentBefore) + (entriesPosted - postedBefore)).ToString(CultureInfo.InvariantCulture);
            }

            if (s.Owner == "hs-asleep" && aliveAfter)
            {
                // Not judged: the sleeping thread ends by itself, the stand-in dispatching nothing.
                long j0 = Clock.ElapsedMilliseconds;
                bool ended = overlayThread.Join(8000);
                facts["endedAfterReturnMs"] = (Clock.ElapsedMilliseconds - j0).ToString(CultureInfo.InvariantCulture);
                facts["endedByItself"] = ended.ToString();
            }
            // Still blocked: what is left of the windows 150 ms after the wait returned.
            while (Clock.ElapsedMilliseconds - returnedAt < 150) { sampleQueue(); Thread.Sleep(1); }
            facts["windowsAfter150"] = countWindows().ToString(CultureInfo.InvariantCulture);

            // The marker must still be queued; PeekMessage without removal.
            facts["markerPending"] = PeekMessage(out MSG marker, gameWindow, WM_APP + 3, WM_APP + 3, 0 /* PM_NOREMOVE */).ToString();

            if (s.Owner == "hs-nodeliver" && aliveAfter)
            {
                // The thread is still stuck: the stand-in dispatches now, which is what frees it.
                phase = "dispatching";
                long p0 = Clock.ElapsedMilliseconds;
                while (overlayThread.IsAlive && Clock.ElapsedMilliseconds - p0 < 8000)
                {
                    pumpNow();
                    Thread.Sleep(1);
                }
                facts["endedAfterDispatchMs"] = (Clock.ElapsedMilliseconds - p0).ToString(CultureInfo.InvariantCulture);
                facts["endedAfterDispatch"] = (!overlayThread.IsAlive).ToString();
            }
            phase = "drain";
            pumpFor(300);
            facts["markerAfterPump"] = markerDispatched.ToString(CultureInfo.InvariantCulture);
            facts["pendingAfterPump"] = pendingDelivered.ToString(CultureInfo.InvariantCulture);
            ownerDone = true;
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
            facts["foreignSentLog"] = foreignLog();
            lock (ownerLog)
                facts["activationLog"] = ownerLog.Count == 0 ? "none" : string.Join(",", ownerLog);
            if (stagedCopy != IntPtr.Zero)
                facts["copyAlive"] = CursorChurnProbe.IconAlive(stagedCopy).ToString();
            Say("RESULT endedWhile=" + endedWhile + " endedMs=" + facts["endedMs"] + " windowsAfter150/400=" + windowsAfter150 + "/" + windowsAfter400
                + " sentSeen=" + sentSeen + " (while the overlay thread lived=" + sentSeenWhileAlive + ", first at " + sentSeenAt + " ms)"
                + " sentActivation=" + sentActivation + " postedActivation=" + postedActivation + " log=" + facts["activationLog"]
                + " received from other threads=" + foreignSent + " [" + facts["foreignSentLog"] + "]");
            Finish("OK", "");
        }

        private static volatile bool opsDone;
        // Until when the stand-in of the ops scenarios stays blocked at the latest (the probe's clock).
        private static long blockUntil;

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
            // The counterproofs: something else that waits for the stand-in, begun
            // before the calls so that it is pending when they are made.
            switch (scenario.Disturb)
            {
                case "other-process":
                    startSender(0x000E /* WM_GETTEXTLENGTH */, 8000);
                    if (!SpinUntil(() => sentSeen, 8000))
                        Invalid("the other process's message did not arrive");
                    break;
                case "other-thread":
                    new Thread(() => SendMessageTimeout(gameWindow, WM_APP + 77, IntPtr.Zero, IntPtr.Zero, 0, 8000, out _)) { IsBackground = true }.Start();
                    if (!SpinUntil(() => sentSeen, 8000))
                        Invalid("the other thread's message did not arrive");
                    break;
                case "uia-client":
                    startOther("uia=" + gameWindow.ToInt64().ToString(CultureInfo.InvariantCulture));
                    if (!SpinUntil(() => sentSeen, 8000))
                        Invalid("the UI Automation client's first message did not arrive");
                    break;
                case "gave-up":
                    using (Process sender = startSender(0x0000 /* WM_NULL */, 60))
                        if (!sender.WaitForExit(8000) || !sentSeen)
                            Invalid("the other process's send did not run into its limit, or was never pending");
                    break;
            }
            // The stand-in must still be blocked now and stay so for the reading: a
            // disturbance that took long to stage must not be read as the library's doing.
            if (phase != "blocked")
                Invalid("the stand-in stopped blocking before the calls");
            Interlocked.Exchange(ref blockUntil, Clock.ElapsedMilliseconds + 6000);
            long t0 = Clock.ElapsedMilliseconds;
            panel.SetBounds(before.left + 60, before.top + 40, before.right - before.left + 20, before.bottom - before.top + 20);
            panel.SetShape(new[] { new OverlayRegion(0, 0, 100, 100) });
            panel.SetClickThrough(true);
            if (scenario.Disturb == "overlay-waits")
            {
                // What the three calls must not do, done on purpose behind them: a send to
                // the stand-in from the overlay thread, with a limit longer than the
                // stand-in's block so that the child still ends.
                MethodInfo post = hostType.GetMethod("Post", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Action) }, null);
                post.Invoke(null, new object[] { (Action)(() => SendMessageTimeout(gameWindow, 0x0000 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero, 0, 8000, out _)) });
            }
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
            // The direct reading: with the three changes on the window and the stand-in
            // still not dispatching, the overlay thread runs a posted call. A thread
            // that waits for the stand-in in a send does not. A build without
            // OverlayHost.Post cannot be asked.
            if (hostType.GetMethod("Post", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Action) }, null) == null)
                facts["overlayAnswered"] = "n/a";
            else
            {
                long a0 = Clock.ElapsedMilliseconds;
                bool answered = true;
                try { onOverlay(() => { }); }
                catch (InvalidOperationException) { answered = false; }
                facts["overlayAnswered"] = (answered && phase == "blocked").ToString();
                facts["overlayAnswerMs"] = (Clock.ElapsedMilliseconds - a0).ToString(CultureInfo.InvariantCulture);
            }
            opsDone = true;
            long start = Clock.ElapsedMilliseconds;
            while (!ownerDone && Clock.ElapsedMilliseconds - start < 8000)
                Thread.Sleep(5);
            facts["sentSeen"] = sentSeen.ToString();
            facts["sentSeenFromCallsMs"] = sentSeen ? (sentFirstSeenClock - t0).ToString(CultureInfo.InvariantCulture) : "";
            facts["sentActivation"] = sentActivation.ToString(CultureInfo.InvariantCulture);
            facts["foreignSent"] = foreignSent.ToString(CultureInfo.InvariantCulture);
            facts["foreignQuestions"] = foreignQuestions.ToString(CultureInfo.InvariantCulture);
            facts["foreignOthers"] = foreignOthers.ToString(CultureInfo.InvariantCulture);
            facts["nestedSent"] = nestedSent.ToString(CultureInfo.InvariantCulture);
            facts["foreignSentLog"] = foreignLog();
            Say("RESULT bounds=" + bounds + " shape=" + shape + " clickThrough=" + through + " in " + facts["opsMs"] + " ms; overlayAnswered="
                + facts["overlayAnswered"] + "; sentSeen=" + sentSeen + " (" + facts["sentSeenFromCallsMs"] + " ms from the calls) sentActivation="
                + sentActivation + " received from other threads: " + facts["foreignSentLog"]);
            Finish("OK", "");
        }

        // Every kind of message the hook saw another thread send to the stand-in's
        // thread, with whether its sender waited and how often, and after it what the
        // stand-in's thread sent itself while it handled them.
        private static string foreignLog()
        {
            lock (foreignSentCount)
            {
                var parts = new List<string>();
                foreach (string what in foreignSentOrder)
                    parts.Add(what + " x" + foreignSentCount[what].ToString(CultureInfo.InvariantCulture));
                string text = parts.Count == 0 ? "none" : string.Join(", ", parts);
                if (nestedSentOrder.Count == 0)
                    return text;
                var own = new List<string>();
                foreach (string what in nestedSentOrder)
                    own.Add(what + " x" + foreignSentCount[what].ToString(CultureInfo.InvariantCulture));
                return text + SentItselfMark + string.Join(", ", own);
            }
        }

        // The counterproofs' other program: this executable once more, as a process of
        // its own that sends the stand-in game window one message (send=) or asks UI
        // Automation for its element (uia=).
        private static Process startOther(string argument)
        {
            string exe = Environment.ProcessPath;
            var info = new ProcessStartInfo { FileName = exe, UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            info.ArgumentList.Add("shutdown-owner-blocked");
            info.ArgumentList.Add(argument);
            return Process.Start(info);
        }

        private static Process startSender(uint message, int limitMs) =>
            startOther("send=" + gameWindow.ToInt64().ToString(CultureInfo.InvariantCulture) + ","
                + message.ToString(CultureInfo.InvariantCulture) + "," + limitMs.ToString(CultureInfo.InvariantCulture));

        // UI Automation's client interface, as far as the counterproof needs it: the
        // methods before the one called only hold their place in the order.
        [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation
        {
            void CompareElementsUnused();
            void CompareRuntimeIdsUnused();
            void GetRootElementUnused();
            IUIAutomationElement ElementFromHandle(IntPtr window);
        }

        [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            void SetFocusUnused();
            void GetRuntimeIdUnused();
            void FindFirstUnused();
            void FindAllUnused();
            void FindFirstBuildCacheUnused();
            void FindAllBuildCacheUnused();
            void BuildUpdatedCacheUnused();
            [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int propertyId);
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
            standInApartment = Thread.CurrentThread.GetApartmentState().ToString();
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

        // What programs of a desktop send to windows that are not theirs, to ask them
        // something. Measured: a UI Automation client that asks for a window's
        // element and three of its properties (SOB22) sends the window WM_GETOBJECT,
        // the registered message UiaServerConnection_HookMessage and
        // CB_GETCOMBOBOXINFO; the accessibility client that runs on the second
        // machine sends WM_GETTEXT as well. While it handles these, the window's own
        // thread sends itself WM_GETOBJECT, WM_GETTEXTLENGTH and WM_GETTEXT, which
        // are counted apart. Not measured, on the list as the same kind of
        // question: WM_GETTEXTLENGTH from another thread (SOB18 stages it), WM_NULL
        // and WM_GETICON.
        private static bool isAskedByOthers(uint m) =>
            m == 0x0000 || m == 0x000D || m == 0x000E || m == 0x003D || m == 0x007F || m == 0x0164
            || (m >= 0xC000 && registeredName(m) == "UiaServerConnection_HookMessage");

        // The name a registered message was registered with: the atom table it lives
        // in is the one of the clipboard formats.
        private static string registeredName(uint m)
        {
            var name = new StringBuilder(96);
            return GetClipboardFormatName(m, name, 96) > 0 ? name.ToString() : "";
        }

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
                case 0x0164: return "CB_GETCOMBOBOXINFO";
                default:
                    string registered = m >= 0xC000 ? registeredName(m) : "";
                    return registered != "" ? "'" + registered + "'" : "0x" + m.ToString("X4");
            }
        }

        private static IntPtr ownerProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp)
        {
            if (hwnd == gameWindow)
            {
                if (waiting)
                {
                    // An entry into this procedure while the library's wait runs: sent or posted, and which.
                    bool sentEntry = InSendMessage();
                    if (sentEntry) Interlocked.Increment(ref entriesSent); else Interlocked.Increment(ref entriesPosted);
                    if (!isActivationMessage(msg) && !isAskedByOthers(msg))
                        Interlocked.Increment(ref entriesUnlisted);
                    lock (entryLog)
                        if (entryLog.Count < 40)
                            entryLog.Add(messageName(msg) + (sentEntry ? "(sent)" : "(posted)"));
                    if (sentEntry && nestedWanted && Interlocked.Exchange(ref nestedDone, 1) == 0)
                    {
                        // The wait called again from inside a message it delivered: it must return at once.
                        resetLastEndWait();
                        long n0 = Stopwatch.GetTimestamp();
                        waitAtQuitMethod().Invoke(null, null);
                        nestedMs = MsOf(Stopwatch.GetTimestamp() - n0);
                        nestedResult = lastEndWait();
                    }
                }
                if (msg == WM_APP + 1)
                {
                    ownerSequence();
                    return IntPtr.Zero;
                }
                if (msg == WM_APP + 3)
                {
                    Interlocked.Increment(ref markerDispatched);
                    return IntPtr.Zero;
                }
                if (msg == WM_APP + 79)
                {
                    Interlocked.Increment(ref pendingDelivered);
                    return IntPtr.Zero;
                }
                if (msg == WM_APP + 77)
                {
                    // SOB20: a send of its own while it handles another thread's message.
                    SendMessageTimeout(hwnd, WM_APP + 78, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);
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
            if (!sentSeen)
                sentFirstSeenClock = Clock.ElapsedMilliseconds;
            sentSeen = true;
            if (alive)
                sentSeenWhileAlive = true;
        }

        // WH_CALLWNDPROC on the stand-in's thread. lParam points at a CWPSTRUCT
        // (lParam, wParam, message, hwnd). Posted messages do not pass here. The
        // hook's wParam was measured, and it is the reverse of what the documentation
        // of CallWndProc says: 1 for a message another thread sent, of this process
        // or of another, a plain send and a notify alike, and 0 for one the
        // stand-in's own thread sent. InSendMessageEx is not zero while the thread
        // handles another thread's message: for such a message it says whether the
        // sender waits, and a wParam of 0 with it is what the thread sent itself
        // while answering. Until this was measured the hook kept the messages with a
        // wParam of 0 and so listed the thread's own.
        private static IntPtr onCallWnd(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                uint how = code >= 0 && counting && lParam != IntPtr.Zero ? InSendMessageEx(IntPtr.Zero) : 0;
                if (how != 0)
                {
                    uint message = (uint)Marshal.ReadInt32(lParam, 2 * IntPtr.Size);
                    IntPtr target = Marshal.ReadIntPtr(lParam, 3 * IntPtr.Size);
                    bool fromOther = wParam != IntPtr.Zero;
                    if (fromOther)
                    {
                        foreignSent++;
                        if (isAskedByOthers(message)) foreignQuestions++;
                        else foreignOthers++;
                    }
                    string to = "the game window";
                    if (target != gameWindow)
                    {
                        var cls = new StringBuilder(64);
                        GetClassName(target, cls, 64);
                        to = "a '" + cls + "' window";
                    }
                    // 0x1 is a plain send, 0x8 that it was answered already: only then does a sender wait.
                    string what = messageName(message) + " to " + to
                        + (!fromOther ? "" : (how & 0x9) == 0x1 ? " (the sender waits)" : " (nobody waits)");
                    if (!fromOther)
                        nestedSent++;
                    List<string> order = fromOther ? foreignSentOrder : nestedSentOrder;
                    lock (foreignSentCount)
                    {
                        if (foreignSentCount.TryGetValue(what, out int n))
                            foreignSentCount[what] = n + 1;
                        else if (order.Count < 16)
                        {
                            order.Add(what);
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
            if (isHandshakeScenario(s))
            {
                handshakeSequence(s);
                return;
            }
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
                // It stays blocked until that thread is done. ops-blocked: at most 20 s from
                // here, then runOps sets the limit to 6 s after the three calls.
                // calls-blocked: at most 6 s from here.
                Interlocked.Exchange(ref blockUntil, Clock.ElapsedMilliseconds + (s.Owner == "ops-blocked" ? 20000 : 6000));
                phase = "blocked";
                while (!opsDone && Clock.ElapsedMilliseconds < Interlocked.Read(ref blockUntil))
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
        [DllImport("user32.dll")] private static extern uint InSendMessageEx(IntPtr reserved);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClipboardFormatNameW")]
        private static extern int GetClipboardFormatName(uint format, StringBuilder name, int max);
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
