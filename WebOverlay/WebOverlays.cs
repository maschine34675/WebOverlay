using System;

namespace WebOverlay
{
    /// <summary>
    /// Shows web pages in windows over Escape From Tushonka, so a mod can build a
    /// user interface in HTML instead of an immediate-mode toolkit.
    ///
    /// Everything is safe to call from Unity's thread and nothing blocks it:
    /// the browser starts asynchronously on its own thread. Nothing here
    /// throws: when overlays are already known to be unusable,
    /// <see cref="Create"/> returns null; failures that surface later (no
    /// WebView2 runtime, the browser will not start) raise the handle's
    /// <see cref="IWebOverlay.Failed"/> event - dispose the handle there and
    /// fall back.
    /// </summary>
    public static class WebOverlays
    {
        /// <summary>
        /// Kicks off the browser start and reports whether overlays are still
        /// plausible. False only when a previous start already failed; a true
        /// does not yet guarantee success - that is what
        /// <see cref="IWebOverlay.Failed"/> is for.
        /// </summary>
        public static bool IsAvailable => OverlayHost.EnsureStarted();

        /// <summary>The installed WebView2 runtime, once known.</summary>
        public static string RuntimeVersion => OverlayHost.RuntimeVersion;

        /// <summary>
        /// Creates an overlay. Returns null when overlays are unavailable, in
        /// which case the caller should use its own fallback.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static IWebOverlay Create(string title, OverlayOptions options = null)
        {
            if (!OverlayHost.EnsureStarted())
                return null;

            // NoInlining keeps GetCallingAssembly honest: the caller's name
            // namespaces the default persistence key, so equal titles from
            // different mods do not trade window positions.
            string ownerName;
            try
            {
                ownerName = System.Reflection.Assembly.GetCallingAssembly().GetName().Name;
            }
            catch
            {
                ownerName = "unknown";
            }

            // A private copy: the overlay reads its options for its whole
            // lifetime, and a caller mutating or reusing the object must not
            // half-transform a live overlay.
            var handle = new OverlayHandle(title ?? "Overlay", ownerName, snapshot(options));
            return handle.Start() ? handle : null;
        }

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
                // One decision, two ways of expressing it: the older flag wins
                // only where the newer one says nothing.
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
                VirtualHosts = copy(options.VirtualHosts),
                UserScripts = copy(options.UserScripts),
                AcceptCertificates = copy(options.AcceptCertificates),
            };
        }

        private static AcceptedCertificate[] copy(AcceptedCertificate[] entries)
        {
            if (entries == null)
                return null;
            // Deep, like the scripts: a mod that edits an entry after Create
            // must not change which certificate a live overlay accepts. A null
            // entry stays null so the overlay can refuse it by position.
            var result = new AcceptedCertificate[entries.Length];
            for (int i = 0; i < entries.Length; i++)
                result[i] = entries[i] == null ? null : new AcceptedCertificate(entries[i].Authority, entries[i].Sha256);
            return result;
        }

        private static UserScript[] copy(UserScript[] scripts)
        {
            if (scripts == null)
                return null;
            // Deep, like the virtual hosts: the entries and their origin lists
            // are mutable, and a mod that edits a script after Create must not
            // change what a document it has not loaded yet is given.
            var result = new UserScript[scripts.Length];
            for (int i = 0; i < scripts.Length; i++)
                result[i] = scripts[i] == null ? null : new UserScript(scripts[i].Source)
                {
                    TopFrameOnly = scripts[i].TopFrameOnly,
                    Origins = scripts[i].Origins == null ? null : (string[])scripts[i].Origins.Clone(),
                };
            return result;
        }

        private static VirtualHost[] copy(VirtualHost[] hosts)
        {
            if (hosts == null)
                return null;
            // Deep: the entries are mutable objects, and a caller reusing one
            // must not be able to retarget a live overlay's folder mapping.
            var result = new VirtualHost[hosts.Length];
            for (int i = 0; i < hosts.Length; i++)
                result[i] = hosts[i] == null ? null : new VirtualHost(hosts[i].Host, hosts[i].Folder)
                {
                    Access = hosts[i].Access,
                };
            return result;
        }
    }

    /// <summary>
    /// Why an overlay reported <see cref="IWebOverlay.Failed"/>. The cases are
    /// grouped by what the consumer can tell its user to do about them, not by
    /// where in the library the error happened; the exact sentence is in
    /// <see cref="IWebOverlay.FailureMessage"/> and the log.
    /// </summary>
    public enum OverlayFailure
    {
        /// <summary>No failure, or a cause the library could not classify.</summary>
        Unknown = 0,

        /// <summary>
        /// `WebView2Loader.dll` is missing next to the library - the
        /// installation is incomplete, so reinstalling it is the fix.
        /// </summary>
        LibraryIncomplete,

        /// <summary>
        /// No WebView2 runtime on this machine. The user has to install it;
        /// current Windows 10/11 installations already have it.
        /// </summary>
        RuntimeMissing,

        /// <summary>
        /// The runtime is there but the shared browser environment did not
        /// start (or timed out). Usually transient or a broken user-data
        /// folder; overlays stay unavailable for this game session.
        /// </summary>
        EnvironmentFailed,

        /// <summary>The overlay's own window could not be created.</summary>
        WindowFailed,

        /// <summary>
        /// The browser view for this overlay could not be created or brought
        /// into a usable, secure state.
        /// </summary>
        ViewFailed,

        /// <summary>
        /// Transparency was requested and cannot be delivered here - an
        /// interactive HUD without composition support (Windows 8+ and a 2021+
        /// runtime), or a transparent background the runtime refused. A
        /// non-transparent overlay would still work.
        /// </summary>
        CompositionUnavailable,

        /// <summary>
        /// The browser or its renderer process died (the renderer only after
        /// bounded reload attempts). Creating the overlay again may well work.
        /// </summary>
        RendererCrashed,

        /// <summary>
        /// A folder in <see cref="OverlayOptions.VirtualHosts"/> could not be
        /// served - a missing folder, a malformed host name, or a runtime too
        /// old to map folders at all. The overlay refuses to continue rather
        /// than let the page's own host name reach the network.
        /// </summary>
        VirtualHostFailed,

        /// <summary>
        /// <see cref="OverlayOptions.AcceptCertificates"/> holds an entry the
        /// library will not act on - a malformed authority or pin, a null
        /// entry, or an authority no <see cref="OverlayOptions.AllowedOrigins"/>
        /// entry covers. A security option that cannot be applied as written is
        /// refused rather than quietly narrowed or dropped, because the
        /// alternative (a pin read as "no pin") is the weaker one. The message
        /// names the entry. Arrived in 1.13.0.
        /// </summary>
        AcceptCertificatesInvalid,
    }

    /// <summary>
    /// Which thread an overlay's events arrive on.
    /// </summary>
    public enum EventDispatch
    {
        /// <summary>
        /// The library's own thread, as events have always arrived. Queue what
        /// a handler learns and touch game state from your own `Update`.
        /// </summary>
        OverlayThread = 0,

        /// <summary>
        /// The game's main thread, delivered from the library plugin's
        /// `Update`, so a handler may touch Unity objects directly. Costs up
        /// to one frame - and note whose frame: the work happens inside the
        /// library's `Update`, so a profiler bills it there and its place in
        /// the frame follows plugin load order.
        /// </summary>
        MainThread,

        /// <summary>
        /// The game's main thread, but on your terms: events wait until you
        /// call <see cref="IWebOverlay.PumpEvents"/>, so they run inside your
        /// own `Update`, at the point you choose, on your own frame budget.
        /// An overlay set to this and never pumped receives nothing - the
        /// queue fills and then drops, with one warning.
        /// </summary>
        Manual,
    }

    /// <summary>
    /// How a channel message should be treated beyond sending it once.
    /// </summary>
    [Flags]
    public enum PostOptions
    {
        /// <summary>Sent once, to whoever is listening now.</summary>
        None = 0,

        /// <summary>
        /// Remembered as the current value of this channel and re-sent to
        /// every page that loads afterwards, before anything else reaches it.
        /// The library reloads a page by itself after a renderer crash, and a
        /// fresh document starts from its own defaults - so configuration a
        /// mod sent once would quietly be lost mid-session. Only the newest
        /// retained payload per channel is kept, and retargeting the overlay
        /// with <see cref="IWebOverlay.LoadHtml"/> or
        /// <see cref="IWebOverlay.Navigate"/> forgets them all: the page
        /// changed, so its state is not the new page's state. What was set
        /// before any page was named stays for the first page that starts to
        /// load; a channel set again after naming a page counts as that
        /// page's.
        /// </summary>
        Retain = 1,

        /// <summary>
        /// Worth sending only while it is the newest: if the page has not
        /// received the previous payload on this channel yet, that one is
        /// dropped and this takes its place. In a window overlay a payload
        /// still waiting for a page that a
        /// <see cref="IWebOverlay.Navigate"/> or
        /// <see cref="IWebOverlay.LoadHtml"/> is leaving is not replaced; the
        /// new one goes behind it. For per-frame telemetry - marker
        /// positions, a camera feed - where an older frame has no value once a
        /// newer one exists.
        ///
        /// This applies while the library still holds the message. Once it has
        /// handed a message to the browser there is no queue here to collapse,
        /// so a page that consumes slower than the mod sends should also ask
        /// for `{ latest: true }` on its side of the channel.
        /// </summary>
        LatestOnly = 2,
    }

    /// <summary>
    /// How an overlay ended up doing transparency, which decides how a page
    /// should be styled: composition gives true per-pixel alpha, the chroma
    /// key does not. Available once <see cref="IWebOverlay.Ready"/> has fired;
    /// the page learns the same thing without any mod code from the class the
    /// library puts on its root element.
    /// </summary>
    public enum OverlayTransparency
    {
        /// <summary>An ordinary opaque window.</summary>
        None = 0,

        /// <summary>
        /// True per-pixel alpha: `rgba()` glass, soft shadows and clean
        /// antialiasing blend with the game. Page class `wo-composed`.
        /// </summary>
        Composition,

        /// <summary>
        /// The fallback on older systems: transparency is binary and
        /// semi-transparent pixels blend towards near-black, so a page wants
        /// solid panels here. Page class `wo-chroma`.
        /// </summary>
        ChromaKey,
    }

    /// <summary>
    /// A rectangle in the overlay's own pixels, measured from its top-left
    /// corner. Used by <see cref="IWebOverlay.SetShape"/>.
    /// </summary>
    public struct OverlayRegion
    {
        public OverlayRegion(int x, int y, int width, int height)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }

        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    /// <summary>
    /// Maps `https://&lt;Host&gt;/` to a local folder, so a page can load real
    /// files - scripts, fonts, images - instead of being one inlined string.
    /// See <see cref="OverlayOptions.VirtualHosts"/>.
    /// </summary>
    public sealed class VirtualHost
    {
        public VirtualHost()
        {
        }

        public VirtualHost(string host, string folder)
        {
            Host = host;
            Folder = folder;
        }

        /// <summary>
        /// The host name alone, without scheme or slashes - for example
        /// "yourmod.assets". Pick something unique to your mod: it is also the
        /// origin the page's `localStorage` belongs to.
        /// </summary>
        public string Host { get; set; }

        /// <summary>Absolute path to the folder served under that host.</summary>
        public string Folder { get; set; }

        /// <summary>
        /// How much of this folder other origins in the same overlay may read.
        /// The default is what every mapping has always had.
        /// </summary>
        /// <remarks>
        /// This is a property of the host being READ, not of a pair of hosts:
        /// it belongs on the host the assets come from. A page on host A that
        /// wants web fonts from host B has to loosen B.
        ///
        /// An inline <c>LoadHtml</c> page has an opaque origin and is
        /// therefore cross-origin to EVERY mapped host, including its only
        /// one - so a single host is not protection from this.
        /// </remarks>
        public HostAccess Access { get; set; } = HostAccess.DenyCors;
    }

    /// <summary>
    /// What other origins may read from a virtual host. The names follow
    /// WebView2's own COREWEBVIEW2_HOST_RESOURCE_ACCESS_KIND, whose table is:
    ///
    /// <list type="bullet">
    /// <item><description><c>Deny</c> - nothing cross-origin at all, not even an
    /// <c>img</c> or <c>script</c> source.</description></item>
    /// <item><description><c>DenyCors</c> - ordinary sub-resource loads pass;
    /// anything CORS-checked (fetch, XHR, and web fonts, which are fetched in
    /// CORS mode by specification) is refused.</description></item>
    /// <item><description><c>Allow</c> - everything, CORS-checked included.
    /// </description></item>
    /// </list>
    /// </summary>
    public enum HostAccess
    {
        /// <summary>The default, and what every mapping had before this existed.</summary>
        DenyCors = 0,

        /// <summary>Nothing cross-origin. Strictest, and it can break a page's own assets.</summary>
        Deny,

        /// <summary>
        /// Everything, CORS-checked included. Say this when a page on one of
        /// your hosts needs web fonts or fetch from another of them.
        /// </summary>
        /// <remarks>
        /// It is not free: this is the equivalent of the folder answering
        /// "Access-Control-Allow-Origin: *", to every origin in the overlay -
        /// including any remote origin the mod put in
        /// <see cref="OverlayOptions.AllowedOrigins"/>. Map a folder that holds
        /// only what the page may read, not a whole plugin directory.
        /// </remarks>
        Allow,
    }

    /// <summary>
    /// How an overlay window should look and behave.
    ///
    /// For a WINDOW the player uses in a raid: set <see cref="Width"/> and
    /// <see cref="Height"/> (never leave both 0 - the default is 80% of the
    /// picture, centred, exactly where the game reads the mouse while the
    /// player turns), set <see cref="FreeCursorWhileShown"/>, and consider
    /// <see cref="ClickThroughWhenUnfocused"/>. If your handlers touch Unity
    /// objects, set <see cref="DispatchOnMainThread"/>. For a HUD: set
    /// <see cref="Transparent"/> and none of the cursor options. The
    /// repository's examples/ folder holds both shapes, compiled verbatim on
    /// every release.
    /// </summary>
    public sealed class OverlayOptions
    {
        /// <summary>Width in pixels; 0 means 80% of the game's window.</summary>
        /// <remarks>
        /// Leaving both at 0 puts the window over the middle of the picture,
        /// and in a first-person game that is the exact point the mouse is
        /// read from while the player turns - Windows delivers the movement to
        /// whatever window is under the pointer, whoever has the foreground.
        /// A panel there stops the player turning, with nothing anywhere
        /// reporting an error, because nothing is in error. See
        /// <see cref="ClickThroughWhenUnfocused"/>, or simply give the window
        /// a size and a place of its own.
        /// </remarks>
        public int Width { get; set; }

        /// <summary>Height in pixels; 0 means 85% of the game's window.</summary>
        public int Height { get; set; }

        /// <summary>
        /// The narrowest the window may become, in pixels; 0 means the
        /// library's own floor of 200. Holds for the size the window opens
        /// at, against the player resizing a framed window, against a page's
        /// <c>overlay.beginResize</c>, against
        /// <see cref="IWebOverlay.SetBounds"/> and against a remembered size.
        /// Not for HUDs, which follow the game window, and not larger than
        /// the screen. Arrived in 1.12.0.
        /// </summary>
        public int MinWidth { get; set; }

        /// <summary>
        /// The lowest the window may become, in pixels; 0 means the library's
        /// own floor of 150. See <see cref="MinWidth"/>. Arrived in 1.12.0.
        /// </summary>
        public int MinHeight { get; set; }

        /// <summary>
        /// Draw a title bar with a close button. On by default, and worth
        /// keeping: while the overlay holds the keyboard the game cannot see a
        /// toggle key, so without a frame the close keys are the only way out.
        /// </summary>
        /// <remarks>
        /// A frameless window gets its title bar and resize corners from its
        /// own page: call <c>overlay.beginMove()</c> or
        /// <c>overlay.beginResize('bottom-right')</c> from a pointerdown
        /// handler, and the library moves or sizes the window natively until
        /// the button is released - placed from the cursor's screen position,
        /// held to <see cref="MinWidth"/>/<see cref="MinHeight"/>, and
        /// remembered like a framed window when <see cref="RememberBounds"/>
        /// is on, unless the press never moved. Each call returns a promise
        /// that settles once when the gesture ends, with 'moved', 'unchanged'
        /// or 'refused'; it is the page's only sign of the end, because the
        /// page sees no pointerup for a press the library took over. Mouse
        /// only. Never move a window from mouse events with
        /// <see cref="IWebOverlay.SetBounds"/>: that lags a frame behind the
        /// cursor and is never remembered. Arrived in 1.12.0.
        /// </remarks>
        public bool Frame { get; set; } = true;

        /// <summary>
        /// Virtual key codes that close the overlay while it has the keyboard.
        /// Escape by default.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Put your own toggle key here too -
        /// <see cref="WebOverlayPlugin.CloseKeysFor"/> or
        /// <see cref="WebOverlayPlugin.VirtualKey"/> build the list. A focused
        /// overlay holds the keyboard, so the game never sees your hotkey
        /// while it is open; without this the key that opened the window
        /// cannot close it again.
        /// </para>
        /// <para>
        /// A close key hides the window without asking your mod. Keep no
        /// "is it open" flag of your own, or update it from
        /// <see cref="IWebOverlay.VisibilityChanged"/>: Escape, the frame's
        /// close button and a failure all hide the overlay behind your back,
        /// and a stale flag turns the next press of your hotkey into a press
        /// that does nothing. <see cref="IWebOverlay.Toggle"/> follows the
        /// window's own state and never drifts.
        /// </para>
        /// <para>
        /// Only keys the browser treats as shortcuts arrive here: keys that
        /// type no character (function keys, Escape, arrows, Insert, Home and
        /// the like) and any key pressed with Ctrl or Alt held. A plain letter
        /// or digit goes to the page as typing, so it can close the overlay
        /// only as part of a Ctrl or Alt combination. Measured for a letter
        /// alone and with Ctrl or Alt, F8, F9, F10 and an arrow key; the rest
        /// is WebView2's documented rule.
        /// </para>
        /// <para>
        /// Read once, at creation. A mod whose hotkey can change at runtime,
        /// or that animates its own close, leaves its hotkey out of this list
        /// and handles it in <see cref="IWebOverlay.KeyPressed"/> instead,
        /// against the key's current value. An empty list is allowed; on a
        /// frameless overlay the page then has to offer the way out.
        /// </para>
        /// </remarks>
        public int[] CloseKeys { get; set; } = { 0x1B };

        /// <summary>Allow the browser's right-click menu. Off by default.</summary>
        public bool ContextMenu { get; set; }

        /// <summary>Allow F12 developer tools. Useful while building a page.</summary>
        public bool DevTools { get; set; }

        /// <summary>
        /// Overall window opacity from 0.15 to 1.0; values outside are clamped.
        /// The whole window - content included - fades evenly. The overlay stays
        /// interactive, so this suits panels that should not fully cover the game.
        /// </summary>
        public double Opacity { get; set; } = 1.0;

        /// <summary>
        /// HUD mode. Pixels the page leaves unpainted show the game; painted
        /// content floats over it. Without <see cref="Interactive"/> the
        /// window ignores the mouse and never takes focus, so the game stays
        /// fully playable - which also means <see cref="CloseKeys"/> cannot
        /// apply: hide the HUD from the mod's own hotkey via
        /// <see cref="IWebOverlay.Hide()"/> or Toggle. Unless a size is set, the
        /// HUD covers the game's whole client area, and <see cref="Frame"/>
        /// is ignored (<see cref="Opacity"/> too when composition hosted -
        /// fade in the page's CSS instead; the chroma-key fallback still
        /// applies it). A sized HUD sits at the game
        /// picture's top-left corner - prefer the full-size default and place
        /// elements with CSS.
        ///
        /// On Windows 8+ with a 2021+ WebView2 runtime the HUD is composition
        /// hosted: transparency is TRUE per-pixel alpha - rgba() glass, soft
        /// shadows and clean antialiasing all blend with the game. On older
        /// systems it falls back to a chroma key, where transparency is
        /// binary, semi-transparent pixels blend towards near-black, and
        /// rgb(3,1,3) is reserved - design for solid-ish panels if those
        /// systems matter to you.
        /// </summary>
        public bool Transparent { get; set; }

        /// <summary>
        /// Extra origins ("https://example.com") the overlay may navigate to
        /// and receive messages from. The origin of every URL passed to
        /// <see cref="IWebOverlay.Navigate"/> is trusted automatically. In a
        /// window overlay all other navigation - redirects, followed links -
        /// is blocked, so that a foreign page does not get to the message
        /// bridge; an in-game overlay cannot stop such a navigation, shuts the
        /// document out and loads your page again (see docs/API.md). A
        /// document on an
        /// allowed origin that is not the mod's target (after a redirect or a
        /// link) gets nothing the mod sends on its own, but it can call the
        /// <see cref="IWebOverlay.OnRequest(string, Func{string, string})"/>
        /// handlers and read what they return.
        /// </summary>
        public string[] AllowedOrigins { get; set; }

        /// <summary>
        /// Remember the window's position and size across sessions (stored in
        /// `%LOCALAPPDATA%\WebOverlay\window-bounds.txt`) and keep them while
        /// toggling. On by default. HUDs never persist - they follow the game
        /// window. A remembered spot that is no longer on any screen falls
        /// back to the centered default.
        /// </summary>
        public bool RememberBounds { get; set; } = true;

        /// <summary>
        /// Makes a <see cref="Transparent"/> HUD receive mouse input: HTML
        /// buttons, hovers and wheel scrolling work, forwarded to the page
        /// while the game keeps the keyboard. Requires composition support
        /// (Windows 8+ with a 2021+ WebView2 runtime) - creation fails
        /// otherwise, reported through <see cref="IWebOverlay.Failed"/>.
        /// The window then swallows mouse input over its WHOLE rectangle, so
        /// size such an overlay to its content instead of the full screen.
        /// A click never takes the keyboard or the foreground from the game
        /// (from 1.13.0; before it, a click did): the page gets the click and
        /// its focus events, the game keeps every key, so a text field here
        /// cannot be typed into. <see cref="CloseKeys"/> do not apply.
        /// The browser's own popups out of the HUD - lists, pickers, tooltips,
        /// the context menu, DevTools - leave the game the front too; a click
        /// on a file input does not, since the system file dialog takes the
        /// front and the keyboard until it is closed, so a HUD page should
        /// not offer one.
        /// Ignored without <see cref="Transparent"/>.
        /// </summary>
        public bool Interactive { get; set; }

        /// <summary>
        /// The key the bounds are stored under; defaults to
        /// "&lt;calling assembly&gt;/&lt;title&gt;". Set it when the title changes
        /// between sessions, or when several overlays share a title but
        /// should remember separate spots.
        /// </summary>
        public string PersistenceKey { get; set; }

        /// <summary>
        /// Raise this overlay's events on the game's main thread instead of the
        /// overlay thread, so a handler may touch Unity objects directly and
        /// the usual queue-and-drain boilerplate disappears. Off by default.
        ///
        /// Events are queued and delivered from the library plugin's own
        /// Update, so they arrive up to one frame later and, after
        /// <c>Dispose()</c>, not at all. Outside the game -
        /// no plugin, no Update - there is nothing to dispatch to, so the
        /// overlay keeps its normal threading and says so once in the log.
        /// In an in-game overlay (SPT 5.0 build) events arrive on the main
        /// thread with or without this, unless <see cref="Dispatch"/> is
        /// <see cref="EventDispatch.Manual"/>.
        /// </summary>
        public bool DispatchOnMainThread { get; set; }

        /// <summary>
        /// Which thread this overlay's events arrive on, and who pays for
        /// them. <see cref="DispatchOnMainThread"/> is the older way of saying
        /// <see cref="EventDispatch.MainThread"/> and still works; setting
        /// either is enough.
        /// </summary>
        public EventDispatch Dispatch { get; set; }

        /// <summary>
        /// Puts the library's palette on the page as CSS custom properties -
        /// `--wo-gold`, `--wo-ink`, `--wo-text`, `--wo-dim`, `--wo-accent`,
        /// `--wo-font`, `--wo-border`, `--wo-radius` - so overlays from
        /// different mods can look like one family without copying hex values
        /// around. Off by default: a mod with its own look should not have to
        /// fight a theme it did not ask for. See `docs/STYLE.md`.
        /// </summary>
        public bool InjectTheme { get; set; }

        /// <summary>
        /// While this overlay is visible and the game window does not have the
        /// focus, hand the mouse cursor back to the player. A game that
        /// captures the cursor keeps it captured when a window of the same
        /// process takes the foreground, so a framed overlay opened mid-raid
        /// would otherwise be unreachable - this is the library undoing its own
        /// side effect. The moment the game has the focus again the library
        /// stops touching the cursor and the game takes it back.
        ///
        /// Needs the library's Unity plugin, so it does nothing in a non-Unity
        /// host. Off by default, and pointless for a HUD, which never takes
        /// the foreground: a mod that wants the cursor free for an
        /// interactive HUD asks the game itself (see the recipe "A modal
        /// interactive HUD" in docs/RECIPES.md).
        /// </summary>
        public bool FreeCursorWhileShown { get; set; }

        /// <summary>
        /// While the game is the window in front, let the mouse pass through
        /// this overlay to the game instead of landing on it.
        ///
        /// For a panel that covers the middle of the screen this is the
        /// difference between a playable game and a frozen one. The game locks
        /// the cursor to the centre of its own window, and Windows delivers
        /// mouse movement to whatever window sits under the pointer - so a
        /// panel over that point receives the movement and the player cannot
        /// turn, with nothing reporting an error: the cursor state is right and
        /// the game has the foreground.
        ///
        /// The cost is that the panel can no longer be clicked to bring it back
        /// to the front, because a click is mouse input like any other. Its
        /// hotkey still works, which is how it was opened. Off by default for
        /// that reason. Only for a panel: it is a rule about the foreground,
        /// which a HUD never takes, so it does nothing for one - an
        /// interactive HUD that needs the same thing uses
        /// <see cref="ClickThroughWhileGameHoldsMouse"/> (1.13.0), or
        /// <see cref="IWebOverlay.SetClickThrough"/> to decide itself.
        /// </summary>
        public bool ClickThroughWhenUnfocused { get; set; }

        /// <summary>
        /// For an <see cref="Interactive"/> HUD: let the mouse pass through to
        /// the game while the game holds it - the cursor locked and hidden,
        /// the player looking around - and take clicks while the cursor is
        /// free, in a menu or with another mod showing it.
        ///
        /// A HUD over the middle of the screen would otherwise receive the
        /// movement the game needs to turn the player, because Windows
        /// delivers mouse input to the window under the pointer. It is the
        /// HUD's counterpart of <see cref="ClickThroughWhenUnfocused"/>, and
        /// uses the same per-frame answer to "does the game hold the mouse",
        /// settled over several frames so that two parties writing the cursor
        /// in turn do not flip the window back and forth. Unlike that option
        /// it has no foreground condition, since a HUD never takes the
        /// foreground. It works only while the library's Unity plugin runs its
        /// per-frame pass, which also reads the cursor state; without the
        /// plugin the option does nothing and the HUD stays clickable.
        ///
        /// Combines with <see cref="IWebOverlay.SetClickThrough"/> as one
        /// rule: the HUD is click-through while either says so. A
        /// <c>SetClickThrough(true)</c> forces it whatever the cursor does,
        /// and <c>SetClickThrough(false)</c> withdraws only that force. Has no
        /// effect on a window that is not an interactive HUD: a panel has
        /// <see cref="ClickThroughWhenUnfocused"/>, and a display-only HUD is
        /// click-through already. Off by default; leaves
        /// <see cref="ClickThroughWhenUnfocused"/> meaning what it did.
        /// Arrived in 1.13.0.
        /// </summary>
        public bool ClickThroughWhileGameHoldsMouse { get; set; }

        /// <summary>
        /// For an <see cref="Interactive"/> HUD whose page uses image cursors
        /// (<c>cursor: url(...)</c>): when the browser goes on naming a cursor
        /// image it has already freed, and has announced nothing newer for
        /// 100 ms, send it one mouse move to a point just outside the page and
        /// one back to where the pointer is. The browser then announces the
        /// cursor of the position again, and the pointer shows the cursor the
        /// page asked for instead of an older image or the arrow. Measured
        /// after a button release that coincides with the pointer crossing to
        /// another cursor region; without this the wrong cursor can stay for
        /// seconds. The recovery is there to end that state, it does not
        /// prevent it: a wrong image can still show for a moment. Measured
        /// with the recovery on: about 100 to 160 ms per onset at the desk
        /// (the longest in five runs was 160 ms); in the game test the
        /// longest was 291 ms in 7 walks at 60 frames per second and 681 ms
        /// in the one walk at 5 frames per second (where the setting rests on
        /// notes). These are measurements, not bounds.
        ///
        /// The cost: at that moment the page sees the pointer leave and come
        /// back. Counted on a test page per recovery: one <c>mouseleave</c>
        /// and one <c>mouseenter</c> on the root element and on the element
        /// under the pointer, one <c>mouseout</c> and one <c>mouseover</c>,
        /// one <c>pointerleave</c> and one <c>pointerenter</c>, and one
        /// <c>mousemove</c> at the pointer's position. The element under the
        /// pointer matched <c>:hover</c> before and after; whether a style
        /// flickers in between was not measured. The enter follows the leave
        /// within about a millisecond (0.4 to 1.2 ms measured), and the pair
        /// comes roughly 100 to 200 ms after a button release, or while the
        /// pointer rests, so a handler that closes something on leave can
        /// wait a few tens of milliseconds and do nothing if the enter has
        /// come. Never two such pairs are sent within 500 ms, so at most two
        /// a second per window; that is the bound that always holds. At most
        /// three are sent for one stuck state, and a state ends with every new
        /// announcement by the browser and with every answer that is not the
        /// same freed name, so a browser that fell back into the state after
        /// each pair would start a new one each time (in the measurements
        /// that happened only after a new click). None is sent while a mouse
        /// button is held and none within 50 ms after one was released. Only
        /// pages with image cursors are expected to be affected: a system
        /// cursor is not freed, and a page that uses only system cursors is
        /// not expected to see this (not measured for every keyword). With
        /// false the cursor can stay on the previous image until the page's
        /// cursor changes again. On by default; only meaningful for an
        /// <see cref="Interactive"/> window. Arrived in 1.14.0.
        /// </summary>
        public bool RecoverStuckCursor { get; set; } = true;

        /// <summary>
        /// Build the window and load the page, but do not show the window
        /// until <see cref="IWebOverlay.Show()"/> is called. Off by default:
        /// a new overlay shows itself as soon as its browser view exists,
        /// unless a <see cref="IWebOverlay.Hide()"/> arrives first.
        ///
        /// The page loads while the window is hidden, so
        /// <see cref="IWebOverlay.Ready"/> and
        /// <see cref="IWebOverlay.PageLoaded"/> can arrive before the first
        /// <c>Show</c> and that <c>Show</c> is instant. The window is never
        /// visible before it, not even for a frame. Nothing is reported for
        /// the time it stays hidden: <see cref="IWebOverlay.VisibilityChanged"/>
        /// stays silent until a real transition (<see cref="IWebOverlay.Closed"/>
        /// still follows every <c>Hide</c>, as it always did),
        /// <see cref="IWebOverlay.IsVisible"/> is false, and
        /// <see cref="IWebOverlay.Toggle"/> shows it. A <c>Show</c> made
        /// before the browser view exists is honoured, and a
        /// <c>Show(Action&lt;VisibilityOutcome&gt;)</c> answers as it always
        /// does. Everything that happens on a show - placing the window,
        /// remembering where it was, taking the cursor with
        /// <see cref="FreeCursorWhileShown"/> - waits for that first
        /// <c>Show</c>. While hidden, the page does not render and its
        /// animation frames do not run. Arrived in 1.13.0.
        /// </summary>
        public bool StartHidden { get; set; }

        /// <summary>
        /// Let pages start downloads. Off by default, and deliberately so: a
        /// page over a game has no business writing files to the player's
        /// disk, a download bar over the game is never wanted, and every page
        /// here is the mod's own - a mod that wants the bytes of something
        /// serves it from a virtual host or fetches it itself. Every blocked
        /// download that reaches the library is logged as a warning of its
        /// own, with the URL; the library keeps no memory of what it blocked
        /// and collapses nothing. Measured: three scripted clicks on
        /// the same link in one loaded page, one line; the mod loading the
        /// page again, one more. Other URLs and triggers were not measured.
        /// On a runtime too old
        /// to expose download control (before 2021) downloads keep the
        /// browser's default behaviour, and the log says so. Arrived in
        /// 1.10.0, tightening what earlier versions left browser-managed.
        /// </summary>
        public bool AllowDownloads { get; set; }

        /// <summary>
        /// Folders served to the page as `https://&lt;host&gt;/`, so it can load
        /// real files instead of inlining everything. The mapped origins are
        /// trusted automatically, exactly like a
        /// <see cref="IWebOverlay.Navigate"/> target.
        ///
        /// A page that navigates to its own mapped host (rather than being
        /// pushed in through <see cref="IWebOverlay.LoadHtml"/>) gains what an
        /// inline page cannot have: same-origin assets - fonts included -
        /// working `localStorage` isolated per host name, no 2 MB document
        /// limit, and real file paths in the developer tools.
        ///
        /// The folder is served read-only, and the mapping exists only inside
        /// this overlay's own browser view - so nothing outside it can reach
        /// the files. Inside it, `fetch` and XHR from another origin are
        /// denied, but another origin you allow in the same overlay can still
        /// load files as a script, image or iframe. Map a folder that holds
        /// only what your interface serves.
        ///
        /// An in-game overlay (SPT 5.0 build) does not serve folders: with an
        /// entry here it fails with
        /// <see cref="OverlayFailure.VirtualHostFailed"/>.
        /// </summary>
        public VirtualHost[] VirtualHosts { get; set; }

        /// <summary>
        /// Scripts of the mod that run in every document of this overlay
        /// before the page's own scripts do - the place for something that has
        /// to patch `requestAnimationFrame`, `alert`, `Storage` or the first
        /// click before the page can capture the original. An
        /// <see cref="IWebOverlay.ExecuteScript(string)"/> call comes too late for that.
        /// Arrived in 1.13.0.
        /// </summary>
        /// <remarks>
        /// They are registered with the browser right after the library's own
        /// page shim, in the order of the array, and the first navigation waits
        /// until the last registration is confirmed. So `window.overlay`
        /// already exists for them (unless the shim was rejected, see
        /// <see cref="IWebOverlay.ChannelsAvailable"/>), they run in this order,
        /// and every document the overlay ever loads - the first one included,
        /// whether from <see cref="IWebOverlay.Navigate"/> or
        /// <see cref="IWebOverlay.LoadHtml"/> - gets them. A document that is
        /// already open is not touched. Unless an entry says otherwise they
        /// also run in iframes and in the `about:blank` frames a page builds.
        ///
        /// A registration the browser refuses is logged as a warning and the
        /// overlay carries on without that script and with the rest: the
        /// failure is not an <see cref="IWebOverlay.Failed"/>, because the
        /// window works and the page can still be useful. A script that throws
        /// does not stop the ones after it. At most
        /// <see cref="MaxUserScripts"/> entries are used, each at most
        /// <see cref="MaxUserScriptLength"/> characters long; a null entry, an
        /// empty one or a surplus one is skipped with a warning.
        ///
        /// The array and its entries are copied at <c>Create</c>.
        /// </remarks>
        public UserScript[] UserScripts { get; set; }

        /// <summary>
        /// Servers whose TLS certificate this overlay accepts although the
        /// browser cannot verify it - the self-signed certificate of a game
        /// server on the player's own machine being the case it exists for.
        /// Null or empty (the default) accepts nothing, as before. Arrived in
        /// 1.13.0. An in-game overlay (SPT 5.0 build) cannot apply it: with
        /// an entry here it fails with
        /// <see cref="OverlayFailure.AcceptCertificatesInvalid"/>.
        /// </summary>
        /// <remarks>
        /// Each entry names one authority, `host:port`, and should pin the
        /// certificate (<see cref="AcceptedCertificate.Sha256"/>). A request is
        /// let through only if it is `https`, its authority equals an entry
        /// (host case-insensitive, the port written out: `443` matches an
        /// address without a port) and, for a pinned entry, the server's
        /// certificate has that fingerprint. Everything else keeps today's
        /// behaviour: the load fails. The decision covers every request of the
        /// overlay - the page, scripts and images, `fetch`, `EventSource` and
        /// frames - not only the first navigation.
        ///
        /// Every authority must be covered by <see cref="AllowedOrigins"/>
        /// (as `https://host:port`; the origin of a later
        /// <see cref="IWebOverlay.Navigate"/> does not count, so the check does
        /// not depend on timing). An entry the library cannot act on - a
        /// malformed authority or pin, a null entry, an authority outside
        /// <see cref="AllowedOrigins"/> - fails the overlay at <c>Create</c>
        /// with <see cref="OverlayFailure.AcceptCertificatesInvalid"/>; it is
        /// never ignored or loosened.
        ///
        /// An entry without a pin trusts whatever answers on that authority, so
        /// any process of the machine that takes the port over (on a remote
        /// host: anyone on the path) can pose as the server and read what the
        /// page sends. The option is meant for loopback servers, and the server
        /// becomes reachable for every page the overlay may load, so do not
        /// combine it with remote <see cref="AllowedOrigins"/>. The library writes one warning
        /// per overlay naming such entries.
        ///
        /// The browser remembers an accepted certificate for the host for the
        /// rest of its session, and that memory is not private to the overlay:
        /// see docs/API.md before relying on this for anything but
        /// loopback addresses. A runtime too old to report certificate errors
        /// (one without `ICoreWebView2_14`) leaves the overlay working as it did without the
        /// option, with one warning.
        ///
        /// The array and its entries are copied at <c>Create</c>.
        /// </remarks>
        public AcceptedCertificate[] AcceptCertificates { get; set; }

        /// <summary>The number of <see cref="UserScripts"/> entries the library uses.</summary>
        public const int MaxUserScripts = 32;

        /// <summary>The longest <see cref="UserScript.Source"/>, in characters.</summary>
        public const int MaxUserScriptLength = 1024 * 1024;
    }

    /// <summary>
    /// One server whose certificate an overlay accepts. See
    /// <see cref="OverlayOptions.AcceptCertificates"/>. Arrived in 1.13.0.
    /// </summary>
    public sealed class AcceptedCertificate
    {
        public AcceptedCertificate()
        {
        }

        public AcceptedCertificate(string authority, string sha256 = null)
        {
            Authority = authority;
            Sha256 = sha256;
        }

        /// <summary>
        /// The server as the page addresses it: `host:port`, nothing else - no
        /// scheme, user info, path or wildcard. The port is always written,
        /// `443` for an address without one; an IPv6 host is bracketed
        /// (`[::1]:6969`). The host is compared case-insensitively and
        /// internationalised names as punycode. Only `https` is ever accepted.
        /// </summary>
        public string Authority { get; set; }

        /// <summary>
        /// The certificate's SHA-256 fingerprint: the hash of its DER bytes,
        /// as 64 hexadecimal digits in either case, optionally with `:` or
        /// spaces between the bytes (the way most tools print it). Null means
        /// no pin; any other text that is not exactly that - an empty string
        /// included - fails the overlay, so a typo cannot turn a pin into no
        /// pin. Several entries for one authority are alternatives, which is
        /// how a certificate is rotated; an unpinned one among them makes the
        /// pinned ones moot.
        /// </summary>
        public string Sha256 { get; set; }
    }

    /// <summary>
    /// A script of the mod that runs in every document before the page's own
    /// scripts. See <see cref="OverlayOptions.UserScripts"/>. Arrived in 1.13.0.
    /// </summary>
    public sealed class UserScript
    {
        public UserScript()
        {
        }

        public UserScript(string source)
        {
            Source = source;
        }

        /// <summary>
        /// The JavaScript text. An entry whose source is null, empty or only
        /// white space is skipped with a warning, and so is one longer than
        /// <see cref="OverlayOptions.MaxUserScriptLength"/> characters.
        /// </summary>
        /// <remarks>
        /// Without <see cref="TopFrameOnly"/> and <see cref="Origins"/> the text
        /// is handed to the browser as it is, so a leading <c>"use strict"</c>
        /// keeps working and a top-level <c>let</c> or <c>const</c> is global
        /// to the document. With either, the library wraps the text in a block
        /// guarded by the check; the strict-mode directive then no longer
        /// leads the script, and <c>let</c>/<c>const</c>/<c>class</c> are
        /// local to that block. Assign to <c>window</c> to share a value.
        /// </remarks>
        public string Source { get; set; }

        /// <summary>
        /// Run only in the top-level document, not in iframes. The default
        /// (false) runs the script in every frame of the overlay too, the way
        /// the library's own page shim does - including frames of other
        /// origins that the page embeds, where the script then runs with
        /// <c>window.overlay</c> in content the mod did not write.
        /// </summary>
        public bool TopFrameOnly { get; set; }

        /// <summary>
        /// Run only in documents whose origin is one of these, each written as
        /// `scheme://host[:port]` (http or https). Null means any origin; an
        /// empty array means no origin, so the script is not registered (a
        /// list a mod builds from its configuration must not widen when it is
        /// empty). Compared against the document's own `window.origin`, so a
        /// blank iframe is judged by the origin it inherits.
        /// </summary>
        /// <remarks>
        /// The literal entry <c>"null"</c> matches the opaque origin of a page
        /// loaded with <see cref="IWebOverlay.LoadHtml"/> (and of a sandboxed
        /// frame of any site, so it admits more than "the page I loaded"; no
        /// other entry can match such a page, which is the difference to a
        /// page served from <see cref="OverlayOptions.VirtualHosts"/>.
        /// Hosts are compared the way the browser spells them (an
        /// internationalised name as punycode, an IPv6 literal in brackets, no
        /// default port); an entry with
        /// user info is not an origin.
        /// An entry that is not a valid origin is skipped with a warning that
        /// names it by position and does not quote it, and a
        /// script left with no valid entry - or with an empty array - is not
        /// registered at all, with one warning, rather than running
        /// everywhere.
        /// </remarks>
        public string[] Origins { get; set; }
    }

    /// <summary>
    /// How a <see cref="IWebOverlay.Show(Action{VisibilityOutcome})"/> or
    /// <see cref="IWebOverlay.Hide(Action{VisibilityOutcome})"/> request
    /// ended. Answered exactly once per request - or, only once the game is
    /// shutting down, not at all. Arrived in 1.11.0.
    /// </summary>
    public enum VisibilityOutcome
    {
        /// <summary>
        /// The overlay is now in the requested state and was not before. The
        /// matching <see cref="IWebOverlay.VisibilityChanged"/> was raised no
        /// later than this answer was queued; under
        /// <see cref="EventDispatch.Manual"/> a
        /// <see cref="IWebOverlay.PumpEvents"/> call that finds both waiting
        /// delivers the answer first - and one may find only the event.
        /// </summary>
        Applied = 0,

        /// <summary>
        /// The overlay already was in the requested state. Nothing changed
        /// and no <see cref="IWebOverlay.VisibilityChanged"/> was raised.
        /// </summary>
        AlreadyThere,

        /// <summary>
        /// A Show refused because the game is in exclusive fullscreen, where
        /// a window over it would minimise it. The overlay stays alive and
        /// hidden - the player can switch modes - so this is neither a
        /// visibility change nor a failure.
        /// </summary>
        RefusedFullscreen,

        /// <summary>
        /// A newer Show, Hide or Toggle on this overlay replaced the request
        /// before it was applied; the newer request reports the result. Only
        /// possible while the browser view is still being built, which is
        /// where a request waits.
        /// </summary>
        Superseded,

        /// <summary>
        /// The overlay had failed before the request could be applied - for a
        /// Hide as much as for a Show, since a dead window is not "there".
        /// </summary>
        Failed,

        /// <summary>
        /// The handle was disposed before, or while, the request was being
        /// applied. A disposed handle stops dispatching events, so whatever
        /// the request did is not reported to it - under
        /// <see cref="EventDispatch.OverlayThread"/> an event already in
        /// flight can still arrive inline before this answer - and this
        /// outcome wins over every other.
        /// </summary>
        Disposed,

        /// <summary>
        /// The library's command queue refused the request: this overlay had
        /// its share of commands waiting already, or the whole queue was at
        /// its ceiling. Nothing was queued and nothing will happen. Retry
        /// later; never fall back on it.
        /// </summary>
        QueueRefused,
    }

    /// <summary>A single overlay window.</summary>
    public interface IWebOverlay : IDisposable
    {
        bool IsVisible { get; }

        /// <summary>
        /// Whether the page the mod last targeted has finished loading. Sends
        /// before that are buffered rather than lost, so this is for a
        /// consumer that streams: hold off while it is false instead of
        /// filling the outbox. Pairs with <see cref="PageLoaded"/>.
        /// </summary>
        /// <remarks>
        /// In a window overlay it is false while a navigation the page started
        /// itself from the loaded page is under way, and true again when that
        /// navigation has ended without a new document (an answer without
        /// content, a download the overlay does not take, a navigation the page
        /// stops). <see cref="PageLoaded"/> is not raised for that.
        /// </remarks>
        bool IsPageLoaded { get; }

        /// <summary>
        /// Which kind of transparency this overlay actually got. Meaningful
        /// once <see cref="Ready"/> has fired; the page can read the same fact
        /// from the `wo-composed` / `wo-chroma` class on its root element.
        /// </summary>
        OverlayTransparency Transparency { get; }

        /// <summary>
        /// Why <see cref="Failed"/> fired; <see cref="OverlayFailure.Unknown"/>
        /// while the overlay is healthy. Read it in the handler to tell the
        /// user what to do about it.
        /// </summary>
        OverlayFailure Failure { get; }

        /// <summary>
        /// The exact reason behind <see cref="Failure"/>, as one log-ready
        /// sentence; null while the overlay is healthy.
        /// </summary>
        string FailureMessage { get; }

        void Show();
        void Hide();
        void Toggle();

        /// <summary>
        /// <see cref="Show()"/> that says how it ended, through
        /// <paramref name="completed"/>, exactly once - or, only once the game
        /// is shutting down, not at all. The answer travels like an
        /// <see cref="ExecuteScript(string, Action{string})"/> result: the
        /// overlay thread, the game's main thread, or your next
        /// <see cref="PumpEvents"/>, and it is still delivered after
        /// <see cref="IDisposable.Dispose"/>. It may run synchronously inside
        /// this call when the request is refused at once, and after a
        /// dispose it may arrive on the overlay thread whatever the dispatch
        /// mode. Keep pumping a manual overlay while an answer is
        /// outstanding, and never wait for one in <c>OnDestroy</c>.
        ///
        /// A request that arrives before the browser view exists - every
        /// consumer's first does, whether it runs before the creation or
        /// while the creation is waiting for the view - waits for the view
        /// and is answered before <see cref="Ready"/>.
        /// <see cref="VisibilityOutcome.Applied"/> means the native window,
        /// not the page: it precedes <see cref="PageLoaded"/>. There is no
        /// order promise between the answer and the
        /// <see cref="VisibilityChanged"/> it caused: use the answer for the
        /// request you made and the event for transitions you did not ask
        /// for. Arrived in 1.11.0.
        /// </summary>
        void Show(Action<VisibilityOutcome> completed);

        /// <summary>
        /// <see cref="Hide()"/> that says how it ended; everything said for
        /// <see cref="Show(Action{VisibilityOutcome})"/> applies. A window
        /// whose browser view does not exist yet is already hidden and is
        /// answered <see cref="VisibilityOutcome.AlreadyThere"/> at once.
        /// Arrived in 1.11.0.
        /// </summary>
        void Hide(Action<VisibilityOutcome> completed);

        /// <summary>Loads a URL, for a mod that already serves pages.</summary>
        /// <remarks>
        /// What is sent after a call that names another page is for that page;
        /// what waited from before is dropped. Until a first page has started
        /// to load, what was sent before any page was named is kept. In a
        /// window overlay, when several calls of this or
        /// <see cref="LoadHtml"/> are made before the browser has reported the
        /// start of the first, the page named last is the one loaded (for a
        /// refused last page and a start the browser does not report see
        /// docs/API.md, "Several Navigate or LoadHtml calls in a row").
        /// <para>
        /// An http or https address with a `#` part that is otherwise the one
        /// of the document showing moves inside that document. On a page that
        /// is loaded nothing else happens, and <see cref="PageLoaded"/> is not
        /// raised. In a window overlay that was not reporting the document as
        /// the mod's loaded page, the call can name a new page: what was sent
        /// and retained before it is dropped and <see cref="PageLoaded"/> is
        /// raised. docs/API.md lists the cases under "Moving inside a page with
        /// a fragment". A window overlay treats the very same address with a
        /// `#` part that way too; an in-game overlay reloads it.
        /// </para>
        /// <para>
        /// An in-game overlay (SPT 5.0 build) loads only http and https
        /// addresses, and an https address that is not on this machine only
        /// when its origin is in <see cref="OverlayOptions.AllowedOrigins"/>;
        /// a refused one logs a warning; a refused https address as the first
        /// page also raises <see cref="Failed"/>.
        /// </para>
        /// </remarks>
        void Navigate(string url);

        /// <summary>Shows markup directly, so no web server is needed.</summary>
        /// <remarks>
        /// The document runs in an opaque origin, and that has three
        /// consequences worth knowing before the page grows: `localStorage`,
        /// `sessionStorage` and `document.cookie` each throw a SecurityError on
        /// first touch, so nothing a page stores survives a restart - a
        /// try/catch around them turns that into silence, not storage; every
        /// other origin is cross-origin to it, so `fetch` from a mapped host
        /// needs <see cref="HostAccess.Allow"/>; and the markup is limited to
        /// 2 MB. A page that needs storage, files of its own or more room
        /// belongs in a folder served through
        /// <see cref="OverlayOptions.VirtualHosts"/> and opened with
        /// <see cref="Navigate"/>. What a mod must keep across sessions it can
        /// also keep itself, in its config, and hand the page on load.
        /// <para>
        /// What is sent around the call, and several calls in a row, work as
        /// described for <see cref="Navigate"/>.
        /// </para>
        /// <para>
        /// An in-game overlay (SPT 5.0 build) takes at most 1,400,000
        /// characters; more is refused with a warning, not with
        /// <see cref="Failed"/>. It cannot use
        /// <see cref="OverlayOptions.VirtualHosts"/> (setting them makes it
        /// fail): serve a large page from a local server of your own and use
        /// <see cref="Navigate"/>, or use a window overlay.
        /// </para>
        /// </remarks>
        void LoadHtml(string html);

        /// <summary>
        /// Sends a string to the page, where it arrives as a `message` event on
        /// `window.chrome.webview`.
        /// </summary>
        void Post(string message);

        /// <summary>
        /// Sends a string on a named channel, where it arrives at every
        /// `window.overlay.on(channel, ...)` handler in the page. Saves both
        /// sides the prefix-and-split every consumer wrote for itself.
        /// </summary>
        void Post(string channel, string payload);

        /// <summary>
        /// The same, with <see cref="PostOptions"/> - a value the page should
        /// get again after it reloads, or one that is only worth sending while
        /// it is the newest.
        /// </summary>
        void Post(string channel, string payload, PostOptions options);

        /// <summary>
        /// <see cref="Post(string)"/> that says whether the command entered
        /// the library's command queue. False means it did not and will not:
        /// the handle was disposed, or the queue refused it - this overlay
        /// had its share of commands waiting already, or the whole queue was
        /// at its ceiling. Retry later; never fall back on it. During
        /// shutdown the library accepts everything and does nothing, like
        /// every other call, so the answer is true then.
        ///
        /// True is not delivery. A queued message can still be lost to the
        /// outbox limit before the page loads (plain sends; a
        /// <see cref="PostOptions.Retain"/>ed one is kept), to a document
        /// that is not the mod's target, to a retarget - <see cref="LoadHtml"/>
        /// or <see cref="Navigate"/> to another page forgets what waits and
        /// what is retained; only until a first page has started to load is
        /// what was sent before any page was named kept - to a renderer crash
        /// without <see cref="PostOptions.Retain"/>,
        /// to a failure or close that lands first, and to the browser itself,
        /// which does not report whether it took the string. What
        /// <see cref="PostOptions.Retain"/> buys is that a true survives
        /// reloads. A page that must acknowledge still does so through
        /// <see cref="Request(string, string, Action{string})"/> or
        /// <see cref="ExecuteScript(string, Action{string})"/>, both of which
        /// answer null when refused. Arrived in 1.11.0.
        /// </summary>
        bool TryPost(string message);

        /// <summary>
        /// <see cref="Post(string, string)"/> that says whether the command
        /// entered the library's command queue; see
        /// <see cref="TryPost(string)"/> for what the answer means. Arrived in
        /// 1.11.0.
        /// </summary>
        bool TryPost(string channel, string payload);

        /// <summary>
        /// <see cref="Post(string, string, PostOptions)"/> that says whether
        /// the command entered the library's command queue; see
        /// <see cref="TryPost(string)"/> for what the answer means. Arrived in
        /// 1.11.0.
        /// </summary>
        bool TryPost(string channel, string payload, PostOptions options);

        /// <summary>
        /// Asks the page a question and takes its answer, from the page's
        /// `window.overlay.onRequest(channel, ...)` handler - which may return
        /// a value or a promise. Answered exactly once: with the page's reply,
        /// or with null if no answer arrives within five seconds, so a page
        /// that cannot answer never hangs the mod. While a document that is
        /// not the mod's target is showing, the question is not put to it and
        /// ends at its deadline. The answer arrives where
        /// the events do - see
        /// <see cref="ExecuteScript(string, Action{string})"/> for what each
        /// <see cref="EventDispatch"/> mode means for one.
        /// </summary>
        void Request(string channel, string payload, Action<string> answer);

        /// <summary>
        /// Asks the page a question with an explicit deadline in
        /// milliseconds; see <see cref="Request(string, string, Action{string})"/>.
        /// </summary>
        void Request(string channel, string payload, Action<string> answer, int timeoutMilliseconds);

        /// <summary>
        /// Answers questions the page asks with `window.overlay.request(channel, ...)`.
        /// One handler per channel; a null handler removes it, and a channel
        /// without one is answered with null rather than left open. The
        /// handler runs where the events run - the overlay thread, or the
        /// game's main thread with
        /// <see cref="OverlayOptions.DispatchOnMainThread"/>. The answer goes
        /// to the document that asked, also when that document is not the
        /// mod's target: a document on any origin the mod allowed can call the
        /// handler and read what it returns.
        /// </summary>
        void OnRequest(string channel, Func<string, string> handler);

        /// <summary>
        /// The same, for an answer that is not ready yet: call `reply` once,
        /// whenever and from wherever the answer arrives - after a scan, a
        /// file write, a round trip of your own. A handler that throws before
        /// replying answers null, and a reply that arrives after the page gave
        /// up waiting is dropped rather than resolving a stale promise, so the
        /// page can raise its own deadline with
        /// `overlay.request(channel, payload, timeoutMs)` when it expects to
        /// wait.
        /// </summary>
        void OnRequest(string channel, Action<string, Action<string>> handler);

        /// <summary>Runs JavaScript in the page, for pushing live values.</summary>
        void ExecuteScript(string script);

        /// <summary>
        /// Runs JavaScript and hands back what it evaluated to, as the JSON the
        /// browser produced ("42", "\"text\"", "null" for no value). The
        /// callback is answered exactly once - with null when the script could
        /// not run at all: a page that is no longer the mod's target, a
        /// renderer that crashed under it, an overlay that failed or closed, a
        /// script the browser rejected, or one dropped before it reached a
        /// page. While the mod's page is not there yet, the script waits for
        /// it like any send, and that wait has no time limit of its own: the
        /// callback is answered once the script has run, was dropped, or the
        /// overlay failed or was closed - even after the handle was disposed.
        /// The one exception is the game shutting down, where the library
        /// delivers nothing at all rather than wake a fallback on the way out.
        /// While no page has been named, the script has no deadline of its own
        /// in either engine, and a timeout of your own does not take it back:
        /// it can still run on a page named later. Disposing the handle drops
        /// it.
        ///
        /// Threading follows the events: the overlay thread, the game's main
        /// thread with <see cref="EventDispatch.MainThread"/>, or your own
        /// <see cref="PumpEvents"/> call with
        /// <see cref="EventDispatch.Manual"/> - where the answer waits for the
        /// pump like everything else, so keep pumping while you are waiting
        /// for one. Disposing the handle is the exception even there: nobody
        /// pumps a handle they have thrown away, so the answers owed at that
        /// point are delivered on the spot instead.
        /// </summary>
        void ExecuteScript(string script, Action<string> result);

        /// <summary>Opens the browser developer tools, if enabled in the options.</summary>
        void OpenDevTools();

        /// <summary>
        /// Delivers this overlay's waiting events, on the calling thread. Only
        /// for <see cref="EventDispatch.Manual"/>, where it is the one thing
        /// that makes events arrive at all; call it from your own `Update`.
        /// Harmless in the other modes, where it has nothing to deliver.
        /// </summary>
        void PumpEvents();

        /// <summary>
        /// Moves or resizes the overlay, in screen coordinates. Any argument
        /// left null keeps its current value. A window positioned this way is not written to the
        /// remembered-bounds store - that belongs to the player - but it does
        /// win over a remembered spot for the rest of the session, also when
        /// <see cref="OverlayOptions.RememberBounds"/> is off. Called right
        /// after Create, before the window exists, it is applied when the
        /// window first appears, and a spot on no screen then falls back to
        /// the default; before 1.12.0 such a call was dropped, and with
        /// RememberBounds off every Show re-centred the window. A call that
        /// names nothing changes nothing. A HUD follows the game window and
        /// keeps no spot of its own. For a
        /// window the player moves, see <see cref="OverlayOptions.Frame"/>
        /// instead: this call is for a mod deciding where its window goes.
        /// </summary>
        void SetBounds(int? x, int? y, int? width, int? height);

        /// <summary>
        /// Cuts the overlay down to these rectangles: it draws there and takes
        /// the mouse there, and everything outside belongs to the game. Null
        /// (the default) means the whole window. Rectangles are measured from
        /// the top-left of the page, so a framed overlay keeps its title bar
        /// whatever shape is set.
        ///
        /// This is how an <see cref="OverlayOptions.Interactive"/> HUD can
        /// cover the screen and still leave the game playable: give it the
        /// rectangles it actually draws in. Both halves - picture and mouse -
        /// come from the one mechanism Windows offers for this, so they cannot
        /// be separated: whatever is cut away is cut away for both. Pad the
        /// rectangles a little if your content has soft shadows.
        ///
        /// The page usually knows its own layout better than the mod does and
        /// can say so directly with `overlay.setShape([element, ...])`, which
        /// accepts elements or `{x, y, w, h}` objects, converts them to device
        /// pixels, and should be called again when the layout changes.
        ///
        /// Null or an empty list means the whole window. A rectangle without
        /// area - width or height 0 - means nothing at all: the overlay draws
        /// nowhere and takes no mouse, which is how a mod parks a window that
        /// must not cover the picture. A negative size counts as 0. The shape
        /// is measured in the window's pixels and does not follow the window:
        /// it survives navigation, <see cref="Hide()"/> and
        /// <see cref="Show()"/> and every later <see cref="SetBounds"/>, but
        /// it is not scaled when the game changes its resolution, so set it
        /// again after one. The last call wins, and a call made right after
        /// <see cref="WebOverlays.Create"/>, before the window exists, is
        /// applied before the window is first shown - the first frame is
        /// already cut. Before 1.13.0 such a call was dropped.
        /// </summary>
        void SetShape(OverlayRegion[] regions);

        /// <summary>
        /// Lets the mouse through this overlay to whatever is behind it, or
        /// takes it back. The last call wins; it is applied on the overlay
        /// thread, and a call made before the window exists is remembered and
        /// applied before the window is first shown.
        ///
        /// This is for an <see cref="OverlayOptions.Interactive"/> HUD that
        /// must sometimes be a window and sometimes not: while the player
        /// looks around with the cursor locked, the HUD in the middle of the
        /// screen would otherwise take the mouse the game needs, and while the
        /// cursor is free it should take clicks. When the HUD turns
        /// click-through it lets go of a mouse capture it holds and the page
        /// is told the pointer left, so hover and pressed states clear. The
        /// picture does not change, and the keyboard stays with the game as
        /// it always did. Use <see cref="OverlayOptions.ClickThroughWhileGameHoldsMouse"/>
        /// instead when the rule is exactly "while the game holds the mouse";
        /// the two combine as below.
        ///
        /// The rule is one sentence: the overlay is click-through while this
        /// was last called with true, or while an automatic option
        /// (<see cref="OverlayOptions.ClickThroughWhileGameHoldsMouse"/> for a
        /// HUD, <see cref="OverlayOptions.ClickThroughWhenUnfocused"/> for a
        /// panel) says so. So <c>SetClickThrough(true)</c> forces it, and
        /// <c>SetClickThrough(false)</c> only withdraws that force: the
        /// automatic option, if it was set, decides again, and with none the
        /// window takes the mouse. A new overlay behaves as if
        /// <c>SetClickThrough(false)</c> was the last call.
        ///
        /// A display-only HUD (<see cref="OverlayOptions.Transparent"/>
        /// without <c>Interactive</c>) is click-through for good and ignores
        /// the call. (An interactive HUD without composition is not
        /// created at all.) A
        /// panel can be forced through the same way, which also stops its
        /// own click from bringing it to the front - its hotkey still works.
        /// It keeps its <see cref="OverlayOptions.Opacity"/>. Arrived in
        /// 1.13.0.
        /// </summary>
        void SetClickThrough(bool through);

        /// <summary>
        /// Raised when the page calls `window.chrome.webview.postMessage(...)`.
        /// Runs on the overlay thread: hop to Unity's thread before touching
        /// game state. Channel traffic does not appear here - it has its own
        /// event - but anything else the page sends arrives verbatim.
        /// </summary>
        event Action<string> MessageReceived;

        /// <summary>
        /// Raised when the page calls `window.overlay.send(channel, payload)`.
        /// Same threading as <see cref="MessageReceived"/>.
        /// </summary>
        event Action<string, string> ChannelMessage;

        /// <summary>
        /// Raised for keys pressed in the overlay that did not close it, with
        /// the virtual key code. Same threading as the other events.
        /// </summary>
        /// <remarks>
        /// The same rule as <see cref="OverlayOptions.CloseKeys"/> applies:
        /// only keys the browser treats as shortcuts arrive - keys that type
        /// no character, and any key with Ctrl or Alt held. This is the place
        /// for a hotkey that can be rebound at runtime, or for one whose close
        /// your page animates first: compare against the key's current value
        /// here, and hide when your animation is done.
        /// </remarks>
        event Action<int> KeyPressed;

        /// <summary>
        /// Raised whenever the page the mod targeted has finished loading -
        /// on every navigation, so a reload after a renderer crash raises it
        /// again. This is "my page is live", as opposed to <see cref="Ready"/>,
        /// which only means the browser view exists. It is not raised for a
        /// document that is not the mod's target, and in a window overlay not
        /// when a navigation the page started ends without a new document. A
        /// move inside a page with a `#` address is no navigation;
        /// <see cref="Navigate"/> says when such a call raises this all the
        /// same.
        /// </summary>
        event Action PageLoaded;

        /// <summary>
        /// Raised whenever the overlay is hidden or closed. Note that this
        /// includes the mod's own <see cref="Hide()"/>, so it cannot tell "the
        /// player closed it" from "we closed it" - use
        /// <see cref="VisibilityChanged"/> for state, and expect this event to
        /// narrow to real closes in a future major version.
        /// </summary>
        event Action Closed;

        /// <summary>
        /// Raised when the overlay becomes visible or invisible, and only on
        /// an actual change - so it can be trusted as state instead of being
        /// reconciled against the consumer's own flag every frame. Fires false
        /// when a failure hides the overlay, and once more when a visible
        /// overlay is destroyed.
        /// </summary>
        event Action<bool> VisibilityChanged;

        /// <summary>
        /// Raised once the browser view is fully set up. Latched: a handler
        /// subscribed after the fact still runs - immediately, on the
        /// subscribing thread - otherwise on the overlay thread; treat it as
        /// "any thread". That immediacy belongs to
        /// <see cref="EventDispatch.OverlayThread"/> alone. Whenever the
        /// overlay dispatches elsewhere, a late subscription is queued like
        /// every other event rather than run inside the Add call: with
        /// <see cref="EventDispatch.MainThread"/> it arrives on the game's
        /// next frame, and with <see cref="EventDispatch.Manual"/> on your
        /// next <see cref="PumpEvents"/> - so a gate must not read its own
        /// fallback flag on the frame it subscribed.
        /// </summary>
        event Action Ready;

        /// <summary>
        /// Raised when the overlay cannot work - browser start failed, the
        /// browser process died, HUD transparency unavailable. The overlay
        /// stays hidden; dispose the handle and use a fallback.
        /// <see cref="Failure"/> and <see cref="FailureMessage"/> say why, and
        /// are set before this fires. Latched exactly like
        /// <see cref="Ready"/>, including when a late subscription is answered
        /// under each <see cref="EventDispatch"/> mode.
        /// </summary>
        event Action Failed;

        /// <summary>
        /// Raised when the channel shim could not be installed - and only
        /// then. The overlay itself keeps working: the page renders, in a
        /// window overlay raw
        /// <see cref="Post(string)"/> / <see cref="MessageReceived"/> still
        /// work, and so does
        /// <see cref="ExecuteScript(string, Action{string})"/>.
        /// What is dead is everything built on <c>window.overlay</c>: named
        /// channels, request/reply, retained replay into the page. A consumer
        /// whose page depends on those should fall back the way it would for
        /// <see cref="Failed"/>; in a window overlay, one that only uses the
        /// raw bridge may ignore this. In an in-game overlay (SPT 5.0 build)
        /// do not count on the raw bridge either: pages are taken to have
        /// neither <c>window.overlay</c> nor <c>window.chrome.webview</c>,
        /// which leaves scripts and the picture, so a page that exchanges
        /// messages has to fall back. Latched exactly like
        /// <see cref="Failed"/>, so a late subscription still hears it.
        /// Arrived in 1.10.0.
        /// </summary>
        event Action ChannelsFailed;

        /// <summary>
        /// Whether <c>window.overlay</c> is going to exist in this overlay's
        /// pages: null while the answer is not in yet (the shim installs
        /// during creation), then true or false for the overlay's lifetime.
        /// The false transition is the moment <see cref="ChannelsFailed"/>
        /// fires. In an in-game overlay (SPT 5.0 build) true does not cover an
        /// origin first named after the overlay had started: registering the
        /// page script for it can fail, and where it succeeds, UserScripts run
        /// there before <c>window.overlay</c> exists, so list such origins in
        /// <see cref="OverlayOptions.AllowedOrigins"/> when the overlay is
        /// created. Arrived in 1.10.0.
        /// </summary>
        bool? ChannelsAvailable { get; }
    }

    internal sealed class OverlayHandle : IWebOverlay
    {
        private readonly OverlayWindow window;
        private int disposed;

        public OverlayHandle(string title, string ownerName, OverlayOptions options)
        {
            dispatch = options.Dispatch;
            window = new OverlayWindow(title, ownerName, options);
            window.MessageReceived = message => raise(() => MessageReceived?.Invoke(message));
            window.ChannelMessage = (channel, payload) => raise(() => ChannelMessage?.Invoke(channel, payload));
            window.RequestReceived = (channel, payload, reply) =>
            {
                Action<string, Action<string>> handler;
                lock (responders)
                    responders.TryGetValue(channel, out handler);
                if (handler == null)
                {
                    // Nobody answers this channel; say so rather than let the
                    // page wait out its own timeout.
                    reply(null);
                    return;
                }
                // The page is owed an answer whatever happens to the handler,
                // so this takes the road of a script result, which disposing
                // does not cut off. The mod's handler is another matter: one
                // that has not started when the handle is disposed is not
                // called, and the reply is null, which reaches the page only
                // while the window is still open. `reply` is once-only, so a
                // handler that answered and then threw is still fine.
                raiseResult(() =>
                {
                    if (disposed != 0)
                    {
                        reply(null);
                        return;
                    }
                    try
                    {
                        handler(payload, reply);
                    }
                    catch (Exception ex)
                    {
                        OverlayHost.LogWarning("a request handler threw ("
                            + ex.GetType().Name + ": " + ex.Message + ").");
                        reply(null);
                    }
                });
            };
            window.KeyPressed = key => raise(() => KeyPressed?.Invoke(key));
            window.Closed = () => raise(() => Closed?.Invoke());
            window.VisibilityChanged = visible => raise(() => VisibilityChanged?.Invoke(visible));
            window.PageLoaded = () => raise(() => PageLoaded?.Invoke());
            window.Ready = () => fire(ref readyHandlers, ref readyAlready);
            window.Failed = () => fire(ref failedHandlers, ref failedAlready);
            window.ChannelsOk = () => System.Threading.Interlocked.CompareExchange(ref channelsState, 1, 0);
            window.ChannelsBroken = () =>
            {
                // The transition guards the raise: only the first outcome
                // counts, so a raced second report cannot fire the latch
                // twice or flip an answered question.
                if (System.Threading.Interlocked.CompareExchange(ref channelsState, 2, 0) == 0)
                    fire(ref channelsFailedHandlers, ref channelsFailedAlready);
            };
        }

        private readonly EventDispatch dispatch;

        // Only used by EventDispatch.Manual: the consumer's own queue, drained
        // when it says so.
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> manual =
            new System.Collections.Concurrent.ConcurrentQueue<Action>();
        private int manualQueued;
        private int manualOverflowWarned;

        // Far above a frame's worth of events at any sane rate; a consumer
        // that never pumps should notice, not grow without bound.
        private const int ManualQueueLimit = 4096;

        /// <summary>
        /// Hands one event to the consumer, on the game's main thread when the
        /// overlay asked for it. A dispatched event that is still queued when
        /// the handle is disposed is dropped: the consumer has already let go
        /// of the overlay, and calling it afterwards is how a fallback ends up
        /// running against a null field.
        /// </summary>
        private void raise(Action invoke)
        {
            if (dispatch == EventDispatch.Manual)
            {
                enqueueManual(() =>
                {
                    if (disposed == 0)
                        invokeIsolated(invoke);
                });
                return;
            }
            if (dispatch != EventDispatch.MainThread || !OverlayHost.DispatchToMainThread(() =>
                {
                    if (disposed == 0)
                        invokeIsolated(invoke);
                }))
            {
                invokeIsolated(invoke);
            }
        }

        private void enqueueManual(Action action)
        {
            if (System.Threading.Interlocked.Increment(ref manualQueued) > ManualQueueLimit)
            {
                System.Threading.Interlocked.Decrement(ref manualQueued);
                if (System.Threading.Interlocked.Exchange(ref manualOverflowWarned, 1) == 0)
                    OverlayHost.LogWarning("this overlay's event queue is full (" + ManualQueueLimit
                        + ") and events are being dropped - is anything calling PumpEvents?");
                return;
            }
            manual.Enqueue(action);
        }

        public void PumpEvents()
        {
            // Answers first: somebody is blocked on one, nobody is blocked on
            // an event.
            drainManualResults();
            while (manual.TryDequeue(out Action action))
            {
                System.Threading.Interlocked.Decrement(ref manualQueued);
                action();
            }
        }

        /// <summary>
        /// Delivers a script result. Unlike an event, this is a promise made to
        /// one caller, so it is handed over even after the handle was disposed:
        /// whoever asked for the value is still waiting for it, and dropping it
        /// would break the "answered exactly once" contract that makes the API
        /// safe to await. Only a game that is shutting down swallows it, like
        /// every other callback.
        /// </summary>
        // Answers wait in a queue of their own, separate from the events. A
        // full event queue may drop events and a disposed handle stops
        // delivering them - both documented - but an answer is a promise made
        // to one caller and neither may swallow it.
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> manualResults =
            new System.Collections.Concurrent.ConcurrentQueue<Action>();

        private void drainManualResults()
        {
            while (manualResults.TryDequeue(out Action action))
                action();
        }

        private void raiseResult(Action invoke)
        {
            // Queued like everything else in Manual mode: a consumer that owns
            // the delivery point owns it for answers too, and must keep
            // pumping while it is waiting for one. Except once the handle is
            // disposed - nobody pumps a handle they have thrown away, so
            // queueing there would be the one case where "answered exactly
            // once" quietly became "never". Closing the overlay is precisely
            // when the outstanding promises are settled, so the answer has to
            // go out on the spot instead.
            if (dispatch == EventDispatch.Manual && disposed == 0)
            {
                manualResults.Enqueue(() => invokeIsolated(invoke));
                // Disposal may have started between the check and the enqueue,
                // in which case the drain there has already run and nothing
                // else would ever come for this one. Draining is a TryDequeue
                // loop, so doing it twice costs nothing.
                if (disposed != 0)
                    drainManualResults();
                return;
            }
            // droppable: false for the same reason Manual has a queue of its
            // own - a full queue may cost events, never an answer.
            if (dispatch != EventDispatch.MainThread
                || !OverlayHost.DispatchToMainThread(() => invokeIsolated(invoke), droppable: false))
            {
                invokeIsolated(invoke);
            }
        }

        public event Action<string> MessageReceived;
        public event Action<string, string> ChannelMessage;
        public event Action<int> KeyPressed;

        // One responder per channel, set from the consumer's thread and read
        // on the overlay thread.
        private readonly System.Collections.Generic.Dictionary<string, Action<string, Action<string>>> responders =
            new System.Collections.Generic.Dictionary<string, Action<string, Action<string>>>(StringComparer.Ordinal);
        public event Action Closed;
        public event Action<bool> VisibilityChanged;
        public event Action PageLoaded;

        // Ready and Failed are latched: creation runs on the overlay thread and
        // can finish - or fail - before the consumer had a chance to subscribe.
        // A handler added after the fact still runs - on the adding thread, or
        // from the pump when this overlay dispatches to the main thread; either
        // way each handler runs exactly once.
        private readonly object stateSync = new object();
        private Action readyHandlers;
        private Action failedHandlers;
        private bool readyAlready;
        private bool failedAlready;
        private Action channelsFailedHandlers;
        private bool channelsFailedAlready;
        // 0 unknown, 1 available, 2 failed. An int rather than bool?, because
        // it is read from consumer threads and Nullable<bool> cannot be
        // volatile - and a plain int rather than a volatile one, because the
        // writers go through Interlocked and a by-ref volatile would warn.
        // The getter pairs them with a volatile read.
        private int channelsState;

        public event Action Ready
        {
            add { addLatched(ref readyHandlers, ref readyAlready, value); }
            remove { lock (stateSync) readyHandlers -= value; }
        }

        public event Action Failed
        {
            add { addLatched(ref failedHandlers, ref failedAlready, value); }
            remove { lock (stateSync) failedHandlers -= value; }
        }

        public event Action ChannelsFailed
        {
            add { addLatched(ref channelsFailedHandlers, ref channelsFailedAlready, value); }
            remove { lock (stateSync) channelsFailedHandlers -= value; }
        }

        public bool? ChannelsAvailable
        {
            get
            {
                int state = System.Threading.Volatile.Read(ref channelsState);
                return state == 0 ? (bool?)null : state == 1;
            }
        }

        private void addLatched(ref Action handlers, ref bool already, Action value)
        {
            bool fireNow;
            lock (stateSync)
            {
                handlers += value;
                fireNow = already;
            }
            if (fireNow)
                raise(value);
        }

        private void fire(ref Action handlers, ref bool already)
        {
            Action snapshot;
            lock (stateSync)
            {
                already = true;
                snapshot = handlers;
            }
            if (snapshot == null)
                return;
            // Each subscriber on its own: one throwing handler must neither
            // silence the others nor unwind into the native callback frames.
            // The latch itself was set above, synchronously, so a handler
            // subscribing while these are still queued is not lost.
            foreach (Delegate handler in snapshot.GetInvocationList())
                raise((Action)handler);
        }

        private static void invokeIsolated(Action handler)
        {
            // Asked at the moment of delivery: something queued before the
            // game began to shut down may be pumped or drained only after.
            if (OverlayHost.Stopping)
                return;
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                OverlayHost.LogWarning("an event handler threw (" + ex.GetType().Name + ": " + ex.Message + ").");
            }
        }

        public bool IsVisible => window.IsVisible;

        public bool IsPageLoaded => window.IsPageLoaded;

        public OverlayTransparency Transparency => window.Transparency;

        public OverlayFailure Failure => window.Failure;

        public string FailureMessage => window.FailureMessage;

        internal bool Start()
        {
            OverlayHost.Register(window);
            // Creation goes in its own queue: it is the one thing that may
            // have to wait for a browser, and everything else must keep
            // flowing while it does.
            OverlayHost.PostCreation(() => window.Create());
            return true;
        }

        public void Show() => post(() => window.Show());

        public void Hide() => post(() => window.Hide());

        public void Toggle() => post(() =>
        {
            // Against the desired state, not the visible one: while the browser
            // is still starting, IsVisible is false although the overlay is
            // about to show - a toggle in that gap means "keep it closed".
            if (window.DesiredVisible)
                window.Hide();
            else
                window.Show();
        });

        public void Show(Action<VisibilityOutcome> completed)
        {
            if (completed == null)
            {
                Show();
                return;
            }
            Action<VisibilityOutcome> settle = visibilitySettler(completed);
            if (disposed != 0)
            {
                settle(VisibilityOutcome.Disposed);
                return;
            }
            if (!OverlayHost.TryPost(window, () =>
                {
                    // Disposed between the call and the run: the window may
                    // still be alive - CloseFromHost is queued behind this -
                    // but nothing it does now is observable to the consumer,
                    // whose events stopped at Dispose.
                    if (disposed != 0)
                        settle(VisibilityOutcome.Disposed);
                    else
                        window.Show(settle);
                }))
            {
                settle(VisibilityOutcome.QueueRefused);
            }
        }

        public void Hide(Action<VisibilityOutcome> completed)
        {
            if (completed == null)
            {
                Hide();
                return;
            }
            Action<VisibilityOutcome> settle = visibilitySettler(completed);
            if (disposed != 0)
            {
                settle(VisibilityOutcome.Disposed);
                return;
            }
            if (!OverlayHost.TryPost(window, () =>
                {
                    if (disposed != 0)
                        settle(VisibilityOutcome.Disposed);
                    else
                        window.Hide(settle);
                }))
            {
                settle(VisibilityOutcome.QueueRefused);
            }
        }

        /// <summary>
        /// Wraps a visibility completion so that it settles exactly once
        /// wherever the answer comes from - the call itself, the window, a
        /// failure, a close - travels like a script result, stays quiet
        /// during shutdown, and reports Disposed whenever the handle is
        /// disposed by the time it settles, because the outcome must agree
        /// with what the consumer can still observe.
        /// </summary>
        private Action<VisibilityOutcome> visibilitySettler(Action<VisibilityOutcome> completed)
        {
            int once = 0;
            return outcome =>
            {
                if (System.Threading.Interlocked.Exchange(ref once, 1) != 0 || OverlayHost.Stopping)
                    return;
                if (disposed != 0)
                    outcome = VisibilityOutcome.Disposed;
                raiseResult(() => completed(outcome));
            };
        }

        public void Navigate(string url) => post(() => window.Navigate(url));

        public void LoadHtml(string html) => post(() => window.LoadHtml(html));

        public void Post(string message) => post(() => window.PostMessageToPage(message));

        public void Post(string channel, string payload) =>
            Post(channel, payload, PostOptions.None);

        public void Post(string channel, string payload, PostOptions options) =>
            post(() => window.PostToChannel(channel, payload, options));

        public bool TryPost(string message) => tryPost(() => window.PostMessageToPage(message));

        public bool TryPost(string channel, string payload) =>
            TryPost(channel, payload, PostOptions.None);

        public bool TryPost(string channel, string payload, PostOptions options) =>
            tryPost(() => window.PostToChannel(channel, payload, options));

        /// <summary>
        /// The same droppable path as <see cref="post"/>, with the host's
        /// answer handed back instead of discarded. A disposed handle answers
        /// false itself; the host answers true during shutdown by its own
        /// rule, and that answer is passed on unchanged - two methods giving
        /// opposite answers to one question would be the trap here.
        /// </summary>
        private bool tryPost(Action action)
        {
            if (disposed != 0)
                return false;
            return OverlayHost.TryPost(window, action);
        }

        public void Request(string channel, string payload, Action<string> answer) =>
            Request(channel, payload, answer, 5000);

        public void Request(string channel, string payload, Action<string> answer, int timeoutMilliseconds)
        {
            if (answer == null)
            {
                // No answer wanted: that is just a message on a channel.
                Post(channel, payload);
                return;
            }
            if (disposed != 0)
            {
                raiseResult(() => answer(null));
                return;
            }
            if (!OverlayHost.TryPost(window, () => window.RequestFromPage(channel, payload,
                value => raiseResult(() => answer(value)), timeoutMilliseconds)))
            {
                // The queue is full, so the question never left. Answering
                // null now keeps "answered exactly once" true even under a
                // flood - the alternative is a caller waiting five seconds
                // for a timeout on a question nobody was ever asked.
                raiseResult(() => answer(null));
            }
        }

        public void OnRequest(string channel, Func<string, string> handler) =>
            OnRequest(channel, handler == null
                ? (Action<string, Action<string>>)null
                : (payload, reply) => reply(handler(payload)));

        public void OnRequest(string channel, Action<string, Action<string>> handler)
        {
            if (channel == null)
                return;
            lock (responders)
            {
                if (handler == null)
                    responders.Remove(channel);
                else
                    responders[channel] = handler;
            }
        }

        public void ExecuteScript(string script) => post(() => window.ExecuteScript(script));

        public void ExecuteScript(string script, Action<string> result)
        {
            if (result == null)
            {
                ExecuteScript(script);
                return;
            }
            // The result travels the same way as every event, so a consumer
            // that asked for main-thread delivery gets it here too.
            if (disposed != 0)
            {
                raiseResult(() => result(null));
                return;
            }
            if (!OverlayHost.TryPost(window, () => window.ExecuteScript(script, value => raiseResult(() => result(value)))))
                raiseResult(() => result(null));
        }

        public void OpenDevTools() => post(() => window.OpenDevTools());

        public void SetBounds(int? x, int? y, int? width, int? height) =>
            post(() => window.SetBounds(x, y, width, height));

        public void SetShape(OverlayRegion[] regions)
        {
            // Converted here, and copied: the overlay reads these on its own
            // thread long after the caller moved on.
            Interop.WebView2Api.RECT[] rects = null;
            if (regions != null && regions.Length > 0)
            {
                rects = new Interop.WebView2Api.RECT[regions.Length];
                for (int i = 0; i < regions.Length; i++)
                {
                    rects[i] = new Interop.WebView2Api.RECT
                    {
                        left = regions[i].X,
                        top = regions[i].Y,
                        right = regions[i].X + Math.Max(0, regions[i].Width),
                        bottom = regions[i].Y + Math.Max(0, regions[i].Height),
                    };
                }
            }
            post(() => window.SetShape(rects));
        }

        // The latest wish and whether a command to apply it is on its way.
        // The command reads the wish when it runs, so any number of calls in
        // between cost one queue entry - and it is an obligation rather than a
        // droppable command, because a wish that is lost leaves the HUD
        // blocking the player's mouse with nothing in the log to say why.
        private int clickThroughWanted;
        private int clickThroughQueued;

        public void SetClickThrough(bool through)
        {
            if (disposed != 0)
                return;
            System.Threading.Volatile.Write(ref clickThroughWanted, through ? 1 : 0);
            if (System.Threading.Interlocked.Exchange(ref clickThroughQueued, 1) != 0)
                return;
            OverlayHost.Post(() =>
            {
                // Cleared before the wish is read: a call that lands between
                // the two sees the flag down and queues its own command.
                System.Threading.Volatile.Write(ref clickThroughQueued, 0);
                window.SetClickThrough(System.Threading.Volatile.Read(ref clickThroughWanted) != 0);
            });
        }

        public void Dispose()
        {
            // Atomic: the consumer's Failed handler (overlay thread) and a
            // game-shutdown Dispose (Unity thread) can race, and a double
            // CloseFromHost would double-free native resources.
            if (System.Threading.Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            // Nobody pumps a handle they have thrown away. Events queued for
            // one are dropped on purpose; answers owed to a caller are not, so
            // they go out here instead of waiting for a pump that will never
            // come.
            drainManualResults();
            OverlayHost.Post(() => window.CloseFromHost());
        }

        private void post(Action action)
        {
            if (disposed != 0)
                return;
            // Fire-and-forget commands are the flood vector, so they take the
            // droppable path; obligations - answers, disposal - go through
            // OverlayHost.Post directly and are never dropped.
            OverlayHost.TryPost(window, action);
        }
    }
}
