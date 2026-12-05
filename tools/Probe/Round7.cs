using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using WebOverlay;

// The keyboard contract of an interactive HUD: a click into one must leave
// the keyboard and the foreground with the game, as RECIPES and the
// Interactive documentation promise. No mode before this one ever set
// OverlayHost.GameWindow, so every HUD the probe made was a window without an
// owner - and the failure a consumer reported (SatelliteOverlay 0.4.0: a
// click in its flyout left the player without controls) needs the HUD owned
// by a game window on another thread, which is how every HUD sits in a raid.
// Windows joins the input state of two threads whose windows are owner and
// owned, so focus and activation are then one state shared by the game's
// thread and the overlay thread.
//
// This mode builds that situation: a stand-in game window on a thread of its
// own, set as the game window; an interactive HUD over it; real input into
// the HUD, then a real key press to see where the keyboard went. It runs a
// matrix of variants, each with a role:
//
//   contract      the library as it ships. Its rows are the promise.
//     library        with the probe's observers on the overlay thread, and
//                    every input a page can get: three buttons and an X
//                    button, hover, the wheel, a press dragged out of the
//                    HUD, focus() from the page itself, a <select>,
//                    activation asked for in code, Show and Hide cycles
//     library-bare   no hook, no subclass, nothing of the probe's on the
//                    overlay thread - so the observers cannot be what passes
//     panel          a panel in front keeps the keyboard when the HUD is
//                    clicked, and a panel still takes the keyboard itself
//     popups         the browser's own popup windows out of the HUD - a
//                    select list, pickers, a tooltip, the context menu, a
//                    file dialog, DevTools - which are no windows of the
//                    HUD's (Round8.cs)
//   baseline      what was right before and must stay right:
//     unowned        no GameWindow, as every older mode ran. Not a fix
//                    candidate: without the owner the HUD sits elsewhere and
//                    is made topmost by hand
//     display-only   a HUD that is not interactive lets the click through
//   recipe        both: MA_NOACTIVATE plus a CBT hook refusing focus and
//                 non-click activation, applied from outside exactly the
//                 way SatelliteOverlay 0.4.2 applies it: its subclass
//                 answers without asking the library's window procedure,
//                 and its hook, set after the library's and so asked first,
//                 refuses without passing the request on. On a build with
//                 the guard it therefore shadows the library's answers -
//                 the guard's counters stay at 0 there, which HF24 asserts -
//                 and that is how the two meet in a raid. It worked on
//                 1.12.0 and must keep working on top of the library.
//   counterproof  only on a build with the keyboard guard; each takes one
//                 half of the fix away again and must break the contract,
//                 or that half is not what holds it. "Break" means the
//                 click reached the page and the HUD then held the front
//                 or the key; a run that cannot show either is
//                 INCONCLUSIVE, not a pass:
//     force-activate  WM_MOUSEACTIVATE answered MA_ACTIVATE over the library
//     no-guard        the library's CBT hook removed for the variant
//   measurement   no rows; what one answer alone changes on a build without
//                 the keyboard guard, before 1.13.0: noactivate, focus-veto,
//                 activation-veto, click-veto, swallow, and detach
//                 (AttachThreadInput FALSE), which always runs last because
//                 it changes the two threads for good. On a build with the
//                 guard the library's own MA_NOACTIVATE answer and its guard
//                 stay underneath, so there each shows what it adds to them
//
// Name variants after the mode to run only those. --repeat N runs the matrix
// N times, every second pass in reverse order, because one sample of a
// focus race proves little. --frame-pump makes the stand-in game answer its
// messages once per 16 ms frame, as Unity does, instead of at once.
//
// Real input, guarded as in every mode that sends it: a click only lands on
// a window of this probe, a key only goes out while a window of this probe
// is in front, nothing is sent while a key or a button is held - somebody is
// using the machine then - the cursor has to be where the probe put it at
// the press and at the release, and it goes back where it was afterwards.
internal static partial class NewApi
{
    internal static void HudFocus(string[] args) => HudFocusProbe.Run(args);

    private static partial class HudFocusProbe
    {
        private const int HudWidth = 520;
        private const int HudHeight = 360;
        private const int PanelWidth = 380;
        private const int PanelHeight = 260;

        // Page coordinates of what gets clicked, inside the HUD.
        private const int PadX = 380, PadY = 120;
        private const int FieldX = 140, FieldY = 247;
        private const int SelectX = 380, SelectY = 245;

        // 'J': in a text field a harmless letter, and a game window that
        // receives it records WM_KEYDOWN 0x4A.
        private const ushort ProbeKey = 0x4A;
        private const string ProbeKeyDown = "WM_KEYDOWN 0x4A";

        private const string Page = "<!doctype html><html><body style='margin:0;height:100vh;overflow:hidden;"
            + "background:rgba(20,40,90,0.55);font:15px sans-serif;color:#fff'>"
            + "<div id='pad' style='position:absolute;left:280px;top:60px;width:200px;height:120px;"
            + "background:#2a6a4a;user-select:none'>plain element</div>"
            + "<input id='field' style='position:absolute;left:30px;top:230px;width:220px;height:34px'>"
            + "<select id='choice' style='position:absolute;left:300px;top:230px;width:160px;height:30px'>"
            + "<option>one</option><option>two</option><option>three</option></select>"
            + "<script>"
            + "function s(t) { overlay.send('ev', t); }"
            + "function who(e) { return e && e.target ? (e.target.id || e.target.tagName) : '?'; }"
            + "window.addEventListener('focus', function () { s('window focus'); });"
            + "window.addEventListener('blur', function () { s('window blur'); });"
            + "document.addEventListener('focusin', function (e) { s('focusin ' + who(e)); });"
            + "document.addEventListener('mousedown', function (e) {"
            + "  if (e.button === 1) e.preventDefault();"
            + "  s('mousedown ' + who(e) + ' button=' + e.button + ' hasFocus=' + document.hasFocus()); });"
            + "document.addEventListener('mouseup', function (e) {"
            + "  if (e.button > 2) e.preventDefault();"
            + "  s('mouseup ' + who(e) + ' button=' + e.button); });"
            + "document.addEventListener('click', function (e) { s('click ' + who(e) + ' hasFocus=' + document.hasFocus()); });"
            + "document.addEventListener('auxclick', function (e) { e.preventDefault(); s('auxclick ' + who(e) + ' button=' + e.button); });"
            + "document.addEventListener('contextmenu', function (e) { e.preventDefault(); s('contextmenu ' + who(e)); });"
            + "document.addEventListener('wheel', function (e) { s('wheel ' + who(e)); }, { passive: true });"
            + "document.getElementById('pad').addEventListener('mouseenter', function () { s('mouseenter pad'); });"
            + "document.addEventListener('keydown', function (e) { s('keydown ' + e.key); });"
            + "overlay.on('focus', function (what) {"
            + "  if (what === 'window') window.focus(); else document.getElementById(what).focus();"
            + "  s('focus() on ' + what + ' returned, hasFocus=' + document.hasFocus()); });"
            + "</script></body></html>";

        private const string PanelPage = "<!doctype html><html><body style='margin:0;height:100vh;overflow:hidden;"
            + "background:#303848;font:15px sans-serif;color:#fff'>a panel"
            + "<input id='panelfield' style='position:absolute;left:20px;top:60px;width:200px;height:30px'>"
            + "<script>"
            + "function s(t) { overlay.send('ev', t); }"
            + "document.addEventListener('keydown', function (e) { s('keydown ' + e.key); });"
            + "document.addEventListener('mousedown', function (e) { s('mousedown ' + (e.target.id || e.target.tagName)); });"
            + "</script></body></html>";

        private enum Role { Contract, Baseline, Recipe, Counterproof, Measurement }

        private enum Button { Left, Right, Middle, X1 }

        // What taking the library's guard away for a counterproof came to.
        private enum GuardRemoval { NotAsked, NoGuardInBuild, Removed, NoneInstalled, Failed }

        private sealed class Variant
        {
            internal string Name;
            internal string Meaning;
            internal Role Role = Role.Measurement;
            internal bool Owned = true;
            // The probe's CBT and WH_CALLWNDPROCRET hooks on the overlay thread.
            internal bool Observe = true;
            // Nonzero: a subclass answers WM_MOUSEACTIVATE with this, over
            // whatever the library would answer.
            internal int MouseActivate;
            internal bool SwallowPress;
            internal bool VetoFocus;
            internal bool VetoActivation;
            internal bool VetoClickActivation;
            internal bool Detach;
            internal bool RemoveGuard;
            internal bool DisplayOnly;
            internal bool WithPanel;
            internal bool Extended;
            internal bool PageFocus;
            // Native popups of the browser instead of the usual steps (Round8.cs).
            internal bool Popups;
        }

        private static readonly Variant[] Variants =
        {
            new Variant { Name = "library", Role = Role.Contract, Extended = true,
                Meaning = "the library as it ships, the HUD owned by the game window, every kind of input" },
            new Variant { Name = "library-bare", Role = Role.Contract, Observe = false,
                Meaning = "the same without a single hook or subclass of the probe's on the overlay thread" },
            new Variant { Name = "panel", Role = Role.Contract, WithPanel = true,
                Meaning = "a panel of the same game window next to the HUD" },
            new Variant { Name = "popups", Role = Role.Contract, Popups = true,
                Meaning = "the browser's own popup windows out of the HUD: a select list, colour and date pickers, a tooltip, the context menu, a file dialog, DevTools" },
            new Variant { Name = "unowned", Role = Role.Baseline, Owned = false,
                Meaning = "no GameWindow, as every older mode ran - not a fix candidate: the HUD sits elsewhere and is made topmost by hand" },
            new Variant { Name = "display-only", Role = Role.Baseline, DisplayOnly = true,
                Meaning = "a HUD that is not interactive" },
            new Variant { Name = "both", Role = Role.Recipe, MouseActivate = MA_NOACTIVATE, VetoFocus = true, VetoActivation = true, PageFocus = true,
                Meaning = "MA_NOACTIVATE plus a CBT hook refusing focus and non-click activation, from outside (SatelliteOverlay 0.4.2)" },
            new Variant { Name = "force-activate", Role = Role.Counterproof, MouseActivate = MA_ACTIVATE,
                Meaning = "WM_MOUSEACTIVATE answered MA_ACTIVATE again, over the library's answer" },
            new Variant { Name = "no-guard", Role = Role.Counterproof, RemoveGuard = true,
                Meaning = "the library's keyboard guard removed for the length of the variant" },
            new Variant { Name = "noactivate", MouseActivate = MA_NOACTIVATE,
                Meaning = "WM_MOUSEACTIVATE answered MA_NOACTIVATE by a subclass, no veto of the probe's" },
            new Variant { Name = "focus-veto", VetoFocus = true,
                Meaning = "a CBT hook refuses focus to the HUD, no subclass of the probe's" },
            new Variant { Name = "activation-veto", MouseActivate = MA_NOACTIVATE, VetoActivation = true, PageFocus = true,
                Meaning = "MA_NOACTIVATE plus refusing non-click activation, without the focus veto" },
            new Variant { Name = "click-veto", VetoActivation = true, VetoClickActivation = true, PageFocus = true,
                Meaning = "every activation of the HUD refused, the click's too, with no MA_NOACTIVATE of the probe's: is the click dropped?" },
            new Variant { Name = "swallow", MouseActivate = MA_NOACTIVATE, SwallowPress = true,
                Meaning = "MA_NOACTIVATE, and the left button never reaches the library: does the browser still ask for focus?" },
            new Variant { Name = "detach", Detach = true,
                Meaning = "AttachThreadInput(overlay thread, game thread, FALSE) - not the chosen fix; always last" },
        };

