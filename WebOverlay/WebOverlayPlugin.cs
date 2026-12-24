using BepInEx;
using BepInEx.Configuration;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
#if SPT50
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using BepInEx.Unity.IL2CPP.Configuration;
#endif

namespace WebOverlay
{
    /// <summary>
    /// Library plugin. It hosts no interface of its own; it exists so mods can
    /// depend on one shared browser instead of each carrying its own, and so
    /// the game window and the overlay thread are found and shut down once.
    /// </summary>
    [BepInPlugin(Branding.PluginGuid, Branding.PluginName, Branding.PluginVersion)]
#if SPT50
    public class WebOverlayPlugin : BasePlugin
#else
    public class WebOverlayPlugin : BaseUnityPlugin
#endif
    {
        /// <summary>
        /// Off by default: it is a tool for answering one specific kind of
        /// report - "the mouse stopped working while a panel was open" - which
        /// cannot be told from correct behaviour without knowing which window
        /// the OS has in front.
        /// </summary>
        internal static ConfigEntry<bool> DiagnoseCursor;

        /// <summary>
        /// Off by default like its neighbour, and for the same reason: it
        /// answers a bug report and is of no use to a player.
        /// </summary>
        internal static ConfigEntry<bool> DiagnosePage;

#if SPT50
        // Under IL2CPP the plugin class is a plain object that Unity sends no
        // messages to; WebOverlayDriver hands them on to the methods below.
        private ManualLogSource Logger => Log;

        public override void Load()
#else
        private void Awake()
#endif
        {
            // Behind Advanced: this answers one kind of bug report and is of no
            // use to a player, and the section is the only thing this library
            // puts in the settings menu - so an ordinary player now sees
            // nothing from it, which is the correct amount for a library.
            DiagnoseCursor = Config.Bind("Diagnostics", "Log cursor state", false,
                new ConfigDescription(
                    "Writes one line whenever the foreground window or the cursor state changes,"
                    + " and when an interactive HUD asks for the keyboard focus or an activation and is refused."
                    + " Also writes the game's quit signals with the windows that are in front and active at that moment,"
                    + " how long the library's own shutdown took, and a line when an interactive HUD shows its own copy"
                    + " of a cursor image."
                    + " Also writes overlay show and hide, window bounds and move requests, certificate decisions,"
                    + " dropped or refused navigations, the cursor-capture state and a few start-up notes."
                    + " Only useful when reporting a problem with the mouse, the keyboard or a game that does not close.",
                    null,
                    new ConfigurationManagerAttributes
                    {
                        DispName = "Log cursor state",
                        IsAdvanced = true,
                    }));
            OverlayHost.Diagnose = DiagnoseCursor.Value;
            DiagnoseCursor.SettingChanged += (_, __) => OverlayHost.Diagnose = DiagnoseCursor.Value;

            // A second question, and a different one: not what the window is
            // doing, but what the page says went wrong inside it. Nothing
            // reaches the log from in there otherwise - a refused font renders
            // as a silent fallback, and a player's report says "it looks
            // wrong" and nothing more.
            DiagnosePage = Config.Bind("Diagnostics", "Log page problems", false,
                new ConfigDescription(
                    "Writes a line when a mod's page reports a script error, a rejected promise,"
                    + " a console error or a font that would not load. Takes effect for windows"
                    + " opened after it is switched on - not for one already on screen."
                    + " Only useful when reporting a problem"
                    + " with how a mod's window looks.",
                    null,
                    new ConfigurationManagerAttributes
                    {
                        DispName = "Log page problems",
                        IsAdvanced = true,
                    }));
            OverlayHost.DiagnosePage = DiagnosePage.Value;
            DiagnosePage.SettingChanged += (_, __) =>
            {
                OverlayHost.DiagnosePage = DiagnosePage.Value;
                OverlayHost.ResetPageDiagnostics();
            };
#if SPT50
            // Lambdas, because the log methods are overloaded here (there is a
            // second form for interpolated strings). Guarded, because most
            // lines are written on the overlay thread, and on this runtime an
            // exception that leaves a thread ends the process: a log listener
            // that throws must not be able to do that.
            OverlayHost.LogInfo = line =>
            {
                try
                {
                    this.Logger.LogInfo(line);
                }
                catch
                {
                }
            };
            OverlayHost.LogWarning = line =>
            {
                try
                {
                    this.Logger.LogWarning(line);
                }
                catch
                {
                }
            };
#else
            OverlayHost.LogInfo = this.Logger.LogInfo;
            OverlayHost.LogWarning = this.Logger.LogWarning;
#endif
            OverlayHost.GameWindow = findGameWindow();
            // This component's Update is the main thread, so from here on
            // overlays created with DispatchOnMainThread can be served.
            OverlayHost.MainThreadPumpAvailable = true;
            // Only Unity knows the display mode, and the rest of the library
            // deliberately does not know Unity; this is how Show() can refuse
            // exclusive fullscreen without every consumer remembering to.
            // The probe answers from a value Update caches, not from Unity
            // directly: it is asked on the overlay thread, and
            // Screen.fullScreenMode is not one of Unity's thread-safe
            // bindings - the throw was swallowed as "supported", so the
            // refusal never fired in the game before 1.11.0. Seeded here so
            // a consumer asking from its own Awake, before this Update ran,
            // is not told "supported" by a default.
            displayModeSupported = Screen.fullScreenMode != FullScreenMode.ExclusiveFullScreen;
            OverlayHost.DisplayModeProbe = () => displayModeSupported;
            // Whether the game is holding the mouse rather than lending it to
            // the player. ClickThroughWhenUnfocused only matters then; in a
            // menu the cursor is free and a window may be clicked as usual.
            OverlayHost.CursorCapturedProbe = () =>
                !Cursor.visible || Cursor.lockState == CursorLockMode.Locked;

#if !SPT50
            if (OverlayHost.GameWindow == IntPtr.Zero)
                this.Logger.LogWarning("the game window was not found; overlays will be unparented.");
#endif

            // Unity's scripting reference points to this as the guaranteed quit
            // event (on its wantsToQuit page). That no quit is called off after
            // it was not tested here: no quit was called off in the tests.
            // Measured in the game, all on the main thread in one frame:
            // wantsToQuit, then OnApplicationQuit 3 to 17 ms later in the main
            // menu (17 to 39 ms in a raid), then this handler 17 to 41 ms after
            // that in the main menu (26 to 38 ms in a raid). The handlers
            // subscribed after this one follow at once in a build without the
            // wait, and later by the length of the wait in stop(). OnDestroy
            // came 416 to 562 ms after the test plugin's handler in the main
            // menu and about 0.95 to 1.25 s after it in a raid.
            // So a consumer that disposes in OnDestroy finds the library
            // stopping already. One that disposes earlier (OnApplicationQuit,
            // or Dispose() and Quit() in the same frame) can leave the overlay
            // thread inside a call that waits for the game's thread, which no
            // longer dispatches; stop() is meant to free it (see there for
            // what was measured where). The two Diagnose lines of onQuitting
            // and OnDestroy show the order.
            // wantsToQuit is not used: it only asks, and a later handler can
            // still say no. OnApplicationQuit is not used either: the
            // engine's obsolete Application.CancelQuit was made to be called
            // from inside it, so a quit may still be called off there
            // (whether this engine version honours that was not checked), and
            // a library that stopped for a quit that did not happen would
            // stay stopped for the rest of the session, which is worse than
            // the case it would cover.
#if SPT50
            // Converted once and kept, so that the removal hands the game the
            // very object it was given and nothing depends on what a second
            // conversion of the same method would return.
            quittingHandler = onQuitting;
            quittingNative = quittingHandler;
            Application.add_quitting(quittingNative);
            attachDriver();
#else
            Application.quitting += onQuitting;
#endif

            this.Logger.LogInfo(Branding.PluginName + " " + Branding.PluginVersion + " ready.");
        }

#if SPT50
        private Action quittingHandler;
        private Il2CppSystem.Action quittingNative;

        // BepInEx may load plugins before the game window is visible, so a
        // search that failed in Load is repeated. Bounded by time rather than
        // frames, because the frame rate during the game's start varies widely;
        // the minimum of tries keeps one long hitch from using up the time.
        private const double GameWindowSearchSeconds = 10;
        private const int GameWindowSearchMinTries = 10;

        private System.Diagnostics.Stopwatch gameWindowSearch;
        private int gameWindowTries;

        private void attachDriver()
        {
            if (OverlayHost.GameWindow == IntPtr.Zero)
                gameWindowSearch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                WebOverlayDriver.Owner = this;
                AddComponent<WebOverlayDriver>();
            }
            catch (Exception ex)
            {
                // MainThreadPumpAvailable stays true although nothing will
                // pump: otherwise main-thread handlers run on the overlay
                // thread, which is not attached to IL2CPP, and one that
                // touches Unity can end the process. Queued and never
                // delivered is the safe failure.
                this.Logger.LogWarning("the per-frame component could not be added (" + ex.GetType().Name + ": "
                    + ex.Message + "); main-thread events will not be delivered and the cursor handling will not work.");
                // The retry that would report this runs from the component.
                if (OverlayHost.GameWindow == IntPtr.Zero)
                    this.Logger.LogWarning("the game window was not found; overlays will be unparented.");
            }
        }

