using System;
using System.Reflection;
using System.Threading;
using WebOverlay;

// The foreground a window gives back when it goes. Hide on a panel handed the
// game the front whenever its view existed, whether or not the panel held it;
// Hide on a HUD handed back nothing, on the reasoning that a HUD never holds
// the front - which is true of everything the library does and false of what
// the game's own thread can do (hud-focus, "SetForegroundWindow(HUD) on the
// game thread": the HUD does come to the front). Since 1.13.0 a window that
// is hidden or closed gives the front to the game when - and only when - it
// held it itself, asked before it went.
//
// This mode needs no input of any kind. Everything that moves the foreground
// is a SetForegroundWindow call from a thread of this process, which the
// process may make while it owns the foreground, and the verdict is read
// with GetForegroundWindow and the focus window of the game's thread. A
// stand-in game window (hud-focus's, on a thread of its own) is the game, and a
// second window of the same kind is "another application". The keyboard is
// judged by where the game thread's focus window is, not by typing a key:
// that is what hud-focus's own row (HF25) adds under real input.
//
// The foreground of a desktop that is not being composited, or of a session
// that is not in front, may refuse the process the right to change it; the
// rows whose stimulus did not happen are INCONCLUSIVE, and the mode exits 4.
internal static partial class NewApi
{
    internal static void HudHandBack() => HudFocusProbe.HandBack();

    private static partial class HudFocusProbe
    {
        private static int handBackInconclusive;