        private sealed class StepResult
        {
            internal string What;
            internal List<string> Page = new List<string>();
            internal bool GameKept;
            internal string Front;
            internal string Keyboard;
            internal IntPtr Capture;
            internal List<string> GameLost = new List<string>();
            internal bool GameGotClick;
            // Null when no key was typed after the step.
            internal string KeyWentTo;

            internal bool PageGot(string prefix) => Page.Exists(e => e.StartsWith(prefix));
        }

        private sealed class VariantResult
        {
            internal Variant Variant;
            internal int Pass;
            internal bool Shared;
            internal bool Judged;
            internal long MouseActivateAnswer;
            internal long PanelAnswer;
            internal StepResult Plain;
            internal StepResult Field;
            internal bool HeldBeforeHide;
            internal bool HideGaveBack;
            internal string AfterHide;
            internal int FocusVetoes;
            internal int ActivationVetoes;
            internal int GuardFocus = -1;
            internal int GuardActivation = -1;
            // The library's guard hook when the steps began and ended.
            internal IntPtr GuardHookStart;
            internal IntPtr GuardHookEnd;
            internal int InfoLines;
            internal int WarningLines;
            internal GuardRemoval Removal = GuardRemoval.NotAsked;
        }

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly uint OwnProcess = (uint)Environment.ProcessId;
        private static readonly List<string> pageEvents = new List<string>();
        private static readonly List<string> overlayEvents = new List<string>();
        private static readonly List<string> infoLines = new List<string>();
        private static readonly List<string> warningLines = new List<string>();
        // Overlay windows found so far and still alive, so a lookup by title
        // never returns an older window of the same title.
        private static readonly HashSet<IntPtr> knownWindows = new HashSet<IntPtr>();
        private static StandInGame game;
        private static IntPtr hudWindow;
        private static IntPtr panelWindow;
        private static Variant current;
        private static int gameX, gameY, gameWidth, gameHeight;
        private static int gameSpotX, gameSpotY;
        private static bool framePump;
        private static int repeatCount = 1;
        private static int inconclusive;
        private static int vetoFocusCount, vetoActivationCount;
        private static bool guardInstalled;

