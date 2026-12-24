using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using EFT.InputSystem;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.EventSystems;

namespace WebOverlay
{
    /// <summary>
    /// SPT 5.0 only. Which in-game overlays hold keyboard and mouse, in the
    /// order they took them. The first holder engages
    /// <see cref="InGameInputLock"/>, the last one to leave releases it. Only
    /// the top holder has the keyboard and reacts to close keys. Main thread
    /// only. No member throws.
    /// </summary>
    internal static class InGameFocus
    {
        // The last entry is the top.
        private static readonly List<InGameView> holders = new List<InGameView>();

        private static int handoverFrame = -1;
        private static bool callbackWarned;
        private static bool focusWarned;

        /// <summary>The overlay that took input last; null when none holds it.</summary>
        internal static InGameView Top => holders.Count == 0 ? null : holders[holders.Count - 1];

        /// <summary>
        /// Whether the top holder changed in this frame: the former top gave
        /// its input up or was removed (also as the last holder), or another
        /// view was put over it. A key press behind that change is still
        /// reported by Unity for the rest of the frame and is not meant for
        /// the new top, so it must not close that one too.
        /// </summary>
        internal static bool HandedOverThisFrame => handoverFrame >= 0 && handoverFrame == Time.frameCount;

        internal static bool Holds(InGameView view) => view != null && holders.Contains(view);

        /// <summary>
        /// Puts the view on top (moving it there when it already holds
        /// input). False, with nothing changed, when the game could not be
        /// held back; the view then takes neither pointer nor keyboard. The
        /// former top and the new one are told through
        /// <see cref="InGameView.OnFocus"/>.
        /// </summary>
        internal static bool Take(InGameView view)
        {
            if (view == null)
                return false;
            try
            {
                // With no holder the lock may still be engaged with a release
                // pending; engaging again is what cancels that release.
                if ((holders.Count == 0 || !InGameInputLock.Engaged) && !InGameInputLock.Engage())
                    return false;

                InGameView former = Top;
                holders.Remove(view);
                holders.Add(view);
                if (ReferenceEquals(former, view))
                    return true;

                if (former != null)
                {
                    // Before the callbacks: the new top may ask while it is told.
                    handoverFrame = Time.frameCount;
                    tell(former, false);
                }
                // The callback above may have changed the stack again.
                if (ReferenceEquals(Top, view))
                    tell(view, true);
                return true;
            }
            catch (Exception ex)
            {
                InGameInputLog.Once(ref focusWarned, "an in-game overlay could not take keyboard and mouse ("
                    + ex.GetType().Name + ": " + ex.Message + "). The game keeps its controls for it.");
                return false;
            }
        }

        /// <summary>
        /// Removes the view. The new top, if any, is told through
        /// <see cref="InGameView.OnFocus"/>. With the last holder the lock is
        /// released, deferred as <see cref="InGameInputLock.Release"/> says;
        /// <paramref name="heldKeys"/> are the Windows virtual-key codes whose
        /// release it waits for (the overlay's close keys, so that a press
        /// that closes it does not reach the game), or null.
        /// </summary>
        internal static void Give(InGameView view, int[] heldKeys)
        {
            try
            {
                int index = view == null ? -1 : holders.IndexOf(view);
                if (index < 0)
                    return;
                bool wasTop = index == holders.Count - 1;
                holders.RemoveAt(index);
                if (holders.Count == 0)
                    InGameInputLock.Release(heldKeys);
                if (wasTop)
                {
                    handoverFrame = Time.frameCount;
                    if (holders.Count > 0)
                        tell(Top, true);
                }
            }
            catch (Exception ex)
            {
                InGameInputLog.Once(ref focusWarned, "an in-game overlay could not give keyboard and mouse back ("
                    + ex.GetType().Name + ": " + ex.Message + "). Close all in-game overlays if the game does not react.");
            }
        }

        /// <summary>Per frame, before the views: ticks the lock.</summary>
        internal static void Tick() => InGameInputLock.Tick();

        /// <summary>Forgets every holder and releases the lock at once, at shutdown.</summary>
        internal static void Shutdown()
        {
            holders.Clear();
            handoverFrame = -1;
            InGameInputLock.Shutdown();
        }