        internal static void HandBack()
        {
            setDiagnose(false);
            int screenWidth = GetSystemMetrics(0), screenHeight = GetSystemMetrics(1);
            gameWidth = Math.Min(1000, screenWidth - 100);
            gameHeight = Math.Min(640, screenHeight - 100);
            gameX = (screenWidth - gameWidth) / 2;
            gameY = (screenHeight - gameHeight) / 2;
            game = StandInGame.Start(gameX, gameY, gameWidth, gameHeight, framePump: false);
            StandInGame other = StandInGame.Start(20, 20, 320, 200, framePump: false, className: "HudHandBackOther");
            if (game == null || other == null)
            {
                Console.WriteLine("FAIL the stand-in windows could not be created");
                Environment.Exit(1);
            }
            SetWindowPos(game.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            Console.WriteLine("stand-in game 0x" + game.Handle.ToString("X") + ", another application's window 0x"
                + other.Handle.ToString("X"));

            warmUp();
            setGameWindow(game.Handle);
            MethodInfo holds = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayWindow")
                .GetMethod("HoldsForeground", BindingFlags.NonPublic | BindingFlags.Static);
            if (holds == null)
                Console.WriteLine("(this build has no OverlayWindow.HoldsForeground: a build from before the hand-back;"
                    + " the rows of the decision are skipped and the rest measure what that build does)");

            try
            {
                hudPart(other, holds);
                panelPart(other);
                panelOwnedPart();
            }
            finally
            {
                setGameWindow(IntPtr.Zero);
                Volatile.Write(ref hudWindow, IntPtr.Zero);
                Volatile.Write(ref panelWindow, IntPtr.Zero);
            }
            game.Close();
            other.Close();
            Thread.Sleep(300);
            if (failures == 0 && handBackInconclusive > 0)
            {
                Console.WriteLine(handBackInconclusive + " INCONCLUSIVE, no failures");
                Environment.Exit(4);
            }
            finish();
        }

        private static void hudPart(StandInGame other, MethodInfo holds)
        {
            Console.WriteLine("== a HUD that holds the front through the game's own call");
            IWebOverlay hud = createOverlay("HandBack HUD", hudOptions(interactive: true), Page, "", null, null, out IntPtr window);
            Volatile.Write(ref hudWindow, window);

            // HB1: the game's thread brings the HUD to the front, then it is hidden.
            bool gameFront = takeFront(game);
            game.Invoke(() => SetForegroundWindow(window));
            Thread.Sleep(600);
            bool held = GetForegroundWindow() == window;
            describeFront("the game's thread called SetForegroundWindow(HUD)");
            game.Take();
            hud.Hide();
            Thread.Sleep(900);
            describeFront("after Hide");
            handBackRow("HB1", "a HUD that holds the front (the game's thread put it there) and is hidden gives it to the game",
                gameFront && held, "the HUD did not come to the front", gameHasFront(), frontDetail());
            hud.Show();
            Thread.Sleep(500);

            // HB2: not the HUD's to give when another application has the front.
            bool otherFront = takeFront(other);
            hud.Hide();
            Thread.Sleep(900);
            handBackRow("HB2", "a HUD that is hidden while another application holds the front leaves it there",
                otherFront, "the other window could not be brought to the front", GetForegroundWindow() == other.Handle, frontDetail());
            hud.Show();
            Thread.Sleep(500);

            // HB3: what counts as holding it.
            decisionRows(window, other, holds);

            // HB4: Dispose of a HUD that holds the front.
            gameFront = takeFront(game);
            game.Invoke(() => SetForegroundWindow(window));
            Thread.Sleep(600);
            held = GetForegroundWindow() == window;
            hud.Dispose();
            Thread.Sleep(1000);
            Volatile.Write(ref hudWindow, IntPtr.Zero);
            describeFront("after Dispose");
            handBackRow("HB4", "a HUD that holds the front and is disposed gives it to the game",
                gameFront && held, "the HUD did not come to the front", gameHasFront(), frontDetail());

            // HB5: and not when another application has it.
            hud = createOverlay("HandBack HUD 2", hudOptions(interactive: true), Page, "", null, null, out window);
            Volatile.Write(ref hudWindow, window);
            otherFront = takeFront(other);
            hud.Dispose();
            Thread.Sleep(1000);
            Volatile.Write(ref hudWindow, IntPtr.Zero);
            handBackRow("HB5", "a HUD that is disposed while another application holds the front leaves it there",
                otherFront, "the other window could not be brought to the front", GetForegroundWindow() == other.Handle, frontDetail());
        }

        /// <summary>
        /// What the library counts as "the foreground is this window or inside
        /// it", asked of real windows: the HUD, a child of it, a window it
        /// owns (a file dialog stands for that), the game and another
        /// application. Only the first two are the HUD's to hand back.
        /// </summary>
        private static void decisionRows(IntPtr hud, StandInGame other, MethodInfo holds)
        {
            if (holds == null)
                return;
            IntPtr child = FindWindowEx(hud, IntPtr.Zero, null, null);
            IntPtr owned = IntPtr.Zero;
            bool made = runOnOverlayThread(() => owned = CreateWindowEx(0, "STATIC", "HandBack owned", WS_POPUP | WS_VISIBLE,
                gameX + 10, gameY + 10, 120, 60, hud, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
            bool ownedOk = made && owned != IntPtr.Zero && GetWindow(owned, GW_OWNER) == hud;
            bool Asked(IntPtr foreground) => (bool)holds.Invoke(null, new object[] { foreground, hud });
            string answers = "HUD " + Asked(hud) + ", its child " + (child == IntPtr.Zero ? "(none)" : Asked(child).ToString())
                + ", a window it owns " + Asked(owned) + ", the game " + Asked(game.Handle)
                + ", another application " + Asked(other.Handle) + ", nothing " + Asked(IntPtr.Zero);
            bool right = Asked(hud) && !Asked(owned) && !Asked(game.Handle) && !Asked(other.Handle) && !Asked(IntPtr.Zero)
                && (child == IntPtr.Zero || Asked(child));
            handBackRow("HB3", "only the HUD or a window inside it counts as holding the front - not a window the HUD owns, the game, another application",
                ownedOk, "the window owned by the HUD could not be made", right, answers);

            // Measured, not judged: Hide with the owned window in front. Hiding
            // an owner hides what it owns, so the window is gone before there is
            // anything to fight over; what Windows then puts in front is its own.
            if (ownedOk)
            {
                runOnOverlayThread(() => SetForegroundWindow(owned));
                Thread.Sleep(400);
                Console.WriteLine("   (measured, not judged: with a window owned by the HUD in front, "
                    + Describe(GetForegroundWindow()) + " was; it is not asked about in a row)");
                runOnOverlayThread(() => DestroyWindow(owned));
            }
        }

        private static void panelPart(StandInGame other)
        {
            Console.WriteLine("== a panel");
            int panelX = Math.Min(gameX + 560, gameX + gameWidth - PanelWidth - 10);
            IWebOverlay panel = createOverlay("HandBack panel", panelOptions(), PanelPage, "panel ", panelX, gameY + 20, out IntPtr window);
            Volatile.Write(ref panelWindow, window);

            // HB6: the control, what a panel has always done.
            panel.Show();
            Thread.Sleep(600);
            bool held = GetForegroundWindow() == window;
            panel.Hide();
            Thread.Sleep(900);
            describeFront("after Hide on a panel that held the front");
            handBackRow("HB6", "a panel that holds the front and is hidden gives it to the game",
                held, "the panel did not come to the front", gameHasFront(), frontDetail());

            // HB7: a second Hide, with another application in front.
            bool otherFront = takeFront(other);
            panel.Hide();
            Thread.Sleep(900);
            handBackRow("HB7", "Hide on a panel that is already hidden does not pull the game to the front",
                otherFront, "the other window could not be brought to the front", GetForegroundWindow() == other.Handle, frontDetail());

            // HB8: the player went to another application while the panel was up.
            panel.Show();
            Thread.Sleep(600);
            otherFront = takeFront(other);
            panel.Hide();
            Thread.Sleep(900);
            handBackRow("HB8", "Hide on a panel that was shown, with the player in another application, leaves that application in front",
                otherFront, "the other window could not be brought to the front", GetForegroundWindow() == other.Handle, frontDetail());

            // HB9: a panel that never was shown.
            panel.Dispose();
            Thread.Sleep(800);
            Volatile.Write(ref panelWindow, IntPtr.Zero);
            OverlayOptions options = panelOptions();
            options.StartHidden = true;
            panel = createOverlay("HandBack panel hidden", options, PanelPage, "panel ", panelX, gameY + 20, out window);
            Volatile.Write(ref panelWindow, window);
            otherFront = takeFront(other);
            bool neverShown = !IsWindowVisible(window);
            panel.Hide();
            Thread.Sleep(900);
            handBackRow("HB9", "Hide on a panel that was never shown (StartHidden) does not pull the game to the front",
                otherFront && neverShown, neverShown ? "the other window could not be brought to the front" : "the panel was shown",
                GetForegroundWindow() == other.Handle, frontDetail());

            // HB10: Dispose of a panel that holds the front.
            panel.Show();
            Thread.Sleep(600);
            held = GetForegroundWindow() == window;
            panel.Dispose();
            Thread.Sleep(1000);
            Volatile.Write(ref panelWindow, IntPtr.Zero);
            handBackRow("HB10", "a panel that holds the front and is disposed gives it to the game",
                held, "the panel did not come to the front", gameHasFront(), frontDetail());
        }

        /// <summary>
        /// HB11: a window owned by the panel (DevTools, a file dialog) in front
        /// when the panel is hidden. Hiding the owner hides it too, and the
        /// game, not whatever Windows picks, gets the front - as before 1.13.0.
        /// </summary>
        private static void panelOwnedPart()
        {
            int panelX = Math.Min(gameX + 560, gameX + gameWidth - PanelWidth - 10);
            IWebOverlay panel = createOverlay("HandBack panel owned", panelOptions(), PanelPage, "panel ", panelX, gameY + 20, out IntPtr window);
            Volatile.Write(ref panelWindow, window);
            panel.Show();
            Thread.Sleep(600);
            IntPtr owned = IntPtr.Zero;
            bool made = runOnOverlayThread(() => owned = CreateWindowEx(0, "STATIC", "HandBack panel owned", WS_POPUP | WS_VISIBLE,
                gameX + 10, gameY + 10, 120, 60, window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
            bool ownedOk = made && owned != IntPtr.Zero && GetWindow(owned, GW_OWNER) == window;
            if (ownedOk)
                runOnOverlayThread(() => SetForegroundWindow(owned));
            Thread.Sleep(500);
            bool inFront = ownedOk && GetForegroundWindow() == owned;

            // HB12 / HB13: the library's own decision, asked while the owned
            // window is in front. The end state of HB11 alone proves little:
            // Windows hands the front back along the owner chain by itself.
            // The panel is owned by the game, so GA_ROOTOWNER of its dialog is
            // the game, never the panel - the decision has to walk the chain.
            MethodInfo exit = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayWindow")
                .GetMethod("holdsForegroundOnExit", BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo windowField = panel.GetType().GetField("window", BindingFlags.NonPublic | BindingFlags.Instance);
            object instance = windowField?.GetValue(panel);
            if (exit != null && instance != null)
            {
                bool Decides(IntPtr foreground) => (bool)exit.Invoke(instance, new object[] { foreground, window });
                IntPtr deeper = IntPtr.Zero, gameOwned = IntPtr.Zero;
                bool madeMore = runOnOverlayThread(() =>
                {
                    deeper = CreateWindowEx(0, "STATIC", "HandBack owned twice", WS_POPUP | WS_VISIBLE,
                        gameX + 20, gameY + 20, 100, 50, owned, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    gameOwned = CreateWindowEx(0, "STATIC", "HandBack game owned", WS_POPUP | WS_VISIBLE,
                        gameX + 30, gameY + 30, 100, 50, game.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                });
                IntPtr gameRoot = GetAncestor(owned, 3 /* GA_ROOTOWNER */);
                bool chainOk = ownedOk && GetWindow(window, GW_OWNER) == game.Handle;
                string detail = "owned " + Decides(owned) + ", owned by that " + (deeper == IntPtr.Zero ? "(none)" : Decides(deeper).ToString())
                    + "; GA_ROOTOWNER of the owned window is " + Describe(gameRoot) + " (the game is " + Describe(game.Handle) + ")";
                handBackRow("HB12", "a panel owned by the game counts a window it owns - and one owned by that - as holding the front (the library's decision, not the end state)",
                    chainOk && made, "the panel is not owned by the stand-in game or the owned window could not be made",
                    Decides(owned) && (deeper == IntPtr.Zero || Decides(deeper)), detail);
                handBackRow("HB13", "counterproof: a window owned by the game, the game itself and nothing do not count",
                    madeMore && gameOwned != IntPtr.Zero, "the game-owned window could not be made",
                    !Decides(gameOwned) && !Decides(game.Handle) && !Decides(IntPtr.Zero),
                    "game-owned " + Decides(gameOwned) + ", game " + Decides(game.Handle) + ", nothing " + Decides(IntPtr.Zero));
                runOnOverlayThread(() =>
                {
                    if (deeper != IntPtr.Zero) DestroyWindow(deeper);
                    if (gameOwned != IntPtr.Zero) DestroyWindow(gameOwned);
                });
                if (ownedOk)
                    runOnOverlayThread(() => SetForegroundWindow(owned));
                Thread.Sleep(300);
            }
            else
            {
                Console.WriteLine("(this build has no OverlayWindow.holdsForegroundOnExit: HB12 and HB13 are skipped)");
            }

            panel.Hide();
            Thread.Sleep(900);
            describeFront("after Hide on a panel with a window it owns in front");
            handBackRow("HB11", "a panel hidden while a window it owns is in front gives the front to the game",
                inFront, "the owned window could not be brought to the front", gameHasFront(), frontDetail());
            if (owned != IntPtr.Zero && IsWindow(owned))
                runOnOverlayThread(() => DestroyWindow(owned));
            panel.Dispose();
            Thread.Sleep(800);
            Volatile.Write(ref panelWindow, IntPtr.Zero);
        }

        private static void handBackRow(string id, string claim, bool stimulus, string missing, bool passed, string detail)
        {
            if (!stimulus)
            {
                handBackInconclusive++;
                Console.WriteLine("INCONCLUSIVE " + id + " " + claim + " [" + missing + "]");
                return;
            }
            check(id + " " + claim, passed, detail);
        }

        /// <summary>Brings a stand-in window to the front by a call from its own thread; true if it got there.</summary>
        private static bool takeFront(StandInGame window)
        {
            bool called = false;
            window.Invoke(() =>
            {
                called = SetForegroundWindow(window.Handle);
                SetActiveWindow(window.Handle);
                SetFocus(window.Handle);
            });
            if (!called)
                Console.WriteLine("   (SetForegroundWindow from that window's thread returned false)");
            Thread.Sleep(500);
            if (GetForegroundWindow() != window.Handle)
                Console.WriteLine("   (a call from that window's thread left the front with " + Describe(GetForegroundWindow())
                    + (IsWindowVisible(window.Handle) ? "" : "; the window is not visible") + ")");
            return GetForegroundWindow() == window.Handle;
        }

        private static bool gameHasFront() =>
            GetForegroundWindow() == game.Handle && gui(game.ThreadId).hwndFocus == game.Handle;

        private static string frontDetail() =>
            "front " + Describe(GetForegroundWindow()) + ", the game thread's keyboard " + Describe(gui(game.ThreadId).hwndFocus);

        private static void describeFront(string when) =>
            Console.WriteLine("-- " + when + ": " + frontDetail());
    }
}