        internal static void Run(string[] args)
        {
            var chosen = new List<Variant>();
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--frame-pump")
                {
                    framePump = true;
                    continue;
                }
                if (args[i] == "--repeat")
                {
                    if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out repeatCount) || repeatCount < 1)
                        usage("--repeat needs a count of one or more");
                    i++;
                    continue;
                }
                Variant named = Array.Find(Variants, v => v.Name == args[i]);
                if (named == null)
                    usage("unknown variant '" + args[i] + "'");
                chosen.Add(named);
            }
            if (chosen.Count == 0)
                chosen.AddRange(Variants);

            // Diagnose stays off: the library must be silent in normal play.
            setDiagnose(false);
            hookLog("LogInfo", infoLines);
            hookLog("LogWarning", warningLines);

            int screenWidth = GetSystemMetrics(0), screenHeight = GetSystemMetrics(1);
            gameWidth = Math.Min(1000, screenWidth - 100);
            gameHeight = Math.Min(640, screenHeight - 100);
            gameX = (screenWidth - gameWidth) / 2;
            gameY = (screenHeight - gameHeight) / 2;
            game = StandInGame.Start(gameX, gameY, gameWidth, gameHeight, framePump);
            if (game == null)
            {
                Console.WriteLine("FAIL the stand-in game window could not be created");
                Environment.Exit(1);
            }
            // Above every other window, without activating it: the clicks
            // below have to land on this probe's windows, and an owned window
            // follows its owner into the topmost band.
            SetWindowPos(game.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            // A spot of the game no HUD or panel covers.
            gameSpotX = gameX + gameWidth - 120;
            gameSpotY = gameY + gameHeight - 100;
            Console.WriteLine("stand-in game 0x" + game.Handle.ToString("X") + " on thread " + game.ThreadId
                + " at " + gameX + "," + gameY + " " + gameWidth + "x" + gameHeight
                + (framePump ? ", answering once per 16 ms frame" : ", answering at once"));

            var results = new List<VariantResult>();
            try
            {
                // Before any HUD exists: a key reaches the game in front.
                // Every later "the key reached the game" rests on this path.
                focusGame();
                game.Take();
                string notTyped = typeKey();
                Thread.Sleep(500);
                bool reached = game.Take().Exists(e => e.StartsWith(ProbeKeyDown));
                check("HF0 with the stand-in game in front a key reaches it", notTyped == null && reached,
                    notTyped ?? (reached ? "WM_KEYDOWN seen" : "no WM_KEYDOWN"));

                warmUp();
                guardInstalled = describeGuard();

                Variant detach = chosen.Find(v => v.Detach);
                for (int pass = 1; pass <= repeatCount; pass++)
                {
                    List<Variant> order = chosen.FindAll(v => !v.Detach);
                    if (pass % 2 == 0)
                        order.Reverse();
                    foreach (Variant variant in order)
                        results.Add(runVariant(variant, pass));
                }
                // Detaching changes the two threads for the rest of the
                // process, so nothing may run after it.
                if (detach != null)
                    results.Add(runVariant(detach, repeatCount));
                // A release lost on the very last input has had no later
                // step to stop: no verdict over a button that may be down.
                refuseIfReleaseLost();
            }
            catch (Program.DesktopBusyException busy)
            {
                // The desktop stopped being the probe's to measure. What was
                // measured before stays measured: a failure among it is a
                // result, not "come back later", so it keeps exit code 1.
                printTable(results);
                if (failures == 0)
                    throw;
                Console.WriteLine("stopped early: " + busy.Message);
                Console.WriteLine(failures + " FAILURES before the desktop got busy");
                Environment.Exit(1);
            }
            finally
            {
                setGameWindow(IntPtr.Zero);
            }

            printTable(results);
            game.Close();
            Thread.Sleep(300);
            checkGuardRemovedAtShutdown();
            if (failures == 0 && inconclusive > 0)
            {
                Console.WriteLine(inconclusive + " INCONCLUSIVE, no failures");
                Environment.Exit(4);
            }
            finish();
        }

        private static void usage(string problem)
        {
            Console.WriteLine(problem + "; usage: hud-focus [variant ...] [--repeat N] [--frame-pump]; variants: "
                + string.Join(", ", Array.ConvertAll(Variants, v => v.Name)));
            Environment.Exit(2);
        }

        /// <summary>
        /// The first overlay of the process starts the browser. That is not
        /// what any variant measures, so it happens before them, unowned and
        /// without input.
        /// </summary>
        private static void warmUp()
        {
            setGameWindow(IntPtr.Zero);
            IWebOverlay overlay = createOverlay("HudFocusProbe warm-up", hudOptions(interactive: true), Page, "warm-up ",
                null, null, out _);
            overlay.Dispose();
            Thread.Sleep(800);
            takeAll();
        }

        private static VariantResult runVariant(Variant variant, int pass)
        {
            Console.WriteLine();
            Console.WriteLine("== " + variant.Name + (repeatCount > 1 ? " (pass " + pass + ")" : "") + ", "
                + variant.Role.ToString().ToLowerInvariant() + ": " + variant.Meaning);
            if (variant.Role == Role.Measurement && guardInstalled)
                Console.WriteLine("   (this build answers MA_NOACTIVATE itself and keeps its keyboard guard underneath,"
                    + " so this shows what the variant adds to the library, not what it does alone)");
            var result = new VariantResult { Variant = variant, Pass = pass };
            setGameWindow(variant.Owned ? game.Handle : IntPtr.Zero);

            OverlayOptions options = hudOptions(!variant.DisplayOnly);
            if (variant.Popups)
            {
                // The context menu and DevTools are off unless asked for.
                options.ContextMenu = true;
                options.DevTools = true;
            }
            IWebOverlay overlay = createOverlay("HudFocusProbe HUD " + variant.Name, options, variant.Popups ? PopupPage : Page, "",
                null, null, out IntPtr window);
            Volatile.Write(ref hudWindow, window);
            uint overlayThread = GetWindowThreadProcessId(window, out _);
            if (!variant.Owned)
            {
                // Without an owner nothing keeps it above the topmost game.
                SetWindowPos(window, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            describeWindow("HUD", window, overlayThread);
            // Asked before any subclass of the probe's is in place: this is
            // the library's own answer.
            result.MouseActivateAnswer = mouseActivateAnswer(window);
            Console.WriteLine("asked directly, the HUD answers WM_MOUSEACTIVATE with " + mouseActivateName(result.MouseActivateAnswer));

            IWebOverlay panel = null;
            if (variant.WithPanel)
            {
                int panelX = Math.Min(gameX + 560, gameX + gameWidth - PanelWidth - 10);
                panel = createOverlay("HudFocusProbe panel", panelOptions(), PanelPage, "panel ", panelX, gameY + 20,
                    out IntPtr panelHandle);
                if (panelHandle == window)
                {
                    Console.WriteLine("FAIL the panel's window lookup returned the HUD (0x" + window.ToString("X") + ")");
                    Environment.Exit(1);
                }
                Volatile.Write(ref panelWindow, panelHandle);
                describeWindow("panel", panelHandle, overlayThread);
                result.PanelAnswer = mouseActivateAnswer(panelHandle);
                Console.WriteLine("asked directly, the panel answers WM_MOUSEACTIVATE with " + mouseActivateName(result.PanelAnswer));
            }

            int[] guardBefore = null, guardAfter = null;
            Interlocked.Exchange(ref vetoFocusCount, 0);
            Interlocked.Exchange(ref vetoActivationCount, 0);
            IntPtr cbtHook = IntPtr.Zero, returnHook = IntPtr.Zero, previous = IntPtr.Zero;
            try
            {
                Volatile.Write(ref current, variant);
                if (variant.Observe)
                {
                    cbtHook = SetWindowsHookEx(WH_CBT, CbtProc, IntPtr.Zero, overlayThread);
                    returnHook = SetWindowsHookEx(WH_CALLWNDPROCRET, ReturnProc, IntPtr.Zero, overlayThread);
                    if (cbtHook == IntPtr.Zero || returnHook == IntPtr.Zero)
                        Console.WriteLine("WARN a hook on the overlay thread could not be set, error " + Marshal.GetLastWin32Error());
                }
                if (variant.MouseActivate != 0 || variant.SwallowPress)
                {
                    previous = GetWindowLongPtr(window, GWLP_WNDPROC);
                    Volatile.Write(ref previousProc, previous);
                    SetWindowLongPtr(window, GWLP_WNDPROC, SubclassPointer);
                }
                if (variant.RemoveGuard)
                {
                    result.Removal = removeLibraryGuard();
                    Console.WriteLine("the library's keyboard guard: " + removalText(result.Removal));
                }
                // The guard's counts cover the steps alone, with the probe's
                // hooks and any removal already in place.
                guardBefore = guardCounters();
                result.GuardHookStart = guardHandle();
                if (panel != null)
                {
                    // A panel comes up in front; the steps show it again.
                    panel.Hide();
                    Thread.Sleep(500);
                }

                // The game in front with the keyboard, the way a raid runs.
                focusGame();
                if (variant.Detach)
                {
                    bool detached = AttachThreadInput(overlayThread, game.ThreadId, false);
                    Console.WriteLine("AttachThreadInput(overlay thread, game thread, FALSE) = " + detached
                        + (detached ? "" : ", error " + Marshal.GetLastWin32Error()));
                    Thread.Sleep(200);
                }
                // The overlay thread reports the game window as its active
                // window only while the two threads share one input state.
                result.Shared = gui(overlayThread).hwndActive == game.Handle;
                Console.WriteLine("input state shared with the game thread: " + yes(result.Shared)
                    + "  [game thread: " + threadState(game.ThreadId) + "; overlay thread: " + threadState(overlayThread) + "]");
                dump("overlay thread", take(overlayEvents));
                dump("page", take(pageEvents));
                decideJudging(result);

                int infoBefore = lineCount(infoLines), warningsBefore = lineCount(warningLines);
                if (variant.DisplayOnly)
                    runDisplayOnly(result, window, overlayThread);
                else if (panel != null)
                    runPanel(result, window, panel, overlayThread);
                else if (variant.Popups)
                    runPopups(result, overlay, window, overlayThread);
                else
                    runInteractive(result, overlay, window, overlayThread);
                hideStep(result, overlay, window, overlayThread);
                result.InfoLines = lineCount(infoLines) - infoBefore;
                result.WarningLines = lineCount(warningLines) - warningsBefore;
                guardAfter = guardCounters();
                result.GuardHookEnd = guardHandle();
            }
            finally
            {
                if (previous != IntPtr.Zero && GetWindowLongPtr(window, GWLP_WNDPROC) == SubclassPointer)
                    SetWindowLongPtr(window, GWLP_WNDPROC, previous);
                if (cbtHook != IntPtr.Zero)
                    UnhookWindowsHookEx(cbtHook);
                if (returnHook != IntPtr.Zero)
                    UnhookWindowsHookEx(returnHook);
                // Also after a removal that missed its time: it may still run,
                // and the restore, queued behind it, then puts the guard back.
                if (result.Removal == GuardRemoval.Removed || result.Removal == GuardRemoval.Failed)
                    restoreLibraryGuard(result.Removal);
                Volatile.Write(ref current, null);
                overlay.Dispose();
                panel?.Dispose();
                Thread.Sleep(800);
                Volatile.Write(ref hudWindow, IntPtr.Zero);
                Volatile.Write(ref panelWindow, IntPtr.Zero);
            }

            result.FocusVetoes = Volatile.Read(ref vetoFocusCount);
            result.ActivationVetoes = Volatile.Read(ref vetoActivationCount);
            if (guardBefore != null && guardAfter != null)
            {
                result.GuardFocus = guardAfter[0] - guardBefore[0];
                result.GuardActivation = guardAfter[1] - guardBefore[1];
            }
            Console.WriteLine("the probe's own vetoes fired: focus " + result.FocusVetoes + ", activation " + result.ActivationVetoes
                + (result.GuardFocus < 0 ? "; no keyboard guard in this build"
                    : "; the library's guard refused: focus " + result.GuardFocus + ", activation " + result.GuardActivation));
            judgeEnd(result);
            return result;
        }

        /// <summary>
        /// Which rows of a variant count. Without the shared input state an
        /// owned variant does not reproduce the reported situation at all, and
        /// passing there would prove nothing - that is INCONCLUSIVE, not PASS.
        /// </summary>
        private static void decideJudging(VariantResult r)
        {
            Variant v = r.Variant;
            bool needsShared = v.Owned && !v.Detach;
            if (v.Role == Role.Measurement)
                return;
            if (needsShared && !r.Shared)
            {
                inconclusive++;
                Console.WriteLine("INCONCLUSIVE [" + v.Name + "] the overlay thread does not share the game thread's input state,"
                    + " so this variant cannot show the reported failure; its rows are not judged");
                return;
            }
            r.Judged = v.Role != Role.Counterproof;
        }

        private static void row(VariantResult r, string id, string claim, bool passed, string detail)
        {
            if (!r.Judged)
                return;
            check(label(r, id, claim), passed, detail);
        }

        /// <summary>
        /// A row whose stimulus can go missing - a message the page never
        /// confirmed, work the overlay thread never ran. Without it a row
        /// that saw nothing wrong shows nothing either way, so it is
        /// INCONCLUSIVE, not a pass. A loss the step did see - the game
        /// without the front or the key - fails regardless: something took
        /// them, whatever the stimulus did.
        /// </summary>
        private static void rowIfStimulus(VariantResult r, string id, string claim, bool stimulus, string missing,
            bool lost, bool passed, string detail)
        {
            if (!r.Judged)
                return;
            if (!stimulus && !lost)
            {
                inconclusive++;
                Console.WriteLine("INCONCLUSIVE " + label(r, id, claim) + " [" + missing + "]");
                return;
            }
            check(label(r, id, claim), stimulus && passed, stimulus ? detail : detail + "; also " + missing);
        }

        private static string label(VariantResult r, string id, string claim) =>
            id + " [" + r.Variant.Name + (repeatCount > 1 ? " pass " + r.Pass : "") + "] " + claim;

        // ---- the variants' steps ---------------------------------------------

        private static void runInteractive(VariantResult r, IWebOverlay overlay, IntPtr window, uint overlayThread)
        {
            Variant v = r.Variant;
            bool contract = v.Role == Role.Contract;
            if (contract)
                row(r, "HF8a", "asked directly, an interactive HUD answers WM_MOUSEACTIVATE with MA_NOACTIVATE",
                    r.MouseActivateAnswer == MA_NOACTIVATE, mouseActivateName(r.MouseActivateAnswer));

            StepResult plain = r.Plain = clickStep("a plain element", window, PadX, PadY, overlayThread);
            row(r, "HF1", "a click on a plain element of an interactive HUD reaches the page",
                plain.PageGot("mousedown pad") && plain.PageGot("click pad"), pageDetail(plain));
            row(r, "HF2", "and the game keeps the front and the keyboard", plain.GameKept, keptDetail(plain));
            row(r, "HF3", "a key pressed afterwards reaches the game", plain.KeyWentTo == "game", plain.KeyWentTo);

            if (v.Extended)
            {
                // Deliberately without giving the game the front first.
                StepResult again = clickStep("the plain element again", window, PadX, PadY, overlayThread);
                row(r, "HF9", "a second click into the HUD leaves the game the front and the keyboard too",
                    again.PageGot("click pad") && again.GameKept && again.KeyWentTo == "game", keptDetail(again) + ", key to " + again.KeyWentTo);
            }

            focusGame();
            StepResult field = r.Field = clickStep("a text field", window, FieldX, FieldY, overlayThread);
            row(r, "HF4", "a click into a text field of the HUD reaches the page and focuses the field, document.hasFocus() true",
                field.PageGot("mousedown field") && field.PageGot("click field hasFocus=true") && field.PageGot("focusin field"),
                pageDetail(field));
            row(r, "HF5", "and the game keeps the front and the keyboard", field.GameKept, keptDetail(field));
            row(r, "HF6", "a key pressed afterwards reaches the game", field.KeyWentTo == "game", field.KeyWentTo);

            if (v.Extended)
                runExtended(r, overlay, window, overlayThread);
            else if (v.PageFocus)
            {
                focusGame();
                pageFocusStep(overlay, "field", overlayThread);
                focusGame();
                pageFocusStep(overlay, "window", overlayThread);
            }
            if (v.Detach)
                detachDurability(overlay, window, overlayThread);
        }

        /// <summary>Every other way input can reach the page, for the library variant.</summary>
        private static void runExtended(VariantResult r, IWebOverlay overlay, IntPtr window, uint overlayThread)
        {
            var buttons = new[] { (Button.Right, 2, "right"), (Button.Middle, 1, "middle"), (Button.X1, 3, "X1") };
            foreach ((Button button, int number, string name) in buttons)
            {
                focusGame();
                StepResult step = clickStep("the plain element with the " + name + " button", window, PadX, PadY, overlayThread, button);
                row(r, "HF12", "a " + name + " click reaches the page and leaves the game the front and the keyboard",
                    step.PageGot("mousedown pad button=" + number) && step.GameKept && step.KeyWentTo == "game",
                    pageDetail(step) + "; " + keptDetail(step) + ", key to " + step.KeyWentTo);
            }

            focusGame();
            StepResult hover = hoverStep(window, overlayThread);
            row(r, "HF16", "moving the mouse over the HUD reaches the page and leaves the game the front and the keyboard",
                hover.PageGot("mouseenter pad") && hover.GameKept && hover.KeyWentTo == "game", pageDetail(hover) + "; " + keptDetail(hover));

            focusGame();
            StepResult wheel = wheelStep(window, overlayThread);
            row(r, "HF11", "a wheel turn over the HUD leaves the game the front and the keyboard",
                wheel.GameKept && wheel.KeyWentTo == "game", keptDetail(wheel) + ", key to " + wheel.KeyWentTo);
            Console.WriteLine("   (the page " + (wheel.PageGot("wheel") ? "got" : "did not get") + " the wheel turn - that is Windows' wheel routing, not a row)");

            focusGame();
            StepResult drag = dragOutStep(window, overlayThread);
            row(r, "HF10", "a press dragged out of the HUD is released at the page and leaves no capture behind",
                drag.PageGot("mousedown pad") && drag.PageGot("mouseup") && drag.Capture == IntPtr.Zero,
                pageDetail(drag) + "; capture " + Describe(drag.Capture));
            row(r, "HF10b", "and the game keeps the front and the keyboard", drag.GameKept && drag.KeyWentTo == "game",
                keptDetail(drag) + ", key to " + drag.KeyWentTo);

            focusGame();
            selectStep(window, overlayThread);

            // The page confirms each call, so a message that never arrived
            // cannot pass as a focus() that changed nothing.
            focusGame();
            StepResult pageField = pageFocusStep(overlay, "field", overlayThread);
            bool fieldKept = pageField.GameKept && pageField.KeyWentTo == "game";
            rowIfStimulus(r, "HF17", "focus() on a field from the page itself leaves the game the front and the keyboard",
                pageField.PageGot("focus() on field returned"), "the page never confirmed the call",
                !fieldKept, fieldKept, pageDetail(pageField) + "; " + keptDetail(pageField));
            focusGame();
            StepResult pageWindow = pageFocusStep(overlay, "window", overlayThread);
            bool windowKept = pageWindow.GameKept && pageWindow.KeyWentTo == "game";
            rowIfStimulus(r, "HF17b", "window.focus() from the page itself leaves the game the front and the keyboard",
                pageWindow.PageGot("focus() on window returned"), "the page never confirmed the call",
                !windowKept, windowKept, pageDetail(pageWindow) + "; " + keptDetail(pageWindow));

            focusGame();
            StepResult inCode = activateOnOverlayThread(window, overlayThread, out bool activationRan, out int guardRefused);
            bool codeKept = inCode.GameKept && inCode.KeyWentTo == "game";
            if (guardInstalled)
                rowIfStimulus(r, "HF18", "SetActiveWindow on a HUD from the overlay thread is refused by the keyboard guard",
                    activationRan, "the overlay thread did not run the call in time",
                    !codeKept, guardRefused > 0 && codeKept,
                    "the guard refused " + guardRefused + " activation(s); " + keptDetail(inCode) + ", key to " + inCode.KeyWentTo);
            else
                Console.WriteLine("   (no keyboard guard in this build, so SetActiveWindow from code is measured, not judged)");
            focusGame();
            StepResult broughtUp = foregroundFromGameThread(window, overlayThread);

            // The HUD now holds the front by a path the keyboard guard cannot
            // see. Hidden, it hands the front and the keyboard to the game
            // (1.13.0). Real input: the key at the end goes to wherever the
            // keyboard is.
            bool hudInFront = broughtUp.Front == "HUD";
            if (hudInFront)
            {
                takeAll();
                long hiddenAt = Clock.ElapsedMilliseconds;
                overlay.Hide();
                StepResult handedBack = observe("Hide while the HUD held the front @" + hiddenAt, overlayThread, typeAfter: true);
                rowIfStimulus(r, "HF25", "a HUD that the game's thread brought to the front, when hidden, gives the game the front and the keyboard",
                    true, "", !handedBack.GameKept || handedBack.KeyWentTo != "game",
                    handedBack.GameKept && handedBack.KeyWentTo == "game", keptDetail(handedBack) + ", key to " + handedBack.KeyWentTo);
                overlay.Show();
                Thread.Sleep(500);
            }
            else
                rowIfStimulus(r, "HF25", "a HUD that the game's thread brought to the front, when hidden, gives the game the front and the keyboard",
                    false, "the game's thread did not bring the HUD to the front (front " + broughtUp.Front + ")", false, false, "");

            focusGame();
            for (int i = 1; i <= 3; i++)
            {
                overlay.Hide();
                Thread.Sleep(500);
                takeAll();
                long at = Clock.ElapsedMilliseconds;
                overlay.Show();
                StepResult shown = observe("Show #" + i + " @" + at, overlayThread, typeAfter: true);
                row(r, "HF19", "Show #" + i + " leaves the game the front and the keyboard",
                    shown.GameKept && shown.KeyWentTo == "game", keptDetail(shown) + ", key to " + shown.KeyWentTo);
            }
            focusGame();
        }

        private static void runDisplayOnly(VariantResult r, IntPtr window, uint overlayThread)
        {
            StepResult through = r.Plain = clickStep("where the display-only HUD covers the game", window, PadX, PadY, overlayThread);
            row(r, "HF15", "a click on a display-only HUD goes through to the game",
                through.GameGotClick && !through.PageGot("mousedown"), pageDetail(through) + "; game click " + yes(through.GameGotClick));
            row(r, "HF15b", "and the game keeps the front and the keyboard", through.GameKept && through.KeyWentTo == "game",
                keptDetail(through) + ", key to " + through.KeyWentTo);
        }

        private static void runPanel(VariantResult r, IntPtr window, IWebOverlay panel, uint overlayThread)
        {
            row(r, "HF8b", "a panel still answers WM_MOUSEACTIVATE as a window a click activates",
                r.PanelAnswer == MA_ACTIVATE || r.PanelAnswer == MA_ACTIVATEANDEAT, mouseActivateName(r.PanelAnswer));

            takeAll();
            long at = Clock.ElapsedMilliseconds;
            panel.Show();
            // Right after Show the panel's frame holds the keyboard, not its
            // page - the page has it once clicked, as in every release
            // before. Either way the key is the panel's and not the game's.
            StepResult shown = observe("Show on the panel @" + at, overlayThread, typeAfter: true);
            row(r, "HF14", "a panel that is shown takes the front and the keyboard",
                shown.Front == "panel" && toPanel(shown.KeyWentTo), "front " + shown.Front + ", key to " + shown.KeyWentTo);

            StepResult click = r.Plain = clickStep("the HUD's plain element while the panel is in front", window, PadX, PadY, overlayThread);
            row(r, "HF13", "a click into the HUD reaches its page and leaves the panel the front and the keyboard",
                click.PageGot("mousedown pad") && click.Front == "panel" && toPanel(click.KeyWentTo),
                pageDetail(click) + "; front " + click.Front + ", keyboard " + click.Keyboard + ", key to " + click.KeyWentTo);

            takeAll();
            at = Clock.ElapsedMilliseconds;
            panel.Hide();
            StepResult hidden = observe("Hide on the panel @" + at, overlayThread, typeAfter: true);
            row(r, "HF14b", "Hide on the panel hands the front and the keyboard to the game",
                hidden.GameKept && hidden.KeyWentTo == "game", keptDetail(hidden) + ", key to " + hidden.KeyWentTo);
        }

        /// <summary>
        /// Hide straight after a click into the HUD, with whatever that click
        /// left in place: does the game have the keyboard afterwards?
        /// </summary>
        private static void hideStep(VariantResult r, IWebOverlay overlay, IntPtr window, uint overlayThread)
        {
            focusGame();
            StepResult last = clickStep("the text field, right before Hide", window, FieldX, FieldY, overlayThread, typeAfter: false);
            r.HeldBeforeHide = !last.GameKept;
            takeAll();
            overlay.Hide();
            Thread.Sleep(800);
            IntPtr front = GetForegroundWindow();
            GUITHREADINFO afterHide = gui(game.ThreadId);
            r.HideGaveBack = front == game.Handle && afterHide.hwndFocus == game.Handle;
            r.AfterHide = "front " + Describe(front) + ", keyboard " + Describe(afterHide.hwndFocus);
            Console.WriteLine("-- after Hide: " + r.AfterHide);
            dump("overlay thread", take(overlayEvents));
            dump("game", game.Take());
            row(r, "HF7", "after Hide the game has the front and the keyboard", r.HideGaveBack,
                r.AfterHide + (r.HeldBeforeHide ? "; the HUD held them before Hide" : "; the HUD did not hold them before Hide"));
        }

        /// <summary>The rows that need the whole variant behind them.</summary>
        private static void judgeEnd(VariantResult r)
        {
            Variant v = r.Variant;
            if (v.Extended)
                row(r, "HF20", "with Diagnose off the library writes nothing to the log while the HUD is used",
                    r.InfoLines == 0 && r.WarningLines == 0, r.InfoLines + " info line(s), " + r.WarningLines + " warning(s)");
            if (v.Role == Role.Recipe && r.Judged)
            {
                // The recipe's hook is asked first and passes on nothing it
                // refuses, so the library's guard must count none of it: the
                // two do not both answer the same request.
                const string Shadow = "the recipe's hook is asked first, so the library's guard refuses nothing it already turned down";
                if (r.GuardFocus < 0)
                    Console.WriteLine("(HF24 [" + v.Name + "] not judged: this build has no keyboard guard to shadow)");
                else if (r.GuardHookStart == IntPtr.Zero || r.GuardHookEnd != r.GuardHookStart)
                {
                    // Counters that stay at 0 without a guard prove nothing,
                    // and a guard set again during the steps sits in front
                    // of the recipe's hook.
                    inconclusive++;
                    Console.WriteLine("INCONCLUSIVE " + label(r, "HF24", Shadow) + " ["
                        + (r.GuardHookStart == IntPtr.Zero ? "the library's guard was not in place during the variant"
                            : "the library's guard was set again during the variant, after the recipe's hook") + "]");
                }
                else
                {
                    int guardTotal = r.GuardFocus + r.GuardActivation;
                    rowIfStimulus(r, "HF24", Shadow,
                        r.FocusVetoes + r.ActivationVetoes > 0, "the recipe's hook refused nothing", guardTotal > 0, guardTotal == 0,
                        "the recipe refused focus " + r.FocusVetoes + ", activation " + r.ActivationVetoes
                        + "; the library's guard focus " + r.GuardFocus + ", activation " + r.GuardActivation);
                }
            }
            if (v.Role != Role.Counterproof || !(r.Shared || !v.Owned))
                return;
            if (!guardInstalled)
            {
                Console.WriteLine("(counterproof " + v.Name + " not judged: this build has no keyboard guard, so there is nothing to take away)");
                return;
            }
            string without = v.RemoveGuard ? "the keyboard guard" : "the MA_NOACTIVATE answer";
            string claim = label(r, "HF21", "without " + without
                + " a click into the HUD takes the keyboard again, so that half holds the contract");
            if (v.RemoveGuard && r.Removal != GuardRemoval.Removed)
            {
                inconclusive++;
                Console.WriteLine("INCONCLUSIVE " + claim + " [the guard was not taken away: " + removalText(r.Removal) + "]");
                return;
            }
            StepResult p = r.Plain;
            if (p == null || !p.PageGot("mousedown pad"))
            {
                inconclusive++;
                Console.WriteLine("INCONCLUSIVE " + claim + " [the click never reached the page]");
                return;
            }
            // Broken means the HUD has what the game should have kept - not
            // merely that the game lost it, which anything else can cause.
            string key = p.KeyWentTo ?? "";
            bool hudTook = isHud(p.Front) || isHud(p.Keyboard) || key.Contains("page") || key.Contains("HUD frame");
            bool gameKeptAll = p.GameKept && key == "game";
            string detail = keptDetail(p) + ", key to " + p.KeyWentTo;
            if (!hudTook && !gameKeptAll)
            {
                inconclusive++;
                Console.WriteLine("INCONCLUSIVE " + claim + " [neither the HUD nor the game holds the keyboard: " + detail + "]");
                return;
            }
            check(claim, hudTook, detail);
        }

        private static bool isHud(string described) =>
            described != null && (described == "HUD" || described.StartsWith("HUD child"));

        // ---- single steps -----------------------------------------------------

        /// <summary>One real click into the HUD, what it moved, and where a key goes afterwards.</summary>
        private static StepResult clickStep(string what, IntPtr window, int pageX, int pageY, uint overlayThread,
            Button button = Button.Left, bool typeAfter = true)
        {
            Program.RECTP box = Program.GetRect(window);
            int x = box.left + pageX, y = box.top + pageY;
            takeAll();
            long at = Clock.ElapsedMilliseconds;
            clickAt(x, y, button);
            return observe("a click on " + what + " at " + x + "," + y + " @" + at, overlayThread, typeAfter);
        }

        private static StepResult hoverStep(IntPtr window, uint overlayThread)
        {
            Program.RECTP box = Program.GetRect(window);
            takeAll();
            long at = Clock.ElapsedMilliseconds;
            hoverAt(box.left + PadX, box.top + PadY, 700);
            return observe("hovering over the plain element @" + at, overlayThread, typeAfter: true);
        }

        private static StepResult wheelStep(IntPtr window, uint overlayThread)
        {
            Program.RECTP box = Program.GetRect(window);
            SystemParametersInfo(SPI_GETMOUSEWHEELROUTING, 0, out uint routing, 0);
            takeAll();
            long at = Clock.ElapsedMilliseconds;
            wheelAt(box.left + PadX, box.top + PadY);
            return observe("a wheel turn over the plain element (wheel routing: " + routingName(routing) + ") @" + at,
                overlayThread, typeAfter: true);
        }

        private static StepResult dragOutStep(IntPtr window, uint overlayThread)
        {
            Program.RECTP box = Program.GetRect(window);
            takeAll();
            long at = Clock.ElapsedMilliseconds;
            dragFromTo(box.left + PadX, box.top + PadY, gameSpotX, gameSpotY);
            return observe("a press on the plain element released over the game @" + at, overlayThread, typeAfter: true);
        }

        /// <summary>
        /// A click on a select, its list left open. Measured, never judged:
        /// the list may be a window of the browser process, and nothing is
        /// typed while it is up - a key could land in it. A click on the
        /// plain element closes it again.
        /// </summary>
        private static void selectStep(IntPtr window, uint overlayThread)
        {
            Program.RECTP box = Program.GetRect(window);
            takeAll();
            long at = Clock.ElapsedMilliseconds;
            clickAt(box.left + SelectX, box.top + SelectY);
            observe("a click on a <select>, its list open @" + at, overlayThread, typeAfter: false);
            clickAt(box.left + PadX, box.top + PadY);
            Thread.Sleep(500);
            takeAll();
        }

        private static StepResult pageFocusStep(IWebOverlay overlay, string what, uint overlayThread)
        {
            takeAll();
            long at = Clock.ElapsedMilliseconds;
            overlay.Post("focus", what);
            // The page confirms the call. Up to three seconds for that before
            // looking, so a slow reply is not taken for a missing one - and
            // not swallowed by the key check that follows.
            string confirmation = "focus() on " + what + " returned";
            wait(() => { lock (pageEvents) return pageEvents.Exists(e => e.StartsWith(confirmation)); }, 3000);
            return observe((what == "window" ? "window.focus()" : "focus() on the " + what) + " from the page, no input @" + at,
                overlayThread, typeAfter: true);
        }

        /// <summary>
        /// Activation asked for in code on the overlay thread - not by a click,
        /// so the keyboard guard's second rule is the only thing in the way.
        /// </summary>
        private static StepResult activateOnOverlayThread(IntPtr window, uint overlayThread, out bool ran, out int guardRefused)
        {
            takeAll();
            int[] before = guardCounters();
            long at = Clock.ElapsedMilliseconds;
            IntPtr previouslyActive = IntPtr.Zero;
            ran = runOnOverlayThread(() => previouslyActive = SetActiveWindow(window));
            int[] after = guardCounters();
            guardRefused = before != null && after != null ? after[1] - before[1] : -1;
            Console.WriteLine("   SetActiveWindow(HUD) " + (ran ? "returned " + Describe(previouslyActive) : "did not run in time")
                + (guardRefused < 0 ? "" : "; the guard refused " + guardRefused + " activation(s) meanwhile"));
            return observe("SetActiveWindow(HUD) on the overlay thread @" + at, overlayThread, typeAfter: true);
        }

        /// <summary>
        /// The same asked for from the game's thread. Measured only: a hook
        /// on the overlay thread does not see an activation made on another
        /// thread, and the HUD does come to the front - a documented limit,
        /// not a promise. Nothing in the library makes such a call.
        /// </summary>
        private static StepResult foregroundFromGameThread(IntPtr window, uint overlayThread)
        {
            takeAll();
            long at = Clock.ElapsedMilliseconds;
            game.Invoke(() => SetForegroundWindow(window));
            return observe("SetForegroundWindow(HUD) on the game thread @" + at, overlayThread, typeAfter: true);
        }

        /// <summary>Whether a detachment survives the window changes a HUD goes through.</summary>
        private static void detachDurability(IWebOverlay overlay, IntPtr window, uint overlayThread)
        {
            Console.WriteLine("-- does the detachment last?");
            IWebOverlay second = createOverlay("HudFocusProbe second", hudOptions(interactive: false), Page, "second ",
                null, null, out _);
            Console.WriteLine("   after a second owned window was created: input state shared " + yes(sharedNow(overlayThread)));
            overlay.Hide();
            Thread.Sleep(500);
            overlay.Show();
            Thread.Sleep(700);
            Console.WriteLine("   after Hide and Show of the HUD: shared " + yes(sharedNow(overlayThread)));
            second.Dispose();
            Thread.Sleep(700);
            Console.WriteLine("   after the second window was disposed: shared " + yes(sharedNow(overlayThread)));
            takeAll();
            clickStep("the plain element after all that", window, PadX, PadY, overlayThread);
        }

        private static bool sharedNow(uint overlayThread)
        {
            focusGame();
            return gui(overlayThread).hwndActive == game.Handle;
        }

        /// <summary>
        /// What happened after an input: the page's events, the game's, the
        /// overlay thread's, the front and the keyboard - and, when asked,
        /// where a key goes now.
        /// </summary>
        private static StepResult observe(string what, uint overlayThread, bool typeAfter)
        {
            refuseIfReleaseLost();
            Thread.Sleep(900);
            var step = new StepResult { What = what };
            step.Page = take(pageEvents);
            List<string> gameEvents = game.Take(), overlay = take(overlayEvents);
            IntPtr front = GetForegroundWindow();
            GUITHREADINFO state = gui(game.ThreadId);
            GUITHREADINFO overlayState = gui(overlayThread);
            step.Front = Describe(front);
            step.Keyboard = Describe(state.hwndFocus);
            step.Capture = overlayState.hwndCapture;
            step.GameGotClick = gameEvents.Exists(e => e.StartsWith("WM_LBUTTONDOWN"));
            step.GameLost = gameEvents.FindAll(e => e.StartsWith("WM_KILLFOCUS")
                || e.StartsWith("WM_ACTIVATE WA_INACTIVE") || e.StartsWith("WM_ACTIVATEAPP off"));
            step.GameKept = front == game.Handle && state.hwndFocus == game.Handle && step.GameLost.Count == 0;
            Console.WriteLine("-- after " + what + ": front " + step.Front + ", keyboard " + step.Keyboard
                + "  [overlay thread: active " + Describe(overlayState.hwndActive) + ", focus " + Describe(overlayState.hwndFocus)
                + (overlayState.hwndCapture != IntPtr.Zero ? ", capture " + Describe(overlayState.hwndCapture) : "") + "]");
            dump("page", step.Page);
            dump("overlay thread", overlay);
            dump("game", gameEvents);
            if (typeAfter)
                step.KeyWentTo = typeAndSee();
            return step;
        }

        private static string typeAndSee()
        {
            string notTyped = typeKey();
            Thread.Sleep(500);
            List<string> gameKeys = game.Take(), pageKeys = take(pageEvents);
            var where = new List<string>();
            if (gameKeys.Exists(e => e.StartsWith(ProbeKeyDown)))
                where.Add("game");
            if (pageKeys.Exists(e => e.StartsWith("keydown")))
                where.Add("page");
            if (pageKeys.Exists(e => e.StartsWith("KeyPressed")))
                where.Add("HUD frame");
            if (pageKeys.Exists(e => e.StartsWith("panel keydown")))
                where.Add("panel");
            if (pageKeys.Exists(e => e.StartsWith("panel KeyPressed")))
                where.Add("panel frame");
            string result = notTyped ?? (where.Count == 0 ? "nowhere seen" : string.Join("+", where));
            Console.WriteLine("   a key pressed now reaches: " + result);
            dump("page", pageKeys);
            dump("game", gameKeys);
            dump("overlay thread", take(overlayEvents));
            return result;
        }

        private static bool toPanel(string keyWentTo) => keyWentTo == "panel" || keyWentTo == "panel frame";

        private static string keptDetail(StepResult s) =>
            "front " + s.Front + ", keyboard " + s.Keyboard
            + (s.GameLost.Count == 0 ? "" : ", the game saw " + string.Join("; ", s.GameLost));

        private static string pageDetail(StepResult s)
        {
            var seen = new List<string>();
            foreach (string e in s.Page)
            {
                int at = e.IndexOf("  @", StringComparison.Ordinal);
                seen.Add(at < 0 ? e : e.Substring(0, at));
            }
            return seen.Count == 0 ? "the page saw nothing" : "page: " + string.Join(", ", seen);
        }

        private static void printTable(List<VariantResult> results)
        {
            Console.WriteLine();
            Console.WriteLine("variant          role          shared | plain: page kept key        | field: page kept key        | Hide     | probe f/a | guard f/a");
            foreach (VariantResult r in results)
            {
                string name = r.Variant.Name + (repeatCount > 1 ? " #" + r.Pass : "");
                Console.WriteLine(name.PadRight(16) + " " + r.Variant.Role.ToString().ToLowerInvariant().PadRight(13) + " "
                    + yes(r.Shared).PadRight(6) + " | " + cells(r.Plain) + " | " + cells(r.Field) + " | "
                    + (r.HideGaveBack ? "game" : "NOT game").PadRight(8) + " | "
                    + (r.FocusVetoes + "/" + r.ActivationVetoes).PadRight(9) + " | "
                    + (r.GuardFocus < 0 ? "-" : r.GuardFocus + "/" + r.GuardActivation));
            }
        }

        private static string cells(StepResult s) =>
            s == null ? "-".PadRight(27)
                : ("      " + yes(s.PageGot("mousedown")).PadRight(4) + " " + yes(s.GameKept).PadRight(4) + " "
                    + (s.KeyWentTo ?? "-").PadRight(11));

        private static string yes(bool value) => value ? "yes" : "NO";

        // ---- the library's keyboard guard, from outside -----------------------

        private static FieldInfo guardField() =>
            hostType().GetField("focusHook", BindingFlags.NonPublic | BindingFlags.Static);

        /// <summary>The guard's hook handle; zero without one, or in a build without the guard.</summary>
        private static IntPtr guardHandle()
        {
            FieldInfo hook = guardField();
            return hook == null ? IntPtr.Zero : (IntPtr)hook.GetValue(null);
        }

        /// <summary>Whether this build has the guard, and whether it is in place.</summary>
        private static bool describeGuard()
        {
            FieldInfo hook = guardField();
            if (hook == null)
            {
                Console.WriteLine("keyboard guard: none in this build (before 1.13.0), so the counterproofs are not judged");
                return false;
            }
            IntPtr handle = (IntPtr)hook.GetValue(null);
            check("HF22 the keyboard guard is installed on the overlay thread once it runs", handle != IntPtr.Zero,
                handle == IntPtr.Zero ? "no hook" : "hook 0x" + handle.ToString("X"));
            return handle != IntPtr.Zero;
        }

        private static int[] guardCounters()
        {
            FieldInfo focus = hostType().GetField("focusRefusals", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo activation = hostType().GetField("activationRefusals", BindingFlags.NonPublic | BindingFlags.Static);
            if (focus == null || activation == null)
                return null;
            return new[] { (int)focus.GetValue(null), (int)activation.GetValue(null) };
        }

        /// <summary>
        /// Takes the guard away for a counterproof, on the overlay thread
        /// where it was set, and clears the library's handle as its own
        /// removal does.
        /// </summary>
        private static GuardRemoval removeLibraryGuard()
        {
            FieldInfo hook = guardField();
            if (hook == null)
                return GuardRemoval.NoGuardInBuild;
            var outcome = GuardRemoval.Failed;
            bool ran = runOnOverlayThread(() =>
            {
                var handle = (IntPtr)hook.GetValue(null);
                if (handle == IntPtr.Zero)
                    outcome = GuardRemoval.NoneInstalled;
                else if (UnhookWindowsHookEx(handle))
                {
                    hook.SetValue(null, IntPtr.Zero);
                    outcome = GuardRemoval.Removed;
                }
            });
            return ran ? outcome : GuardRemoval.Failed;
        }

        private static string removalText(GuardRemoval removal)
        {
            switch (removal)
            {
                case GuardRemoval.Removed: return "removed for this variant";
                case GuardRemoval.NoGuardInBuild: return "none in this build";
                case GuardRemoval.NoneInstalled: return "not installed, so there was nothing to remove";
                case GuardRemoval.Failed: return "could NOT be removed (the unhook failed or the overlay thread did not run it in time)";
                default: return "not asked";
            }
        }

        /// <summary>
        /// Sets the guard again after a counterproof, through the library's
        /// own installer, but only if it is gone - so a removal that ran
        /// after its time was up is still put right, and a guard that stayed
        /// is not set twice. Queued on the overlay thread behind the removal.
        /// Judged only on evidence: it passes when the guard was confirmed
        /// gone and is back, fails when the installer ran and left no hook,
        /// and a restore that has not run yet - the overlay thread stalled -
        /// is INCONCLUSIVE rather than a failure to install.
        /// </summary>
        private static void restoreLibraryGuard(GuardRemoval removal)
        {
            const string Row = "HF22b the keyboard guard can be installed again after a counterproof";
            try
            {
                FieldInfo hook = guardField();
                MethodInfo install = hostType().GetMethod("installFocusGuard", BindingFlags.NonPublic | BindingFlags.Static);
                var restoreRan = new ManualResetEventSlim(false);
                bool ran = runOnOverlayThread(() =>
                {
                    try
                    {
                        if ((IntPtr)hook.GetValue(null) == IntPtr.Zero)
                            install.Invoke(null, null);
                    }
                    finally
                    {
                        restoreRan.Set();
                    }
                });
                // Still queued: give it the time it may yet need before reading the handle.
                if (!ran)
                    restoreRan.Wait(5000);
                var handle = (IntPtr)hook.GetValue(null);
                Console.WriteLine("the library's keyboard guard is back: " + (handle != IntPtr.Zero ? "hook 0x" + handle.ToString("X") : "NOT installed"));
                if (handle != IntPtr.Zero)
                {
                    // After a removal that was not confirmed there may have
                    // been nothing to install, so only a confirmed one counts.
                    if (removal == GuardRemoval.Removed)
                        check(Row, true, "hook 0x" + handle.ToString("X") + (ran ? "" : ", set after the first five seconds"));
                }
                else if (restoreRan.IsSet)
                    check(Row, false, "the library's installer ran and left no hook");
                else
                {
                    inconclusive++;
                    Console.WriteLine("INCONCLUSIVE " + Row + " [the overlay thread has not run the restore after ten seconds,"
                        + " and the guard is still gone - later rows run without it]");
                }
            }
            catch (Exception ex)
            {
                check(Row, false, ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <summary>
        /// The guard dies with the overlay thread rather than with the process:
        /// shutting the thread down must take down a guard that was there,
        /// leave no stale handle, and the library's own unhook must not have
        /// failed - it warns if it does. Windows would drop a thread's hook
        /// with the thread anyway, so the warning is what shows the library
        /// removed it itself.
        /// </summary>
        private static void checkGuardRemovedAtShutdown()
        {
            FieldInfo hook = guardField();
            if (hook == null)
                return;
            var installed = (IntPtr)hook.GetValue(null);
            int warningsBefore = lineCount(warningLines);
            hostType().GetMethod("Shutdown", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
            var thread = (Thread)hostType().GetField("thread", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            bool ended = thread == null || thread.Join(10000);
            var left = (IntPtr)hook.GetValue(null);
            List<string> complaints;
            lock (warningLines)
                complaints = warningLines.GetRange(warningsBefore, warningLines.Count - warningsBefore)
                    .FindAll(w => w.Contains("keyboard guard"));
            check("HF23 shutting the overlay thread down removes the keyboard guard",
                installed != IntPtr.Zero && ended && left == IntPtr.Zero && complaints.Count == 0,
                (installed == IntPtr.Zero ? "NO guard was in place before" : "hook 0x" + installed.ToString("X") + " before")
                + ", " + (ended ? "thread ended" : "thread still running")
                + ", handle " + (left == IntPtr.Zero ? "cleared" : "0x" + left.ToString("X") + " left")
                + (complaints.Count == 0 ? ", no warning" : ", the library warned: " + string.Join("; ", complaints)));
        }

        /// <summary>Runs work on the overlay thread; false if it did not run within five seconds.</summary>
        private static bool runOnOverlayThread(Action action)
        {
            var done = new ManualResetEventSlim(false);
            Exception failure = null;
            MethodInfo post = hostType().GetMethod("Post", BindingFlags.NonPublic | BindingFlags.Static, null,
                new[] { typeof(Action) }, null);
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

        // ---- the game in front, clicks and keys ------------------------------

        /// <summary>
        /// Gives the stand-in game the front and the keyboard the way a player
        /// does: a real click on a part of it no HUD covers. That is also the
        /// one way this process is always allowed to change the foreground.
        /// </summary>
        private static void focusGame()
        {
            clickAt(gameSpotX, gameSpotY);
            Thread.Sleep(500);
            if (GetForegroundWindow() != game.Handle || gui(game.ThreadId).hwndFocus != game.Handle)
            {
                Console.WriteLine("   (a click on the game left the front with " + Describe(GetForegroundWindow())
                    + " and the keyboard with " + Describe(gui(game.ThreadId).hwndFocus) + "; the game takes them itself)");
                game.Invoke(() =>
                {
                    SetForegroundWindow(game.Handle);
                    SetActiveWindow(game.Handle);
                    SetFocus(game.Handle);
                });
                Thread.Sleep(300);
            }
            if (GetForegroundWindow() != game.Handle)
                throw new Program.DesktopBusyException("the stand-in game could not be brought to the front ("
                    + Describe(GetForegroundWindow()) + " is in front)");
            takeAll();
        }

        private static void clickAt(int x, int y, Button button = Button.Left)
        {
            refuseIfInputHeld();
            Program.RefuseForeignTarget(x, y);
            GetCursorPos(out POINT before);
            bool pressed = false;
            try
            {
                if (!mouseTo(x, y))
                    throw notTaken("mouse move");
                Thread.Sleep(120);
                // Asked again just before the press: a window can appear, a
                // hand on the mouse move it, or a key go down, in the moment
                // between.
                Program.RefuseForeignTarget(x, y);
                refuseIfMoved(x, y);
                refuseIfInputHeld();
                press(button, down: true);
                pressed = true;
                Thread.Sleep(70);
                // A hand that moved the mouse meanwhile still gets the
                // release over the press point, and the step is abandoned.
                bool moved = !cursorAt(x, y);
                releaseOver(button, x, y);
                pressed = false;
                if (moved)
                    throw busy("the mouse moved while the probe held a button");
                Thread.Sleep(80);
            }
            finally
            {
                if (pressed)
                    releaseOver(button, x, y);
                restoreCursor(before);
            }
        }

        /// <summary>
        /// The release that goes out whatever happened - a button left down
        /// is worse than a release in the wrong place - over the press point,
        /// which was a window of this probe, not wherever the mouse is now.
        /// If something has covered that point since, the log says so.
        /// </summary>
        private static void releaseOver(Button button, int x, int y)
        {
            SetCursorPos(x, y);
            if (!ownWindowAt(x, y))
                Console.WriteLine("WARN a button release went out over a window that is not this probe's, at " + x + "," + y);
            press(button, down: false);
        }

        private static bool ownWindowAt(int x, int y)
        {
            try
            {
                Program.RefuseForeignTarget(x, y);
                return true;
            }
            catch (Program.DesktopBusyException)
            {
                return false;
            }
        }

        private static void dragFromTo(int fromX, int fromY, int toX, int toY)
        {
            refuseIfInputHeld();
            Program.RefuseForeignTarget(fromX, fromY);
            Program.RefuseForeignTarget(toX, toY);
            GetCursorPos(out POINT before);
            bool pressed = false;
            try
            {
                if (!mouseTo(fromX, fromY))
                    throw notTaken("mouse move");
                Thread.Sleep(120);
                Program.RefuseForeignTarget(fromX, fromY);
                refuseIfMoved(fromX, fromY);
                refuseIfInputHeld();
                press(Button.Left, down: true);
                pressed = true;
                Thread.Sleep(100);
                for (int i = 1; i <= 8; i++)
                {
                    if (!mouseTo(fromX + (toX - fromX) * i / 8, fromY + (toY - fromY) * i / 8))
                        throw notTaken("mouse move during the drag");
                    Thread.Sleep(40);
                }
                Thread.Sleep(100);
                // The drop goes out only where the probe put the mouse, over
                // a window of its own. Anything else throws while the button
                // is still down, and the release goes out over the press
                // point instead, below.
                if (!cursorAt(toX, toY))
                    throw busy("the mouse moved while the probe dragged");
                Program.RefuseForeignTarget(toX, toY);
                press(Button.Left, down: false);
                pressed = false;
                Thread.Sleep(80);
            }
            finally
            {
                if (pressed)
                    releaseOver(Button.Left, fromX, fromY);
                restoreCursor(before);
            }
        }

        private static void hoverAt(int x, int y, int milliseconds)
        {
            refuseIfInputHeld();
            Program.RefuseForeignTarget(x, y);
            GetCursorPos(out POINT before);
            try
            {
                if (!mouseTo(x, y))
                    throw notTaken("mouse move");
                Thread.Sleep(milliseconds);
            }
            finally
            {
                restoreCursor(before);
            }
        }

        private static void wheelAt(int x, int y)
        {
            refuseIfInputHeld();
            Program.RefuseForeignTarget(x, y);
            GetCursorPos(out POINT before);
            try
            {
                if (!mouseTo(x, y))
                    throw notTaken("mouse move");
                Thread.Sleep(150);
                Program.RefuseForeignTarget(x, y);
                refuseIfMoved(x, y);
                // Wheel routing to the keyboard focus, or hybrid, hands the
                // turn to the window in front rather than the one under the
                // pointer - so that has to be the probe's as well.
                refuseIfForeign(GetForegroundWindow(), "turn the wheel");
                refuseIfInputHeld();
                if (!sendInput(new INPUTR { type = 0, mi = new MOUSEINPUTR { dwFlags = MOUSEEVENTF_WHEEL, mouseData = unchecked((uint)-120) } }))
                    throw notTaken("wheel turn");
                Thread.Sleep(150);
            }
            finally
            {
                restoreCursor(before);
            }
        }

        private static void press(Button button, bool down)
        {
            uint flags;
            uint data = 0;
            switch (button)
            {
                case Button.Right:
                    flags = down ? 0x0008u : 0x0010u;
                    break;
                case Button.Middle:
                    flags = down ? 0x0020u : 0x0040u;
                    break;
                case Button.X1:
                    flags = down ? 0x0080u : 0x0100u;
                    data = 1;   // XBUTTON1
                    break;
                default:
                    flags = down ? 0x0002u : 0x0004u;
                    break;
            }
            var input = new INPUTR { type = 0, mi = new MOUSEINPUTR { dwFlags = flags, mouseData = data } };
            if (sendInput(input))
                return;
            // A press Windows did not take is no press: the caller has not
            // marked the button down yet, so nothing gets released for it.
            if (down)
                throw notTaken(button + " button press");
            retryRelease(() => sendInput(input), button + " button");
        }

        /// <summary>
        /// A release Windows did not take is tried once more. If that fails
        /// too the button or key may still be down: the log says so, and
        /// every later step refuses to send anything, naming the probe's
        /// own release rather than a hand on the machine. Never throws - it
        /// runs in the finally blocks that put the cursor back.
        /// </summary>
        private static void retryRelease(Func<bool> send, string what)
        {
            Thread.Sleep(50);
            if (send())
                return;
            lostRelease = what;
            Console.WriteLine("WARN Windows did not take the release of the " + what + ", twice; it may still be down");
        }

        // Set when a release did not go out; nothing is sent or judged after that.
        private static string lostRelease;

        private static Program.DesktopBusyException notTaken(string what) =>
            busy("Windows did not take the probe's " + what + " (SendInput injected nothing, error " + sendInputError
                + ": the input is blocked - by UIPI or another program - or a secure screen or the lock screen has it)");

        /// <summary>
        /// After a release that did not go out nothing more is sent and no
        /// step is judged: a button or key that may still be down changes
        /// what every later step would see. Not "come back when the machine
        /// is free" - somebody has to check the button or key first.
        /// </summary>
        private static void refuseIfReleaseLost()
        {
            if (lostRelease != null)
                throw new Program.DesktopBusyException("the probe's own release of the " + lostRelease
                    + " did not go out, so it may still be down - make sure every mouse button and the J key are up,"
                    + " then run the mode again.");
        }

        /// <summary>
        /// Puts the cursor back where it was - unless a release did not go
        /// out: moving the mouse with a button that may still be down would
        /// drag whatever lies on the way.
        /// </summary>
        private static void restoreCursor(POINT before)
        {
            if (lostRelease == null)
                SetCursorPos(before.x, before.y);
            else
                Console.WriteLine("WARN the cursor stays where it is: a button may still be down, and moving it would drag");
        }

        /// <summary>
        /// Presses the probe key once, or says why it did not. Refuses outright
        /// while a window of another process is in front: the key would type
        /// into it.
        /// </summary>
        private static string typeKey()
        {
            refuseIfInputHeld();
            IntPtr front = GetForegroundWindow();
            if (front == IntPtr.Zero)
                return "not typed: no window in front";
            refuseIfForeign(front);
            if (!keyEvent(ProbeKey, up: false))
                throw notTaken("key press");
            Thread.Sleep(40);
            IntPtr during = GetForegroundWindow();
            if (!keyEvent(ProbeKey, up: true))
                retryRelease(() => keyEvent(ProbeKey, up: true), "probe key");
            // Asked again between press and release; the release goes out
            // regardless, a key left down is worse.
            if (during != IntPtr.Zero && during != front)
                refuseIfForeign(during);
            // A key-up that did not go out stops the run here, before the
            // step that typed is judged.
            refuseIfReleaseLost();
            return null;
        }

        private static void refuseIfForeign(IntPtr front, string what = "type")
        {
            IntPtr root = GetAncestor(front, GA_ROOT);
            GetWindowThreadProcessId(root, out uint owner);
            if (owner != OwnProcess)
                throw busy("refusing to " + what + ": the window in front belongs to "
                    + (front == IntPtr.Zero ? "nobody" : "process " + owner) + ", not to this probe");
        }

        /// <summary>
        /// Nothing goes out while a modifier or a mouse button is held: a held
        /// Ctrl turns the probe key into a shortcut, and either means someone
        /// is using the machine.
        /// </summary>
        private static void refuseIfInputHeld()
        {
            refuseIfReleaseLost();
            foreach (int key in HeldKeys)
                if ((GetAsyncKeyState(key) & 0x8000) != 0)
                    throw busy("refusing to send input: key 0x" + key.ToString("X2") + " is held down");
        }

        // The left, right and middle buttons, X1 and X2, Shift, Ctrl, Alt,
        // both Windows keys, and the probe key - which a key-up that did not
        // go out, in this run or an earlier one, may have left down.
        private static readonly int[] HeldKeys = { 0x01, 0x02, 0x04, 0x05, 0x06, 0x10, 0x11, 0x12, 0x5B, 0x5C, ProbeKey };

        private static void refuseIfMoved(int x, int y)
        {
            if (!cursorAt(x, y))
                throw busy("the mouse is not where the probe put it, so somebody moved it");
        }

        private static bool cursorAt(int x, int y)
        {
            GetCursorPos(out POINT now);
            return Math.Abs(now.x - x) <= 2 && Math.Abs(now.y - y) <= 2;
        }

        private static Program.DesktopBusyException busy(string reason) =>
            new Program.DesktopBusyException(reason + " - run the mode again when the machine is free.");

        // ---- what the overlay thread does ----------------------------------

        private static readonly HookProc CbtProc = onCbt;
        private static readonly HookProc ReturnProc = onCallWndProcReturn;
        private static readonly WndProc Subclass = onSubclass;
        private static readonly IntPtr SubclassPointer = Marshal.GetFunctionPointerForDelegate(Subclass);
        private static IntPtr previousProc;

        /// <summary>
        /// Who asks for the keyboard and the activation on the overlay thread,
        /// the probe's veto in the variants that ask for one, and what the
        /// rest of the chain - the library's guard among it - answered.
        /// </summary>
        private static IntPtr onCbt(int code, IntPtr wParam, IntPtr lParam)
        {
            string line = null;
            bool veto = false;
            try
            {
                IntPtr hud = Volatile.Read(ref hudWindow);
                Variant variant = Volatile.Read(ref current);
                if (code == HCBT_SETFOCUS)
                {
                    bool intoHud = hud != IntPtr.Zero && wParam != IntPtr.Zero && inside(wParam, hud);
                    veto = intoHud && variant != null && variant.VetoFocus;
                    line = "HCBT_SETFOCUS to " + Describe(wParam) + " from " + Describe(lParam);
                    if (veto)
                        Interlocked.Increment(ref vetoFocusCount);
                }
                else if (code == HCBT_ACTIVATE)
                {
                    // CBTACTIVATESTRUCT: BOOL fMouse first.
                    bool byClick = lParam != IntPtr.Zero && Marshal.ReadInt32(lParam) != 0;
                    bool ofHud = hud != IntPtr.Zero && wParam != IntPtr.Zero && inside(wParam, hud);
                    veto = ofHud && variant != null && variant.VetoActivation && (!byClick || variant.VetoClickActivation);
                    line = "HCBT_ACTIVATE of " + Describe(wParam) + (byClick ? " by a click" : " not by a click");
                    if (veto)
                        Interlocked.Increment(ref vetoActivationCount);
                }
            }
            catch
            {
            }
            if (veto)
            {
                // Returning 1 is a request; what it achieved shows in the
                // events and the state that follow, not here.
                record(overlayEvents, line + " - the probe's veto returned 1");
                return (IntPtr)1;
            }
            IntPtr answer = CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            if (line != null)
                record(overlayEvents, line + (answer != IntPtr.Zero ? " - refused further down the chain" : ""));
            return answer;
        }

        /// <summary>
        /// The answers the HUD's windows gave - WM_MOUSEACTIVATE above all,
        /// which is the library's own answer unless a subclass of the
        /// probe's answers first.
        /// </summary>
        private static IntPtr onCallWndProcReturn(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                IntPtr hud = Volatile.Read(ref hudWindow);
                if (code >= 0 && lParam != IntPtr.Zero && hud != IntPtr.Zero)
                {
                    CWPRETSTRUCT m = Marshal.PtrToStructure<CWPRETSTRUCT>(lParam);
                    if (m.hwnd != IntPtr.Zero && inside(m.hwnd, hud))
                    {
                        string line = null;
                        switch (m.message)
                        {
                            case WM_MOUSEACTIVATE: line = "WM_MOUSEACTIVATE answered " + mouseActivateName(m.lResult.ToInt64()); break;
                            case WM_ACTIVATE: line = "WM_ACTIVATE " + activateName(m.wParam); break;
                            case WM_SETFOCUS: line = "WM_SETFOCUS"; break;
                            case WM_KILLFOCUS: line = "WM_KILLFOCUS"; break;
                            case WM_NCACTIVATE: line = "WM_NCACTIVATE " + (m.wParam != IntPtr.Zero ? "on" : "off"); break;
                            case WM_ACTIVATEAPP: line = "WM_ACTIVATEAPP " + (m.wParam != IntPtr.Zero ? "on" : "off"); break;
                        }
                        if (line != null)
                            record(overlayEvents, line + " at " + Describe(m.hwnd));
                    }
                }
            }
            catch
            {
            }
            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        private static IntPtr onSubclass(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            Variant variant = Volatile.Read(ref current);
            if (variant != null)
            {
                if (message == WM_MOUSEACTIVATE && variant.MouseActivate != 0)
                    return (IntPtr)variant.MouseActivate;
                if (variant.SwallowPress && (message == WM_LBUTTONDOWN || message == WM_LBUTTONUP))
                {
                    record(overlayEvents, (message == WM_LBUTTONDOWN ? "WM_LBUTTONDOWN" : "WM_LBUTTONUP")
                        + " swallowed by the probe, the library never sees it");
                    return IntPtr.Zero;
                }
            }
            return CallWindowProc(Volatile.Read(ref previousProc), hwnd, message, wParam, lParam);
        }

        private static bool inside(IntPtr window, IntPtr root) =>
            window == root || GetAncestor(window, GA_ROOT) == root;

        /// <summary>
        /// What a window says when asked whether a left click may activate
        /// it - the question Windows puts before every click. Asking
        /// activates nothing: only the system acts on the answer.
        /// </summary>
        private static long mouseActivateAnswer(IntPtr window) =>
            SendMessage(window, WM_MOUSEACTIVATE, window, (IntPtr)(((int)WM_LBUTTONDOWN << 16) | HTCLIENT)).ToInt64();

        private static void describeWindow(string what, IntPtr window, uint overlayThread)
        {
            Program.RECTP box = Program.GetRect(window);
            Console.WriteLine(what + " 0x" + window.ToString("X") + " on overlay thread " + overlayThread
                + ", owner " + Describe(GetWindow(window, GW_OWNER))
                + ", ex-style 0x" + GetWindowLongPtr(window, GWL_EXSTYLE).ToInt64().ToString("X")
                + ", at " + box.left + "," + box.top + " " + (box.right - box.left) + "x" + (box.bottom - box.top));
            EnumChildWindows(window, (child, unused) =>
            {
                uint thread = GetWindowThreadProcessId(child, out uint process);
                Console.WriteLine("   child 0x" + child.ToString("X") + " " + className(child)
                    + (process == OwnProcess ? " on thread " + thread : " of process " + process)
                    + (IsWindowVisible(child) ? ", visible" : ", hidden"));
                return true;
            }, IntPtr.Zero);
        }

        // ---- bookkeeping ----------------------------------------------------

        private static OverlayOptions hudOptions(bool interactive) => new OverlayOptions
        {
            Transparent = true,
            Interactive = interactive,
            Frame = false,
            Width = HudWidth,
            Height = HudHeight,
            RememberBounds = false,
            CloseKeys = new int[0],
        };

        private static OverlayOptions panelOptions() => new OverlayOptions
        {
            Transparent = false,
            Frame = false,
            Width = PanelWidth,
            Height = PanelHeight,
            RememberBounds = false,
            CloseKeys = new int[0],
        };

        private static IWebOverlay createOverlay(string title, OverlayOptions options, string html, string prefix,
            int? x, int? y, out IntPtr window)
        {
            bool loaded = false, failed = false;
            IWebOverlay overlay = WebOverlays.Create(title, options);
            if (overlay == null)
            {
                Console.WriteLine("FAIL create returned null for '" + title + "'");
                Environment.Exit(1);
            }
            if (x.HasValue || y.HasValue)
                overlay.SetBounds(x, y, null, null);
            overlay.Failed += () => failed = true;
            overlay.PageLoaded += () => loaded = true;
            overlay.ChannelMessage += (channel, payload) => { if (channel == "ev") record(pageEvents, prefix + payload); };
            overlay.KeyPressed += key => record(pageEvents, prefix + "KeyPressed 0x" + key.ToString("X2"));
            overlay.LoadHtml(html);
            wait(() => loaded || failed, 30000);
            Thread.Sleep(1000);
            // Asked up to three times: an older window of the same title that
            // is destroyed in the middle of the search ends it early.
            window = IntPtr.Zero;
            int found = 0;
            for (int attempt = 0; attempt < 3 && window == IntPtr.Zero; attempt++)
            {
                if (attempt > 0)
                    Thread.Sleep(500);
                window = findNewWindow(title, out found);
            }
            if (!loaded || failed || window == IntPtr.Zero)
            {
                Console.WriteLine("FAIL '" + title + "' did not come up (loaded=" + loaded + " failed=" + failed
                    + ", new windows of that title: " + found + ")");
                Environment.Exit(1);
            }
            return overlay;
        }

        /// <summary>
        /// The one new top-level window of this process with that title.
        /// FindWindow returns whichever match is first in z-order, which can
        /// be an older window of the same title still being torn down, or
        /// another overlay that shares the title.
        /// </summary>
        private static IntPtr findNewWindow(string title, out int found)
        {
            knownWindows.RemoveWhere(known => !IsWindow(known));
            var fresh = new List<IntPtr>();
            IntPtr candidate = IntPtr.Zero;
            while ((candidate = FindWindowEx(IntPtr.Zero, candidate, null, title)) != IntPtr.Zero)
            {
                GetWindowThreadProcessId(candidate, out uint process);
                if (process == OwnProcess && !knownWindows.Contains(candidate))
                    fresh.Add(candidate);
            }
            found = fresh.Count;
            if (fresh.Count != 1)
                return IntPtr.Zero;
            knownWindows.Add(fresh[0]);
            return fresh[0];
        }

        private static void setGameWindow(IntPtr window) =>
            hostType().GetProperty("GameWindow", BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, window);

        /// <summary>Keeps what the library writes through one of its log sinks, on top of the probe's own.</summary>
        private static void hookLog(string sink, List<string> into)
        {
            FieldInfo field = hostType().GetField(sink, BindingFlags.NonPublic | BindingFlags.Static);
            var previous = (Action<string>)field.GetValue(null);
            field.SetValue(null, (Action<string>)(line =>
            {
                lock (into)
                    into.Add(line);
                previous?.Invoke(line);
            }));
        }

        private static int lineCount(List<string> lines)
        {
            lock (lines)
                return lines.Count;
        }

        private static void record(List<string> list, string line)
        {
            line += "  @" + Clock.ElapsedMilliseconds;
            lock (list)
                list.Add(line);
        }

        private static List<string> take(List<string> list)
        {
            lock (list)
            {
                var copy = new List<string>(list);
                list.Clear();
                return copy;
            }
        }

        private static void takeAll()
        {
            take(pageEvents);
            take(overlayEvents);
            game.Take();
        }

        private static void dump(string source, List<string> lines)
        {
            foreach (string line in lines)
                Console.WriteLine("   [" + source + "] " + line);
        }

        private static string threadState(uint thread)
        {
            GUITHREADINFO info = gui(thread);
            return "active " + Describe(info.hwndActive) + ", focus " + Describe(info.hwndFocus);
        }

        private static GUITHREADINFO gui(uint thread)
        {
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            GetGUIThreadInfo(thread, ref info);
            return info;
        }

        private static string Describe(IntPtr window)
        {
            if (window == IntPtr.Zero)
                return "none";
            if (game != null && window == game.Handle)
                return "game";
            IntPtr hud = Volatile.Read(ref hudWindow);
            if (hud != IntPtr.Zero && window == hud)
                return "HUD";
            IntPtr panel = Volatile.Read(ref panelWindow);
            if (panel != IntPtr.Zero && window == panel)
                return "panel";
            GetWindowThreadProcessId(window, out uint process);
            string whose = process == OwnProcess ? "" : " of process " + process;
            IntPtr root = GetAncestor(window, GA_ROOT);
            if (hud != IntPtr.Zero && root == hud)
                return "HUD child " + className(window) + whose;
            if (panel != IntPtr.Zero && root == panel)
                return "panel child " + className(window) + whose;
            return className(window) + (process == OwnProcess ? " (this probe)" : whose);
        }

        private static string className(IntPtr window)
        {
            var name = new StringBuilder(256);
            GetClassName(window, name, name.Capacity);
            return name.ToString();
        }

        private static string activateName(IntPtr wParam)
        {
            switch ((int)((long)wParam & 0xFFFF))
            {
                case 0: return "WA_INACTIVE";
                case 1: return "WA_ACTIVE";
                case 2: return "WA_CLICKACTIVE";
                default: return "0x" + ((long)wParam).ToString("X");
            }
        }

        private static string mouseActivateName(long answer)
        {
            switch (answer)
            {
                case MA_ACTIVATE: return "MA_ACTIVATE";
                case MA_ACTIVATEANDEAT: return "MA_ACTIVATEANDEAT";
                case MA_NOACTIVATE: return "MA_NOACTIVATE";
                case MA_NOACTIVATEANDEAT: return "MA_NOACTIVATEANDEAT";
                default: return answer.ToString();
            }
        }

        private static string routingName(uint routing)
        {
            switch (routing)
            {
                case 0: return "to the keyboard focus";
                case 1: return "hybrid";
                case 2: return "to the window under the mouse";
                default: return routing.ToString();
            }
        }

        // ---- the stand-in game ------------------------------------------------

        /// <summary>
        /// A game window on a thread of its own, with a message loop of its
        /// own. The probe's main thread sleeps between steps, and a window
        /// there would leave every message sent to it waiting, the
        /// activation messages included. By default it answers at once; with
        /// --frame-pump it answers once per 16 ms frame, as Unity's loop does.
        /// </summary>
        private sealed class StandInGame
        {
            internal IntPtr Handle;
            internal uint ThreadId;
            private readonly List<string> events = new List<string>();
            private readonly Queue<Action> work = new Queue<Action>();
            private WndProc proc;

            // A window class belongs to the window procedure that registered it,
            // so a second stand-in (another application, Round15.cs) needs a
            // class of its own to have its work run on its own thread.
            private string className = GameClass;

            internal static StandInGame Start(int x, int y, int width, int height, bool framePump, string className = GameClass)
            {
                var game = new StandInGame { className = className };
                var ready = new ManualResetEventSlim(false);
                var thread = new Thread(() => game.run(x, y, width, height, framePump, ready)) { IsBackground = true, Name = "StandInGame" };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait(5000);
                return game.Handle == IntPtr.Zero ? null : game;
            }

            internal List<string> Take() => take(events);

            /// <summary>Runs an action on the game's thread and waits for it.</summary>
            internal void Invoke(Action action)
            {
                var done = new ManualResetEventSlim(false);
                lock (work)
                    work.Enqueue(() => { try { action(); } finally { done.Set(); } });
                PostMessage(Handle, WM_RUNWORK, IntPtr.Zero, IntPtr.Zero);
                done.Wait(3000);
            }

            internal void Close() => Invoke(() => DestroyWindow(Handle));

            private void run(int x, int y, int width, int height, bool framePump, ManualResetEventSlim ready)
            {
                try
                {
                    ThreadId = GetCurrentThreadId();
                    proc = wndProc;
                    var windowClass = new WNDCLASSEX
                    {
                        cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                        lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
                        hInstance = GetModuleHandle(null),
                        hCursor = LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW),
                        hbrBackground = CreateSolidBrush(0x00284828),
                        lpszClassName = className,
                    };
                    RegisterClassEx(ref windowClass);
                    Handle = CreateWindowEx(0, className, "HudFocusProbe game", WS_POPUP | WS_VISIBLE,
                        x, y, width, height, IntPtr.Zero, IntPtr.Zero, windowClass.hInstance, IntPtr.Zero);
                }
                finally
                {
                    ready.Set();
                }
                if (Handle == IntPtr.Zero)
                    return;
                if (!framePump)
                {
                    while (GetMessage(out MSG message, IntPtr.Zero, 0, 0) > 0)
                    {
                        TranslateMessage(ref message);
                        DispatchMessage(ref message);
                    }
                    return;
                }
                // Whatever arrived since the last frame, then a frame's worth
                // of work during which nothing is answered.
                while (true)
                {
                    while (PeekMessage(out MSG message, IntPtr.Zero, 0, 0, PM_REMOVE))
                    {
                        if (message.message == WM_QUIT)
                            return;
                        TranslateMessage(ref message);
                        DispatchMessage(ref message);
                    }
                    Thread.Sleep(16);
                }
            }

            private IntPtr wndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
            {
                switch (message)
                {
                    case WM_ACTIVATE: record(events, "WM_ACTIVATE " + activateName(wParam)); break;
                    case WM_SETFOCUS: record(events, "WM_SETFOCUS"); break;
                    case WM_KILLFOCUS: record(events, "WM_KILLFOCUS, keyboard to " + Describe(wParam)); break;
                    case WM_ACTIVATEAPP: record(events, "WM_ACTIVATEAPP " + (wParam != IntPtr.Zero ? "on" : "off")); break;
                    case WM_NCACTIVATE: record(events, "WM_NCACTIVATE " + (wParam != IntPtr.Zero ? "on" : "off")); break;
                    case WM_MOUSEACTIVATE: record(events, "WM_MOUSEACTIVATE"); break;
                    case WM_LBUTTONDOWN: record(events, "WM_LBUTTONDOWN"); break;
                    case WM_KEYDOWN: record(events, "WM_KEYDOWN 0x" + ((long)wParam).ToString("X2")); break;
                    case WM_DESTROY:
                        PostQuitMessage(0);
                        break;
                    case WM_RUNWORK:
                        while (true)
                        {
                            Action next;
                            lock (work)
                            {
                                if (work.Count == 0)
                                    break;
                                next = work.Dequeue();
                            }
                            next();
                        }
                        return IntPtr.Zero;
                }
                return DefWindowProc(hwnd, message, wParam, lParam);
            }
        }

        // ---- interop ------------------------------------------------------------

        private const string GameClass = "HudFocusProbeGame";

        private const uint WM_DESTROY = 0x0002;
        private const uint WM_ACTIVATE = 0x0006;
        private const uint WM_SETFOCUS = 0x0007;
        private const uint WM_KILLFOCUS = 0x0008;
        private const uint WM_QUIT = 0x0012;
        private const uint WM_ACTIVATEAPP = 0x001C;
        private const uint WM_MOUSEACTIVATE = 0x0021;
        private const uint WM_NCACTIVATE = 0x0086;
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_RUNWORK = 0x8000 + 17;   // WM_APP + 17

        private const int MA_ACTIVATE = 1;
        private const int MA_ACTIVATEANDEAT = 2;
        private const int MA_NOACTIVATE = 3;
        private const int MA_NOACTIVATEANDEAT = 4;
        private const int HTCLIENT = 1;
        private const int WH_CBT = 5;
        private const int WH_CALLWNDPROCRET = 12;
        private const int HCBT_ACTIVATE = 5;
        private const int HCBT_SETFOCUS = 9;
        private const int GWLP_WNDPROC = -4;
        private const int GWL_EXSTYLE = -20;
        private const uint GW_OWNER = 4;
        private const uint GA_ROOT = 2;
        private const int IDC_ARROW = 32512;
        private const uint WS_POPUP = 0x80000000;
        private const uint WS_VISIBLE = 0x10000000;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint PM_REMOVE = 0x0001;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const uint SPI_GETMOUSEWHEELROUTING = 0x201C;

        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        private delegate bool EnumProc(IntPtr hwnd, IntPtr param);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x, y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int left, top, right, bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct GUITHREADINFO
        {
            public int cbSize;
            public uint flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public RECT rcCaret;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CWPRETSTRUCT
        {
            public IntPtr lResult;
            public IntPtr lParam;
            public IntPtr wParam;
            public uint message;
            public IntPtr hwnd;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public int cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszMenuName;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
            public IntPtr hIconSm;
        }

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr SetActiveWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr window);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr window, uint command);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
        private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

        [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
        private static extern IntPtr CallWindowProc(IntPtr previous, IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);

        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr param);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr window);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "FindWindowExW")]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string title);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        private static extern bool SystemParametersInfo(uint action, uint param, out uint value, uint update);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClassExW")]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX windowClass);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW", SetLastError = true)]
        private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
        private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "GetMessageW")]
        private static extern int GetMessage(out MSG message, IntPtr window, uint min, uint max);

        [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
        private static extern bool PeekMessage(out MSG message, IntPtr window, uint min, uint max, uint remove);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG message);

        [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
        private static extern IntPtr DispatchMessage(ref MSG message);

        [DllImport("user32.dll", EntryPoint = "PostMessageW")]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int exitCode);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr window);

        [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
        private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(uint color);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")]
        private static extern IntPtr GetModuleHandle(string module);
    }
}