        private static void tell(InGameView view, bool top)
        {
            try
            {
                view.OnFocus(top);
            }
            catch (Exception ex)
            {
                InGameInputLog.Once(ref callbackWarned, "an in-game overlay failed while the keyboard moved"
                    + " between overlays (" + ex.GetType().Name + ": " + ex.Message
                    + "). It may not receive typing until it is shown again.");
            }
        }
    }

    /// <summary>
    /// SPT 5.0 only. Holds the game's own controls back while an in-game
    /// overlay holds input: a node of the library in the game's input tree
    /// swallows every command except those that end something already begun,
    /// empties the axes, and asks for a free cursor; the game's interface
    /// event system is switched on under a flag of the library's own, so that
    /// a click reaches the page in a raid too (measured, see
    /// docs/INTERNALS.md).
    ///
    /// The types of the game are named only in classes that this class
    /// reaches through non-inlined helpers, with the try/catch in the caller:
    /// a type that a game update changed throws when the method naming it is
    /// compiled. The lock then reports that it could not engage. Main thread
    /// only. No member throws.
    /// </summary>
    internal static class InGameInputLock
    {
        // Longest wait for a held key, so that a key whose release Unity
        // never reports cannot keep the game held back.
        private const long ReleaseCapMs = 2000;

        private static bool engaged;
        private static bool releasePending;
        private static int[] awaitedKeys;
        private static int releaseFrame;
        private static int lastHeldFrame;
        private static long releaseRequestedMs;
        private static bool engageWarned;
        private static bool keepWarned;
        private static bool releaseWarned;

        /// <summary>Whether the game is currently held back (also while a release is pending).</summary>
        internal static bool Engaged => engaged;

        /// <summary>
        /// Holds the game back; cancels a pending release. False when the
        /// game's input tree could not be found or the node could not be
        /// created; the reason is logged once, and a later call tries again.
        /// </summary>
        internal static bool Engage()
        {
            if (engaged)
            {
                releasePending = false;
                awaitedKeys = null;
                return true;
            }

            try
            {
                string problem = Game.Attach();
                if (problem != null)
                {
                    InGameInputLog.Once(ref engageWarned, "the game's controls could not be held back: " + problem
                        + ". The in-game overlay gets no keyboard and mouse now; the next request tries again.");
                    return false;
                }
            }
            catch (Exception ex)
            {
                // Whatever was done before the failure is taken back.
                try
                {
                    Game.Detach();
                }
                catch
                {
                    // The warning below already names the cause.
                }

                InGameInputLog.Once(ref engageWarned, "the game's controls could not be held back ("
                    + ex.GetType().Name + ": " + ex.Message + "). This game version may have changed its input"
                    + " system; in-game overlays then get no keyboard and mouse.");
                return false;
            }

            engaged = true;
            releasePending = false;
            InGameInputLog.Detail("the game's controls are held back for an in-game overlay.");
            return true;
        }

        /// <summary>
        /// Gives the game its controls back, but not in this frame: the lock
        /// stays engaged until the next frame and until none of
        /// <paramref name="heldKeys"/> (Windows virtual-key codes, may be
        /// null) is held any more, so that the key press that closed an
        /// overlay does not reach the game as well. With keys given, one more
        /// frame passes after the last one in which one of them was held, and
        /// the frame of this call counts as such; a key that Unity keeps
        /// reporting as held delays the release by two seconds at most.
        /// <see cref="Tick"/> carries it out.
        /// </summary>
        internal static void Release(int[] heldKeys)
        {
            if (!engaged)
                return;
            try
            {
                awaitedKeys = heldKeys == null ? null : (int[])heldKeys.Clone();
                releaseFrame = Time.frameCount;
                // A key let go right after this call is up at the next Tick,
                // in the very frame in which Unity reports its release.
                lastHeldFrame = awaitedKeys == null ? -1 : releaseFrame;
                releaseRequestedMs = Environment.TickCount64;
                releasePending = true;
            }
            catch (Exception ex)
            {
                InGameInputLog.Once(ref releaseWarned, "the release of the game's controls could not be deferred ("
                    + ex.GetType().Name + ": " + ex.Message + "). They are given back at once.");
                releaseNow();
            }
        }