        private void retryGameWindow()
        {
            if (stopped || gameWindowSearch == null)
                return;
            gameWindowTries++;
            IntPtr found = findGameWindow();
            if (found != IntPtr.Zero)
            {
                OverlayHost.GameWindow = found;
                gameWindowSearch = null;
                this.Logger.LogInfo("the game window was found late, " + gameWindowTries + " frames after loading.");
            }
            else if (gameWindowTries >= GameWindowSearchMinTries
                && gameWindowSearch.Elapsed.TotalSeconds >= GameWindowSearchSeconds)
            {
                gameWindowSearch = null;
                this.Logger.LogWarning("the game window was not found; overlays will be unparented.");
            }
        }

        internal void DriverUpdate()
        {
            retryGameWindow();
            Update();
        }

        internal void DriverLateUpdate()
        {
            LateUpdate();
        }

        internal void DriverDestroy()
        {
            OnDestroy();
        }

#endif
        /// <summary>
        /// Delivers the events of overlays that asked for main-thread
        /// dispatch. Nothing is queued unless a mod opted in, so this is an
        /// empty dequeue attempt per frame otherwise.
        /// </summary>
        private void Update()
        {
            // Stopped by the quit signal, with the component still alive for
            // a few frames: the cursor was given back and must not be taken
            // again for a window that is about to go.
            if (stopped)
                return;
            // Read where Unity allows it, answered wherever it is asked.
            displayModeSupported = Screen.fullScreenMode != FullScreenMode.ExclusiveFullScreen;
            OverlayHost.PumpMainThread();
            // Whether the overlay is the window in front, asked of the OS -
            // Unity's own notion of focus does not have to agree, and the game
            // keeps its cursor regardless of what it thinks.
            bool wanted = OverlayHost.WantsFreeCursor();
            observe(wanted);
            freeCursorIfWanted(wanted);
        }

