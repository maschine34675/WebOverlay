using System;
using UnityEngine;

namespace WebOverlay
{
    /// <summary>
    /// SPT 5.0 only. Shows web pages inside the game's own picture: the page
    /// is rendered by the browser the game ships and drawn by the game, on
    /// screen or on an object of the mod's own. There is no window: such an
    /// overlay is part of what the game draws. That is meant for exclusive
    /// fullscreen and for recordings of the game; it was run in exclusive
    /// fullscreen on one machine, recordings were not tested.
    ///
    /// This is an addition, not a replacement: <see cref="WebOverlays"/>
    /// keeps creating windows, and nothing here is used unless a mod calls
    /// <see cref="Create"/>. The differences to a window overlay are listed
    /// in docs/API.md. Arrived in 1.16.0.
    /// </summary>
    public static class InGameOverlays
    {
        /// <summary>
        /// Whether an in-game overlay can be created right now. False before
        /// the library has started, while the game quits, when the game's
        /// browser is not there, and after the library has given up on that
        /// browser until the game is restarted. Asking never starts the
        /// browser.
        /// </summary>
        public static bool IsAvailable
        {
            get
            {
                try
                {
                    return InGameHost.IsAvailable;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Creates an in-game overlay. Safe to call from any thread; returns
        /// at once, and the browser starts over the next frames. Null when
        /// <see cref="IsAvailable"/> is false, with one exception: after the
        /// library has given up on the game's browser until a restart, the
        /// handle is returned and raises <see cref="IWebOverlay.Failed"/> with
        /// <see cref="OverlayFailure.EnvironmentFailed"/>. Failures that
        /// surface later raise it as well: dispose the handle there and fall
        /// back.
        /// </summary>
        /// <param name="title">A name for logs.</param>
        /// <param name="options">
        /// The same options a window overlay takes. Those that describe a
        /// window have no meaning here; docs/API.md lists them.
        /// </param>
        /// <param name="inGame">What only an in-game overlay has; null for the defaults.</param>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static IInGameOverlay Create(string title, OverlayOptions options = null, InGameOptions inGame = null)
        {
            try
            {
                if (!InGameHost.CanCreate)
                    return null;

                // NoInlining keeps GetCallingAssembly honest; the name goes
                // into log lines so two mods' overlays can be told apart.
                string ownerName;
                try
                {
                    ownerName = System.Reflection.Assembly.GetCallingAssembly().GetName().Name;
                }
                catch
                {
                    ownerName = "unknown";
                }

                // Private copies: the overlay reads its options for its whole
                // lifetime, and a caller that changes or reuses an object must
                // not change a live overlay.
                var handle = new InGameOverlayHandle(title ?? "Overlay", ownerName, snapshot(options), snapshot(inGame));
                return handle.Start() ? handle : null;
            }
            catch (Exception ex)
            {
                // Nothing here may reach a consumer as an exception.
                try
                {
                    OverlayHost.LogWarning("an in-game overlay could not be created (" + ex.GetType().Name + ": "
                        + ex.Message?.TrimEnd('.', ' ') + "). Use a window overlay instead, and report this with the"
                        + " log if it happens again.");
                }
                catch
                {
                }
                return null;
            }
        }

        /// <summary>
        /// Whether an in-game panel that currently takes the pointer, of this
        /// or of any other mod, covers that point of the screen. For a mod that
        /// feeds the pointer of a detached overlay itself: a press or the wheel
        /// at a covered point also reaches the panel. HUDs, hidden and parked
        /// panels and panels without the pointer do not count, nor does a panel
        /// that was just shown and has not appeared yet. Main thread only;
        /// false on any other thread, and while the engine has not started.
        /// </summary>
        /// <param name="screenPoint">
        /// In the pixels Input.mousePosition gives, origin bottom left.
        /// </param>
        public static bool PanelCovers(Vector2 screenPoint)
        {
            try
            {
                return InGameHost.IsMainThread && panelCovers(screenPoint);
            }
            catch
            {
                return false;
            }
        }

        // Not inlined: the screen class names types of the game's browser, and
        // a failure to load them has to surface inside the caller's try.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static bool panelCovers(Vector2 screenPoint) => InGameScreen.PanelCovers(screenPoint);

        private static InGameOptions snapshot(InGameOptions inGame)
        {
            if (inGame == null)
                return new InGameOptions();
            return new InGameOptions
            {
                Surface = inGame.Surface,
                TakeInputWhenShown = inGame.TakeInputWhenShown,
                Order = inGame.Order,
            };
        }

        // Every field is carried over, also those the in-game engine has no
        // use for: it reports the ones it ignores by name, and a field that
        // is missing here would be reported as unset.
        private static OverlayOptions snapshot(OverlayOptions options)
        {
            if (options == null)
                return new OverlayOptions();
            return new OverlayOptions
            {
                Width = options.Width,
                Height = options.Height,
                MinWidth = options.MinWidth,
                MinHeight = options.MinHeight,
                Frame = options.Frame,
                CloseKeys = options.CloseKeys == null ? null : (int[])options.CloseKeys.Clone(),
                ContextMenu = options.ContextMenu,
                DevTools = options.DevTools,
                Opacity = options.Opacity,
                Transparent = options.Transparent,
                Interactive = options.Interactive,
                AllowedOrigins = options.AllowedOrigins == null ? null : (string[])options.AllowedOrigins.Clone(),
                RememberBounds = options.RememberBounds,
                PersistenceKey = options.PersistenceKey,
                DispatchOnMainThread = options.DispatchOnMainThread,
                Dispatch = options.Dispatch != EventDispatch.OverlayThread ? options.Dispatch
                    : options.DispatchOnMainThread ? EventDispatch.MainThread
                    : EventDispatch.OverlayThread,
                InjectTheme = options.InjectTheme,
                FreeCursorWhileShown = options.FreeCursorWhileShown,
                ClickThroughWhenUnfocused = options.ClickThroughWhenUnfocused,
                ClickThroughWhileGameHoldsMouse = options.ClickThroughWhileGameHoldsMouse,
                RecoverStuckCursor = options.RecoverStuckCursor,
                AllowDownloads = options.AllowDownloads,
                StartHidden = options.StartHidden,
                // The entries are only counted (both features are refused
                // here), so the arrays need no deep copy.
                VirtualHosts = options.VirtualHosts == null ? null : (VirtualHost[])options.VirtualHosts.Clone(),
                AcceptCertificates = options.AcceptCertificates == null ? null
                    : (AcceptedCertificate[])options.AcceptCertificates.Clone(),
                UserScripts = copy(options.UserScripts),
            };
        }

        private static UserScript[] copy(UserScript[] scripts)
        {
            if (scripts == null)
                return null;
            // Deep: a mod that edits a script after Create must not change
            // what a document it has not loaded yet is given.
            var result = new UserScript[scripts.Length];
            for (int i = 0; i < scripts.Length; i++)
                result[i] = scripts[i] == null ? null : new UserScript(scripts[i].Source)
                {
                    TopFrameOnly = scripts[i].TopFrameOnly,
                    Origins = scripts[i].Origins == null ? null : (string[])scripts[i].Origins.Clone(),
                };
            return result;
        }
    }
}