        /// <summary>
        /// Per frame: carries out a pending release; while engaged, puts the
        /// node back when it is missing from the game's input tree or no
        /// longer the child the tree asks first (a raid started or ended),
        /// and keeps the event system switched on.
        /// </summary>
        internal static void Tick()
        {
            if (!engaged)
                return;

            if (releasePending && releaseDue())
            {
                releaseNow();
                return;
            }

            try
            {
                Game.Maintain();
            }
            catch (Exception ex)
            {
                InGameInputLog.Once(ref keepWarned, "holding the game's controls back failed ("
                    + ex.GetType().Name + ": " + ex.Message + "). The game may react to keys and mouse while an"
                    + " in-game overlay has input.");
            }
        }

        /// <summary>Releases at once, at shutdown.</summary>
        internal static void Shutdown()
        {
            if (engaged)
                releaseNow();
        }

        private static bool releaseDue()
        {
            try
            {
                int frame = Time.frameCount;
                if (frame <= releaseFrame)
                    return false;
                if (Environment.TickCount64 - releaseRequestedMs >= ReleaseCapMs)
                    return true;
                if (InGameKeys.AnyHeld(awaitedKeys))
                {
                    lastHeldFrame = frame;
                    return false;
                }

                // One frame more after a key was let go: the game reads its
                // input at a point of the frame this library does not choose,
                // and a binding can act on the release of a key.
                return lastHeldFrame < 0 || frame > lastHeldFrame + 1;
            }
            catch
            {
                // Giving the controls back is the safe answer.
                return true;
            }
        }

        private static void releaseNow()
        {
            engaged = false;
            releasePending = false;
            awaitedKeys = null;
            try
            {
                Game.Detach();
                InGameInputLog.Detail("the game has its controls back.");
            }
            catch (Exception ex)
            {
                InGameInputLog.Once(ref releaseWarned, "giving the game its controls back failed ("
                    + ex.GetType().Name + ": " + ex.Message + "). Restart the game if it does not react to input.");
            }
        }

        // Everything that names a type of the game. Each way in is not inlined,
        // so that a type the game no longer has throws at the call, inside the
        // caller's try, and not while the caller itself is compiled.
        private static class Game
        {
            // The game enables its event system per temporary owner by flag
            // and uses 1 and 2 for its own; a bit of the library's own keeps
            // it from switching the system off under those.
            private const int EventSystemFlag = 64;

            private const int LoggedMoves = 5;

            private static InputTree tree;
            private static InGameInputNode node;
            private static int moves;