        /// <summary>
        /// Only for the fallback path, where the cursor is set directly and
        /// the game keeps setting it back; asking the game for the cursor is a
        /// state change and needs no second call per frame.
        /// </summary>
        private void LateUpdate()
        {
            if (stopped)
                return;
            freeCursorIfWanted(OverlayHost.WantsFreeCursor());
        }

        /// <summary>
        /// Once per frame, and ahead of everything that can return early: the
        /// path that returns soonest is the one where this library is holding
        /// the cursor, so watching from further down could never see a working
        /// overlay, only a broken one - an instrument blind to exactly the
        /// state in question, whose silence reads as evidence.
        ///
        /// Deliberately not called from LateUpdate as well. A second look in
        /// the same frame learns nothing, and it costs a window-style write
        /// every time the answer flips - which, with a menu and the game
        /// writing the cursor in turn, is every frame.
        /// </summary>
        private void observe(bool wanted)
        {
            OverlayHost.UpdateClickThrough();
            observeMouseMovement();
            reportCursorState(wanted);
        }

        /// <summary>
        /// A game that captures the mouse keeps capturing it when another
        /// window of the same process takes the foreground, which would leave
        /// a framed overlay unreachable and the player stuck. While such an
        /// overlay is up and the game is not focused, the cursor goes back to
        /// the player; as soon as the game has the focus again the library
        /// stops touching it and the game takes it back on its own.
        /// </summary>
        private void freeCursorIfWanted(bool wanted)
        {
            // Preferred: ask the game to want the cursor too, which is a state
            // and so only worth saying when it changes. Then the game stops
            // fighting - it is not being overruled, it agrees - and the one
            // write it does perform brings back the lock mode and the cursor
            // bitmap along with the visibility.
            if (wanted != askedGameForCursor)
            {
                if (GameCursorBridge.Show(wanted))
                {
                    askedGameForCursor = wanted;
                    // Giving it back is the half that can go wrong quietly, so
                    // it is watched for a few calls; see verifyCursorReturned.
                    cursorReturnChecks = wanted ? 0 : ReturnChecks;
                    return;
                }
                // The game would not take the request - it changed shape under
                // us, or went away. Stop believing it is holding the cursor,
                // or the fallback below would never be reached again and the
                // player would be left without one.
                askedGameForCursor = false;
            }
            else if (askedGameForCursor)
            {
                return;
            }

            if (cursorReturnChecks > 0)
                verifyCursorReturned();

            // Fallback, for a game that does not have that lever: set it
            // directly and keep setting it. This is the flickering path, but a
            // flickering cursor beats an unreachable window.
            if (!wanted)
                return;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        /// <summary>
        /// Says, once per change, who holds the foreground and what the cursor
        /// looks like. Off unless the consumer turns it on, and it prints only
        /// on a transition, so a session that behaves produces a handful of
        /// lines.
        ///
        /// This exists because a report of "the mouse stops working while a
        /// panel is open" cannot be told apart from its neighbours by reading
        /// the code: the pointer being pinned to the middle of the screen is
        /// what a correctly captured cursor looks like, and whether that is
        /// wrong depends entirely on which window the OS thinks is in front.
        /// Guessing at that from here has cost two wrong answers already.
        /// </summary>
        private void reportCursorState(bool wanted)
        {
            if (!DiagnoseCursor.Value)
                return;
            IntPtr foreground = OverlayHost.ForegroundWindow();
            bool overlayInFront = foreground != IntPtr.Zero
                && foreground != OverlayHost.GameWindow
                && OverlayHost.ForegroundIsOverlay(foreground);
            string state = (foreground == OverlayHost.GameWindow ? "game"
                    : overlayInFront ? "overlay" : "other")
                + " | visible=" + Cursor.visible
                + " | lock=" + Cursor.lockState
#if SPT50
                + " | mouse=" + (mouseUnreadable ? "unknown" : mouseMoving ? "moving" : "still")
#else
                + " | mouse=" + (mouseMoving ? "moving" : "still")
#endif
                + " | wanted=" + wanted
                + " | asked=" + askedGameForCursor
                // The identities themselves, because "other" only says the
                // foreground is neither the game nor a window this library
                // recognises - and which of those two it failed to match is
                // the whole question.
                + " | fg=" + OverlayHost.DescribeWindow(foreground)
                + " game=" + OverlayHost.GameWindow.ToString("X")
                + " mine=" + OverlayHost.DescribeOverlayWindows();
            if (state == lastCursorState)
                return;
            lastCursorState = state;

            // Two parties writing the cursor in the same frame - a menu
            // showing it, the game hiding it again - make this a genuine
            // change every frame, and an instrument that floods the log is
            // not readable. Keep the newest state, hold the line rate to
            // something a person can follow, and say how much was skipped
            // rather than quietly dropping it.
            float now = Time.unscaledTime;
            if (now - lastCursorLogAt < LogEvery)
            {
                skippedCursorLines++;
                return;
            }
            lastCursorLogAt = now;
            Logger.LogInfo("cursor: " + state + (skippedCursorLines > 0
                ? " (+" + skippedCursorLines + " changes in the last second)"
                : string.Empty));
            skippedCursorLines = 0;
        }

        private const float LogEvery = 1f;

        private string lastCursorState;
        private float lastCursorLogAt = float.NegativeInfinity;
        private int skippedCursorLines;

        // Whether Unity has seen the mouse move recently. The remaining
        // question after both mods were cleared is whether the movement
        // reaches the game at all: if Unity sees deltas and the player still
        // does not turn, something inside the game is dropping them; if it
        // sees none, the movement is not arriving at the game's window in the
        // first place, and no amount of mod code can be the cause.
        private float mouseSeenAt;

#if SPT50
        // Set when reading the legacy input module failed once; asking again
        // would only throw again, every frame.
        private bool mouseUnreadable;

#endif
        private void observeMouseMovement()
        {
            if (!DiagnoseCursor.Value)
                return;
#if SPT50
            if (mouseUnreadable)
                return;
            try
            {
#endif
            if (Mathf.Abs(Input.GetAxisRaw("Mouse X")) > 0.001f
                || Mathf.Abs(Input.GetAxisRaw("Mouse Y")) > 0.001f)
            {
                mouseSeenAt = Time.unscaledTime;
            }
#if SPT50
            }
            catch (Exception ex)
            {
                mouseUnreadable = true;
                OverlayHost.LogDiagnostic("the mouse axes cannot be read (" + ex.GetType().Name + ").");
            }
#endif
        }

        /// <summary>Movement within the last second, which is what a player would call "the mouse works".</summary>
        private bool mouseMoving => Time.unscaledTime - mouseSeenAt < 1f;


        /// <summary>
        /// Checks, one frame after the cursor was given back, that the game
        /// really took it - and repairs the one state it cannot have meant.
        ///
        /// The game writes the cursor only when the live state disagrees with
        /// what it wants, which is what makes asking it so much better than
        /// overruling it. The cost is that a state it agrees with by accident
        /// is a state it never corrects. Hidden but not captured is exactly
        /// that: the pointer is invisible and the mouse moves it instead of
        /// turning the player, so the game looks frozen to the mouse while the
        /// keyboard still works. It can be reached because the lock mode and
        /// the visibility are set by different parties at different moments -
        /// the game itself reapplies the lock from the CURRENT visibility when
        /// the window regains focus, which is the same moment this release
        /// happens.
        ///
        /// One write, only when that state is actually observed. Hiding always
        /// means capturing, so there is exactly one right answer here.
        /// </summary>
        private void verifyCursorReturned()
        {
            CursorLockMode found = Cursor.lockState;
            if (Cursor.visible || found == CursorLockMode.Locked)
            {
                // Either the game has taken it back or it still intends to;
                // both are its business and neither needs help.
                cursorReturnChecks = 0;
                return;
            }
            // Watched over several calls rather than judged on the first: this
            // runs from Update and LateUpdate, and the game's own Update may
            // not have had its turn yet in this frame. Only a state that is
            // still wrong after all of them is one nobody is going to fix.
            if (--cursorReturnChecks > 0)
                return;
            Cursor.lockState = CursorLockMode.Locked;
            if (!warnedAboutCursorReturn)
            {
                warnedAboutCursorReturn = true;
                Logger.LogWarning("the cursor was left hidden but not captured after handing it back"
                    + " (lock mode was " + found + "); the game keeps the mouse now.");
            }
        }

        // Whether the game is currently holding the cursor visible on this
        // plugin's behalf. Released again in OnDestroy, or the player would
        // keep a cursor nobody asked for.
        private bool askedGameForCursor;
        private int cursorReturnChecks;
        private bool warnedAboutCursorReturn;

        // Update and LateUpdate both call in, so this is a handful of frames.
        private const int ReturnChecks = 8;

        // Set by the first signal; Update stops taking the cursor from then on.
        private bool stopped;

        // Runs inside Unity's static Application.quitting event: nothing may
        // escape it, or the handlers of every other mod after this one are
        // skipped. The log line comes first and may not stop stop().
        private void onQuitting()
        {
            try
            {
                logSignal("the game announced the quit (Application.quitting)");
                stop();
            }
            catch
            {
            }
        }

        private void logSignal(string what)
        {
            // Nothing is read from the system unless the switch is on.
            if (!OverlayHost.Diagnose)
                return;
            try
            {
                OverlayHost.LogDiagnostic(what + "; stopped already=" + stopped
                    + OverlayHost.DescribeInputState() + ".");
            }
            catch
            {
            }
        }

        private void OnDestroy()
        {
            try
            {
#if SPT50
                if (quittingNative != null)
                    Application.remove_quitting(quittingNative);
#else
                Application.quitting -= onQuitting;
#endif
                logSignal("the plugin is being destroyed (OnDestroy)");
                stop();
            }
            catch
            {
            }
        }

        /// <summary>
        /// Everything that ends the library's work: the one sequence both
        /// signals run. The cursor is given back, nothing is handed to the
        /// main thread any more and the overlay thread is told to stop. It
        /// is safe to run twice: Update and LateUpdate do nothing once
        /// <c>stopped</c> is set, so the cursor is not asked for again and the
        /// second run finds nothing to give back, and the wait below happens
        /// once per process. Unity's scripting reference points to
        /// Application.quitting as the guaranteed quit event, which is why
        /// <c>stopped</c> is never reset; a quit called off after it was not
        /// seen and not tested.
        /// The last step waits, with a bound, for the overlay thread to end:
        /// a thread still inside a window call that needs this one (destroying
        /// the active overlay window hands the activation to the game's
        /// window, and the game's thread no longer dispatches) would keep the
        /// process from ending. The first 250 ms only wait; a healthy teardown
        /// is over by then and nothing reaches the game's window procedure.
        /// After that, and only then, the wait lets Windows deliver the
        /// messages that other threads SENT to this one, which is what the
        /// blocked thread needs, and removes no posted message. That runs the
        /// game's window procedure for those messages from inside its quit.
        /// Measured at the desk with a stand-in procedure, and in the game on
        /// a second machine, where the thread was freed and the game's own
        /// procedure raised its focus signals to scripts from inside this
        /// event; a quit started by a WM_CLOSE posted to the game's window
        /// was measured too. The desk does not show the call from the event
        /// itself. The whole wait is bounded by two seconds.
        /// The cursor part may throw (it calls into Unity), and the shutdown
        /// must happen anyway.
        /// </summary>
        private void stop()
        {
            stopped = true;
            try
            {
                // Give the cursor back before going away, or the game keeps
                // showing one because of an overlay that no longer exists.
                if (askedGameForCursor)
                {
                    // If the game will not take it back, put the cursor where
                    // it would have been anyway rather than leave one on
                    // screen for an overlay that no longer exists.
                    if (!GameCursorBridge.Show(false))
                    {
                        Cursor.lockState = CursorLockMode.Locked;
                        Cursor.visible = false;
                    }
                    askedGameForCursor = false;
                }
            }
            catch (Exception ex)
            {
                try
                {
                    OverlayHost.LogWarning("giving the cursor back at the quit failed (" + ex.GetType().Name + ").");
                }
                catch
                {
                }
            }
            finally
            {
                // Nothing may be handed to the main thread after this
                // component stops running, or the events would queue up
                // forever.
                OverlayHost.MainThreadPumpAvailable = false;
                OverlayHost.DisplayModeProbe = null;
                OverlayHost.CursorCapturedProbe = null;
                OverlayHost.DiagnosePage = false;
                OverlayHost.Shutdown();
                OverlayHost.WaitForEndAtQuit();
            }
        }

        /// <summary>
        /// Enumerating this thread's windows beats searching globally: the
        /// thread already implies the process, the class filter drops Unity's
        /// hidden helper window, and unlike the foreground window it does not
        /// depend on the game being focused.
        /// </summary>
        private static IntPtr findGameWindow()
        {
            IntPtr found = IntPtr.Zero;
            EnumThreadWindows(GetCurrentThreadId(), (hwnd, param) =>
            {
                var className = new StringBuilder(256);
                GetClassName(hwnd, className, className.Capacity);
                if (className.ToString() != "UnityWndClass")
                    return true;
                if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero)
                    return true;

                found = hwnd;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        // Written by Update on the main thread, read by the overlay thread
        // and by consumers on whichever thread asks. True until the first
        // frame, which is what a non-Unity host wants too.
        private static volatile bool displayModeSupported = true;

        /// <summary>
        /// A window over the game cannot work in exclusive fullscreen: showing
        /// it would minimise the game. <see cref="IWebOverlay.Show()"/> refuses
        /// it by itself; this is for a mod that wants to explain the situation
        /// in its own interface. Safe to call from any thread - it reports
        /// what the main thread last saw.
        /// </summary>
        public static bool IsDisplayModeSupported => displayModeSupported;

        /// <summary>
        /// The Win32 virtual-key code for a Unity key, or 0 when there is
        /// none. <see cref="OverlayOptions.CloseKeys"/> speaks virtual keys
        /// while a configurable hotkey speaks <see cref="KeyCode"/>, and every
        /// consumer was writing this table again - the second copy only
        /// because a review caught a close key hard-coded while the toggle key
        /// was rebindable.
        /// </summary>
        public static int VirtualKey(KeyCode key)
        {
            if (key >= KeyCode.A && key <= KeyCode.Z)
                return 0x41 + (key - KeyCode.A);
            if (key >= KeyCode.Alpha0 && key <= KeyCode.Alpha9)
                return 0x30 + (key - KeyCode.Alpha0);
            if (key >= KeyCode.Keypad0 && key <= KeyCode.Keypad9)
                return 0x60 + (key - KeyCode.Keypad0);
            if (key >= KeyCode.F1 && key <= KeyCode.F15)
                return 0x70 + (key - KeyCode.F1);

            switch (key)
            {
                case KeyCode.Backspace: return 0x08;
                case KeyCode.Tab: return 0x09;
                case KeyCode.Return: return 0x0D;
                case KeyCode.KeypadEnter: return 0x0D;
                case KeyCode.Pause: return 0x13;
                case KeyCode.CapsLock: return 0x14;
                case KeyCode.Escape: return 0x1B;
                case KeyCode.Space: return 0x20;
                case KeyCode.PageUp: return 0x21;
                case KeyCode.PageDown: return 0x22;
                case KeyCode.End: return 0x23;
                case KeyCode.Home: return 0x24;
                case KeyCode.LeftArrow: return 0x25;
                case KeyCode.UpArrow: return 0x26;
                case KeyCode.RightArrow: return 0x27;
                case KeyCode.DownArrow: return 0x28;
                case KeyCode.Print: return 0x2C;
                case KeyCode.Insert: return 0x2D;
                case KeyCode.Delete: return 0x2E;
                case KeyCode.Numlock: return 0x90;
                case KeyCode.ScrollLock: return 0x91;
                default: return 0;
            }
        }

        /// <summary>
        /// Close keys for a configurable hotkey: Escape, which players expect,
        /// plus the key that opened the overlay, so the same press closes it
        /// again. Keys without a virtual-key code are left out.
        /// </summary>
        /// <remarks>
        /// "The same press" holds for a key that types no character - a
        /// function key, Insert, Home and the like - and for a shortcut with
        /// Ctrl or Alt. A plain letter or digit reaches a focused overlay's
        /// page as typing and never arrives as a key the library can act on,
        /// so with such a hotkey the overlay closes on Escape only; see
        /// <see cref="OverlayOptions.CloseKeys"/>. Default to a function key.
        /// </remarks>
        public static int[] CloseKeysFor(KeyboardShortcut shortcut)
        {
            var keys = new List<int> { 0x1B };
            int main = VirtualKey(shortcut.MainKey);
            if (main != 0 && main != 0x1B)
                keys.Add(main);
            return keys.ToArray();
        }

        private const uint GW_OWNER = 4;

        private delegate bool EnumThreadWindowsProc(IntPtr hwnd, IntPtr param);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern bool EnumThreadWindows(uint threadId, EnumThreadWindowsProc callback, IntPtr param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder className, int maxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    }
}