            // Null on success, else what was missing. Nothing has been changed
            // when it returns a reason.
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static string Attach()
            {
                tree = findTree();
                if (tree == null)
                    return "its input tree was not found";
                if (ensureNode() == null)
                    return "the library's input node could not be created";
                hold();
                return null;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void Maintain()
            {
                // A destroyed tree compares equal to null.
                if (tree == null)
                    tree = findTree();
                if (tree == null || ensureNode() == null)
                    return;
                hold();
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void Detach()
            {
                // First, so that a node that cannot be removed is inert.
                InGameInputNode.Holding = false;

                Exception failure = null;
                try
                {
                    if (tree != null && node != null && tree.Contains(node))
                        tree.Remove(node);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                try
                {
                    switchEventSystem(false);
                }
                catch (Exception ex)
                {
                    failure ??= ex;
                }

                if (failure != null)
                    throw failure;
            }

            private static void hold()
            {
                if (!isAskedFirst())
                {
                    if (tree.Contains(node))
                        tree.Remove(node);
                    tree.Add(node);
                    if (moves < LoggedMoves)
                    {
                        moves++;
                        InGameInputLog.Detail("the library's node was put at the end of the game's input tree.");
                    }
                }

                InGameInputNode.Holding = true;
                switchEventSystem(true);
            }

            private static InputTree findTree()
            {
                GameObject holder = GameObject.Find("___Input");
                if (holder == null)
                {
                    try
                    {
                        holder = InputManager._mainGameObject;
                    }
                    catch
                    {
                        // Only the second way to the same object.
                    }
                }

                return holder == null ? null : holder.GetComponent<InputTree>();
            }

            private static InGameInputNode ensureNode()
            {
                if (node != null)
                    return node;
                if (!ClassInjector.IsTypeRegisteredInIl2Cpp<InGameInputNode>())
                    ClassInjector.RegisterTypeInIl2Cpp<InGameInputNode>();

                var holder = new GameObject("WebOverlayInputNode");
                try
                {
                    UnityEngine.Object.DontDestroyOnLoad(holder);
                    node = holder.AddComponent<InGameInputNode>();
                }
                finally
                {
                    // No object may be left behind by each failed attempt.
                    if (node == null)
                        UnityEngine.Object.Destroy(holder);
                }

                return node;
            }

            // The tree keeps its children in a list and asks them from the end:
            // Add appends, the player registers with low priority, and a node
            // that is added again moves to the end (measured in a raid, see
            // docs/INTERNALS.md).
            private static bool isAskedFirst()
            {
                var children = tree._children;
                if (children == null || children.Count == 0)
                    return false;
                InputNode last = children[children.Count - 1];
                return last != null && last.Pointer == node.Pointer;
            }

            // Not inlined, so that Detach still compiles and takes the node
            // out when only the event system's type has changed. Switching on
            // is skipped while the flag is set and an event system runs, so
            // that the game's method is not run every frame for nothing.
            [MethodImpl(MethodImplOptions.NoInlining)]
            private static void switchEventSystem(bool on)
            {
                EFT.UI.UIEventSystem ui = EFT.UI.UIEventSystem.Instance;
                if (ui == null)
                    return;
                if (on && ((int)ui._temporaryEnabler & EventSystemFlag) != 0 && EventSystem.current != null)
                    return;
                ui.SetTemporaryStatus((EFT.UI.UIEventSystem.EInputEnabler)EventSystemFlag, on);
            }
        }
    }

    /// <summary>
    /// SPT 5.0 only. Reads keys from Unity for the in-game engine. Keys are
    /// Windows virtual-key codes, as <see cref="OverlayOptions.CloseKeys"/>
    /// has them. Main thread only. No member throws.
    /// </summary>
    internal static class InGameKeys
    {
        private static bool readWarned;

        /// <summary>Whether Unity has a key for that code.</summary>
        internal static bool IsMapped(int virtualKey) => map(virtualKey, out _, out _);

        /// <summary>
        /// Whether one of these keys went down in this frame as a close key:
        /// a key that types a character (letters, digits, space,
        /// punctuation, the number pad's digits and operators) counts only
        /// while Ctrl or Alt is held, as in the window engine; every other
        /// mapped key counts by itself. AltGr types characters on many
        /// layouts: while it is held, such a key does not count. Codes without
        /// a Unity key are ignored.
        /// </summary>
        internal static bool AnyCloseKeyDown(int[] virtualKeys)
        {
            if (virtualKeys == null)
                return false;
            try
            {
                if (InGameFocus.HandedOverThisFrame)
                    return false;

                foreach (int virtualKey in virtualKeys)
                {
                    if (!map(virtualKey, out KeyCode key, out KeyCode second))
                        continue;
                    if (!Input.GetKeyDown(key) && !(second != KeyCode.None && Input.GetKeyDown(second)))
                        continue;
                    if (TypesCharacter(virtualKey) && !controlOrAltHeld())
                        continue;
                    return true;
                }
            }
            catch (Exception ex)
            {
                warnRead(ex);
            }

            return false;
        }

        /// <summary>
        /// Whether Unity reports any key or mouse button as held right now,
        /// whatever its code. False also when Unity's input cannot be read
        /// (logged once), so that a caller that waits for the keys to be let
        /// go does not wait for good.
        /// </summary>
        internal static bool AnyKeyHeld()
        {
            try
            {
                return Input.anyKey;
            }
            catch (Exception ex)
            {
                warnRead(ex);
                return false;
            }
        }

        /// <summary>Whether one of these keys is held right now. Null or empty: false.</summary>
        internal static bool AnyHeld(int[] virtualKeys)
        {
            if (virtualKeys == null)
                return false;
            try
            {
                foreach (int virtualKey in virtualKeys)
                {
                    if (!map(virtualKey, out KeyCode key, out KeyCode second))
                        continue;
                    if (Input.GetKey(key) || (second != KeyCode.None && Input.GetKey(second)))
                        return true;
                }
            }
            catch (Exception ex)
            {
                warnRead(ex);
            }

            return false;
        }

        private static void warnRead(Exception ex)
        {
            InGameInputLog.Once(ref readWarned, "the keyboard could not be read for an in-game overlay ("
                + ex.GetType().Name + ": " + ex.Message + "). Its close keys may not work; give the player another"
                + " way to close it.");
        }

        private static bool controlOrAltHeld() =>
            !altGrHeld()
            && (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)
                || Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt));

        // Windows reports AltGr as left Ctrl with right Alt, Unity also as a
        // key of its own. Either sign is taken as AltGr.
        private static bool altGrHeld() =>
            Input.GetKey(KeyCode.AltGr)
            || (Input.GetKey(KeyCode.LeftControl) && Input.GetKey(KeyCode.RightAlt));

        // Space, digits, letters, number pad, and the punctuation keys of a US
        // layout.
        internal static bool TypesCharacter(int virtualKey) =>
            virtualKey == 0x20
            || (virtualKey >= 0x30 && virtualKey <= 0x39)
            || (virtualKey >= 0x41 && virtualKey <= 0x5A)
            || (virtualKey >= 0x60 && virtualKey <= 0x6F)
            || (virtualKey >= 0xBA && virtualKey <= 0xC0)
            || (virtualKey >= 0xDB && virtualKey <= 0xDE);

        // The reverse of WebOverlayPlugin.VirtualKey, and the keys that one
        // does not list. A code can stand for two Unity keys.
        private static bool map(int virtualKey, out KeyCode key, out KeyCode second)
        {
            second = KeyCode.None;
            if (virtualKey >= 0x41 && virtualKey <= 0x5A)
                key = KeyCode.A + (virtualKey - 0x41);
            else if (virtualKey >= 0x30 && virtualKey <= 0x39)
                key = KeyCode.Alpha0 + (virtualKey - 0x30);
            else if (virtualKey >= 0x60 && virtualKey <= 0x69)
                key = KeyCode.Keypad0 + (virtualKey - 0x60);
            else if (virtualKey >= 0x70 && virtualKey <= 0x7E)
                key = KeyCode.F1 + (virtualKey - 0x70);
            else
            {
                switch (virtualKey)
                {
                    case 0x08: key = KeyCode.Backspace; break;
                    case 0x09: key = KeyCode.Tab; break;
                    case 0x0D: key = KeyCode.Return; second = KeyCode.KeypadEnter; break;
                    case 0x13: key = KeyCode.Pause; break;
                    case 0x14: key = KeyCode.CapsLock; break;
                    case 0x1B: key = KeyCode.Escape; break;
                    case 0x20: key = KeyCode.Space; break;
                    case 0x21: key = KeyCode.PageUp; break;
                    case 0x22: key = KeyCode.PageDown; break;
                    case 0x23: key = KeyCode.End; break;
                    case 0x24: key = KeyCode.Home; break;
                    case 0x25: key = KeyCode.LeftArrow; break;
                    case 0x26: key = KeyCode.UpArrow; break;
                    case 0x27: key = KeyCode.RightArrow; break;
                    case 0x28: key = KeyCode.DownArrow; break;
                    case 0x2C: key = KeyCode.Print; second = KeyCode.SysReq; break;
                    case 0x2D: key = KeyCode.Insert; break;
                    case 0x2E: key = KeyCode.Delete; break;
                    case 0x6A: key = KeyCode.KeypadMultiply; break;
                    case 0x6B: key = KeyCode.KeypadPlus; break;
                    case 0x6D: key = KeyCode.KeypadMinus; break;
                    case 0x6E: key = KeyCode.KeypadPeriod; break;
                    case 0x6F: key = KeyCode.KeypadDivide; break;
                    case 0x90: key = KeyCode.Numlock; break;
                    case 0x91: key = KeyCode.ScrollLock; break;
                    case 0xBA: key = KeyCode.Semicolon; break;
                    case 0xBB: key = KeyCode.Equals; break;
                    case 0xBC: key = KeyCode.Comma; break;
                    case 0xBD: key = KeyCode.Minus; break;
                    case 0xBE: key = KeyCode.Period; break;
                    case 0xBF: key = KeyCode.Slash; break;
                    case 0xC0: key = KeyCode.BackQuote; break;
                    case 0xDB: key = KeyCode.LeftBracket; break;
                    case 0xDC: key = KeyCode.Backslash; break;
                    case 0xDD: key = KeyCode.RightBracket; break;
                    case 0xDE: key = KeyCode.Quote; break;
                    default: key = KeyCode.None; break;
                }
            }

            return key != KeyCode.None;
        }
    }

    /// <summary>
    /// SPT 5.0 only. The library's node in the game's input tree. It exists as
    /// a class the game can call, so it is injected into the game's runtime
    /// before first use, and it is inert unless <see cref="Holding"/> is set.
    /// Only <see cref="InGameInputLock"/> may name it, from inside its guarded
    /// helpers.
    /// </summary>
    internal sealed class InGameInputNode : InputNode
    {
        /// <summary>Whether the node holds the game back.</summary>
        internal static bool Holding;

        private static HashSet<ECommand> endingCommands;

        public InGameInputNode(IntPtr pointer) : base(pointer)
        {
        }

        // An exception must not reach the game from any of these three, and
        // each falls back to leaving the input alone.
        public override ETranslateResult TranslateCommand(ECommand command)
        {
            try
            {
                if (!Holding || endsSomething(command))
                    return ETranslateResult.Ignore;
                return ETranslateResult.Block;
            }
            catch
            {
                return ETranslateResult.Ignore;
            }
        }

        public override void TranslateAxes(ref Il2CppStructArray<float> axes)
        {
            try
            {
                if (Holding)
                    axes = null;
            }
            catch
            {
                // The axes stay as they are.
            }
        }

        public override ECursorResult ShouldLockCursor() =>
            Holding ? ECursorResult.ShowCursor : ECursorResult.Ignore;

        // Commands that end something already begun go through, so that a key
        // held when the lock engages does not stay pressed in the game
        // (sprint, fire, lean, step, vault). The game names them by prefix or
        // by the suffix End; ScrollToEnd is a scroll of its interface.
        [HideFromIl2Cpp]
        private static bool endsSomething(ECommand command)
        {
            if (endingCommands == null)
            {
                var found = new HashSet<ECommand>();
                foreach (ECommand value in Enum.GetValues<ECommand>())
                {
                    string name = value.ToString();
                    if (name != "ScrollToEnd"
                        && (name.StartsWith("End", StringComparison.Ordinal)
                            || name.StartsWith("Finish", StringComparison.Ordinal)
                            || name.StartsWith("Release", StringComparison.Ordinal)
                            || name.StartsWith("Stop", StringComparison.Ordinal)
                            || name.StartsWith("ReturnFrom", StringComparison.Ordinal)
                            || name.EndsWith("End", StringComparison.Ordinal)))
                        found.Add(value);
                }

                endingCommands = found;
            }

            return endingCommands.Contains(command);
        }
    }

    /// <summary>
    /// SPT 5.0 only. The library's log members for the classes of this file,
    /// guarded so that a report never throws into the code that reports.
    /// </summary>
    internal static class InGameInputLog
    {
        /// <summary>A warning, unless <paramref name="warned"/> says it was given before.</summary>
        internal static void Once(ref bool warned, string message)
        {
            if (warned)
                return;
            warned = true;
            try
            {
                OverlayHost.LogWarning?.Invoke(message);
            }
            catch
            {
                // There is nowhere left to report to.
            }
        }

        /// <summary>A line that is written only with diagnostics on.</summary>
        internal static void Detail(string message)
        {
            try
            {
                OverlayHost.LogDiagnostic(message);
            }
            catch
            {
                // As above.
            }
        }
    }
}
