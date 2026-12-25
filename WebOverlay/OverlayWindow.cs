using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using WebOverlay.Interop;

namespace WebOverlay
{
    /// <summary>
    /// One overlay: a window over the game plus the browser view inside it.
    /// Everything here runs on the overlay thread; the public handle marshals
    /// calls onto it.
    /// </summary>
    internal sealed class OverlayWindow
    {
        // A window class outlives every window and cannot be unregistered
        // safely, so its WndProc must be a process-lifetime thunk - a
        // per-instance delegate here would dangle after that instance is
        // collected, and the next window of the class would crash the game.
        // Both fields are touched only on the overlay thread.
        private static readonly OverlayHost.WndProcDelegate classProc = staticWndProc;
        private static readonly Dictionary<IntPtr, OverlayWindow> byHandle =
            new Dictionary<IntPtr, OverlayWindow>();

        private enum CreationState
        {
            Creating,
            Ready,
            Failed,
        }

        private readonly string title;
        private readonly string ownerName;
        private readonly OverlayOptions options;

        // Only pages from these origins may be navigated to or send messages.
        // Filled from the mod's own Navigate calls and options.AllowedOrigins;
        // everything else - redirects, followed links, injected navigation -
        // is cancelled, so a foreign page never gains the message bridge.
        private readonly HashSet<string> allowedOrigins = new HashSet<string>(StringComparer.Ordinal);

        // Origins the mod asked to have served from a local folder. Until the
        // mapping is proven to be in place they are refused outright, so a
        // failed mapping cannot quietly become a real request to the internet.
        private readonly HashSet<string> unmappedOrigins = new HashSet<string>(StringComparer.Ordinal);

        // One FIFO for messages and scripts: their relative order is part of
        // what the consumer expressed. When the mod retargets the overlay,
        // what it sent before that call is dropped - it belonged to the old
        // page and must not leak into the new one.
        private readonly List<Pending> outbox = new List<Pending>();

        /// <summary>
        /// A send waiting for the page. A script may carry the consumer's
        /// result callback, which has to be answered either way: dropping it
        /// silently would leave a caller waiting for a value that can never
        /// arrive.
        /// </summary>
        private struct Pending
        {
            public bool IsScript;
            public string Payload;
            public Action<string> Result;

            /// <summary>Set for a channel message that may be superseded.</summary>
            public string LatestChannel;

            /// <summary>
            /// The question this envelope asks, when it is one. A request that
            /// has already timed out - answered null - must not still be put
            /// to the page later, or a handler with side effects runs for an
            /// answer nobody is listening for any more.
            /// </summary>
            public int RequestId;

            /// <summary>
            /// The document this envelope belongs to, for the one kind that
            /// belongs to one: an answer owed to a page's question. Zero for
            /// everything else - a question of the mod's included, until it
            /// has been put to a page - which belongs to whatever page the
            /// mod is targeting rather than to a particular document.
            /// </summary>
            public int Generation;

            /// <summary>The target epoch the send was accepted in.</summary>
            public int Epoch;
        }

        // The current value of each retained channel, in the order the mod
        // first sent them, so a page that loads later - or reloads after a
        // renderer crash - starts from the state the mod thinks it is in.
        private readonly List<RetainedValue> retained = new List<RetainedValue>();

        private struct RetainedValue
        {
            public string Channel;
            public string Payload;

            /// <summary>The target epoch the value was last set in.</summary>
            public int Epoch;

            /// <summary>Counts up with every value set, across channels.</summary>
            public int Order;
        }

        private int retainOrder;

        // The shape the overlay is cut down to, or null for the whole window.
        private WebView2Api.RECT[] shape;

        // A shape the mod asked for before the window existed. Commands run
        // before creations, so a SetShape right after Create always lands in
        // that gap; it waits here and is applied the moment the window
        // exists, which is before anything can show it. Null is "nothing
        // pending" - asking for the whole window before there is a window to
        // cut is the same thing, so it clears an earlier request instead of
        // being a state of its own. A list is kept as asked, a rectangle
        // without area included: that list cuts everything away, and it must
        // not be mistaken for "no shape".
        private WebView2Api.RECT[] pendingShape;

        // A move or resize the page asked for, followed here until the button
        // is released: which edges track the cursor (none for a move), and
        // where cursor and window were when it began. Deltas are taken from
        // that start rather than accumulated, so a dropped mouse message
        // costs nothing.
        private bool dragging;
        private int dragEdges;
        private POINT dragStartCursor;
        private WebView2Api.RECT dragStartRect;
        private bool warnedAboutHudDrag;
        private bool warnedAboutBadDrag;
        // Whether the gesture moved anything. A press on a title bar that
        // never moves is a click, and a click must not write the spot the
        // window happens to be at into the player's remembered bounds.
        private bool dragChanged;
        // The page's promise for the gesture in progress, and the document
        // that holds it: page ids restart at 1 in every document, so an
        // answer must never reach the next one.
        private int dragRequestId;
        private int dragRequestGeneration;
        private const int DragLeft = 1;
        private const int DragTop = 2;
        private const int DragRight = 4;
        private const int DragBottom = 8;

        // A spot the mod chose with SetBounds. Before the window exists it
        // waits here - commands run before creations, so a SetBounds right
        // after Create always lands in that gap - and once chosen it outlives
        // every Show for the rest of the session, RememberBounds or not.
        private int? pendingX;
        private int? pendingY;
        private int? pendingWidth;
        private int? pendingHeight;
        private bool modPlaced;

        private int minimumWidth => Math.Max(MinimumWidth, options.MinWidth);

        private int minimumHeight => Math.Max(MinimumHeight, options.MinHeight);

        // Requests this overlay sent to the page and is still waiting on. A
        // page that never answers - no handler, a script error, a page that
        // navigated away mid-question - must not leave the mod hanging, so
        // each one carries a deadline.
        private readonly Dictionary<int, PendingRequest> pendingRequests = new Dictionary<int, PendingRequest>();
        private static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        private System.Threading.Timer requestTimer;
        private int nextRequestId;

        private struct PendingRequest
        {
            public Action<string> Answer;
            public long DeadlineMilliseconds;

            /// <summary>An answer has to name the channel that was asked.</summary>
            public string Channel;
        }

        // Scripts whose result a consumer is waiting for. Kept until they are
        // answered so the browser never calls a collected delegate, and
        // retired right after so they do not accumulate.
        private readonly List<ScriptCall> pendingScripts = new List<ScriptCall>();

        // Whether the current target was ever actually handed to the browser.
        // A page named while the browser was still starting is only recorded
        // until then, and a refused navigation has nothing to go back to when
        // the target before it was never handed over.
        private bool targetHandedToBrowser;

        // Counts the accepted calls that named a first target or moved the
        // overlay to another one, and never goes back. What is buffered or
        // retained carries the value it was accepted in, which tells what was
        // meant for the page being left from what was sent after the call,
        // for the page it named.
        private int targetEpoch;

        // Set while a call is leaving a target behind: everything from an
        // epoch below this goes. Zero for nothing. Acted on when the
        // navigation starts rather than when it was requested, because a
        // request the browser takes can still be refused - by this library's
        // own origin filter - and then nothing was left at all. A call made
        // before the browser exists sets it as well, and the start of the
        // first navigation acts on it: what the mod sent for a page it then
        // replaced is not for the page that loads, whether the browser was up
        // at the time or not (the probe's retarget-cold mode).
        private int forgetBefore;

        // While no page of the mod has started to load: what was accepted
        // below this epoch was sent before any page was named. It stays for
        // the first page that does start, whichever the mod names in the end.
        // Zero once a page has started, and from then on a call that names
        // another page drops everything older.
        private int unaimedBelow;

        // Set between handing a navigation to the browser and seeing it start.
        // Any completion in that window belongs to the navigation being
        // replaced, not to the one the mod is waiting for.
        private bool awaitingNavigationStart;

        // When that navigation was handed over, on the overlay's clock. A
        // start that is overdue by more than the grace no longer holds a newer
        // page back: a page that waits for it is handed over when the grace
        // runs out (a timer sees to that), and a call made later goes to the
        // browser at once, as every call did up to 1.15.0.
        private long startOwedSince;
        private const int StartGraceMilliseconds = 5000;

        // The mod named another page while the start above was still owed.
        // The browser has not been given that page. Two navigations handed
        // over back to back ended with no page at all, or with the wrong one
        // called the target, depending on what the two were (the probe's
        // quick-targets mode). The page is handed over when the owed start
        // arrives, in place of the navigation that start belongs to.
        private bool targetQueued;

        // The target of the navigation in flight when the first such call
        // came. If the browser will not take the newer page, that navigation
        // goes on as the target.
        private TargetState earlierTarget;

        // Set once the newer page was handed over in place of that
        // navigation. If the filter refuses the newer page at its start, the
        // earlier one is the target again and is started again.
        private bool haveEarlierTarget;

        // The navigation the overlay cancelled at its start for a newer page
        // of the mod. Its completion says nothing about any page.
        private ulong replacedNavigationId;
        private bool haveReplacedNavigation;

        /// <summary>
        /// The WebView2 NavigationId of the top-level navigation this overlay
        /// last adopted - the one whose completion is the only one worth
        /// believing. Two rapid navigations interleave as Starting(new) then
        /// Completed(old): the browser completes a superseded navigation as
        /// cancelled AFTER the replacement has started, and matching by
        /// position alone then reports the old failure against the new page,
        /// or worse, takes a stale success as the new page being ready.
        /// </summary>
        private ulong activeNavigationId;

        /// <summary>
        /// An explicit flag rather than an id==0 sentinel: nothing promises
        /// ids are nonzero. False also means "fall open" - a runtime whose
        /// args refuse the id keeps today's positional behaviour rather than
        /// stranding IsPageLoaded forever.
        /// </summary>
        private bool haveActiveNavigation;

        /// <summary>
        /// The last top-level navigation the filter refused before it was
        /// ever adopted. The browser completes it as cancelled, and the
        /// refusal has already said so. While no navigation has been adopted
        /// yet the identity check falls open, and that completion was taken
        /// for the overlay's own: a refused first page logged a second
        /// warning, "the page did not load (inline markup)", naming a page
        /// nobody had asked for (rows 312, 319-320). A redirect of an adopted
        /// navigation is not recorded: the mod's own is a page that did not
        /// load, and its completion says so.
        /// </summary>
        private ulong refusedNavigationId;
        private bool haveRefusedNavigation;

        /// <summary>
        /// The URI of that refused navigation. For one URL the refusal does
        /// not hold: a top-level about:srcdoc. The browser cancels it and
        /// then commits its own error page for it anyway, so the page on
        /// screen is gone; its completion is the only sign of it that the
        /// overlay gets, and the source then reads exactly this URI (rows
        /// 297, 321-326).
        /// </summary>
        private string refusedNavigationUri;

        // Bumped for every top-level document. A question asked by one
        // document must not be answered into the next.
        private int documentGeneration;

        // The generation the document on screen began with. Usually the
        // current one. Older when the page started a navigation and the
        // filter then refused its redirect: the counter had moved on at the
        // start, but the document never changed, so every generation from
        // this one to the current one is still its own (rows 313-318).
        private int documentFirstGeneration;

        // The channel shim is installed asynchronously; the first navigation
        // waits for the browser to confirm it rather than racing it.
        // "Shim" here includes the mod's user scripts, which are registered
        // back to back right behind it: the held navigation is released by
        // the last confirmation, whichever registration that is.
        private bool shimSettled;
        private bool navigationOwedToShim;
        private int registrationsOutstanding;
        private List<string> userScripts;
        // The 1-based position each prepared script had in the mod's array,
        // so a warning names the entry the mod wrote and not our filtered list.
        private List<int> userScriptEntries;
        private readonly List<ComCallback> userScriptCallbacks = new List<ComCallback>();

        // OverlayOptions.AcceptCertificates, parsed and checked before the
        // browser starts; null when the mod asked for nothing.
        private CertificateRules certificateRules;
        private ComCallback certificateCallback;
        // One warning per authority and fingerprint: a page that keeps asking
        // for a refused server would otherwise write a line per request.
        private const int MaxCertificateWarnings = 16;
        private readonly HashSet<string> warnedCertificates = new HashSet<string>(StringComparer.Ordinal);
        // The same for certificate errors of authorities the option does not
        // cover: the page decides how many requests it makes and how long
        // their URLs are, so what is written is bounded here, not by the page.
        private const int MaxUncoveredCertificateLines = 16;
        private readonly HashSet<string> loggedUncoveredCertificates = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// One script in flight. The consumer callback lives here rather than
        /// only inside the completion closure, because a close has to be able
        /// to answer it: once the controller is gone the completion may never
        /// arrive. Settling is once-only, so a completion that does arrive
        /// afterwards finds the call already answered.
        /// </summary>
        private sealed class ScriptCall
        {
            public ComCallback Callback;
            public Action<string> Result;
            private int settled;

            public bool Settle() => System.Threading.Interlocked.Exchange(ref settled, 1) == 0;
        }

        /// <summary>
        /// One Show or Hide whose caller asked how it ended. Only ever held
        /// while the browser view is still being built - every other request
        /// is answered where it runs - and only one at a time: a newer
        /// request settles the parked one as superseded. Settling is
        /// once-only, so the creation tail, a failure and a close cannot
        /// answer the same request twice between them.
        /// </summary>
        private sealed class VisibilityCall
        {
            public Action<VisibilityOutcome> Completion;
            private int settled;

            public bool Settle() => System.Threading.Interlocked.Exchange(ref settled, 1) == 0;
        }

        private IntPtr window;
        private IntPtr controller;
        private IntPtr webView;
        private IntPtr compositionController;
        private IntPtr dcompDevice;
        private IntPtr dcompTarget;
        private IntPtr dcompVisual;
        private ComCallback compositionCompleted;
        private ComCallback cursorChangedCallback;
        private bool usesComposition;
        // The system cursor CursorChanged last reported: only the fallback of
        // applyCursor. The count is for the probe, which waits on it.
        private IntPtr currentCursor;
        private int cursorChanges;
        // The library's own copy of the image cursor the browser last
        // announced, and the browser's handle it was made from. Overlay thread
        // only. Shown only when the browser goes on naming a handle it has
        // freed and the handle is no longer on screen (see applyCursor).
        private IntPtr cursorCopy;
        private IntPtr cursorCopySource;
        private IntPtr cursorCopyReported;
        // Always counted, for the in-game test and for diagnostics: answers
        // that found the browser naming a freed handle, and answers that showed
        // the copy.
        private int cursorFreedNames;
        private int cursorCopiesShown;
        // Recovery from a browser that goes on naming a freed cursor (see
        // applyCursor). Overlay thread only. The record is the freed handle
        // the browser names, the cursorChanges value when it was first seen,
        // when (Stopwatch ticks, 0 for none), and how many nudges it got.
        // stuckLastNudge is when the last nudge of any record went. cursorNudges
        // counts all nudges, always, for the probe.
        private IntPtr stuckHandle;
        private int stuckChanges;
        private long stuckSince;
        private int stuckNudges;
        private long stuckLastNudge;
        private int cursorNudges;
        // When a mouse button last went up (Stopwatch ticks, 0 for never).
        private long lastButtonUp;
        // Set by showCursor to the freed handle it found, or left at zero.
        private IntPtr freedSeen;
        // The last mouse message forwarded to the page (not the wheel's, which
        // carries screen coordinates): where the pointer is as far as the page
        // knows, and the MK_* flags it had.
        private bool haveMouse;
        private int lastMouseX;
        private int lastMouseY;
        private int lastMouseKeys;
        // True from a mouse message with a point inside the client area that
        // reached this window while it was visible (moves and button messages:
        // the system routes those by position, or to the window that holds the
        // capture), or from the system's WM_SETCURSOR for the client area,
        // until the system reports the pointer gone (WM_MOUSELEAVE), a message
        // reports a point outside, the window stops taking the mouse
        // (click-through) or is hidden. It answers "is the pointer over this window" without
        // asking a window of another thread. Overlay thread only.
        private bool pointerOver;
        private bool trackingMouseLeave;
        private int mouseButtonsDown;
        private ComCallback controllerCallback;
        private ComCallback keyCallback;
        private ComCallback messageCallback;
        private ComCallback navigationStartingCallback;
        private ComCallback frameNavigationCallback;
        private ComCallback navigationCompletedCallback;
        private ComCallback contentLoadingCallback;
        private ComCallback sourceChangedCallback;
        private ComCallback newWindowCallback;
        private ComCallback permissionCallback;
        private ComCallback processFailedCallback;
        private ComCallback downloadStartingCallback;

        /// <summary>
        /// How the channel shim settled: null while unknown, then true or
        /// false, once, forever. The handle's latched event and property are
        /// driven from these; both fire on the overlay thread like every
        /// other event here.
        /// </summary>
        internal Action ChannelsOk;
        internal Action ChannelsBroken;
        private ComCallback scriptCompletedCallback;
        private ComCallback channelShimCallback;
        private string pendingUrl;
        private string pendingHtml;
        private bool desiredVisible = true;
        // Set once the browser view exists. Show and Hide defer until then,
        // and a Show that wants an answer waits here for the creation tail.
        private bool viewReady;
        private VisibilityCall parkedShow;
        private volatile bool isVisible;
        private CreationState state = CreationState.Creating;
        private bool pageReady;
        private bool htmlLoaded;
        private bool expectInlineNavigation;
        private bool closed;
        private bool everPositioned;
        private bool warnedAboutFullscreen;
        private bool windowedInMainEnvironment;
        private int renderRecoveries;
        private int overflowDropped;

        /// <summary>
        /// Bounds are remembered per key. The default is namespaced with the
        /// calling mod's assembly, so two mods titling their window the same
        /// do not trade positions; an explicit PersistenceKey wins verbatim.
        /// </summary>
        private string persistenceKey => options.PersistenceKey ?? (ownerName + "/" + title);

        private bool remembersBounds => options.RememberBounds && !options.Transparent;

        public OverlayWindow(string title, string ownerName, OverlayOptions options)
        {
            this.title = title;
            this.ownerName = ownerName;
            this.options = options;
            // The one place the default "show when the view is ready" is
            // decided: every later path asks desiredVisible, so a Toggle in
            // the gap and the creation tail agree without knowing the option.
            desiredVisible = !options.StartHidden;
            if (options.AllowedOrigins != null)
                foreach (string origin in options.AllowedOrigins)
                    allowOrigin(origin);
        }

        /// <summary>
        /// Whether a window is a HUD of this library or inside one, the
        /// browser's own child windows included. Overlay thread only, like
        /// <see cref="byHandle"/>: the keyboard guard asks from a hook that
        /// runs on no other thread.
        /// </summary>
        internal static bool IsHudWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return false;
            IntPtr root = GetAncestor(hwnd, GA_ROOT);
            return byHandle.TryGetValue(root != IntPtr.Zero ? root : hwnd, out OverlayWindow owner)
                && owner.options.Transparent;
        }

        /// <summary>
        /// Whether the foreground window is this window or inside it. What
        /// the game's own window holds is not ours to hand back, and neither
        /// is another application's; a window this one only owns - a file
        /// dialog opened from a page, the popup of a list - is not inside it
        /// either: it is modal or short-lived and still open, and taking the
        /// front from it would fight the dialog rather than give the game
        /// back what a HUD took. The foreground is always a top-level
        /// window, so "inside" is the browser's child window only in theory;
        /// it is asked for so the answer does not depend on that.
        /// </summary>
        internal static bool HoldsForeground(IntPtr foreground, IntPtr window)
        {
            if (foreground == IntPtr.Zero || window == IntPtr.Zero)
                return false;
            return foreground == window || IsChild(window, foreground);
        }

        /// <summary>
        /// The question Hide and Dispose ask. For a panel a window it owns
        /// - DevTools, a file dialog, a popup - counts as well: hiding or
        /// destroying the panel takes those with it, so nothing of the
        /// player's is left open, and the game is who should get the front
        /// (a panel handed it back unconditionally before 1.13.0). A HUD's
        /// owned window does not count: it is modal or short-lived and the
        /// library does not take the front from it; what Windows activates
        /// when the owner is hidden then is not measured.
        /// </summary>
        private bool holdsForegroundOnExit(IntPtr foreground, IntPtr target)
        {
            if (HoldsForeground(foreground, target))
                return true;
            if (options.Transparent || foreground == IntPtr.Zero || target == IntPtr.Zero)
                return false;
            // Walk the owner chain up to the target. GA_ROOTOWNER would return
            // the top of the chain, and a panel is itself owned by the game
            // window, so the root owner of its DevTools is never the panel.
            // The bound only guards against a cycle, which Windows does not
            // allow.
            IntPtr owner = foreground;
            for (int depth = 0; depth < 32; depth++)
            {
                owner = GetWindow(owner, GW_OWNER);
                if (owner == IntPtr.Zero)
                    return false;
                if (owner == target)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Gives the foreground to the game after this window gave it up, but
        /// only if this window really held it when it went (<paramref name="held"/>,
        /// asked before the window was hidden or destroyed: Windows picks a
        /// successor itself the moment it goes). A panel takes the foreground
        /// when it is shown; a HUD never does, except through a path the
        /// keyboard guard cannot see - the game's thread calling
        /// SetForegroundWindow on it. Either way the game, not whatever sits
        /// behind, is who the player was playing, but only if the player had
        /// not moved on to another application meanwhile.
        /// </summary>
        private static void handForegroundToGame(bool held)
        {
            IntPtr game = OverlayHost.GameWindow;
            if (held && !OverlayHost.Stopping && game != IntPtr.Zero && IsWindow(game))
                SetForegroundWindow(game);
        }

        private static IntPtr staticWndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (byHandle.TryGetValue(hwnd, out OverlayWindow target))
            {
                if (message == WM_NCDESTROY)
                    byHandle.Remove(hwnd);
                return target.wndProc(hwnd, message, wParam, lParam);
            }
            return OverlayHost.DefWindowProc(hwnd, message, wParam, lParam);
        }

        public bool IsVisible => isVisible;

        internal bool DesiredVisible => desiredVisible;

        public Action<string> MessageReceived;
        public Action<string, string> ChannelMessage;

        /// <summary>
        /// The page asked the mod something: channel, payload, and the reply
        /// to call exactly once. Left null, every request is answered with
        /// nothing rather than left open.
        /// </summary>
        public Action<string, string, Action<string>> RequestReceived;

        public Action<int> KeyPressed;
        public Action Closed;
        public Action<bool> VisibilityChanged;
        public Action PageLoaded;

        /// <summary>
        /// Raises VisibilityChanged only for real transitions, so a consumer
        /// can trust it as state rather than having to compare against its own
        /// flag - which is what Closed, firing on every Hide, forces today.
        /// </summary>
        private bool setVisible(bool value, bool notify = true)
        {
            if (isVisible == value)
                return false;
            OverlayHost.LogDiagnostic("overlay '" + title + "': shown -> " + value);
            isVisible = value;
            if (notify)
                VisibilityChanged?.Invoke(value);
            return true;
        }
        public Action Ready;
        public Action Failed;

        /// <summary>
        /// Read from the consumer's thread, written here - both are single
        /// writes of a word, and the volatile keeps the reader from seeing a
        /// stale one.
        /// </summary>
        private volatile bool pageLoaded;

        public bool IsPageLoaded => pageLoaded;

        /// <summary>
        /// Which transparency this overlay ended up with - decided before the
        /// window exists, so it is already true when the page is injected.
        /// </summary>
        public OverlayTransparency Transparency => !options.Transparent
            ? OverlayTransparency.None
            : usesComposition ? OverlayTransparency.Composition : OverlayTransparency.ChromaKey;

        /// <summary>Handle, title and the two conditions, for a diagnostic report.</summary>
        internal string Describe() =>
            window.ToString("X") + "(" + title + ",free=" + options.FreeCursorWhileShown
                + ",shown=" + isVisible + ")";

        // Click-through has two wishes and one place that acts on them.
        // The mod's own call (clickThroughForced) and the per-frame rule
        // (clickThroughAutomatic) are both recorded on the overlay thread, and
        // the window style is only ever written there: a cross-thread
        // SetWindowLongPtr sends messages to this thread and waits, and the
        // main thread used to do it with the lock of the window list held -
        // the same lock this thread takes when a window unregisters.
        private bool clickThroughForced;
        private bool clickThroughAutomatic;

        // What was last written to the style, so it is only touched on a
        // change and never re-asserted: another party may set the same bits,
        // and writing them back every frame would turn a disagreement into a
        // fight. Overlay thread only.
        private bool clickThroughApplied;

        // What the per-frame rule last asked for. Main thread only, because
        // UpdateClickThrough is called from there once per frame.
        private bool clickThroughAsked;

        /// <summary>
        /// Whether this window is an interactive HUD: composed, transparent
        /// and taking the mouse. The only kind of HUD whose click-through is
        /// a choice - a display-only one is click-through for good, and the
        /// chroma-key fallback cannot take the mouse at all.
        /// </summary>
        private bool isInteractiveHud => usesComposition && options.Transparent && options.Interactive;

        /// <summary>
        /// Whether click-through can change anything for this window. A
        /// display-only HUD and a chroma-keyed one are click-through from
        /// birth and stay so.
        /// </summary>
        private bool canToggleClickThrough => !options.Transparent || isInteractiveHud;

        /// <summary>
        /// The automatic rules, asked once per frame by the plugin with the OS
        /// foreground and whether the game holds the mouse. A panel that asked
        /// for ClickThroughWhenUnfocused lets the mouse through while
        /// something else is in front; an interactive HUD that asked for
        /// ClickThroughWhileGameHoldsMouse does while the game holds the
        /// mouse, with no foreground test because a HUD never takes the
        /// foreground. Does nothing until the answer changes, and then only
        /// posts it: the style is written on the overlay thread.
        /// </summary>
        internal void UpdateClickThrough(IntPtr foreground, bool cursorCaptured)
        {
            if (window == IntPtr.Zero)
                return;
            bool through;
            if (isInteractiveHud)
                through = options.ClickThroughWhileGameHoldsMouse && cursorCaptured;
            else if (options.ClickThroughWhenUnfocused && !options.Transparent)
                through = window != foreground && cursorCaptured;
            else
                return;
            if (through == clickThroughAsked)
                return;
            clickThroughAsked = through;
            // An obligation, not a droppable command: a state change that is
            // lost leaves the window wrong until the answer changes again.
            // Changes are settled ones, so they are rare.
            OverlayHost.Post(() =>
            {
                clickThroughAutomatic = through;
                refreshClickThrough();
            });
        }

        /// <summary>
        /// The mod's own wish, on the overlay thread. True forces click-through;
        /// false only withdraws that force, and the automatic rules decide
        /// again. Remembered while there is no window.
        /// </summary>
        internal void SetClickThrough(bool through)
        {
            if (window == IntPtr.Zero && OverlayHost.SimulateLostEarlyClickThrough)
                return;
            clickThroughForced = through;
            refreshClickThrough();
        }

        /// <summary>
        /// Brings the style in line with what is wanted. Overlay thread only.
        /// Called after every change of a wish and once when the window is
        /// created, so a wish made before the window existed is in place
        /// before the first show.
        /// </summary>
        private void refreshClickThrough()
        {
            if (window == IntPtr.Zero || closed || !canToggleClickThrough)
                return;
            bool through = clickThroughForced || clickThroughAutomatic;
            if (through == clickThroughApplied)
                return;
            clickThroughApplied = through;
            applyClickThrough(through);
        }

        private void applyClickThrough(bool through)
        {
            uint style = (uint)GetWindowLongPtr(window, GWL_EXSTYLE).ToInt64();
            bool hud = isInteractiveHud;
            if (through)
            {
                // Layered as well as transparent: measured on the composed HUD,
                // hit-testing only skips a window when both are set. A layered
                // window also needs its attributes set or it is not painted at
                // all - but at the alpha the mod asked for. Writing 255 here
                // would discard Opacity for the rest of the session, because
                // nothing writes it again after the window is created. A HUD
                // never had its Opacity applied (it is not layered), so it is
                // drawn fully opaque as before.
                style |= WS_EX_LAYERED | WS_EX_TRANSPARENT;
                SetWindowLongPtr(window, GWL_EXSTYLE, new IntPtr(style));
                SetLayeredWindowAttributes(window, 0, hud ? byte.MaxValue : opacityAsAlpha(), LWA_ALPHA);
                if (hud)
                    releaseMouseForClickThrough();
                return;
            }
            style &= ~WS_EX_TRANSPARENT;
            // The layer itself stays when the mod asked for it through Opacity;
            // taking it away there would drop the fade with it. A HUD is
            // created without it, and goes back to that.
            if (hud || opacityAsAlpha() == byte.MaxValue)
                style &= ~WS_EX_LAYERED;
            SetWindowLongPtr(window, GWL_EXSTYLE, new IntPtr(style));
        }

        /// <summary>
        /// A window that stops receiving the mouse also stops hearing it end:
        /// a press that was in progress never gets its button-up, and the
        /// pointer never visibly leaves, so hover and pressed states of the
        /// page would stay as they were until the HUD is clickable again.
        /// Releases a capture this window holds and tells the browser the
        /// pointer left, which is what it is told when the cursor leaves a
        /// window in the ordinary way.
        /// </summary>
        private void releaseMouseForClickThrough()
        {
            if (dragging)
                endDrag();
            if (GetCapture() == window)
                ReleaseCapture();
            mouseButtonsDown = 0;
            pointerOver = false;
            haveMouse = false;
            clearStuckRecord();
            // The system's own leave notification may or may not still come;
            // either way the next move arms tracking again.
            trackingMouseLeave = false;
            sendMouse(WebView2Api.MouseEventLeave, 0, 0, 0, 0);
        }

        /// <summary>Whether this is the window the handle names.</summary>
        /// <remarks>
        /// Ownership only, with no opinion about what the window asked for.
        /// The diagnostic used to ask <see cref="WantsFreeCursor"/> instead,
        /// which also requires FreeCursorWhileShown - so a panel that had only
        /// asked for click-through was reported as some other application's
        /// window, in the one line written to identify it.
        /// </remarks>
        internal bool Is(IntPtr candidate) => window != IntPtr.Zero && window == candidate;

        /// <summary>
        /// Whether this overlay wants the cursor handed back right now. Read
        /// once per frame by the plugin: the question is whether this overlay
        /// is the window in front - not whether Unity thinks it lost focus,
        /// which is a different thing and, in a game that keeps the cursor,
        /// not the one that decides.
        /// </summary>
        /// <remarks>
        /// Being the foreground window is the whole test: Windows does not
        /// give the foreground to a hidden window, so "is it shown" adds
        /// nothing - except a race it used to lose. Show() makes the window
        /// visible and takes the foreground BEFORE it records that the overlay
        /// is shown, so for the moment in between this said "not mine" about a
        /// window sitting in front of the player. Asked once per frame, that
        /// moment is easy to hit, and the cursor then stayed captured for as
        /// long as the panel was up.
        /// </remarks>
        internal bool WantsFreeCursor(IntPtr foreground) =>
            options.FreeCursorWhileShown && Is(foreground);

        public OverlayFailure Failure { get; private set; } = OverlayFailure.Unknown;

        public string FailureMessage { get; private set; }

        // This window's share of the host's command queue: how many of its
        // droppable commands are waiting right now, and when it was last
        // told about refusing more - once, then at most once a minute while
        // the flood lasts, and again for a flood an hour later.
        private int queuedCommands;
        private int commandOverflowWarnedAt;

        internal bool TakeCommandSlot()
        {
            if (System.Threading.Interlocked.Increment(ref queuedCommands) <= OverlayHost.WindowShare)
                return true;
            System.Threading.Interlocked.Decrement(ref queuedCommands);
            if (OverlayHost.ShouldWarnAgain(ref commandOverflowWarnedAt))
                OverlayHost.LogWarning("overlay '" + title + "' (" + ownerName + ") has "
                    + OverlayHost.WindowShare + " commands waiting and further ones are being dropped"
                    + " - is it posting in a loop?");
            return false;
        }

        internal void ReleaseCommandSlot() => System.Threading.Interlocked.Decrement(ref queuedCommands);

        /// <summary>
        /// Answers a visibility request, exactly once - or, once the game is
        /// shutting down, not at all: the answer path would wake the consumer
        /// on the way out, which nothing here may do.
        /// </summary>
        private static void settleVisibility(VisibilityCall call, VisibilityOutcome outcome)
        {
            if (call == null || !call.Settle() || OverlayHost.Stopping)
                return;
            try
            {
                call.Completion(outcome);
            }
            catch (Exception ex)
            {
                OverlayHost.LogWarning("a visibility completion threw ("
                    + ex.GetType().Name + ": " + ex.Message + ").");
            }
        }

        /// <summary>
        /// A newer visibility request replaces whatever was still waiting for
        /// the browser view - with or without a completion of its own.
        /// </summary>
        private void supersedeParkedShow()
        {
            VisibilityCall parked = parkedShow;
            parkedShow = null;
            settleVisibility(parked, VisibilityOutcome.Superseded);
        }

        /// <summary>
        /// Marks the overlay broken and tells the consumer, exactly once. The
        /// window is hidden rather than destroyed - the consumer still owns the
        /// handle and disposes it. The kind is what the consumer can act on;
        /// the reason is the exact sentence, logged and readable from the
        /// handle.
        /// </summary>
        private void fail(OverlayFailure kind, string reason)
        {
            if (state == CreationState.Failed)
                return;
            endDrag();
            state = CreationState.Failed;
            // Before anything can raise Failed: a handler reads these.
            Failure = kind;
            FailureMessage = reason;
            OverlayHost.LogWarning(reason);
            // There is no page any more, so IsPageLoaded must stop saying there
            // is: a consumer that streams reads it to decide whether to send.
            pageReady = false;
            pageLoaded = false;
            // Whoever was waiting for a script result is owed an answer, and
            // this overlay will never produce one. Settled, not disposed, and
            // the list is left alone: unlike CloseFromHost this can run inside
            // the ProcessFailed callback with the controller still open, so a
            // late completion may yet arrive - Settle is once-only, and the
            // eventual close still disposes them exactly as before.
            foreach (ScriptCall pending in pendingScripts.ToArray())
            {
                if (pending.Settle())
                    answer(pending.Result, null);
            }
            // The same for what never reached a page: no load will flush the
            // outbox now, and a question would otherwise sit out its deadline.
            // The map is emptied before anyone is answered, so neither the
            // timer nor the eventual close finds these a second time.
            var openRequests = new List<PendingRequest>(pendingRequests.Values);
            pendingRequests.Clear();
            stopRequestTimerIfIdle();
            foreach (PendingRequest open in openRequests)
                answer(open.Answer, null);
            clearOutbox();
            // During game shutdown a failure is expected, and notifying the
            // consumer would trigger its fallback - picture a fallback browser
            // window popping up while the game quits. That applies to the
            // visibility change this hide causes just as much as to Failed.
            if (window != IntPtr.Zero && isVisible)
            {
                // Not hidden for real while the game quits: hiding the active
                // window waits for the game's thread to answer, which may no
                // longer happen. The window goes with the thread anyway.
                pointerOver = false;
                trackingMouseLeave = false;
                clearStuckRecord();
                if (!OverlayHost.Stopping)
                    ShowWindow(window, SW_HIDE);
                setVisible(false, !OverlayHost.Stopping);
            }
            // A Show still waiting for the browser view will never get one.
            VisibilityCall parked = parkedShow;
            parkedShow = null;
            settleVisibility(parked, VisibilityOutcome.Failed);
            if (!OverlayHost.Stopping)
                Failed?.Invoke();
        }

        public bool Create()
        {
            try
            {
                return createCore();
            }
            catch (Exception ex)
            {
                // Whatever went wrong, the consumer must hear a terminal state -
                // a handle stuck in Creating answers nothing forever.
                fail(OverlayFailure.Unknown, "creation threw (" + ex.GetType().Name + ": " + ex.Message + ").");
                return false;
            }
        }

        /// <summary>
        /// Whether building this overlay is still worth finishing. Read it
        /// again after anything that pumps messages: the consumer may have
        /// disposed the handle, or the host may have started shutting down,
        /// while this method was suspended inside such a wait.
        /// </summary>
        private bool stillWanted => !closed && !OverlayHost.Stopping;

        private bool createCore()
        {
            // Disposed before this ever ran. Commands and creations sit in
            // separate queues since 1.7.0, and commands are drained first, so a
            // Create and a Dispose posted in that order can arrive the other way
            // round. Building the window now would leave a window and a browser
            // view whose owner is already gone and whose CloseFromHost has been
            // and gone. No fail() either: the consumer threw the handle away,
            // and raising Failed would push it into a fallback it never asked
            // for.
            if (closed)
                return false;

            // A creation that was queued before Shutdown and is drained after
            // it: nothing built now would live to be used, and a window
            // created and shown while the game quits is a call the game's
            // thread has to answer.
            if (OverlayHost.Stopping)
                return false;

            // Before anything is built: an option that cannot be applied as
            // written is a mistake of the mod, found the same way whatever the
            // browser is doing, and there is nothing to tear down yet.
            if (!prepareCertificateRules())
                return false;

            if (OverlayHost.Environment == IntPtr.Zero)
            {
                // Naming the cause, not the symptom: the consumer's user can
                // act on "no WebView2 runtime", never on "no environment".
                fail(OverlayHost.StartFailure == OverlayFailure.Unknown
                        ? OverlayFailure.EnvironmentFailed : OverlayHost.StartFailure,
                    OverlayHost.StartFailureMessage == null
                        ? "no browser environment; the overlay cannot be created."
                        : "the overlay cannot be created: " + OverlayHost.StartFailureMessage);
                return false;
            }

            // HUDs prefer composition hosting: true per-pixel alpha instead of
            // the binary chroma key, and the only mode that can forward mouse
            // input. Decided before the window exists because the two modes
            // need different window styles. Display-only HUDs fall back to the
            // proven chroma key when composition is unavailable; interactive
            // ones cannot (a chroma-keyed window never receives per-pixel
            // input), so they fail instead.
            if (options.Transparent)
            {
                usesComposition = tryPrepareComposition();
                if (!usesComposition && options.Interactive)
                {
                    fail(OverlayFailure.CompositionUnavailable, "an interactive HUD needs composition support (Windows 8+ with a 2021+ WebView2 runtime).");
                    return false;
                }
            }

            if (!createWindow())
            {
                fail(OverlayFailure.WindowFailed, "the overlay window could not be created.");
                return false;
            }

            applyPendingShape();

            // A SetClickThrough made before the window existed, for the same
            // reason: in place before anything can show it.
            refreshClickThrough();

            if (usesComposition)
                return createComposedView();

            // Chosen up front, because the completion below needs to know
            // which browser this view ended up in.
            // A suspension point, not a getter: for a windowed view this may
            // have to start a second browser, and waiting for one pumps
            // messages - which can run this very window's CloseFromHost. So
            // whether anyone still wants this overlay has to be asked again.
            IntPtr host = OverlayHost.EnvironmentFor(false);
            if (!stillWanted)
                return false;
            controllerCallback = new ComCallback(WebView2Api.IID_ControllerCompleted, (int result, IntPtr pointer) =>
            {
                // Disposed while the browser was still starting: expected, not
                // a failure. Destroying the parent window makes WebView2 report
                // E_ABORT here, and publishing that as Failed would send the
                // consumer down its fallback during a normal shutdown. Storing
                // the controller would resurrect a closed overlay instead.
                if (closed)
                {
                    if (result == WebView2Api.S_OK && pointer != IntPtr.Zero)
                        WebView2Api.Method<WebView2Api.NoArgsDelegate>(pointer, WebView2Api.Controller_Close)(pointer);
                    return WebView2Api.S_OK;
                }

                if (result != WebView2Api.S_OK || pointer == IntPtr.Zero)
                {
                    fail(OverlayFailure.ViewFailed, "the browser view failed, hr=0x" + result.ToString("X8") + ".");
                    return WebView2Api.S_OK;
                }

                controller = pointer;
                Marshal.AddRef(controller);
                if (!usesComposition)
                {
                    windowedInMainEnvironment = host == OverlayHost.Environment;
                    OverlayHost.WindowedControllerOpened(windowedInMainEnvironment);
                }
                try
                {
                    configure();
                }
                catch (Exception ex)
                {
                    // The ComCallback thunk would swallow this silently and
                    // leave the handle in Creating forever.
                    fail(OverlayFailure.ViewFailed, "configuration threw (" + ex.GetType().Name + ": " + ex.Message + ").");
                }
                return WebView2Api.S_OK;
            });

            int hr = WebView2Api.Method<WebView2Api.CreateControllerDelegate>(
                host, WebView2Api.Environment_CreateController)(
                host, window, controllerCallback.Pointer);
            if (hr != WebView2Api.S_OK)
            {
                fail(OverlayFailure.ViewFailed, "could not request a browser view, hr=0x" + hr.ToString("X8") + ".");
                return false;
            }

            return true;
        }

        private void configure()
        {
            WebView2Api.Method<WebView2Api.GetPointerDelegate>(controller, WebView2Api.Controller_GetCoreWebView2)(
                controller, out webView);
            if (webView == IntPtr.Zero)
            {
                fail(OverlayFailure.ViewFailed, "the browser view could not be obtained.");
                return;
            }

            // The security boundary is part of creation success: an overlay
            // whose navigation filter, message filter, popup suppression or
            // permission denial did not register must not present itself as
            // working - that would be fail-open.
            if (!applySettings() || !subscribeToMessages() || !subscribeToNavigation())
            {
                fail(OverlayFailure.ViewFailed, "a security-critical setting could not be applied.");
                return;
            }
            if (options.Transparent && !applyTransparentBackground())
            {
                // Without a transparent background the "HUD" would be a white
                // click-through sheet over the whole game. Staying invisible is
                // the only safe failure.
                fail(OverlayFailure.CompositionUnavailable, "the HUD stays hidden because transparency is unavailable.");
                return;
            }
            injectChannelShim();

            // Before any navigation too: the first request to the server is
            // the one that raises the certificate error.
            subscribeToCertificateErrors();

            // Before any navigation: a page loaded first would already have
            // failed to find its own files. A mapping that did not take is
            // terminal - the consumer's page cannot work, and continuing is
            // what would send it to the network instead.
            if (!applyVirtualHosts())
            {
                fail(OverlayFailure.VirtualHostFailed,
                    "a virtual host folder could not be served; see the lines above.");
                return;
            }

            if (!subscribeToKeys())
            {
                // A frameless interactive overlay whose close keys did not
                // register would trap the player: no frame, no way out. A
                // framed one still has its close button; a HUD never has focus.
                if (!options.Frame && !options.Transparent)
                {
                    fail(OverlayFailure.ViewFailed, "the close keys could not register on a frameless overlay.");
                    return;
                }
                OverlayHost.LogWarning("the close keys could not register; use the close button.");
            }
            fitToClientArea();
            // A view that was never wanted is put in the state Hide leaves it
            // in, so the first Show is the same transition as every later
            // one. Only for StartHidden: a Hide in the gap keeps loading its
            // page as it always did. Measured with and without this call:
            // the page loads and runs its scripts either way, and reports
            // itself hidden with no animation frames either way - the hidden
            // window alone does it, for a windowed view and a composed one.
            // The call is what makes that independent of how the browser
            // derives visibility.
            if (options.StartHidden && !desiredVisible)
                setControllerVisible(false);

            // Replays what the mod asked for while the browser was starting -
            // through an internal path, because the public methods clear the
            // outbox and would wipe messages posted right after Create. A
            // Hide() or Toggle() in the gap must win over the default Show.
            // A refusal here is deliberately NOT a failure of the overlay. The
            // mod named a page the browser will not take - oversized markup, a
            // malformed URL - which is a content bug in the mod, not a broken
            // window: everything else about this overlay works, and the next
            // LoadHtml will load fine. Failing it would destroy a working
            // overlay over one bad page and push the consumer into its fallback
            // for good. What startPendingNavigation does instead is clear the
            // target, so the overlay is honestly "no page named" rather than
            // pointing at something that can never load; the refusal itself is
            // logged. The crash-recovery path decides differently, because
            // there the page WAS live and its reload being refused leaves
            // nothing to go back to.
            // Only if the shim is in place. Otherwise the completion above
            // starts it, moments later and on this same thread.
            if (shimSettled)
                startPendingNavigation();
            else
                navigationOwedToShim = true;
            // The browser view exists from here on: what the mod asked for
            // while it was starting is applied now, and a Show that waited
            // for an answer gets it here - before Ready, so a Ready handler
            // that asks again finds its earlier question already answered.
            // This is the ordinary path, not an edge: a consumer's first Show
            // runs either before its Create does (commands are drained before
            // creations) or while the creation is waiting for the view, and
            // both orderings park here. The slot is emptied before the apply,
            // so a consumer that answers the transition by asking again finds
            // nothing older to supersede.
            viewReady = true;
            VisibilityCall parked = parkedShow;
            parkedShow = null;
            if (desiredVisible)
            {
                try
                {
                    applyShow(parked);
                }
                catch
                {
                    // The creation fails from here - the completion's own
                    // catch does that - and a request nobody holds any more
                    // would otherwise never be answered.
                    settleVisibility(parked, VisibilityOutcome.Failed);
                    throw;
                }
            }
            else
            {
                settleVisibility(parked, VisibilityOutcome.Superseded);
            }

            // Ready last: everything internal is done, and a consumer handler
            // that throws must not be able to leave the overlay half-built.
            state = CreationState.Ready;
            Ready?.Invoke();
        }

        /// <summary>
        /// Puts `window.overlay` into every document before its own scripts
        /// run, which is the half of named channels a consumer cannot write
        /// for itself. It only wraps the existing message bridge, so it hands
        /// a page nothing it did not already have.
        ///
        /// Installation is asynchronous, and the browser only promises the script is installed
        /// once the completion has run - so the first navigation waits for it
        /// rather than racing it. Without that, the mod's own first page could
        /// come up without the object its very first script uses.
        ///
        /// The mod's <see cref="OverlayOptions.UserScripts"/> are registered the
        /// same way, in order right behind the shim, so they see
        /// `window.overlay`; the held first navigation waits for the last of
        /// them, and one the mod starts itself is ordered behind all of them.
        ///
        /// Only the navigation waits. `Ready` and the window itself do not:
        /// `Ready` has never meant "the page is loaded" - that is
        /// <see cref="PageLoaded"/> - so nothing a consumer can observe moves.
        /// </summary>
        private void injectChannelShim()
        {
            // Settled here, before the shim goes out, so a warning about an
            // unusable entry is not lost behind the browser's confirmation.
            userScripts = prepareUserScripts();
            // Held open while the registrations are issued, so a completion
            // that arrived early could not release the navigation half way.
            registrationsOutstanding = 1;
            if (channelShimCallback == null)
                channelShimCallback = new ComCallback(WebView2Api.IID_AddScriptCompleted, (int hr, IntPtr id) =>
                {
                    if (OverlayHost.SimulateShimRejection)
                    {
                        OverlayHost.SimulateShimRejection = false;
                        hr = unchecked((int)0x80004005); // E_FAIL, once, for the probe
                    }
                    if (hr != WebView2Api.S_OK)
                    {
                        OverlayHost.LogWarning("the channel shim was rejected, hr=0x" + hr.ToString("X8")
                            + "; named channels will not work on this overlay.");
                        ChannelsBroken?.Invoke();
                    }
                    else
                    {
                        ChannelsOk?.Invoke();
                    }
                    settleRegistration();
                    return WebView2Api.S_OK;
                });

            int result = WebView2Api.Method<WebView2Api.ExecuteScriptDelegate>(
                webView, WebView2Api.WebView_AddScriptToExecuteOnDocumentCreated)(
                webView, ChannelProtocol.ShimFor(Transparency, options.InjectTheme, OverlayHost.DiagnosePage),
                channelShimCallback.Pointer);
            if (result == WebView2Api.S_OK)
            {
                registrationsOutstanding++;
            }
            else
            {
                // Refused outright: no completion is coming, so waiting for one
                // would hang the first page for good. The overlay goes on
                // without channels, which the warning says.
                OverlayHost.LogWarning("could not install the channel shim, hr=0x" + result.ToString("X8")
                    + "; named channels will not work on this overlay.");
                ChannelsBroken?.Invoke();
            }
            registerUserScripts();
            settleRegistration();
        }

        /// <summary>
        /// Registers every user script right behind the shim, all issued before
        /// this call returns. The browser runs document-created scripts in the
        /// order they were registered, so the order is the call order, and -
        /// the point of issuing them all here - any navigation the mod starts
        /// from now on, a Ready handler's LoadHtml included, is ordered behind
        /// every one of them. Chaining each registration behind the previous
        /// completion would have left a window in which the mod's own
        /// navigation overtook the later scripts.
        ///
        /// A refusal is a warning and the rest go on. The shim's own refusal
        /// is treated the same way, and for the same reason: the window is
        /// fine, and failing the overlay would throw away a page that mostly
        /// works.
        /// </summary>
        private void registerUserScripts()
        {
            for (int i = 0; i < userScripts.Count; i++)
            {
                if (closed || webView == IntPtr.Zero)
                    return;
                int entry = userScriptEntries[i];
                // One callback per script: the completions carry no identity,
                // and a warning has to name the script that was refused.
                var callback = new ComCallback(WebView2Api.IID_AddScriptCompleted, (int hr, IntPtr id) =>
                {
                    if (OverlayHost.SimulateUserScriptRejection)
                    {
                        OverlayHost.SimulateUserScriptRejection = false;
                        hr = unchecked((int)0x80004005); // E_FAIL, once, for the probe
                    }
                    if (hr != WebView2Api.S_OK)
                        OverlayHost.LogWarning("user script " + entry + " was rejected, hr=0x"
                            + hr.ToString("X8") + "; the page runs without it.");
                    settleRegistration();
                    return WebView2Api.S_OK;
                });
                userScriptCallbacks.Add(callback);
                int result = WebView2Api.Method<WebView2Api.ExecuteScriptDelegate>(
                    webView, WebView2Api.WebView_AddScriptToExecuteOnDocumentCreated)(
                    webView, userScripts[i], callback.Pointer);
                if (result == WebView2Api.S_OK)
                {
                    registrationsOutstanding++;
                    continue;
                }
                OverlayHost.LogWarning("user script " + entry + " could not be registered, hr=0x"
                    + result.ToString("X8") + "; the page runs without it.");
            }
        }

        /// <summary>
        /// One registration is confirmed (or was never going to be): when
        /// none is left outstanding, the navigation the shim has been holding
        /// is released.
        /// </summary>
        private void settleRegistration()
        {
            if (--registrationsOutstanding > 0)
                return;

            shimSettled = true;
            if (navigationOwedToShim)
            {
                navigationOwedToShim = false;
                // The overlay may have been closed or failed while the
                // browser was confirming the script; navigating a view
                // in either state is pointless at best.
                // Unless the mod got there first. The usual consumer
                // shape is a Ready handler that posts LoadHtml, and
                // that work item runs on this thread before the
                // browser confirms the script - so the page is already
                // on its way. Navigating again would start the same
                // document twice: two generations, two PageLoaded, the
                // page's own first scripts twice.
                if (!closed && state != CreationState.Failed && webView != IntPtr.Zero
                    && !targetHandedToBrowser && !startPendingNavigation())
                {
                    forgetTarget();
                }
            }
        }

        /// <summary>
        /// Turns the mod's <see cref="OverlayOptions.UserScripts"/> into the
        /// texts to register, skipping what cannot be used. Every skip is a
        /// warning naming the entry, because a script that silently does not
        /// run is the hardest kind of bug to find from the page.
        /// </summary>
        private List<string> prepareUserScripts()
        {
            var texts = new List<string>();
            userScriptEntries = new List<int>();
            UserScript[] requested = options.UserScripts;
            if (requested == null)
                return texts;
            for (int i = 0; i < requested.Length; i++)
            {
                UserScript script = requested[i];
                string label = "user script " + (i + 1);
                if (script == null || string.IsNullOrWhiteSpace(script.Source))
                {
                    OverlayHost.LogWarning(label + " has no source and is skipped.");
                    continue;
                }
                if (texts.Count >= OverlayOptions.MaxUserScripts)
                {
                    OverlayHost.LogWarning(label + " is skipped: at most " + OverlayOptions.MaxUserScripts
                        + " user scripts are used.");
                    continue;
                }
                if (script.Source.Length > OverlayOptions.MaxUserScriptLength)
                {
                    OverlayHost.LogWarning(label + " is skipped: its source is " + script.Source.Length
                        + " characters, the limit is " + OverlayOptions.MaxUserScriptLength + ".");
                    continue;
                }
                string text = guardUserScript(script, label, out bool usable);
                if (!usable)
                    continue;
                texts.Add(text);
                userScriptEntries.Add(i + 1);
            }
            return texts;
        }

        /// <summary>
        /// An origin entry as `window.origin` spells it: scheme and host in
        /// lower case, an internationalised host as punycode, the port only
        /// when it is not the scheme's default. Null for what cannot match
        /// anything the browser reports - not http(s), or carrying user info.
        /// The literal "null" is the opaque origin of LoadHtml pages and
        /// sandboxed frames.
        /// </summary>
        private static string userScriptOrigin(string entry)
        {
            if (entry == null)
                return null;
            if (entry.Trim() == "null")
                return "null";
            try
            {
                var parsed = new Uri(entry, UriKind.Absolute);
                if ((parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
                    || string.IsNullOrEmpty(parsed.Host) || !string.IsNullOrEmpty(parsed.UserInfo))
                    return null;
                // Not Uri.Host: its IPv6 spelling differs between runtimes
                // (expanded on .NET Framework), window.origin's does not.
                string host = HostSpelling.Of(parsed);
                return parsed.Scheme + "://" + host
                    + (parsed.IsDefaultPort ? "" : ":" + parsed.Port);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// The browser has no per-frame or per-origin switch for a script
        /// registered with AddScriptToExecuteOnDocumentCreated - it runs in
        /// every frame - so a restriction is a check in front of the source.
        /// The origin is read from `window.origin`, the document's real origin:
        /// `location.origin` of an `about:blank` frame is the string "null"
        /// although the frame inherits its creator's origin, and a restriction
        /// must judge the origin the frame acts with.
        /// A script without a restriction is passed through untouched, so
        /// nothing about it - strict mode, global `let` - changes.
        /// </summary>
        private static string guardUserScript(UserScript script, string label, out bool usable)
        {
            usable = true;
            var conditions = new List<string>();
            if (script.TopFrameOnly)
                conditions.Add("window === window.top");
            // An empty array is "no origin", not "any": a restriction a mod
            // builds from a list must not widen when the list is empty. Null
            // is what means any origin.
            if (script.Origins != null)
            {
                var accepted = new List<string>();
                for (int position = 0; position < script.Origins.Length; position++)
                {
                    string origin = userScriptOrigin(script.Origins[position]);
                    if (origin == null)
                    {
                        // By position and without the entry itself: what was
                        // rejected can be a whole address with a password or
                        // a token in it, and logs get passed around.
                        OverlayHost.LogWarning(label + ": the origin at position " + (position + 1)
                            + " is not scheme://host[:port] with http or https (or \"null\") and is ignored.");
                        continue;
                    }
                    if (!accepted.Contains(origin))
                        accepted.Add(origin);
                }
                if (accepted.Count == 0)
                {
                    // Running it everywhere would be the opposite of what the
                    // mod wrote down.
                    OverlayHost.LogWarning(label + " is skipped: none of its origins is valid.");
                    usable = false;
                    return null;
                }
                // Origins are scheme://host[:port] from Uri, which cannot hold
                // a quote or a backslash; the escape is for belt and braces.
                conditions.Add("[" + string.Join(",", accepted.Select(o => "'" + o.Replace("\\", "\\\\").Replace("'", "\\'") + "'"))
                    + "].indexOf(window.origin) >= 0");
            }
            if (conditions.Count == 0)
                return script.Source;
            // The newline keeps a trailing line comment in the source from
            // swallowing the closing brace.
            return "if (" + string.Join(" && ", conditions) + ") {\n" + script.Source + "\n}";
        }

        /// <summary>
        /// Serves the mod's own folders as `https://&lt;host&gt;/`, which is the
        /// only way a page gets real files - and, when it navigates there
        /// instead of being handed inline markup, a real origin with working
        /// storage. Read-only, and the mapping lives only in this overlay's
        /// view, so nothing outside it reaches the folder; inside it, CORS-
        /// checked access from another origin is denied while ordinary
        /// sub-resource loads are not.
        ///
        /// A bad mapping is a broken page, not a broken security boundary, so
        /// it is logged and skipped rather than failing the overlay - the
        /// consumer sees its own missing content.
        /// </summary>
        private bool applyVirtualHosts()
        {
            if (options.VirtualHosts == null || options.VirtualHosts.Length == 0)
                return true;

            // Every requested host is barred until its mapping is in place.
            // Without this a failed mapping would turn the mod's own
            // "https://yourmod.assets/index.html" into an ordinary internet
            // navigation - a foreign page under an origin the mod trusts, with
            // the message bridge open. The folder is what was asked for; the
            // network never is.
            foreach (VirtualHost requested in options.VirtualHosts)
            {
                string origin = requested == null ? null : originOf("https://" + requested.Host);
                if (origin != null)
                    unmappedOrigins.Add(origin);
            }

            Guid iid = WebView2Api.IID_WebView2_3;
            if (Marshal.QueryInterface(webView, ref iid, out IntPtr webView3) != WebView2Api.S_OK
                || webView3 == IntPtr.Zero)
            {
                OverlayHost.LogWarning("this WebView2 runtime cannot map folders to hosts.");
                return false;
            }

            bool allMapped = true;
            try
            {
                var mapping = WebView2Api.Method<WebView2Api.SetVirtualHostMappingDelegate>(
                    webView3, WebView2Api.WebView2_3_SetVirtualHostNameToFolderMapping);
                int position = 0;
                foreach (VirtualHost host in options.VirtualHosts)
                {
                    position++;
                    if (host == null || !isUsableHostName(host.Host))
                    {
                        // By position and without the entry itself, like every
                        // rejected option entry: a whole address is the usual
                        // mistake here.
                        OverlayHost.LogWarning("VirtualHosts entry " + position
                            + ": a virtual host name must be a bare host like \"yourmod.assets\".");
                        allMapped = false;
                        continue;
                    }
                    if (string.IsNullOrEmpty(host.Folder) || !System.IO.Directory.Exists(host.Folder))
                    {
                        // The host name passed the check above. The folder
                        // is not printed: a path can hold the user's name.
                        OverlayHost.LogWarning("virtual host " + host.Host + " (VirtualHosts entry " + position
                            + "): the folder is empty or does not exist.");
                        allMapped = false;
                        continue;
                    }

                    int hr = mapping(webView3, host.Host, System.IO.Path.GetFullPath(host.Folder),
                        accessKind(host.Access));
                    if (hr != WebView2Api.S_OK)
                    {
                        OverlayHost.LogWarning("mapping " + host.Host + " failed, hr=0x" + hr.ToString("X8") + ".");
                        allMapped = false;
                        continue;
                    }

                    // Served from disk now, so the mod may load it and talk to
                    // it - exactly like a Navigate target.
                    unmappedOrigins.Remove(originOf("https://" + host.Host));
                    allowOrigin("https://" + host.Host);
                }
            }
            finally
            {
                Marshal.Release(webView3);
            }
            return allMapped;
        }

        /// <summary>
        /// A host name only - no scheme, path, port or credentials. Anything
        /// else would silently map nothing, or map something other than what
        /// the caller wrote.
        /// </summary>
        private static bool isUsableHostName(string host)
        {
            if (string.IsNullOrEmpty(host))
                return false;
            foreach (char c in host)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '.')
                    continue;
                return false;
            }
            return host[0] != '.' && host[host.Length - 1] != '.';
        }

        /// <summary>
        /// The library's enum is deliberately its own type rather than the raw
        /// numbers: WebView2 orders them DENY, ALLOW, DENY_CORS, and the value
        /// a consumer gets by leaving the property alone has to be today's
        /// behaviour, not whatever happens to be zero over there.
        /// </summary>
        private static int accessKind(HostAccess access)
        {
            switch (access)
            {
                case HostAccess.Deny:
                    return WebView2Api.HostResourceAccessDeny;
                case HostAccess.Allow:
                    return WebView2Api.HostResourceAccessAllow;
                default:
                    return WebView2Api.HostResourceAccessDenyCors;
            }
        }

        /// <summary>
        /// What the page sent where a shape or an edge was expected, for a
        /// log line. A short lower-case word is shown, since a mistyped edge
        /// is the usual case. Anything else can be an address or a whole
        /// document, so only its length is.
        /// </summary>
        private static string describe(string value) =>
            value == null ? "<null>"
            : value.Length <= 20 && value.All(c => (c >= 'a' && c <= 'z') || c == '-') ? "\"" + value + "\""
            : "a text of " + value.Length + " characters";

        /// <summary>
        /// Nothing can reach a page that no longer exists. Without this a send
        /// after the failure would go into the outbox, and a script caller
        /// would wait there until the buffer overflowed or the handle was
        /// disposed - long after the answer was knowable.
        /// </summary>
        private bool refuseAfterFailure(Action<string> result)
        {
            if (state != CreationState.Failed && !closed)
                return false;
            answer(result, null);
            return true;
        }

        /// <summary>
        /// Returns false when the browser refused the page outright, which is
        /// terminal on this path: nothing here has an earlier target to fall
        /// back to, and no further attempt is coming.
        /// </summary>
        private bool startPendingNavigation()
        {
            // This is the navigation that counts from here on: a page that
            // waited behind an earlier start is the one loaded now, and the
            // page of that earlier start is what to fall back to if the
            // browser or the filter will not have the newer one.
            bool queued = targetQueued;
            targetQueued = false;
            haveEarlierTarget = false;
            // Nothing is on screen to go back to: this is the first page, or
            // the renderer that showed the last one is gone.
            targetBeforeNavigation = null;
            if (pendingHtml == null && pendingUrl == null)
                return true;
            if (handOverTarget())
            {
                haveEarlierTarget = queued;
                return true;
            }
            if (queued)
            {
                returnToEarlierTarget();
                if (handOverTarget())
                    return true;
            }
            forgetTarget();
            return false;
        }

        /// <summary>
        /// Hands the recorded target to the browser and waits for its start.
        /// False when the browser refuses it outright.
        /// </summary>
        private bool handOverTarget()
        {
            bool inline = pendingHtml != null;
            expectStart(inline);
            int hr = inline
                ? WebView2Api.Method<WebView2Api.StringDelegate>(
                    webView, WebView2Api.WebView_NavigateToString)(webView, pendingHtml)
                : WebView2Api.Method<WebView2Api.StringDelegate>(
                    webView, WebView2Api.WebView_Navigate)(webView, pendingUrl);
            if (!checkNavigationResult(hr, inline ? "LoadHtml" : "Navigate"))
                return false;
            targetHandedToBrowser = true;
            watchForSilentMove();
            return true;
        }

        /// <summary>
        /// A navigation of the mod's is about to go to the browser: no page is
        /// ready until it has loaded, and its start is owed from here.
        /// </summary>
        private void expectStart(bool inline)
        {
            pageReady = false;
            pageLoaded = false;
            expectInlineNavigation = inline;
            awaitingNavigationStart = true;
            startOwedSince = clock.ElapsedMilliseconds;
            // A completion that was not taken during an earlier wait says
            // nothing about the call that goes to the browser now.
            haveSkippedCompletion = false;
        }

        /// <summary>
        /// Whether the browser still owes the start of the mod's last
        /// navigation, and not for longer than the grace.
        /// </summary>
        private bool startIsOwed() => awaitingNavigationStart
            && clock.ElapsedMilliseconds - startOwedSince < StartGraceMilliseconds;

        /// <summary>
        /// The mod named another page while the start of the navigation in
        /// flight is owed. The page is recorded as the target, and the call
        /// that named it leaves the earlier one like any other; only the
        /// browser has not been told yet (see targetQueued).
        /// </summary>
        private void queueTarget(TargetState previous)
        {
            if (!targetQueued)
            {
                targetQueued = true;
                earlierTarget = previous;
                haveEarlierTarget = false;
            }
            forgetBefore = ++targetEpoch;
            armQueueTimer();
        }

        /// <summary>
        /// Arms the one-shot timer for the moment the grace of the owed start
        /// runs out. Never while the game quits, like the cursor timer.
        /// </summary>
        private void armQueueTimer()
        {
            if (closed || OverlayHost.Stopping || window == IntPtr.Zero)
                return;
            long left = StartGraceMilliseconds - (clock.ElapsedMilliseconds - startOwedSince);
            SetTimer(window, QueueTimerId, (uint)Math.Max(50, left + 50), IntPtr.Zero);
        }

        /// <summary>
        /// The start a queued page waits for is overdue. The page is not held
        /// back any longer: it goes to the browser now, as it would have at
        /// its call up to 1.15.0. Without this a start the browser never
        /// reports left the page the mod named unloaded for good (the probe's
        /// quick-targets mode, the rows after a start that does not come).
        /// </summary>
        private void handOverOverdueTarget()
        {
            if (!targetQueued || webView == IntPtr.Zero)
                return;
            if (state == CreationState.Failed)
            {
                // Nothing is loaded into an overlay that has failed.
                targetQueued = false;
                return;
            }
            if (startIsOwed())
            {
                // The wait began anew since the timer was armed.
                armQueueTimer();
                return;
            }
            targetQueued = false;
            if (pendingHtml == null && movesInsideDocument(pendingUrl))
            {
                // The page that waited is the document that is showing, at
                // another place in it. No start comes for that either.
                if (checkNavigationResult(WebView2Api.Method<WebView2Api.StringDelegate>(
                    webView, WebView2Api.WebView_Navigate)(webView, pendingUrl), "Navigate"))
                {
                    OverlayHost.LogWarning("overlay '" + title + "': the browser reported no start of a navigation within "
                        + (StartGraceMilliseconds / 1000) + " s; the mod has named the document that is showing since.");
                    settleOnShownDocument();
                }
                else
                {
                    returnToEarlierTarget();
                }
                return;
            }
            bool inline = expectInlineNavigation;
            long since = startOwedSince;
            // Still the same wait as far as the document on screen goes: its
            // completion, noted since, counts when this page is refused at
            // its start as well (see the fallback after a refused page).
            bool finished = haveSkippedCompletion;
            bool handedOver = handOverTarget();
            haveSkippedCompletion = finished;
            if (handedOver)
            {
                // If the filter refuses this page at its start, the page of
                // the navigation that never started is the target again.
                haveEarlierTarget = true;
                OverlayHost.LogWarning("overlay '" + title + "': the browser reported no start of a navigation within "
                    + (StartGraceMilliseconds / 1000) + " s; the page the mod named since was handed over without it.");
                return;
            }
            // The browser will not take the newer page. Nothing changed: the
            // navigation that was in flight is the target, and its start is
            // as overdue as before.
            returnToEarlierTarget();
            expectInlineNavigation = inline;
            awaitingNavigationStart = true;
            startOwedSince = since;
        }

        /// <summary>
        /// Whether the page named last is the one the navigation in flight
        /// loads anyway: the mod went away from it and came back before it
        /// had started.
        /// </summary>
        private bool queuedIsEarlierTarget() => pendingHtml != null
            ? earlierTarget.Url == null && string.Equals(earlierTarget.Html, pendingHtml, StringComparison.Ordinal)
            : earlierTarget.Html == null && sameAddress(earlierTarget.Url, pendingUrl);

        private static bool sameAddress(string first, string second)
        {
            if (string.Equals(first, second, StringComparison.Ordinal))
                return true;
            return Uri.TryCreate(first, UriKind.Absolute, out Uri one)
                && Uri.TryCreate(second, UriKind.Absolute, out Uri other)
                && string.Equals(one.AbsoluteUri, other.AbsoluteUri, StringComparison.Ordinal);
        }

        /// <summary>
        /// The start of the navigation in flight has arrived, and the mod has
        /// named another page since. That page goes to the browser now and
        /// takes the navigation's place; the start itself is cancelled, so the
        /// page it belongs to never loads. False when the browser will not
        /// take the newer page: then nothing was replaced, the navigation in
        /// flight is the target again, and its start goes on as any other.
        /// </summary>
        private bool handOverQueuedTarget(IntPtr args, string uri)
        {
            targetQueued = false;
            // The navigation that starts here loads the very page the mod
            // named last. It goes on as the target, with the marks of the
            // last call. Handing the same address over again from inside its
            // own start ended with no navigation at all (the probe's
            // quick-targets mode, the calls A, B, A). The address of the
            // start is asked as well, for a start that is not the one the
            // overlay took it for.
            if (queuedIsEarlierTarget()
                || (pendingHtml == null && uri != null && sameAddress(uri, pendingUrl)))
                return false;
            bool inline = pendingHtml != null;
            // The page named last is the document that is showing, at another
            // place in it: the mod went away and came back before the
            // navigation away had started. The browser starts nothing for a
            // move inside a document, so no start may be waited for.
            bool stays = !inline && movesInsideDocument(pendingUrl);
            int hr = inline
                ? WebView2Api.Method<WebView2Api.StringDelegate>(
                    webView, WebView2Api.WebView_NavigateToString)(webView, pendingHtml)
                : WebView2Api.Method<WebView2Api.StringDelegate>(
                    webView, WebView2Api.WebView_Navigate)(webView, pendingUrl);
            if (!checkNavigationResult(hr, inline ? "LoadHtml" : "Navigate"))
            {
                returnToEarlierTarget();
                return false;
            }
            WebView2Api.Method<WebView2Api.PutBoolDelegate>(args, WebView2Api.NavArgs_PutCancel)(args, 1);
            haveReplacedNavigation = WebView2Api.Method<WebView2Api.GetULongDelegate>(
                args, WebView2Api.NavArgs_GetNavigationId)(args, out replacedNavigationId) == WebView2Api.S_OK;
            if (stays)
            {
                OverlayHost.LogDiagnostic("overlay '" + title + "': the mod named the document that is showing again"
                    + " before a navigation away from it had started; that navigation was cancelled at its start.");
                settleOnShownDocument();
                return true;
            }
            haveEarlierTarget = true;
            // The wait goes on, now for the navigation just handed over.
            expectInlineNavigation = inline;
            startOwedSince = clock.ElapsedMilliseconds;
            watchForSilentMove();
            OverlayHost.LogDiagnostic("overlay '" + title + "': a newer page of the mod took the place of a"
                + " navigation at its start.");
            return true;
        }

        private void returnToEarlierTarget()
        {
            pendingUrl = earlierTarget.Url;
            pendingHtml = earlierTarget.Html;
            htmlLoaded = earlierTarget.HtmlLoaded;
            forgetBefore = earlierTarget.ForgetBefore;
        }

        /// <summary>
        /// Back to "no page named". Only for a navigation of the mod's own that
        /// was refused and has no earlier target to fall back to: a mod that
        /// asked for a page before the browser existed, a reload after a
        /// renderer crash, or a first page the origin filter turns down. Never
        /// for a navigation the page started: the page it started from stays
        /// on screen and is still the target. Leaving the refused page as the
        /// target would point the overlay at something that can never load -
        /// every send would buffer into nothing, IsPageLoaded would stay false
        /// for good, and the mod's next LoadHtml would look like a retarget
        /// away from it and throw out state that never belonged to any page.
        /// </summary>
        private void forgetTarget()
        {
            pendingUrl = null;
            pendingHtml = null;
            htmlLoaded = false;
            expectInlineNavigation = false;
            // Nothing was ever handed to the browser, so no start is owed.
            awaitingNavigationStart = false;
            targetHandedToBrowser = false;
            forgetBefore = 0;
            targetQueued = false;
            haveEarlierTarget = false;
        }

        private bool applySettings()
        {
            WebView2Api.Method<WebView2Api.GetPointerDelegate>(webView, WebView2Api.WebView_GetSettings)(
                webView, out IntPtr settings);
            if (settings == IntPtr.Zero)
                return false;

            try
            {
                // Messaging is what turns a page into a control surface, so it is
                // on by default; the browser chrome is off because this should
                // not look like a browser. Script dialogs are off because a
                // page-triggered alert() would freeze the overlay UI - and they
                // are on by default, so this one is fail-open and must succeed.
                bool critical =
                    setSetting(settings, WebView2Api.Settings_PutIsWebMessageEnabled, true) == WebView2Api.S_OK
                    & setSetting(settings, WebView2Api.Settings_PutAreDefaultScriptDialogsEnabled, false) == WebView2Api.S_OK;
                setSetting(settings, WebView2Api.Settings_PutIsStatusBarEnabled, false);
                setSetting(settings, WebView2Api.Settings_PutAreDefaultContextMenusEnabled, options.ContextMenu);
                setSetting(settings, WebView2Api.Settings_PutAreDevToolsEnabled, options.DevTools);
                // No host objects are ever registered, but the default is
                // permissive - close the door explicitly.
                setSetting(settings, WebView2Api.Settings_PutAreHostObjectsAllowed, false);
                if (!critical)
                    return false;

                // Browser shortcuts (print, find, refresh) make an overlay feel
                // like a browser - off unless a developer wants F5/F12. The
                // password and form-fill stores are shared across every mod
                // using this library, so they stay off entirely. All three live
                // on versioned settings interfaces: QI, absolute slot, and old
                // runtimes simply keep their defaults.
                Guid settings3 = WebView2Api.IID_Settings3;
                if (Marshal.QueryInterface(settings, ref settings3, out IntPtr s3) == WebView2Api.S_OK && s3 != IntPtr.Zero)
                {
                    try
                    {
                        setSetting(s3, WebView2Api.Settings3_PutAreBrowserAcceleratorKeysEnabled, options.DevTools);
                    }
                    finally
                    {
                        Marshal.Release(s3);
                    }
                }

                Guid settings4 = WebView2Api.IID_Settings4;
                if (Marshal.QueryInterface(settings, ref settings4, out IntPtr s4) == WebView2Api.S_OK && s4 != IntPtr.Zero)
                {
                    try
                    {
                        setSetting(s4, WebView2Api.Settings4_PutIsPasswordAutosaveEnabled, false);
                        setSetting(s4, WebView2Api.Settings4_PutIsGeneralAutofillEnabled, false);
                    }
                    finally
                    {
                        Marshal.Release(s4);
                    }
                }
            }
            finally
            {
                Marshal.Release(settings);
            }
            return true;
        }

        private static int setSetting(IntPtr settings, int slot, bool value)
        {
            return WebView2Api.Method<WebView2Api.PutBoolDelegate>(settings, slot)(settings, value ? 1 : 0);
        }

        private bool subscribeToKeys()
        {
            keyCallback = new ComCallback(WebView2Api.IID_AcceleratorKeyPressed, (IntPtr sender, IntPtr args) =>
            {
                if (args == IntPtr.Zero)
                    return WebView2Api.S_OK;

                WebView2Api.Method<WebView2Api.GetIntDelegate>(args, WebView2Api.KeyArgs_GetKeyEventKind)(
                    args, out int kind);
                if (kind != WebView2Api.KeyEventKindKeyDown && kind != WebView2Api.KeyEventKindSystemKeyDown)
                    return WebView2Api.S_OK;

                WebView2Api.Method<WebView2Api.GetUIntDelegate>(args, WebView2Api.KeyArgs_GetVirtualKey)(
                    args, out uint key);
                bool consumed = onKey((int)key);
                // A consumed close key must not also reach the page or trigger
                // a browser accelerator - and auto-repeat would reopen chaos.
                if (consumed)
                    WebView2Api.Method<WebView2Api.PutBoolDelegate>(args, WebView2Api.KeyArgs_PutHandled)(args, 1);
                return WebView2Api.S_OK;
            });

            return WebView2Api.Method<WebView2Api.AddEventDelegate>(controller, WebView2Api.Controller_AddAcceleratorKeyPressed)(
                controller, keyCallback.Pointer, out _) == WebView2Api.S_OK;
        }

        private bool subscribeToMessages()
        {
            messageCallback = new ComCallback(WebView2Api.IID_WebMessageReceived, (IntPtr sender, IntPtr args) =>
            {
                // Not "no MessageReceived, nothing to do" any more: a
                // consumer may use only channels, and answers to its own
                // requests still have to find their way home.
                if (args == IntPtr.Zero)
                    return WebView2Api.S_OK;

                // The bridge only trusts pages the mod itself put there; after
                // any navigation this library failed to block, the sender would
                // be foreign and its messages must not reach the mod.
                string source = readString(args, WebView2Api.MessageArgs_GetSource);
                if (!isMessageAllowed(source))
                {
                    OverlayHost.LogWarning("dropped a message from " + (LogAddress.Of(source) ?? "<unknown>") + ".");
                    return WebView2Api.S_OK;
                }

                WebView2Api.Method<WebView2Api.GetPointerDelegate>(
                    args, WebView2Api.MessageArgs_TryGetWebMessageAsString)(args, out IntPtr text);
                if (text == IntPtr.Zero)
                    return WebView2Api.S_OK;

                string message = Marshal.PtrToStringUni(text);
                Marshal.FreeCoTaskMem(text);
                if (!routeChannelMessage(message))
                    MessageReceived?.Invoke(message);
                return WebView2Api.S_OK;
            });

            return WebView2Api.Method<WebView2Api.AddEventDelegate>(webView, WebView2Api.WebView_AddWebMessageReceived)(
                webView, messageCallback.Pointer, out _) == WebView2Api.S_OK;
        }

        /// <summary>
        /// The security boundary of the overlay: navigation is refused unless
        /// the target origin was put on the list by the mod itself, popups are
        /// suppressed, permission prompts (camera, location, ...) are denied,
        /// and a dead browser process is reported instead of silently showing
        /// a corpse. Returns false when any of these did not register - an
        /// overlay without its boundary must not go live.
        /// </summary>
        private bool subscribeToNavigation()
        {
            bool armed = true;

            // Top-level and iframe navigation run through the same filter -
            // an unfiltered iframe would still load a foreign page.
            navigationStartingCallback = new ComCallback(WebView2Api.IID_NavigationStarting,
                (IntPtr sender, IntPtr args) => onNavigationStarting(args, true));
            armed &= WebView2Api.Method<WebView2Api.AddEventDelegate>(webView, WebView2Api.WebView_AddNavigationStarting)(
                webView, navigationStartingCallback.Pointer, out _) == WebView2Api.S_OK;

            frameNavigationCallback = new ComCallback(WebView2Api.IID_NavigationStarting,
                (IntPtr sender, IntPtr args) => onNavigationStarting(args, false));
            armed &= WebView2Api.Method<WebView2Api.AddEventDelegate>(webView, WebView2Api.WebView_AddFrameNavigationStarting)(
                webView, frameNavigationCallback.Pointer, out _) == WebView2Api.S_OK;

            navigationCompletedCallback = new ComCallback(WebView2Api.IID_NavigationCompleted, (IntPtr sender, IntPtr args) =>
            {
                if (args == IntPtr.Zero)
                    return WebView2Api.S_OK;
                int completedIdHr = WebView2Api.Method<WebView2Api.GetULongDelegate>(
                    args, WebView2Api.NavCompletedArgs_GetNavigationId)(args, out ulong completedId);
                // What the browser says of the document on screen is noted
                // before anything below decides whether this completion
                // counts for the mod's page.
                if (completedIdHr == WebView2Api.S_OK)
                {
                    if (haveShownDocument && completedId == shownNavigationId)
                    {
                        WebView2Api.Method<WebView2Api.GetIntDelegate>(
                            args, WebView2Api.NavCompletedArgs_GetIsSuccess)(args, out int shownLoaded);
                        // A document that failed after it was shown is not
                        // one to move inside.
                        shownDocumentComplete = shownLoaded != 0;
                        haveShownDocument = shownLoaded != 0;
                    }
                    if (haveActiveNavigation && completedId == activeNavigationId)
                        activeNavigationOver = true;
                }
                // The navigation the overlay cancelled at its start for a
                // newer page of the mod ends here as cancelled. Nothing waits
                // for it.
                if (completedIdHr == WebView2Api.S_OK && haveReplacedNavigation
                    && completedId == replacedNavigationId)
                {
                    haveReplacedNavigation = false;
                    OverlayHost.LogDiagnostic("dropped the completion of navigation " + completedId
                        + ", which a newer page of the mod replaced.");
                    return WebView2Api.S_OK;
                }
                // A completion that arrives while we are still waiting for our
                // navigation to start belongs to the one it replaced. Taking
                // it would mark the page the mod is waiting for as loaded -
                // and flush the outbox into a document that is on its way out.
                // Its failures are not ours to report either: a superseded
                // navigation completes as cancelled. It can be what stood
                // in the way of a move inside the document, though.
                if (awaitingNavigationStart)
                {
                    // Noted when it is the document on screen that finished
                    // loading: should the mod's call be refused, that
                    // document stays and no other completion comes for it.
                    if (completedIdHr == WebView2Api.S_OK && haveActiveNavigation
                        && completedId == activeNavigationId && haveShownDocument
                        && shownDocumentComplete && completedId == shownNavigationId)
                    {
                        skippedCompletionId = completedId;
                        haveSkippedCompletion = true;
                    }
                    // Or a navigation the page had started from a loaded page
                    // ended without a document, and that page is still the
                    // one showing: the browser ends such a navigation when
                    // the mod names another address (measured). Noted like a
                    // refused redirect of it: should the mod's call be
                    // refused, or turn out to be a move inside the page, the
                    // page that navigation left from stays.
                    else if (completedIdHr == WebView2Api.S_OK && leftPageStanding(completedId))
                    {
                        WebView2Api.Method<WebView2Api.GetIntDelegate>(
                            args, WebView2Api.NavCompletedArgs_GetIsSuccess)(args, out int endedWell);
                        if (endedWell == 0 && endedWithoutDocument(args))
                        {
                            skippedKeepId = completedId;
                            haveSkippedKeep = true;
                            skippedKeepEnded = true;
                        }
                    }
                    reconcileSilentMove(false);
                    return WebView2Api.S_OK;
                }
                // And one that carries a navigation identity we did not adopt
                // is stale or was refused by the filter: the browser completes
                // a superseded navigation as cancelled AFTER its replacement
                // has started, past the guard above. Believing it would report
                // the old failure against the new page - or flush the outbox
                // on a stale success. If the id cannot be read, fall open to
                // the positional behaviour rather than strand the page.
                // A navigation the filter refused before it was adopted ends
                // here as cancelled. The refusal was reported, and nothing it
                // touched is waiting for this - checked before the identity
                // test below, which falls open while nothing was adopted.
                if (completedIdHr == WebView2Api.S_OK && haveRefusedNavigation
                    && completedId == refusedNavigationId)
                {
                    haveRefusedNavigation = false;
                    string refusedUri = refusedNavigationUri;
                    refusedNavigationUri = null;
                    // Unless the browser went there all the same. A refusal
                    // that holds leaves the source on the page that stayed
                    // (or on about:blank before the first page); only a
                    // navigation the browser committed despite the cancel
                    // puts the refused URI there.
                    if (refusedUri != null && readString(webView, WebView2Api.WebView_GetSource) == refusedUri)
                    {
                        WebView2Api.Method<WebView2Api.GetIntDelegate>(args, WebView2Api.NavCompletedArgs_GetIsSuccess)(
                            args, out int committed);
                        pageReplacedDespiteRefusal(refusedUri, committed != 0);
                        return WebView2Api.S_OK;
                    }
                    OverlayHost.LogDiagnostic("dropped the completion of navigation " + completedId
                        + ", which the filter refused.");
                    return WebView2Api.S_OK;
                }
                if (completedIdHr == WebView2Api.S_OK && haveActiveNavigation
                    && completedId != activeNavigationId)
                {
                    OverlayHost.LogDiagnostic("dropped a completion for superseded navigation "
                        + completedId + " (current is " + activeNavigationId + ").");
                    return WebView2Api.S_OK;
                }
                WebView2Api.Method<WebView2Api.GetIntDelegate>(args, WebView2Api.NavCompletedArgs_GetIsSuccess)(
                    args, out int success);
                // A navigation the page had started from a loaded page ended
                // without a document: an answer without content, for one.
                // The browser reported no document for it, so the page it
                // started from is still the one showing, and it is the page
                // again. Reporting "the page did not load" there named the
                // mod's page for a navigation that was not the mod's, and
                // left the overlay not loaded with its page on screen and
                // every send buffered until the next navigation.
                if (success == 0 && completedIdHr == WebView2Api.S_OK && leftPageStanding(completedId)
                    && endedWithoutDocument(args))
                {
                    keepPageAfterRefusedRedirect(completedId, true, true);
                    return WebView2Api.S_OK;
                }
                // The navigation in flight is over, and whatever it left on
                // screen is the page now: no redirect of it can come back.
                pageBeforeNavigation = null;
                if (success != 0)
                {
                    pageReady = true;
                    // Flush only when the document that actually loaded is the
                    // target the mod asked for. A redirect to a different -
                    // even allowed - origin must not receive data buffered for
                    // the original target.
                    if (currentDocumentIsTarget())
                    {
                        replayRetained();
                        flushOutbox();
                        // "The mod's own page is live", which is what a
                        // consumer means by loaded - not merely "a document
                        // finished", which a redirect elsewhere also is.
                        pageLoaded = true;
                        PageLoaded?.Invoke();
                    }
                    else
                    {
                        // What the mod sends on its own goes to its target and
                        // to nothing else. An answer is another matter: the
                        // document that is showing asked for it, from an
                        // origin the mod allowed, and the mod's handler has
                        // run by now. Dropping it gave that page a null at its
                        // own deadline for an action that had been carried
                        // out (the probe's redirect-answer mode).
                        serveDocumentElsewhere();
                    }
                }
                else
                {
                    // Say so. A navigation that fails outright - a file missing
                    // from a mapped folder, a host that will not answer - used
                    // to produce no output at all, so a typo in a page name
                    // looked exactly like a slow load: the overlay sat there
                    // with IsPageLoaded false and a quietly filling outbox, and
                    // nothing anywhere said why.
                    //
                    // Only a message. The target stays as it is, because it
                    // still is the target: the mod may fix the URL and try
                    // again, and everything buffered is still meant for
                    // whatever page it names. Retargeting or closing settles
                    // those promises, as it always did.
                    WebView2Api.Method<WebView2Api.GetIntDelegate>(
                        args, WebView2Api.NavCompletedArgs_GetWebErrorStatus)(args, out int status);
                    OverlayHost.LogWarning("the page did not load (" + (LogAddress.Of(pendingUrl) ?? "inline markup")
                        + "), web error status " + status
                        + (outbox.Count > 0 ? "; " + outbox.Count + " send(s) stay buffered for it" : "") + ".");
                }
                return WebView2Api.S_OK;
            });
            armed &= WebView2Api.Method<WebView2Api.AddEventDelegate>(webView, WebView2Api.WebView_AddNavigationCompleted)(
                webView, navigationCompletedCallback.Pointer, out _) == WebView2Api.S_OK;

            // Which navigation's document is on screen. The browser raises
            // this when a new document takes the place of the old one, and
            // not for a move inside a document.
            contentLoadingCallback = new ComCallback(WebView2Api.IID_ContentLoading, (IntPtr sender, IntPtr args) =>
            {
                if (args == IntPtr.Zero)
                    return WebView2Api.S_OK;
                bool known = WebView2Api.Method<WebView2Api.GetULongDelegate>(
                    args, WebView2Api.ContentLoadingArgs_GetNavigationId)(args, out ulong loadingId) == WebView2Api.S_OK;
                WebView2Api.Method<WebView2Api.GetIntDelegate>(
                    args, WebView2Api.ContentLoadingArgs_GetIsErrorPage)(args, out int errorPage);
                // The browser's own error page is not a document to move
                // inside: a navigation to its address loads the page anew.
                haveShownDocument = known && errorPage == 0;
                shownNavigationId = loadingId;
                shownDocumentComplete = false;
                return WebView2Api.S_OK;
            });
            armed &= WebView2Api.Method<WebView2Api.AddEventDelegate>(webView, WebView2Api.WebView_AddContentLoading)(
                webView, contentLoadingCallback.Pointer, out _) == WebView2Api.S_OK;

            // The one report the browser makes of a move inside a document.
            sourceChangedCallback = new ComCallback(WebView2Api.IID_SourceChanged, (IntPtr sender, IntPtr args) =>
            {
                if (args == IntPtr.Zero)
                    return WebView2Api.S_OK;
                WebView2Api.Method<WebView2Api.GetIntDelegate>(
                    args, WebView2Api.SourceChangedArgs_GetIsNewDocument)(args, out int newDocument);
                if (newDocument == 0)
                    reconcileSilentMove(false);
                return WebView2Api.S_OK;
            });
            armed &= WebView2Api.Method<WebView2Api.AddEventDelegate>(webView, WebView2Api.WebView_AddSourceChanged)(
                webView, sourceChangedCallback.Pointer, out _) == WebView2Api.S_OK;

            newWindowCallback = new ComCallback(WebView2Api.IID_NewWindowRequested, (IntPtr sender, IntPtr args) =>
            {
                if (args != IntPtr.Zero)
                    WebView2Api.Method<WebView2Api.PutBoolDelegate>(args, WebView2Api.NewWindowArgs_PutHandled)(args, 1);
                return WebView2Api.S_OK;
            });
            armed &= WebView2Api.Method<WebView2Api.AddEventDelegate>(webView, WebView2Api.WebView_AddNewWindowRequested)(
                webView, newWindowCallback.Pointer, out _) == WebView2Api.S_OK;

            permissionCallback = new ComCallback(WebView2Api.IID_PermissionRequested, (IntPtr sender, IntPtr args) =>
            {
                if (args != IntPtr.Zero)
                    WebView2Api.Method<WebView2Api.PutBoolDelegate>(args, WebView2Api.PermissionArgs_PutState)(
                        args, WebView2Api.PermissionStateDeny);
                return WebView2Api.S_OK;
            });
            armed &= WebView2Api.Method<WebView2Api.AddEventDelegate>(webView, WebView2Api.WebView_AddPermissionRequested)(
                webView, permissionCallback.Pointer, out _) == WebView2Api.S_OK;

            processFailedCallback = new ComCallback(WebView2Api.IID_ProcessFailed, (IntPtr sender, IntPtr args) =>
            {
                int kind = -1;
                if (args != IntPtr.Zero)
                    WebView2Api.Method<WebView2Api.GetIntDelegate>(args, WebView2Api.ProcessFailedArgs_GetKind)(
                        args, out kind);
                if (kind == WebView2Api.ProcessFailedKindBrowserExited)
                {
                    fail(OverlayFailure.RendererCrashed, "the browser process exited; the overlay is dead.");
                }
                else if (kind == WebView2Api.ProcessFailedKindRenderExited
                    || kind == WebView2Api.ProcessFailedKindRenderUnresponsive)
                {
                    // No document is on screen to move inside.
                    haveShownDocument = false;
                    shownDocumentComplete = false;
                    if (renderRecoveries < 2)
                    {
                        // A crashed or frozen renderer leaves a dead page;
                        // reloading the mod's content usually recovers.
                        // Bounded, so a page that kills its renderer on load
                        // cannot loop forever.
                        renderRecoveries++;
                        OverlayHost.LogWarning("the page's renderer failed (kind " + kind
                            + "); reloading (attempt " + renderRecoveries + ").");
                        // The scripts that were running in it are gone with it,
                        // and the reload starts a document that never saw them.
                        // Their callers are owed the "could not run" answer now
                        // rather than at Dispose. Settle only - the completions
                        // are still registered natively, and Settle is
                        // once-only, so a late one changes nothing.
                        foreach (ScriptCall pending in pendingScripts.ToArray())
                        {
                            if (pending.Settle())
                                answer(pending.Result, null);
                        }
                        if (!startPendingNavigation())
                        {
                            fail(OverlayFailure.RendererCrashed,
                                "the page's renderer failed and the reload was refused; the overlay is dead.");
                            return WebView2Api.S_OK;
                        }
                    }
                    else
                    {
                        // A handle that stays "Ready" over a permanently dead
                        // page would never hand the consumer to its fallback.
                        fail(OverlayFailure.RendererCrashed, "the page's renderer keeps failing; the overlay is dead.");
                    }
                }
                else
                {
                    OverlayHost.LogWarning("a browser subprocess failed (kind " + kind + ").");
                }
                return WebView2Api.S_OK;
            });
            armed &= WebView2Api.Method<WebView2Api.AddEventDelegate>(webView, WebView2Api.WebView_AddProcessFailed)(
                webView, processFailedCallback.Pointer, out _) == WebView2Api.S_OK;

            blockDownloads();

            return armed;
        }

        /// <summary>
        /// A page over a game has no business writing files to the player's
        /// disk, and a download bar over the game is never wanted - so unless
        /// the mod said <see cref="OverlayOptions.AllowDownloads"/>, every
        /// download is cancelled and its UI suppressed, with one warning
        /// naming the URL - one per download that reaches this handler, with
        /// no memory of earlier ones. Deliberately NOT folded into the armed check: a
        /// runtime from before 2021 has no download control at all, and an
        /// overlay on such a runtime should keep working as it always has -
        /// with browser-managed downloads and a log line saying so - rather
        /// than fail.
        /// </summary>
        private void blockDownloads()
        {
            if (options.AllowDownloads)
                return;
            Guid iid = WebView2Api.IID_WebView2_4;
            if (Marshal.QueryInterface(webView, ref iid, out IntPtr webView4) != WebView2Api.S_OK
                || webView4 == IntPtr.Zero)
            {
                OverlayHost.LogDiagnostic("this runtime has no download control; downloads stay browser-managed.");
                return;
            }
            try
            {
                downloadStartingCallback = new ComCallback(WebView2Api.IID_DownloadStarting, (IntPtr sender, IntPtr args) =>
                {
                    if (args == IntPtr.Zero)
                        return WebView2Api.S_OK;
                    // Fail closed: the refusal comes FIRST, so nothing a
                    // diagnostic read does - an E_FAIL, garbage out-pointer,
                    // anything - can let the download through by accident.
                    WebView2Api.Method<WebView2Api.PutBoolDelegate>(args, WebView2Api.DownloadArgs_PutCancel)(args, 1);
                    WebView2Api.Method<WebView2Api.PutBoolDelegate>(args, WebView2Api.DownloadArgs_PutHandled)(args, 1);
                    string url = null;
                    if (WebView2Api.Method<WebView2Api.GetPointerDelegate>(
                            args, WebView2Api.DownloadArgs_GetDownloadOperation)(args, out IntPtr operation) == WebView2Api.S_OK
                        && operation != IntPtr.Zero)
                    {
                        try
                        {
                            url = readString(operation, WebView2Api.DownloadOp_GetUri);
                        }
                        finally
                        {
                            Marshal.Release(operation);
                        }
                    }
                    OverlayHost.LogWarning("blocked a download" + (url == null ? "" : " from " + LogAddress.Of(url))
                        + "; set AllowDownloads if the mod really wants files.");
                    return WebView2Api.S_OK;
                });
                if (WebView2Api.Method<WebView2Api.AddEventDelegate>(webView4, WebView2Api.WebView2_4_AddDownloadStarting)(
                        webView4, downloadStartingCallback.Pointer, out _) != WebView2Api.S_OK)
                {
                    OverlayHost.LogWarning("could not take control of downloads; they stay browser-managed.");
                    downloadStartingCallback.Dispose();
                    downloadStartingCallback = null;
                }
            }
            finally
            {
                Marshal.Release(webView4);
            }
        }

        /// <summary>
        /// Parses OverlayOptions.AcceptCertificates. An entry the library will
        /// not act on fails the overlay (see
        /// <see cref="OverlayFailure.AcceptCertificatesInvalid"/>): the other
        /// readings - drop it, or take a bad pin for none - are the quiet ones,
        /// and this option is a trust decision.
        /// </summary>
        private bool prepareCertificateRules()
        {
            if (options.AcceptCertificates == null || options.AcceptCertificates.Length == 0)
                return true;
            // From the option alone, not from allowedOrigins as it stands: a
            // Navigate that happened to run before this would otherwise make
            // the same options valid or not depending on timing.
            var origins = new HashSet<string>(StringComparer.Ordinal);
            if (options.AllowedOrigins != null)
            {
                foreach (string entry in options.AllowedOrigins)
                {
                    string origin = entry == null ? null : originOf(entry);
                    if (origin != null)
                        origins.Add(origin);
                }
            }
            if (!CertificateRules.TryParse(options.AcceptCertificates, origins, out CertificateRules parsed, out string error))
            {
                fail(OverlayFailure.AcceptCertificatesInvalid, "overlay '" + title + "': " + error);
                return false;
            }
            certificateRules = parsed;
            if (parsed.Unpinned.Count > 0)
            {
                OverlayHost.LogWarning("overlay '" + title + "' accepts the certificate of "
                    + string.Join(", ", parsed.Unpinned) + " without a pin: anyone who can answer for "
                    + (parsed.Unpinned.Count == 1 ? "that authority" : "those authorities")
                    + " (a local process that takes the port over, or on a remote host anyone on the path)"
                    + " can pose as the server. Set AcceptedCertificate.Sha256.");
            }
            return true;
        }

        /// <summary>
        /// Lets the browser load a server whose certificate it cannot verify,
        /// for the authorities (and certificates) the mod named and nothing
        /// else. Not part of the armed check, like the download control: a
        /// runtime without the interface keeps working exactly as it did before
        /// the option existed, and the warning says why the page will not load.
        /// </summary>
        private void subscribeToCertificateErrors()
        {
            if (certificateRules == null || certificateRules.Count == 0)
                return;
            Guid iid = WebView2Api.IID_WebView2_14;
            IntPtr webView14 = IntPtr.Zero;
            if (OverlayHost.SimulateNoCertificateEvents
                || Marshal.QueryInterface(webView, ref iid, out webView14) != WebView2Api.S_OK
                || webView14 == IntPtr.Zero)
            {
                OverlayHost.LogWarning("overlay '" + title + "': this runtime cannot report certificate errors"
                    + " (no ICoreWebView2_14), so AcceptCertificates has no effect.");
                return;
            }
            try
            {
                certificateCallback = new ComCallback(WebView2Api.IID_ServerCertificateErrorDetected,
                    (IntPtr sender, IntPtr args) => onCertificateError(args));
                if (WebView2Api.Method<WebView2Api.AddEventDelegate>(
                        webView14, WebView2Api.WebView2_14_AddServerCertificateErrorDetected)(
                        webView14, certificateCallback.Pointer, out _) != WebView2Api.S_OK)
                {
                    OverlayHost.LogWarning("overlay '" + title + "': could not listen for certificate errors,"
                        + " so AcceptCertificates has no effect.");
                    certificateCallback.Dispose();
                    certificateCallback = null;
                }
            }
            finally
            {
                Marshal.Release(webView14);
            }
        }

        /// <summary>
        /// Answers one certificate error. Runs synchronously on the overlay
        /// thread, so there is no deferral to hold. The action is only ever
        /// set to "allow" when everything checks out; for an authority the mod
        /// named whose certificate is not the one it pinned it is set to
        /// "cancel", which also keeps the browser's own interstitial (with its
        /// "continue anyway") away from a page over the game. For any other
        /// server nothing is touched, so the default - the same one as without
        /// the option - applies. An exception leaves the default as well.
        /// </summary>
        private int onCertificateError(IntPtr args)
        {
            if (args == IntPtr.Zero || certificateRules == null)
                return WebView2Api.S_OK;
            string uri = readString(args, WebView2Api.CertErrorArgs_GetRequestUri);
            string key = CertificateRules.KeyOfRequest(uri);
            if (key == null || !certificateRules.Covers(key))
            {
                // One line per authority (or per shortened URI when there is
                // none), and a last line when the budget is used up.
                string seen = key ?? LogAddress.Of(uri) ?? "<unknown>";
                if (loggedUncoveredCertificates.Count < MaxUncoveredCertificateLines
                    && loggedUncoveredCertificates.Add(seen))
                {
                    OverlayHost.LogDiagnostic("overlay '" + title + "': certificate error for "
                        + seen + " is not covered by AcceptCertificates; left to the browser."
                        + (loggedUncoveredCertificates.Count == MaxUncoveredCertificateLines
                            ? " Further ones are not logged." : ""));
                }
                return WebView2Api.S_OK;
            }
            int status = -1;
            WebView2Api.Method<WebView2Api.GetIntDelegate>(
                args, WebView2Api.CertErrorArgs_GetErrorStatus)(args, out status);

            string fingerprint;
            bool allow = certificateRules.Accepts(key, () => readCertificateDer(args), out fingerprint);
            WebView2Api.Method<WebView2Api.PutBoolDelegate>(args, WebView2Api.CertErrorArgs_PutAction)(
                args, allow ? WebView2Api.CertificateActionAlwaysAllow : WebView2Api.CertificateActionCancel);
            if (allow)
            {
                OverlayHost.LogDiagnostic("overlay '" + title + "': accepted the certificate of " + key
                    + " (error status " + status + ")" + (fingerprint == null ? ", unpinned." : ", pinned."));
            }
            else if (warnedCertificates.Count < MaxCertificateWarnings
                && warnedCertificates.Add(key + "/" + fingerprint))
            {
                // Capped: a listed port that shows a new certificate to every
                // connection would otherwise log and grow the set without end.
                if (warnedCertificates.Count == MaxCertificateWarnings)
                    OverlayHost.LogWarning("overlay '" + title + "': further certificate refusals are not logged.");
                OverlayHost.LogWarning("overlay '" + title + "': refused the certificate of " + key
                    + (fingerprint == null
                        ? " (it could not be read to compare with the pin)."
                        : "; its SHA-256 fingerprint is " + fingerprint + ", which is not the pinned one."));
            }
            return WebView2Api.S_OK;
        }

        /// <summary>The DER bytes of the certificate the server presented, or null.</summary>
        private static byte[] readCertificateDer(IntPtr args)
        {
            if (WebView2Api.Method<WebView2Api.GetPointerDelegate>(
                    args, WebView2Api.CertErrorArgs_GetServerCertificate)(args, out IntPtr certificate) != WebView2Api.S_OK
                || certificate == IntPtr.Zero)
                return null;
            try
            {
                if (WebView2Api.Method<WebView2Api.GetPointerDelegate>(
                        certificate, WebView2Api.Certificate_ToPemEncoding)(certificate, out IntPtr text) != WebView2Api.S_OK
                    || text == IntPtr.Zero)
                    return null;
                string pem = Marshal.PtrToStringUni(text);
                Marshal.FreeCoTaskMem(text);
                return CertificateRules.DerFromPem(pem);
            }
            finally
            {
                Marshal.Release(certificate);
            }
        }

        private int onNavigationStarting(IntPtr args, bool topLevel)
        {
            if (args == IntPtr.Zero)
                return WebView2Api.S_OK;
            string uri = readString(args, WebView2Api.NavArgs_GetUri);
            // Whether this is the start the mod's own navigation is waiting
            // for. Any top-level start ends that wait, with one exception:
            // while markup is on its way, a start for another kind of address
            // is not it. The browser reports markup as a data: address or as
            // about:blank, so such a start is one the page being left made
            // itself, and the one that is owed is still to come.
            // Nor is a redirect of a navigation that was adopted before the
            // mod's call: it carries that navigation's identity, and the one
            // the mod asked for gets a new one.
            bool redirectOfAdopted = topLevel && haveActiveNavigation
                && WebView2Api.Method<WebView2Api.GetULongDelegate>(
                    args, WebView2Api.NavArgs_GetNavigationId)(args, out ulong startId) == WebView2Api.S_OK
                && startId == activeNavigationId;
            bool waited = topLevel && awaitingNavigationStart && !redirectOfAdopted
                && !(expectInlineNavigation && uri != null && !isInlineAddress(uri));
            // The mod's own as well: the start of a navigation whose wait a
            // later call ended early, when the browser rejected that call.
            bool own = waited || (topLevel && !awaitingNavigationStart && targetBeforeNavigation.HasValue);
            // A newer page of the mod waits behind this start. It takes this
            // navigation's place, and nothing below applies to a start that
            // was replaced.
            if (waited && targetQueued && handOverQueuedTarget(args, uri))
                return WebView2Api.S_OK;
            if (!isNavigationAllowed(uri, topLevel))
            {
                OverlayHost.LogWarning("blocked navigation to " + (LogAddress.Of(uri) ?? "<unknown>") + ".");
                WebView2Api.Method<WebView2Api.PutBoolDelegate>(args, WebView2Api.NavArgs_PutCancel)(args, 1);
                if (topLevel)
                {
                    // Read before anything below restores an identity: a
                    // navigation that was never adopted, or the redirect of
                    // the one that was.
                    bool haveRefusedId = WebView2Api.Method<WebView2Api.GetULongDelegate>(
                        args, WebView2Api.NavArgs_GetNavigationId)(args, out ulong refusedId) == WebView2Api.S_OK;
                    if (haveRefusedId && !(haveActiveNavigation && refusedId == activeNavigationId))
                    {
                        refusedNavigationId = refusedId;
                        refusedNavigationUri = uri;
                        haveRefusedNavigation = true;
                    }
                    // Only the mod's own navigation changes anything below. A
                    // navigation the page starts itself - a link,
                    // location.href - or a redirect of one already under way
                    // changed nothing the mod asked for: the target stays
                    // what it was, and a start the mod's own navigation still
                    // waits for stays owed. Forgetting the target there (up
                    // to 1.13.0) left the page on screen and running while
                    // ExecuteScript and Post were dropped as "not the mod's
                    // target document", a LoadHtml page's own messages were
                    // dropped as foreign, its reload was refused, and the next
                    // retarget counted as a first page (rows 300-312).
                    if (!own)
                    {
                        // Not while the mod's own start is owed: the page that
                        // redirect belongs to is being left, and what waits is
                        // for the page the mod named.
                        if (haveRefusedId && !awaitingNavigationStart)
                        {
                            keepPageAfterRefusedRedirect(refusedId);
                        }
                        else if (haveRefusedId && pageBeforeNavigation.HasValue
                            && refusedId == pageBeforeNavigation.Value.StartedId)
                        {
                            // Noted: should the mod's own call be refused as
                            // well, that page stays after all. Only a redirect
                            // of the navigation that page started: another
                            // refused start must not take its place here.
                            skippedKeepId = refusedId;
                            haveSkippedKeep = true;
                            skippedKeepEnded = false;
                        }
                        return WebView2Api.S_OK;
                    }
                    // The refused page had taken the place of a navigation
                    // whose start was owed (see targetQueued). A refused call
                    // changes nothing, so that navigation's page is the target
                    // again - and since its start was cancelled for the page
                    // refused here, it is started again.
                    if (haveEarlierTarget)
                    {
                        haveEarlierTarget = false;
                        returnToEarlierTarget();
                        keepNewestOfLatestOnly();
                        // Starting that navigation again is still the same
                        // wait as far as the document on screen goes: its
                        // completion, noted since, counts for a refusal of
                        // this start as well.
                        bool finished = haveSkippedCompletion;
                        bool startedAgain = handOverTarget();
                        haveSkippedCompletion = finished;
                        if (startedAgain)
                        {
                            OverlayHost.LogDiagnostic("overlay '" + title + "': the filter refused the page that had"
                                + " taken the place of a navigation at its start; that navigation is started again.");
                            return WebView2Api.S_OK;
                        }
                    }
                    // This navigation started and is over. The browser accepted
                    // the request - a URI with no origin to allow, or a host
                    // whose folder mapping failed - and only this filter turned
                    // it down, so nothing else will ever end the wait. Leaving
                    // it set would make the overlay ignore every completion
                    // that follows, silently, until some later navigation
                    // happened to clear it. The generation is NOT bumped: no
                    // document changed, so nothing owed to the page showing is
                    // stale.
                    awaitingNavigationStart = false;
                    // The page on screen is staying, so what belongs to it has
                    // to stay too - the same answer the browser's own refusal
                    // gets. Forgetting the target here would say "no page" of a
                    // window that is showing one: IsPageLoaded false, sends
                    // buffered into nothing, and the next LoadHtml counted as a
                    // first page rather than a retarget, so that buffer would
                    // then run into it. Only a first navigation has nothing to
                    // come back to.
                    TargetState? before = targetBeforeNavigation;
                    targetBeforeNavigation = null;
                    if (before.HasValue && before.Value.HandedOver)
                    {
                        int refusedEpoch = forgetBefore;
                        restoreTarget(before.Value);
                        keepNewestOfLatestOnly();
                        // The page this call would have left had a navigation
                        // of its own under way, and the filter refused a
                        // redirect of that one while the call was pending.
                        // Both are over, and the page they left from stays.
                        int keptOrder = -1;
                        if (haveSkippedKeep)
                        {
                            haveSkippedKeep = false;
                            keptOrder = keepPageAfterRefusedRedirect(skippedKeepId, false, skippedKeepEnded);
                        }
                        // Or that page finished loading while the call was
                        // pending. Its completion was not taken then, and no
                        // other comes. Only for the document that completion
                        // named, which is the one showing and the one of the
                        // navigation adopted last. After a page of the mod
                        // that did not load, an earlier document is still
                        // showing; it can share the origin of that page and is
                        // not that page, so what waits for the page is not
                        // for it.
                        bool finishedMeanwhile = haveSkippedCompletion && haveActiveNavigation
                            && activeNavigationId == skippedCompletionId && haveShownDocument
                            && shownNavigationId == skippedCompletionId && shownDocumentComplete;
                        haveSkippedCompletion = false;
                        if (!pageReady && finishedMeanwhile && !isTopLevelSrcdoc(uri))
                        {
                            pageReady = true;
                            if (currentDocumentIsTarget())
                            {
                                replayRetained();
                                flushOutbox();
                                pageLoaded = true;
                                PageLoaded?.Invoke();
                            }
                            else
                            {
                                serveDocumentElsewhere();
                            }
                        }
                        // What waited since the refused call is owed to the
                        // page that stays. Not for about:srcdoc, with or
                        // without a fragment, where the browser replaces that
                        // page all the same (rows 297 and 321).
                        else if (pageReady && pageLoaded && !isTopLevelSrcdoc(uri))
                            deliverAfterRefusal(refusedEpoch, keptOrder);
                        // A page that stays without being the mod's target
                        // still gets the answers it asked for, and nothing
                        // else: what the mod sent since is dropped, as a send
                        // made a moment later would be.
                        else if (pageReady && !isTopLevelSrcdoc(uri))
                            serveDocumentElsewhere();
                    }
                    else
                    {
                        forgetTarget();
                    }
                }
                return WebView2Api.S_OK;
            }

            // The document is about to change: sends must buffer until the new
            // page reports completion, or they would vanish into the old one.
            if (topLevel)
            {
                // The page on screen as it is before this navigation changes
                // the bookkeeping: if the filter refuses a redirect of the
                // navigation later, that page stays (see
                // keepPageAfterRefusedRedirect).
                var leaving = new PageBeforeNavigation
                {
                    PageLoaded = pageLoaded,
                    NavigationId = activeNavigationId,
                    HadNavigation = haveActiveNavigation,
                    FirstGeneration = documentFirstGeneration,
                    RetainOrder = retainOrder,
                };
                bool pageWasUp = pageReady;
                pageReady = false;
                pageLoaded = false;
                // The navigation we asked for has begun, so the next
                // completion belongs to it. Cleared here rather than at the
                // call, because only this event says the browser really took
                // it - and only for a navigation the filter above allowed. A
                // start the page made itself while the mod's own is owed
                // leaves the wait as it is.
                if (own)
                {
                    awaitingNavigationStart = false;
                    haveEarlierTarget = false;
                }
                // Adopt this navigation's identity. A server redirect fires
                // another Starting with the SAME id, so re-storing is
                // idempotent; a filter-cancelled Starting never reaches this
                // branch, which is exactly what lets its completion be
                // recognised as stale below.
                int idHr = WebView2Api.Method<WebView2Api.GetULongDelegate>(
                    args, WebView2Api.NavArgs_GetNavigationId)(args, out ulong startedId);
                bool redirect = idHr == WebView2Api.S_OK && haveActiveNavigation
                    && startedId == activeNavigationId;
                if (idHr == WebView2Api.S_OK)
                {
                    activeNavigationId = startedId;
                    haveActiveNavigation = true;
                    activeNavigationOver = false;
                }
                // Another navigation has started for real: the page a refused
                // redirect would have left standing is being left now.
                if (!redirect)
                {
                    haveSkippedKeep = false;
                    haveSkippedCompletion = false;
                }
                // A redirect keeps what its navigation's start recorded: the
                // page on screen has not changed since. A new navigation
                // records it only when the PAGE started it from a page that
                // had finished loading. The mod's own navigations keep their
                // rule - refused at a redirect, they are a page that did not
                // load, like any other failed load of the URL the mod asked
                // for - and a page still loading has nothing settled to go
                // back to.
                if (!redirect)
                {
                    leaving.StartedId = startedId;
                    pageBeforeNavigation = idHr == WebView2Api.S_OK && pageWasUp && !own
                        ? leaving : (PageBeforeNavigation?)null;
                }
                // A new top-level document supersedes the one that asked any
                // question still in flight; see the generation check below.
                documentGeneration++;
                documentFirstGeneration = documentGeneration;
                // The rest waits while the mod's own start is still owed: the
                // call that asked for it can yet be refused, and the page it
                // leaves is only left when that navigation starts.
                if (!awaitingNavigationStart)
                {
                    // Past the point of return: the old page is being left, so
                    // there is nothing to restore it to any more.
                    targetBeforeNavigation = null;
                    // And here, not at the call: the page being left is only
                    // left once the browser really starts going somewhere else.
                    if (forgetBefore != 0)
                    {
                        int epoch = forgetBefore;
                        forgetBefore = 0;
                        forgetPageStateBefore(epoch);
                    }
                    // A page of the mod is on its way. What was sent before
                    // any page was named goes to it, and counts as its own
                    // from here.
                    unaimedBelow = 0;
                }
            }
            return WebView2Api.S_OK;
        }

        /// <summary>
        /// The two addresses the browser reports for markup handed over with
        /// NavigateToString, depending on the runtime.
        /// </summary>
        private static bool isInlineAddress(string uri) =>
            uri == "about:blank" || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// What the page on screen was when the page itself started the
        /// navigation now in flight. Null for the mod's own navigations, for
        /// one started while the page was still loading, and once the
        /// navigation is over.
        /// </summary>
        private struct PageBeforeNavigation
        {
            public ulong StartedId;
            public bool PageLoaded;
            public ulong NavigationId;
            public bool HadNavigation;
            public int FirstGeneration;
            // The last retained value set before that navigation started.
            public int RetainOrder;
        }

        private PageBeforeNavigation? pageBeforeNavigation;

        /// <summary>
        /// The status the browser gave every navigation that was seen to end
        /// without a document. A second test beside leftPageStanding: the
        /// navigations that ended on the browser's error page carried
        /// another status in the runs (0), so a build of the browser that
        /// reported that page only after the completion would still not be
        /// taken for a page that stays.
        /// </summary>
        private static bool endedWithoutDocument(IntPtr completedArgs)
        {
            WebView2Api.Method<WebView2Api.GetIntDelegate>(
                completedArgs, WebView2Api.NavCompletedArgs_GetWebErrorStatus)(completedArgs, out int status);
            return status == WebView2Api.WebErrorStatus_ConnectionAborted;
        }

        /// <summary>
        /// The navigation that ended is the one the page started from a page
        /// that had finished loading, and the browser has reported no
        /// document for it: the document showing is still the one that
        /// navigation started from. (The browser reports its own error page
        /// as a document before the navigation ends, so a navigation that
        /// ends on that page is not one of these.)
        /// </summary>
        private bool leftPageStanding(ulong endedId) =>
            haveActiveNavigation && endedId == activeNavigationId && pageBeforeNavigation.HasValue
            && pageBeforeNavigation.Value.StartedId == endedId && pageBeforeNavigation.Value.HadNavigation
            && haveShownDocument && shownNavigationId == pageBeforeNavigation.Value.NavigationId
            && shownNavigationId != endedId;

        // The document on screen as the browser reports it: ContentLoading
        // names the navigation whose document is showing, NavigationCompleted
        // says that it is done. Kept apart from pageReady and pageLoaded,
        // which say what the mod may assume of its target, and which a call
        // of the mod takes away before anything on screen has changed. A
        // document that failed, the browser's error page and the page of a
        // renderer that is gone are not known here.
        private ulong shownNavigationId;
        private bool haveShownDocument;
        private bool shownDocumentComplete;
        // The navigation adopted last has ended: completed, failed or
        // cancelled.
        private bool activeNavigationOver;
        // The filter refused a redirect of the page's own navigation while
        // the mod's start was owed, so the page it left from was not
        // restored then (see keepPageAfterRefusedRedirect).
        private ulong skippedKeepId;
        private bool haveSkippedKeep;
        // The note is for a navigation of the page's own that ended without
        // a document while the mod's start was owed, not for a refused
        // redirect.
        private bool skippedKeepEnded;
        // The document on screen finished loading while the mod's start was
        // owed, so that completion was not taken (see the refusal of the
        // mod's own navigation).
        private ulong skippedCompletionId;
        private bool haveSkippedCompletion;

        /// <summary>
        /// Whether a navigation that has started can still put another
        /// document on screen: it was adopted, has not ended, and its
        /// document is not the one showing.
        /// </summary>
        private bool navigationInFlight() => haveActiveNavigation && !activeNavigationOver
            && !(haveShownDocument && shownNavigationId == activeNavigationId);

        /// <summary>
        /// Whether the document on screen is known and nothing that has
        /// started can still replace it. It may still be loading.
        /// </summary>
        private bool shownDocumentStays() => haveShownDocument && !navigationInFlight();

        /// <summary>
        /// Whether the document on screen is an earlier one than the
        /// navigation adopted last would have brought: that navigation is
        /// over and the document showing is not its own. So after a page that
        /// did not load, after a redirect of it that the filter refused, and
        /// after a navigation that ended without a document.
        /// </summary>
        private bool showsEarlierDocument() => haveShownDocument && haveActiveNavigation
            && activeNavigationOver && shownNavigationId != activeNavigationId;

        /// <summary>
        /// An address with a fragment has gone to the browser while the
        /// document on screen could not be relied on to stay. The browser may
        /// still answer it with a move inside that document, which starts
        /// nothing. The timer looks again when the grace runs out.
        /// </summary>
        private void watchForSilentMove()
        {
            if (pendingHtml == null && pendingUrl != null && pendingUrl.IndexOf('#') >= 0)
                armQueueTimer();
        }

        /// <summary>
        /// A start is owed for an address with a fragment, and the document
        /// on screen has exactly that address and stays. Then the browser
        /// moved inside the document for the mod's call, or had nothing to
        /// do, and no start will come. Asked when the browser reports a move
        /// inside a document, when a navigation ends while the start is
        /// owed, and when the grace runs out.
        /// </summary>
        private void reconcileSilentMove(bool overdue)
        {
            if (!awaitingNavigationStart || targetQueued || webView == IntPtr.Zero
                || closed || state == CreationState.Failed
                || pendingHtml != null || pendingUrl == null || pendingUrl.IndexOf('#') < 0
                || !shownDocumentStays())
                return;
            string shown = readString(webView, WebView2Api.WebView_GetSource);
            if (shown == null || !sameAddress(shown, pendingUrl))
                return;
            if (overdue)
                OverlayHost.LogWarning("overlay '" + title + "': the browser reported no start of a navigation within "
                    + (StartGraceMilliseconds / 1000) + " s; the document that is showing has the address the mod named.");
            else
                OverlayHost.LogDiagnostic("overlay '" + title + "': the browser moved inside the document that is"
                    + " showing for the page the mod named; no navigation starts for that.");
            settleOnShownDocument();
        }

        /// <summary>
        /// The filter refused a redirect of a navigation the page started -
        /// a link, location.href to a URL whose server answers with a
        /// redirect to an origin nobody allowed. The navigation had already
        /// started, so the overlay had called the page not loaded, buffered
        /// every send and moved the generation on. But a refused redirect
        /// never replaces the document: the page it started from stays on
        /// screen and keeps running (measured), and the mod's target never
        /// changed. So that page is the loaded target again, exactly as when
        /// the filter refuses the navigation at its start: what was sent
        /// while the redirect was pending goes to it now, an answer to a
        /// question it asked before is still its own, and the cancelled
        /// navigation's completion is the stale one - not "the page did not
        /// load" about a page that is showing. Before this the overlay called
        /// the page not loaded until its next load, and up to 1.13.0 it also
        /// forgot its target there (rows 309, 313-318).
        ///
        /// The same holds for a navigation of the page's own that ended
        /// without a document (ended): the browser reported none for it, so
        /// the page it started from is still the one showing.
        ///
        /// Returns the order of the last retained value that page has, for
        /// a caller that delivers itself, or -1 when no page was kept.
        /// </summary>
        private int keepPageAfterRefusedRedirect(ulong refusedId, bool deliver = true, bool ended = false)
        {
            if (!pageBeforeNavigation.HasValue || !haveActiveNavigation)
                return -1;
            PageBeforeNavigation page = pageBeforeNavigation.Value;
            // Only a redirect of the navigation in flight: any other refused
            // Starting is a navigation of its own that never started, and
            // the one in flight goes on.
            if (refusedId != page.StartedId || refusedId != activeNavigationId)
                return -1;
            pageBeforeNavigation = null;
            activeNavigationId = page.NavigationId;
            haveActiveNavigation = page.HadNavigation;
            // That navigation loaded the page that stays; it is long over.
            activeNavigationOver = true;
            documentFirstGeneration = page.FirstGeneration;
            pageReady = true;
            pageLoaded = page.PageLoaded;
            OverlayHost.LogDiagnostic(ended
                ? "a navigation the page had started ended without a document;"
                    + " the page it started from stays and is still the page."
                : "the filter refused a redirect of the page's own navigation;"
                    + " the page it started from stays and is still the page.");
            // No PageLoaded and no replay: the page never left, so it has
            // everything it had - only what waited since the start is owed.
            // To a page that is not the mod's target that is the answers it
            // asked for and nothing else. Not when the caller delivers
            // itself, after a refused call of the mod.
            if (!deliver)
                return page.RetainOrder;
            if (pageLoaded)
            {
                // Values the mod retained since that navigation started were
                // only remembered, the page not being ready. They are owed
                // as well, and go first, as on a load.
                foreach (RetainedValue value in retained.ToArray())
                {
                    if (value.Order > page.RetainOrder)
                        PostMessageToPage(ChannelProtocol.Message(value.Channel, value.Payload), null);
                }
                flushOutbox();
            }
            else
            {
                serveDocumentElsewhere();
            }
            return page.RetainOrder;
        }

        /// <summary>
        /// A document that is not the mod's target is showing and stays. It
        /// gets the answers it asked for; what else waits is dropped and its
        /// callers are told, as when a load ends on such a document.
        /// </summary>
        private void serveDocumentElsewhere()
        {
            deliverAnswersToAsker();
            if (outbox.Count == 0)
                return;
            OverlayHost.LogWarning("dropped " + outbox.Count
                + " buffered send(s); the page ended up somewhere else than the mod's target.");
            clearOutbox();
        }

        /// <summary>
        /// The mod named another page and then, before that navigation had
        /// started, an address inside the document that is still showing.
        /// Or it named an address inside a document that was not its page
        /// until then (see Navigate). Nothing starts and nothing completes
        /// for that, so any wait ends here and the document is the page, as
        /// loaded as the browser has reported it. What the mod sent before
        /// its last call went with the pages it left; what it sent since is
        /// delivered.
        /// PageLoaded is raised as for any page named last: the calls took
        /// IsPageLoaded away, and a mod that waits for the event to set its
        /// page up would otherwise wait for good.
        /// </summary>
        private void settleOnShownDocument()
        {
            targetBeforeNavigation = null;
            awaitingNavigationStart = false;
            // No markup is on its way any more either: a start of the
            // markup the mod named before would be one nobody asked for.
            expectInlineNavigation = false;
            haveEarlierTarget = false;
            // A navigation of the page's own that was noted while the start
            // was owed (a redirect of it the filter refused, or its end
            // without a document) is over as well, and the page it left from
            // is the document that stays. What that page asked before the
            // navigation is still its own.
            if (haveSkippedKeep)
            {
                haveSkippedKeep = false;
                keepPageAfterRefusedRedirect(skippedKeepId, false, skippedKeepEnded);
            }
            haveSkippedCompletion = false;
            int mark = forgetBefore;
            forgetBefore = 0;
            if (mark != 0)
                forgetPageStateBefore(mark);
            // From what the browser reported of the document, not from what
            // was noted when the mod went away: its completion can have come
            // since, while a start was owed, and was not taken then.
            pageReady = shownDocumentStays() && shownDocumentComplete;
            if (!pageReady)
            {
                // A document that is still loading says itself when it is
                // done, and that completion is the one to take from here.
                if (haveShownDocument)
                {
                    activeNavigationId = shownNavigationId;
                    haveActiveNavigation = true;
                    activeNavigationOver = false;
                }
                return;
            }
            // The document that stays is the page from here on, and its
            // navigation is the one the bookkeeping goes by. A navigation
            // adopted since, which ended without that document, is over: a
            // late report of it is not this page's, and a navigation this
            // page starts next leaves from this document.
            activeNavigationId = shownNavigationId;
            haveActiveNavigation = true;
            activeNavigationOver = true;
            pageLoaded = true;
            replayRetained();
            flushOutbox();
            PageLoaded?.Invoke();
        }

        /// <summary>
        /// After a refused call no page is being left, and two sends of one
        /// LatestOnly channel can wait: one from before the call and one from
        /// after it. The newer one is the one worth keeping.
        /// </summary>
        private void keepNewestOfLatestOnly()
        {
            HashSet<string> seen = null;
            for (int i = outbox.Count - 1; i >= 0; i--)
            {
                string channel = outbox[i].LatestChannel;
                if (channel == null)
                    continue;
                if (seen == null)
                    seen = new HashSet<string>(StringComparer.Ordinal);
                if (!seen.Add(channel))
                    outbox.RemoveAt(i);
            }
        }

        /// <summary>
        /// A top-level about:srcdoc, with or without a fragment: the one
        /// address for which the browser replaces the page although the filter
        /// refused the navigation.
        /// </summary>
        private static bool isTopLevelSrcdoc(string uri) =>
            uri == "about:srcdoc" || (uri != null && uri.StartsWith("about:srcdoc#", StringComparison.Ordinal));

        /// <summary>
        /// The filter refused a top-level navigation, and the browser replaced
        /// the page anyway: a top-level about:srcdoc, which it answers with its
        /// own error page whatever the handler says (measured; no other URL
        /// does it). The page the overlay was showing has unloaded, so the
        /// overlay is not loaded: sends and scripts wait, as for any page that
        /// did not load, instead of being dropped as "not the mod's target
        /// document" while IsPageLoaded said true (row 297). The target is
        /// left as it was, so the mod's next Navigate or LoadHtml is the same
        /// reload or retarget it would be after a failed load (rows 321-326).
        /// Nothing is shown again by itself, as after any failed load.
        ///
        /// The generation does not move: nothing reaches the page while it
        /// is not ready, and the navigation that brings the next page moves
        /// it before anything is flushed.
        /// </summary>
        private void pageReplacedDespiteRefusal(string uri, bool loaded)
        {
            pageReady = false;
            pageLoaded = false;
            // A navigation the page had under way left with it: nothing a
            // refused redirect of it could bring back is still there.
            pageBeforeNavigation = null;
            OverlayHost.LogWarning("the browser replaced the page with "
                + (loaded ? LogAddress.Of(uri) : "its error page for " + LogAddress.Of(uri))
                + " although the filter refused that navigation; the page is not loaded until the mod shows it again"
                + (outbox.Count > 0 ? "; " + outbox.Count + " send(s) stay buffered for it" : "") + ".");
        }

        /// <summary>
        /// Whether the top-level document currently shown is the one the mod
        /// last targeted: for LoadHtml the inline page (about:blank or its
        /// data: form), for Navigate a document on the same origin as the URL.
        /// The check runs against the live source, so buffered and direct
        /// sends both stay bound to the mod's own target.
        /// </summary>
        private bool currentDocumentIsTarget()
        {
            string source = readString(webView, WebView2Api.WebView_GetSource);
            if (source == null)
                return false;
            if (htmlLoaded)
                return source == "about:blank" || source.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
            if (pendingUrl == null)
                return false;
            string expected = originOf(pendingUrl);
            string actual = originOf(source);
            return expected != null && expected == actual;
        }

        /// <summary>
        /// Whether a generation belongs to the document now showing: the one
        /// it began with, or a later one taken by a navigation that started
        /// from it and was refused at a redirect.
        /// </summary>
        private bool isCurrentDocument(int generation) =>
            generation >= documentFirstGeneration && generation <= documentGeneration;

        private static string readString(IntPtr comObject, int slot)
        {
            WebView2Api.Method<WebView2Api.GetPointerDelegate>(comObject, slot)(comObject, out IntPtr text);
            if (text == IntPtr.Zero)
                return null;
            string value = Marshal.PtrToStringUni(text);
            Marshal.FreeCoTaskMem(text);
            return value;
        }

        private void allowOrigin(string uriOrOrigin)
        {
            string origin = originOf(uriOrOrigin);
            if (origin != null)
                allowedOrigins.Add(origin);
        }

        /// <summary>
        /// NavigateToString is implemented by the browser as a navigation to a
        /// data: URI (measured in game: the filter blocked it and LoadHtml
        /// pages stayed white). That exact navigation is allowed once per
        /// LoadHtml via a one-shot bound to the top level - a frame must
        /// neither consume nor use it. Runtimes that report the inline page as
        /// about:blank disarm the one-shot there instead.
        ///
        /// A FRAME may always go to about:blank and about:srcdoc. Neither
        /// loads anything - the document is empty or is the parent's own
        /// srcdoc markup - and it takes the origin of the document that
        /// navigated the frame, which is already running here. The browser
        /// starts an about:blank navigation for every iframe inserted without
        /// a URL; refusing it warned once per such frame on every page but a
        /// LoadHtml one, kept a frame emptied with src = 'about:blank' on its
        /// old page there, and left a srcdoc frame blank on every page (rows
        /// 288-299). The top level keeps the old rule: about:blank there
        /// would replace the mod's own page.
        /// </summary>
        private bool isNavigationAllowed(string uri, bool topLevel)
        {
            if (uri == null)
                return false;
            if (uri == "about:blank")
            {
                if (topLevel && htmlLoaded)
                    expectInlineNavigation = false;
                return htmlLoaded || !topLevel;
            }
            if (!topLevel && uri == "about:srcdoc")
                return true;
            if (topLevel && expectInlineNavigation && uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                expectInlineNavigation = false;
                return true;
            }
            string origin = originOf(uri);
            if (origin == null)
                return false;
            // A host the mod wanted served from disk, whose mapping is not in
            // place: this would fetch whatever the name resolves to on the
            // network, under an origin the mod believes is its own folder.
            if (unmappedOrigins.Contains(origin))
                return false;
            return allowedOrigins.Contains(origin);
        }

        /// <summary>
        /// Messages from the mod's own inline page report about:blank or its
        /// data: URI as their source, depending on the runtime. Both are only
        /// reachable through LoadHtml (navigation there is blocked otherwise),
        /// so while inline HTML is loaded they are the mod's own content.
        /// </summary>
        private bool isMessageAllowed(string source)
        {
            if (source == null)
                return false;
            if (htmlLoaded
                && (source == "about:blank" || source.StartsWith("data:", StringComparison.OrdinalIgnoreCase)))
                return true;
            string origin = originOf(source);
            return origin != null && allowedOrigins.Contains(origin);
        }

        /// <summary>
        /// Only http/https with a real host produce an origin. Everything else
        /// (data:, javascript:, file:, about:) returns null and is therefore
        /// never allowed - authority-less schemes would otherwise all collapse
        /// onto the same empty string and trust each other.
        /// </summary>
        private static string originOf(string uri)
        {
            try
            {
                var parsed = new Uri(uri, UriKind.Absolute);
                if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
                    return null;
                if (string.IsNullOrEmpty(parsed.Host))
                    return null;
                return HostSpelling.Origin(parsed);
            }
            catch
            {
                return null;
            }
        }

        private bool onKey(int virtualKey)
        {
            if (options.CloseKeys != null && Array.IndexOf(options.CloseKeys, virtualKey) >= 0)
            {
                Hide();
                return true;
            }

            KeyPressed?.Invoke(virtualKey);
            return false;
        }

        public void Navigate(string url)
        {
            if (string.IsNullOrEmpty(url))
                return;
            // A page that still waits behind an overdue start goes to the
            // browser first, so that this call finds no stale wait.
            if (targetQueued && !startIsOwed())
                handOverOverdueTarget();
            TargetState previous = captureTarget();
            // Asked before the target changes below, for the move inside a
            // document further down.
            bool shownWasTarget = webView != IntPtr.Zero && currentDocumentIsTarget();
            // Retargeting means the target CHANGED, not merely that there was
            // one. Asking for the page already showing is a reload, and a
            // reload keeps the state the mod set up for that page - which is
            // what happens when the page reloads itself. Two routes to the
            // same visible outcome must not end up in different states.
            // Counted from the first page the mod names, not from the first
            // one the browser was given: what the mod sent for a page it then
            // replaced is not for the page that loads, whether the browser
            // was up at the time or not.
            bool named = previous.Url != null || previous.Html != null;
            bool retargeting = named
                && !(previous.Html == null && string.Equals(previous.Url, url, StringComparison.Ordinal));
            if (!named)
                beginFirstTarget();
            pendingUrl = url;
            pendingHtml = null;
            htmlLoaded = false;
            // The mod asked for this page, so its origin becomes trusted.
            allowOrigin(url);
            if (webView == IntPtr.Zero)
            {
                // Only recorded for now, so nothing can be rejected yet. The
                // mark is acted on when the first navigation starts, and a
                // page the browser or the filter then refuses takes the mark
                // with it.
                if (retargeting)
                    forgetBefore = ++targetEpoch;
                return;
            }
            if (startIsOwed())
            {
                // Not to the browser yet, see targetQueued. The same page
                // again changes nothing: it is on its way already.
                if (retargeting)
                    queueTarget(previous);
                return;
            }
            targetQueued = false;
            haveEarlierTarget = false;
            if (movesInsideDocument(url))
            {
                // A move inside the document that is showing. The browser
                // starts no navigation for it (the probe's quick-targets mode
                // saw none), so no start is owed and the page keeps what it
                // has. Arming the wait here left the overlay without a loaded
                // page until its next real navigation. A document that is
                // still loading says itself when it is done. Should a browser
                // load the page anew after all, that start counts as one the
                // page made itself and ends in PageLoaded like any other.
                if (!checkNavigationResult(WebView2Api.Method<WebView2Api.StringDelegate>(
                    webView, WebView2Api.WebView_Navigate)(webView, url), "Navigate"))
                {
                    restoreTarget(previous);
                    return;
                }
                targetHandedToBrowser = true;
                expectInlineNavigation = false;
                // Nothing more while the document is the page named before
                // this call: loaded, it keeps what it has, and still
                // loading, it says itself when it is done. In three cases
                // the call names a new page instead: a start that is overdue
                // is not waited for any longer; the document is on another
                // origin than the page named before; or it is an earlier
                // document that is still showing because the page named
                // before did not load. The origin alone does not tell the
                // last case, so the navigation the document came from
                // decides. What was kept for the old target is not for the
                // document, and no load will come to say that it is live.
                if (awaitingNavigationStart || !shownWasTarget || (!pageLoaded && showsEarlierDocument()))
                {
                    forgetBefore = ++targetEpoch;
                    settleOnShownDocument();
                }
                return;
            }
            expectStart(false);
            if (!checkNavigationResult(WebView2Api.Method<WebView2Api.StringDelegate>(
                webView, WebView2Api.WebView_Navigate)(webView, url), "Navigate"))
            {
                restoreTarget(previous);
                return;
            }
            targetHandedToBrowser = true;
            targetBeforeNavigation = previous;
            // Not yet: the browser has taken the request, but the filter below
            // can still refuse it - and then this page stays on screen with
            // the state that belongs to it. What is buffered and remembered is
            // dropped when the new navigation actually STARTS, which is the
            // moment the old page is really being left. Choosing the FIRST
            // page is not that: a mod that sets its state up before naming a
            // page should keep it, which is the order the state is worth
            // having in. A call that is not a retarget leaves an earlier
            // one's mark alone: that page has still to be left.
            if (retargeting)
                forgetBefore = ++targetEpoch;
            watchForSilentMove();
        }

        /// <summary>
        /// Whether a Navigate to that address only moves inside the document
        /// the browser is showing: an http or https address, the same as the
        /// one showing up to the fragment, with a fragment of its own, and a
        /// document that stays. While a navigation that has started can
        /// still replace the document, or while the document is not known,
        /// the address goes to the browser like any other and the browser's
        /// reports say what became of it (see reconcileSilentMove).
        /// </summary>
        private bool movesInsideDocument(string url)
        {
            if (url == null || url.IndexOf('#') < 0 || !shownDocumentStays())
                return false;
            string shown = readString(webView, WebView2Api.WebView_GetSource);
            return Uri.TryCreate(url, UriKind.Absolute, out Uri wanted)
                && Uri.TryCreate(shown, UriKind.Absolute, out Uri current)
                && (wanted.Scheme == Uri.UriSchemeHttp || wanted.Scheme == Uri.UriSchemeHttps)
                && string.Equals(wanted.GetLeftPart(UriPartial.Query), current.GetLeftPart(UriPartial.Query),
                    StringComparison.Ordinal);
        }

        /// <summary>
        /// The mod names its first page. What was accepted up to here was
        /// sent before any page was named, and the epoch that starts here
        /// tells it from what follows (see unaimedBelow).
        /// </summary>
        private void beginFirstTarget()
        {
            unaimedBelow = ++targetEpoch;
        }

        /// <summary>
        /// A synchronously rejected navigation (invalid URL, inline HTML over
        /// the 2 MB limit) never produces NavigationCompleted. Nothing
        /// happened, so nothing here changes: the buffered sends and the
        /// retained state stay with whatever page is - or becomes - the
        /// target. Dropping them used to look tidy, but the page they were
        /// meant for is either still on screen or still to be named, and a mod
        /// left believing its configuration is up while the page runs on its
        /// defaults is exactly the silent loss Retain exists to prevent.
        /// </summary>
        private bool checkNavigationResult(int hr, string what)
        {
            if (hr == WebView2Api.S_OK)
                return true;
            OverlayHost.LogWarning("" + what + " was rejected, hr=0x" + hr.ToString("X8")
                + "; the page will not change"
                + (outbox.Count > 0 ? " (" + outbox.Count + " buffered send(s) still waiting)" : "") + ".");
            return false;
        }

        /// <summary>
        /// What the mod currently points the overlay at. A rejected navigation
        /// leaves the old document on screen, so the bookkeeping has to go back
        /// with it - otherwise the overlay would consider a page that never
        /// loaded its target, and report "not loaded" for the rest of its life
        /// while buffering every send into nothing.
        /// </summary>
        private struct TargetState
        {
            public string Url;
            public string Html;
            public bool HtmlLoaded;
            public bool ExpectInline;
            public bool PageReady;
            public bool PageLoaded;
            public bool HandedOver;
            public int ForgetBefore;
        }

        /// <summary>
        /// What the overlay was pointed at before the navigation now in
        /// flight. The origin filter can refuse that navigation AFTER the
        /// browser accepted the request, and then the page already on screen
        /// stays there - so its state has to come back, exactly as it does
        /// when the browser refuses the request outright. Null when nothing is
        /// in flight, or when the refused navigation was the first one and
        /// there is nothing to come back to.
        /// </summary>
        private TargetState? targetBeforeNavigation;

        private TargetState captureTarget() => new TargetState
        {
            Url = pendingUrl,
            Html = pendingHtml,
            HtmlLoaded = htmlLoaded,
            ExpectInline = expectInlineNavigation,
            PageReady = pageReady,
            PageLoaded = pageLoaded,
            HandedOver = targetHandedToBrowser,
            ForgetBefore = forgetBefore,
        };

        private void restoreTarget(TargetState previous)
        {
            // The refused navigation will never start, so the overlay must not
            // go on ignoring completions while it waits for one - nor throw
            // away what belongs to the page that is staying.
            awaitingNavigationStart = false;
            forgetBefore = previous.ForgetBefore;
            pendingUrl = previous.Url;
            pendingHtml = previous.Html;
            htmlLoaded = previous.HtmlLoaded;
            expectInlineNavigation = previous.ExpectInline;
            pageReady = previous.PageReady;
            pageLoaded = previous.PageLoaded;
            targetHandedToBrowser = previous.HandedOver;
        }

        /// <summary>Shows markup directly, so a mod needs no web server at all.</summary>
        public void LoadHtml(string html)
        {
            if (html == null)
                return;
            if (targetQueued && !startIsOwed())
                handOverOverdueTarget();
            TargetState previous = captureTarget();
            // Same rule as Navigate: identical markup is a reload of the page
            // already showing, not a move away from it.
            bool named = previous.Url != null || previous.Html != null;
            bool retargeting = named
                && !(previous.Url == null && string.Equals(previous.Html, html, StringComparison.Ordinal));
            if (!named)
                beginFirstTarget();
            pendingHtml = html;
            pendingUrl = null;
            htmlLoaded = true;
            if (webView == IntPtr.Zero)
            {
                if (retargeting)
                    forgetBefore = ++targetEpoch;
                return;
            }
            if (startIsOwed())
            {
                if (retargeting)
                    queueTarget(previous);
                return;
            }
            targetQueued = false;
            haveEarlierTarget = false;
            expectStart(true);
            if (!checkNavigationResult(WebView2Api.Method<WebView2Api.StringDelegate>(
                webView, WebView2Api.WebView_NavigateToString)(webView, html), "LoadHtml"))
            {
                restoreTarget(previous);
                return;
            }
            targetHandedToBrowser = true;
            targetBeforeNavigation = previous;
            if (retargeting)
                forgetBefore = ++targetEpoch;
        }

        /// <summary>
        /// Takes anything that is a channel envelope; everything else is left
        /// alone, so a page that never heard of channels keeps talking to
        /// <see cref="MessageReceived"/> exactly as before.
        /// </summary>
        private bool routeChannelMessage(string message)
        {
            if (!ChannelProtocol.TryParse(message, out string kind, out string channel, out string payload, out int id))
                return false;

            // The library's own channels are handled here and never surface as
            // consumer traffic - the whole prefix, not just the names that
            // exist today, because the README promises the prefix and a future
            // internal channel must not start leaking into mods.
            bool reserved = channel.StartsWith(ChannelProtocol.ReservedPrefix, StringComparison.Ordinal);

            if (kind == ChannelProtocol.KindMessage)
            {
                if (!reserved)
                    ChannelMessage?.Invoke(channel, payload);
                else if (channel == ChannelProtocol.ShapeChannel)
                    applyShapeFromPage(payload);
                else if (channel == ChannelProtocol.DiagChannel)
                    OverlayHost.LogPageDiagnostic(title, payload);
                else if (channel == ChannelProtocol.DragChannel)
                    beginDragFromPage(payload, 0);
                return true;
            }

            if (kind == ChannelProtocol.KindAnswer)
            {
                // An answer on another channel is not this question's: the
                // request stays open for the right one, or its deadline.
                if (pendingRequests.TryGetValue(id, out PendingRequest waiting)
                    && string.Equals(waiting.Channel, channel, StringComparison.Ordinal))
                {
                    pendingRequests.Remove(id);
                    stopRequestTimerIfIdle();
                    answer(waiting.Answer, payload);
                }
                return true;
            }

            // A question from the page. Answering exactly once matters on this
            // side too: the page is holding a promise open.
            int answered = 0;
            if (reserved && channel == ChannelProtocol.DragChannel)
            {
                // The one internal question: answered when the gesture ends.
                beginDragFromPage(payload, id);
                return true;
            }
            if (reserved)
            {
                // No other internal channel answers questions; say so at once
                // rather than let the page wait out its own timeout. Bound to
                // the document that asked, like every answer to the page: the
                // next one numbers its questions from 1 again.
                int askedBy = documentGeneration;
                OverlayHost.Post(() =>
                    PostMessageToPage(ChannelProtocol.Answer(channel, null, id), null, 0, askedBy));
                return true;
            }
            // Which document is asking. The page numbers its questions from 1
            // again in every new document, and matches an answer on that
            // number alone - so an answer the mod takes its time over would
            // otherwise resolve whatever question the NEXT document happens to
            // have given the same number. A deferred reply is the ordinary
            // case, not an exotic one: with main-thread dispatch it already
            // crosses a frame.
            int asked = documentGeneration;
            Action<string> reply = value =>
            {
                if (System.Threading.Interlocked.Exchange(ref answered, 1) != 0)
                    return;
                OverlayHost.Post(() =>
                {
                    // The page that asked is gone. Its promise went with it,
                    // and the document now showing is waiting for an answer of
                    // its own. Only decided here while a page is up: during a
                    // navigation the asking page may yet stay - the filter
                    // can still refuse a redirect - so the answer waits in
                    // the outbox with its generation, and the flush decides
                    // once the outcome is known (rows 313-318).
                    if (pageReady && !isCurrentDocument(asked))
                        return;
                    // The generation travels with it: an answer to a question
                    // asked from a parse-time script can still be waiting in
                    // the outbox when the document changes.
                    PostMessageToPage(ChannelProtocol.Answer(channel, value, id), null, 0, asked);
                });
            };
            if (RequestReceived == null)
                reply(null);
            else
                RequestReceived(channel, payload, reply);
            return true;
        }

        /// <summary>
        /// Cuts the overlay down to a set of rectangles: it draws there and
        /// takes the mouse there, and everything outside belongs to the game.
        /// Null restores the whole window.
        ///
        /// Both halves come from one mechanism on purpose, because Windows
        /// offers no other. Answering the hit test with "not me" keeps the
        /// picture but only passes clicks to windows of the same thread, which
        /// the game never is - measured, the click reached nothing at all. A
        /// window region does route clicks to whatever is behind, across
        /// processes, but clips the picture to the same shape. So a caller
        /// gets exactly one contract, and it is this one.
        /// </summary>
        public void SetShape(WebView2Api.RECT[] regions) => setShape(regions);

        private void setShape(WebView2Api.RECT[] regions)
        {
            WebView2Api.RECT[] wanted = regions != null && regions.Length > 0 ? regions : null;
            if (window == IntPtr.Zero)
            {
                // Not dropped, as it was before 1.13.0: applied when the
                // window appears, before it can be shown. The last call
                // wins, as on a live window. A closed overlay never gets a
                // window, so there is nothing to wait for.
                if (!closed && !OverlayHost.SimulateLostEarlyShape)
                    pendingShape = wanted;
                return;
            }
            if (wanted == null)
            {
                // NULL hands the whole window back; the old region is freed by
                // the system, which owns every region passed in here.
                SetWindowRgn(window, IntPtr.Zero, true);
                shape = null;
                return;
            }

            // Callers - the page included - describe rectangles inside the
            // page, while a window region is measured from the window's outer
            // corner. On a framed overlay those differ by the caption and
            // border, and using the wrong one would cut the title bar off.
            var origin = new POINT { x = 0, y = 0 };
            int offsetX = 0, offsetY = 0;
            if (ClientToScreen(window, ref origin) && GetWindowRect(window, out WebView2Api.RECT bounds))
            {
                offsetX = origin.x - bounds.left;
                offsetY = origin.y - bounds.top;
            }

            IntPtr combined = CreateRectRgn(0, 0, 0, 0);
            if (combined == IntPtr.Zero)
            {
                OverlayHost.LogWarning("the overlay shape could not be built; the shape is unchanged.");
                return;
            }
            foreach (WebView2Api.RECT part in wanted)
            {
                IntPtr piece = CreateRectRgn(part.left + offsetX, part.top + offsetY,
                    part.right + offsetX, part.bottom + offsetY);
                if (piece == IntPtr.Zero)
                    continue;
                CombineRgn(combined, combined, piece, RGN_OR);
                DeleteObject(piece);
            }
            // Ownership passes to the system with this call - never delete it
            // afterwards, and only believe the shape once it was accepted.
            if (SetWindowRgn(window, combined, true) == 0)
            {
                DeleteObject(combined);
                OverlayHost.LogWarning("the overlay shape could not be applied; the shape is unchanged.");
                return;
            }
            shape = wanted;
        }

        /// <summary>
        /// Applies the shape asked for before the window existed. Called
        /// right after the window is created: the window cannot be shown
        /// before its browser view exists, so the first frame anyone sees is
        /// already cut.
        /// </summary>
        private void applyPendingShape()
        {
            WebView2Api.RECT[] wanted = pendingShape;
            pendingShape = null;
            if (wanted != null)
                setShape(wanted);
        }

        /// <summary>
        /// A shape the page sent. A list that cannot be read is ignored
        /// outright: dropping it is not the same as clearing the shape, and
        /// clearing it would hand a full-screen interactive HUD back the whole
        /// mouse - the very thing the caller used a shape to avoid.
        /// </summary>
        private void applyShapeFromPage(string payload)
        {
            if (tryParseRegions(payload, out WebView2Api.RECT[] regions))
                setShape(regions);
            else
                OverlayHost.LogWarning("ignored a malformed shape from the page ("
                    + describe(payload) + "); the overlay keeps the shape it had.");
        }

        /// <summary>
        /// "x,y,w,h;x,y,w,h" in device pixels, which is what the page shim
        /// sends after scaling its CSS rectangles. Deliberately not JSON: this
        /// is the library talking to its own shim. An empty payload is an
        /// explicit "no shape"; anything unreadable is a failure, and the two
        /// must not be confused.
        /// </summary>
        private static bool tryParseRegions(string payload, out WebView2Api.RECT[] regions)
        {
            regions = null;
            if (string.IsNullOrEmpty(payload))
                return true;
            string[] parts = payload.Split(';');
            var rects = new List<WebView2Api.RECT>(parts.Length);
            foreach (string part in parts)
            {
                if (part.Length == 0)
                    continue;
                string[] numbers = part.Split(',');
                if (numbers.Length != 4)
                    return false;
                var rect = new WebView2Api.RECT();
                if (!int.TryParse(numbers[0], System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out rect.left)
                    || !int.TryParse(numbers[1], System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out rect.top)
                    || !int.TryParse(numbers[2], System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out int width)
                    || !int.TryParse(numbers[3], System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out int height))
                    return false;
                rect.right = rect.left + Math.Max(0, width);
                rect.bottom = rect.top + Math.Max(0, height);
                rects.Add(rect);
            }
            regions = rects.Count == 0 ? null : rects.ToArray();
            return true;
        }

        /// <summary>
        /// Moves or resizes the overlay at runtime, in screen coordinates. Not
        /// remembered: the bounds store is for the spot the player chose, and a
        /// mod resizing its own window must not overwrite that. It does win
        /// over a remembered spot for the rest of the session, though - the mod
        /// asked last.
        /// </summary>
        public void SetBounds(int? x, int? y, int? width, int? height)
        {
            // A call that names nothing changes nothing - including whether
            // the window re-centres on Show.
            if (closed || (x == null && y == null && width == null && height == null))
                return;
            modPlaced = true;
            if (window == IntPtr.Zero)
            {
                // Not dropped, as it was before 1.12.0: applied when the
                // window first appears. A later call fills in only what it
                // names, exactly as it would on a live window.
                pendingX = x ?? pendingX;
                pendingY = y ?? pendingY;
                pendingWidth = width ?? pendingWidth;
                pendingHeight = height ?? pendingHeight;
                return;
            }
            // The mod's call wins over a gesture the player is in the middle
            // of; otherwise the next mouse movement would undo it.
            endDrag();
            applyBounds(x, y, width, height);
        }

        private void applyPendingBounds()
        {
            if (pendingX == null && pendingY == null && pendingWidth == null && pendingHeight == null)
                return;
            int? x = pendingX, y = pendingY, width = pendingWidth, height = pendingHeight;
            pendingX = pendingY = pendingWidth = pendingHeight = null;
            // A HUD follows the game window, and its tracker would undo the
            // spot within half a second - a visible jump for nothing.
            if (options.Transparent)
                return;
            applyBounds(x, y, width, height);
            // The same rule a remembered spot obeys: one that is on no screen
            // falls back to the default rather than open where nobody can
            // reach it. A live SetBounds meets it at the next Show anyway.
            if (isOffScreen())
            {
                OverlayHost.LogDiagnostic("overlay '" + title + "': the spot SetBounds asked for is on no"
                    + " screen; using the default instead.");
                positionOverGame();
            }
        }

        private void applyBounds(int? x, int? y, int? width, int? height)
        {
            if (!GetWindowRect(window, out WebView2Api.RECT current))
                return;
            int left = x ?? current.left;
            int top = y ?? current.top;
            int newWidth = Math.Max(minimumWidth, width ?? (current.right - current.left));
            int newHeight = Math.Max(minimumHeight, height ?? (current.bottom - current.top));
            everPositioned = true;
            SetWindowPos(window, IntPtr.Zero, left, top, newWidth, newHeight,
                SWP_NOZORDER | SWP_NOACTIVATE);
            fitToClientArea();
        }

        /// <summary>
        /// The page's <c>overlay.beginMove()</c> / <c>beginResize(edge)</c>:
        /// from here until the button is released, the window follows the
        /// cursor. Done with a capture of our own rather than the system's
        /// modal move loop, because a frameless window has no sizing border
        /// for that loop to work with, and one mechanism for both halves is
        /// one mechanism to prove.
        /// </summary>
        private void beginDragFromPage(string payload, int requestId)
        {
            // Every way out of here either starts a gesture, whose end
            // answers the page's promise, or answers it now: the page cannot
            // learn otherwise, because it never sees the button come up.
            if (!tryParseDrag(payload, out int edges))
            {
                // Once per overlay: a page that sends a bad edge from every
                // pointermove must not turn the log into its echo.
                string line = "ignored a malformed move or resize request from the page ("
                    + describe(payload) + "); use 'move' or an edge such as 'bottom-right'.";
                if (!warnedAboutBadDrag)
                {
                    warnedAboutBadDrag = true;
                    OverlayHost.LogWarning(line);
                }
                else
                {
                    OverlayHost.LogDiagnostic("overlay '" + title + "': " + line);
                }
                answerDrag(requestId, documentGeneration, DragRefused);
                return;
            }
            if (options.Transparent)
            {
                if (!warnedAboutHudDrag)
                {
                    warnedAboutHudDrag = true;
                    OverlayHost.LogWarning("overlay '" + title + "' is a HUD: it follows the game window,"
                        + " so its page cannot move or resize it.");
                }
                answerDrag(requestId, documentGeneration, DragRefused);
                return;
            }
            // A gesture already running keeps its own promise; this one is
            // refused rather than allowed to replace it.
            // Not while the game quits: taking the capture takes it from
            // whichever window holds it, and when that one belongs to the
            // game's thread Windows waits for that thread to be told.
            if (dragging || closed || OverlayHost.Stopping || state == CreationState.Failed || !isVisible || window == IntPtr.Zero)
            {
                answerDrag(requestId, documentGeneration, DragRefused);
                return;
            }
            // The request is a message, and a message can arrive after the
            // press it came from has ended. Starting then would take the
            // mouse from the page for a gesture nobody is making. The check
            // reads the physical mouse button, so a touch or pen press - which
            // does not set it - is refused here too: mouse only.
            if (!primaryButtonDown())
            {
                OverlayHost.LogDiagnostic("overlay '" + title + "': a move or resize request arrived"
                    + " with the primary mouse button not down (released already, or a touch or pen"
                    + " press); ignored.");
                answerDrag(requestId, documentGeneration, DragRefused);
                return;
            }
            if (!GetCursorPos(out POINT cursor) || !GetWindowRect(window, out WebView2Api.RECT rect))
            {
                answerDrag(requestId, documentGeneration, DragRefused);
                return;
            }
            dragEdges = edges;
            dragStartCursor = cursor;
            dragStartRect = rect;
            dragChanged = false;
            dragRequestId = requestId;
            dragRequestGeneration = documentGeneration;
            dragging = true;
            // The press began in the browser's own window, which holds the
            // mouse; taking the capture sends the rest of the gesture here.
            ReleaseCapture();
            SetCapture(window);
            if (GetCapture() != window)
            {
                dragging = false;
                dragRequestId = 0;
                OverlayHost.LogDiagnostic("overlay '" + title + "': could not take the mouse for a move"
                    + " or resize; ignored.");
                answerDrag(requestId, documentGeneration, DragRefused);
                return;
            }
            // Released in the moment between the check above and the capture:
            // the button-up went to the browser, and only the next mouse
            // movement would notice. Look once more instead.
            if (!primaryButtonDown())
                endDrag();
        }

        private const string DragRefused = "refused";

        /// <summary>
        /// Settles the page's promise for one gesture. A request id of 0 is a
        /// plain message from an older page and has nobody waiting. Deferred
        /// through the command queue, so it never goes out from inside the
        /// window procedure, and bound to the asking document like every
        /// other answer to the page.
        /// </summary>
        private void answerDrag(int requestId, int generation, string outcome)
        {
            if (requestId == 0)
                return;
            OverlayHost.Post(() => PostMessageToPage(
                ChannelProtocol.Answer(ChannelProtocol.DragChannel, outcome, requestId), null, 0, generation));
        }

        private static bool tryParseDrag(string payload, out int edges)
        {
            switch (payload)
            {
                case "move": edges = 0; return true;
                case "left": edges = DragLeft; return true;
                case "right": edges = DragRight; return true;
                case "top": edges = DragTop; return true;
                case "bottom": edges = DragBottom; return true;
                case "top-left": edges = DragTop | DragLeft; return true;
                case "top-right": edges = DragTop | DragRight; return true;
                case "bottom-left": edges = DragBottom | DragLeft; return true;
                case "bottom-right": edges = DragBottom | DragRight; return true;
                default: edges = 0; return false;
            }
        }

        /// <summary>
        /// The physical state of the logical primary button - the right one
        /// for a player who swapped them, which is what the page's
        /// <c>button === 0</c> meant.
        /// </summary>
        private static bool primaryButtonDown()
        {
            int key = GetSystemMetrics(SM_SWAPBUTTON) != 0 ? VK_RBUTTON : VK_LBUTTON;
            return (GetAsyncKeyState(key) & 0x8000) != 0;
        }

        /// <summary>Mouse messages while a page-started move or resize runs.</summary>
        private bool handleDrag(uint message, IntPtr lParam)
        {
            switch (message)
            {
                case WM_MOUSEMOVE:
                    // A button-up can be lost to a capture change nobody
                    // reported; the button's own state cannot.
                    if (!primaryButtonDown())
                    {
                        endDrag();
                        return true;
                    }
                    followCursor();
                    return true;
                case WM_LBUTTONUP:
                    followCursor();
                    endDrag();
                    return true;
                case WM_CAPTURECHANGED:
                    // Alt-Tab, another window taking the mouse: the gesture is
                    // over wherever the window got to.
                    if (lParam != window)
                        endDrag();
                    return false;
            }
            return false;
        }

        private void followCursor()
        {
            if (!GetCursorPos(out POINT cursor))
                return;
            int dx = cursor.x - dragStartCursor.x;
            int dy = cursor.y - dragStartCursor.y;
            WebView2Api.RECT start = dragStartRect;
            int left = start.left, top = start.top, right = start.right, bottom = start.bottom;
            if (dragEdges == 0)
            {
                left += dx;
                right += dx;
                top += dy;
                bottom += dy;
            }
            else
            {
                // The opposite edge stays where it was; the dragged one stops
                // at the minimum rather than pushing the other along.
                if ((dragEdges & DragLeft) != 0)
                    left = Math.Min(start.left + dx, start.right - minimumWidth);
                if ((dragEdges & DragRight) != 0)
                    right = Math.Max(start.right + dx, start.left + minimumWidth);
                if ((dragEdges & DragTop) != 0)
                    top = Math.Min(start.top + dy, start.bottom - minimumHeight);
                if ((dragEdges & DragBottom) != 0)
                    bottom = Math.Max(start.bottom + dy, start.top + minimumHeight);
            }
            if (left != start.left || top != start.top || right != start.right || bottom != start.bottom)
                dragChanged = true;
            SetWindowPos(window, IntPtr.Zero, left, top, right - left, bottom - top,
                SWP_NOZORDER | SWP_NOACTIVATE);
        }

        private void endDrag()
        {
            if (!dragging)
                return;
            // Cleared first: releasing the capture sends WM_CAPTURECHANGED
            // straight back here.
            dragging = false;
            if (GetCapture() == window)
                ReleaseCapture();
            int requestId = dragRequestId;
            dragRequestId = 0;
            answerDrag(requestId, dragRequestGeneration, dragChanged ? "moved" : "unchanged");
            if (!dragChanged)
                return;
            everPositioned = true;
            // Exactly what the end of a frame drag does: the spot the player
            // left the window at is the one to reopen at.
            saveBounds();
        }

        /// <summary>Sends a message to the page on a named channel.</summary>
        public void PostToChannel(string channel, string payload, PostOptions options)
        {
            if (channel == null)
                return;
            if ((options & PostOptions.Retain) != 0)
            {
                remember(channel, payload);
                // No point buffering it as well: the page cannot have it yet,
                // and the replay on load is what will hand it over - buffering
                // too would deliver the same value twice.
                if (webView == IntPtr.Zero || !pageReady)
                    return;
            }
            PostMessageToPage(ChannelProtocol.Message(channel, payload),
                (options & PostOptions.LatestOnly) != 0 ? channel : null);
        }

        private void remember(string channel, string payload)
        {
            var value = new RetainedValue
            {
                Channel = channel,
                Payload = payload,
                Epoch = targetEpoch,
                Order = ++retainOrder,
            };
            for (int i = 0; i < retained.Count; i++)
            {
                if (retained[i].Channel != channel)
                    continue;
                // Set for a page that a call still in flight is leaving: the
                // old value goes with that page, and the new one takes its
                // own place in the order the mod sets things up for the page
                // it named. Reusing the slot handed the new page the old
                // page's order (the probe's retarget-order mode).
                if (isBeingLeft(retained[i].Epoch))
                {
                    retained.RemoveAt(i);
                    break;
                }
                // Newest wins, but keeps its place: the order a mod set these
                // up in is the order a fresh page should see them.
                retained[i] = value;
                return;
            }
            retained.Add(value);
        }

        /// <summary>
        /// Whether something accepted in that epoch was meant for a page that
        /// a call still in flight is leaving. Tested against the mark and not
        /// against the newest epoch: a refused call raises the epoch for good
        /// without any page being left.
        /// </summary>
        private bool isBeingLeft(int epoch) => epoch < forgetBefore && epoch >= unaimedBelow;

        /// <summary>
        /// Everything that was meant for the page being left behind, which is
        /// what was accepted before the call that left it: what the mod sent
        /// since belongs to the page it named. What was sent before any page
        /// was named stays too, while no page has started (see unaimedBelow).
        /// Answers to page questions stay, their generation decides. A
        /// question of the mod's dropped here is answered now, since nothing
        /// is left that would put it to a page.
        /// </summary>
        private void forgetPageStateBefore(int epoch)
        {
            retained.RemoveAll(value => value.Epoch < epoch && value.Epoch >= unaimedBelow);
            var unanswered = new List<Action<string>>();
            for (int i = 0; i < outbox.Count;)
            {
                Pending item = outbox[i];
                if (item.Epoch >= epoch || item.Epoch < unaimedBelow || item.Generation != 0)
                {
                    i++;
                    continue;
                }
                outbox.RemoveAt(i);
                if (item.RequestId != 0 && pendingRequests.TryGetValue(item.RequestId, out PendingRequest open))
                {
                    pendingRequests.Remove(item.RequestId);
                    unanswered.Add(open.Answer);
                }
                else if (item.Result != null)
                {
                    unanswered.Add(item.Result);
                }
            }
            stopRequestTimerIfIdle();
            // Only now: a handler may call back in.
            foreach (Action<string> reply in unanswered)
                answer(reply, null);
        }

        /// <summary>
        /// The filter refused a navigation of the mod's after the browser had
        /// taken it, and the page showing stays: hands it what waited since
        /// that call. Retained values first, as on a load. They were only
        /// remembered while the page was not ready, so those set since the
        /// call have not reached it. Epoch zero means the call was not a
        /// retarget, which leaves nothing to tell them apart by.
        /// When the page that stays was kept after a navigation of its own
        /// (keptOrder is the last retained value it has), the values set
        /// since that navigation started have not reached it either.
        /// </summary>
        private void deliverAfterRefusal(int refusedEpoch, int keptOrder = -1)
        {
            foreach (RetainedValue value in retained.ToArray())
            {
                if ((refusedEpoch != 0 && value.Epoch >= refusedEpoch)
                    || (keptOrder >= 0 && value.Order > keptOrder))
                    PostMessageToPage(ChannelProtocol.Message(value.Channel, value.Payload), null);
            }
            flushOutbox();
        }

        /// <summary>
        /// Hands a fresh document the state the mod has been assuming. Before
        /// the outbox, so a message the mod sent while the page was loading
        /// wins over the older retained value on the same channel.
        /// </summary>
        private void replayRetained()
        {
            if (retained.Count == 0)
                return;
            var values = retained.ToArray();
            foreach (RetainedValue value in values)
                PostMessageToPage(ChannelProtocol.Message(value.Channel, value.Payload), null);
        }

        /// <summary>
        /// Asks the page a question. The callback is answered exactly once:
        /// with the page's reply, or with null once the deadline passes - a
        /// page that cannot answer must not be able to hang the mod. A failed
        /// or closed window answers null at once.
        /// </summary>
        public void RequestFromPage(string channel, string payload, Action<string> reply, int timeoutMilliseconds)
        {
            if (channel == null)
            {
                answer(reply, null);
                return;
            }
            // Nothing will ever put this question to a page.
            if (refuseAfterFailure(reply))
                return;
            if (timeoutMilliseconds <= 0)
                timeoutMilliseconds = 5000;

            // Never zero: the envelope uses id 0 to mean "no id at all".
            int id = ++nextRequestId;
            if (id == 0)
                id = ++nextRequestId;
            pendingRequests[id] = new PendingRequest
            {
                Answer = reply,
                DeadlineMilliseconds = clock.ElapsedMilliseconds + timeoutMilliseconds,
                Channel = channel,
            };
            startRequestTimer();
            // The id travels with the envelope so that, if the page is not
            // ready and this waits in the outbox, the deadline can take it
            // back out again. No generation: a question not yet put to a page
            // follows the mod's target, like any send, so one asked right
            // after a reload reaches the new document.
            PostMessageToPage(ChannelProtocol.Request(channel, payload, id), null, id, 0);
        }

        private void startRequestTimer()
        {
            if (requestTimer != null)
                return;
            // Sweeps on the overlay thread, where the request map lives.
            requestTimer = new System.Threading.Timer(
                _ => OverlayHost.Post(expireRequests), null, 250, 250);
        }

        private void stopRequestTimerIfIdle()
        {
            if (pendingRequests.Count > 0 || requestTimer == null)
                return;
            requestTimer.Dispose();
            requestTimer = null;
        }

        private void expireRequests()
        {
            if (pendingRequests.Count == 0)
            {
                stopRequestTimerIfIdle();
                return;
            }
            long now = clock.ElapsedMilliseconds;
            List<int> due = null;
            foreach (KeyValuePair<int, PendingRequest> entry in pendingRequests)
            {
                if (entry.Value.DeadlineMilliseconds > now)
                    continue;
                due = due ?? new List<int>();
                due.Add(entry.Key);
            }
            if (due == null)
                return;
            foreach (int id in due)
            {
                // An answer handler earlier in this loop may have let the
                // overlay fail or close, which answers every open question.
                if (!pendingRequests.TryGetValue(id, out PendingRequest expired))
                    continue;
                pendingRequests.Remove(id);
                // If the question never left the outbox, take it back: the
                // caller has just been told there is no answer, and putting
                // the question to a page that loads later would run its
                // handler - side effects and all - for nobody.
                for (int i = outbox.Count - 1; i >= 0; i--)
                {
                    if (outbox[i].RequestId == id)
                        outbox.RemoveAt(i);
                }
                answer(expired.Answer, null);
            }
            stopRequestTimerIfIdle();
        }

        public void PostMessageToPage(string message) => PostMessageToPage(message, null);

        public void PostMessageToPage(string message, string latestChannel) =>
            PostMessageToPage(message, latestChannel, 0, 0);

        public void PostMessageToPage(string message, string latestChannel, int requestId, int generation)
        {
            if (message == null)
                return;
            if (refuseAfterFailure(null))
                return;
            // WebView2 does not deliver messages sent before the page finished
            // loading, so they wait in a bounded outbox until it has - and a
            // live send only goes out while the mod's own target is showing.
            if (webView == IntPtr.Zero || !pageReady)
            {
                buffer(false, message, null, latestChannel, requestId, generation);
                return;
            }
            // An answer belongs to the document that asked. That one is gone,
            // and its question with it; the document now showing numbers its
            // own questions from 1 again, so the answer must not reach it.
            if (generation != 0 && !isCurrentDocument(generation))
                return;
            // And it reaches that document also when it is not the mod's
            // target: a page on another origin the mod allowed, after a
            // redirect or a link. Everything else is for the target alone.
            if (generation == 0 && !currentDocumentIsTarget())
            {
                OverlayHost.LogWarning("dropped a message; the page is not the mod's target document.");
                return;
            }
            WebView2Api.Method<WebView2Api.StringDelegate>(webView, WebView2Api.WebView_PostWebMessageAsString)(
                webView, message);
        }

        public void ExecuteScript(string script, Action<string> result = null)
        {
            if (script == null)
            {
                answer(result, null);
                return;
            }
            if (refuseAfterFailure(result))
                return;
            if (webView == IntPtr.Zero || !pageReady)
            {
                buffer(true, script, result);
                return;
            }
            if (!currentDocumentIsTarget())
            {
                OverlayHost.LogWarning("dropped a script; the page is not the mod's target document.");
                answer(result, null);
                return;
            }

            // A real completion handler: passing null there is undocumented
            // behavior, and its error code is the only way a script failure
            // ever becomes visible. Without a result to deliver, one shared
            // callback serves every call; with one, each call needs its own,
            // or two overlapping scripts would resolve to the same consumer.
            ComCallback callback;
            if (result == null)
            {
                if (scriptCompletedCallback == null)
                    scriptCompletedCallback = new ComCallback(WebView2Api.IID_ExecuteScriptCompleted, (int hrScript, IntPtr resultJson) =>
                    {
                        if (hrScript != WebView2Api.S_OK)
                            OverlayHost.LogWarning("a script failed, hr=0x" + hrScript.ToString("X8") + ".");
                        return WebView2Api.S_OK;
                    });
                callback = scriptCompletedCallback;
            }
            else
            {
                var call = new ScriptCall { Result = result };
                call.Callback = new ComCallback(WebView2Api.IID_ExecuteScriptCompleted, (int hrScript, IntPtr resultJson) =>
                {
                    if (hrScript != WebView2Api.S_OK)
                        OverlayHost.LogWarning("a script failed, hr=0x" + hrScript.ToString("X8") + ".");
                    // The string belongs to the browser for the length of this
                    // call only, so it is copied before it goes anywhere.
                    if (call.Settle())
                        answer(result, hrScript == WebView2Api.S_OK && resultJson != IntPtr.Zero
                            ? Marshal.PtrToStringUni(resultJson) : null);
                    pendingScripts.Remove(call);
                    call.Callback.Dispose();
                    return WebView2Api.S_OK;
                });
                pendingScripts.Add(call);
                callback = call.Callback;
            }

            int hr = WebView2Api.Method<WebView2Api.ExecuteScriptDelegate>(webView, WebView2Api.WebView_ExecuteScript)(
                webView, script, callback.Pointer);
            if (hr != WebView2Api.S_OK)
            {
                OverlayHost.LogWarning("ExecuteScript was rejected, hr=0x" + hr.ToString("X8") + ".");
                // Rejected calls never complete, so the handler has to be
                // retired here or it would wait for a callback forever.
                ScriptCall rejected = result == null ? null : pendingScripts.Find(c => c.Callback == callback);
                if (rejected != null)
                {
                    pendingScripts.Remove(rejected);
                    rejected.Callback.Dispose();
                    if (rejected.Settle())
                        answer(result, null);
                }
            }
        }

        private void buffer(bool isScript, string payload, Action<string> result = null,
            string latestChannel = null, int requestId = 0, int generation = 0)
        {
            if (latestChannel != null)
            {
                // Only the newest is worth keeping: the page has not seen any
                // of these yet, so an older one would only be a stale frame
                // rendered before the current one.
                // From the end: two of one channel wait here when the older
                // is for a page that a call still in flight is leaving. That
                // one is left alone, so the newer takes its own place among
                // what was sent for the page the mod named.
                for (int i = outbox.Count - 1; i >= 0; i--)
                {
                    if (outbox[i].LatestChannel != latestChannel)
                        continue;
                    if (isBeingLeft(outbox[i].Epoch))
                        break;
                    Pending existing = outbox[i];
                    existing.Payload = payload;
                    existing.Epoch = targetEpoch;
                    outbox[i] = existing;
                    return;
                }
            }
            if (outbox.Count < OutboxLimit)
            {
                outbox.Add(new Pending
                {
                    IsScript = isScript,
                    Payload = payload,
                    Result = result,
                    RequestId = requestId,
                    Generation = generation,
                    LatestChannel = latestChannel,
                    Epoch = targetEpoch,
                });
                return;
            }
            overflowDropped++;
            if (overflowDropped == 1)
                OverlayHost.LogWarning("the outbox is full (" + OutboxLimit
                    + " entries); further sends are dropped until the page loads.");
            answer(result, null);
        }

        /// <summary>
        /// Hands a script result - or the absence of one - to the consumer.
        /// Every path that gives up on a script has to come through here.
        /// </summary>
        private static void answer(Action<string> result, string value)
        {
            // Nothing is delivered during shutdown - the contract says so,
            // and until 1.11.0 this one path did not keep it: the answers
            // settled by the closing of every overlay went out inline.
            if (result == null || OverlayHost.Stopping)
                return;
            try
            {
                result(value);
            }
            catch (Exception ex)
            {
                OverlayHost.LogWarning("a script result handler threw ("
                    + ex.GetType().Name + ": " + ex.Message + ").");
            }
        }

        /// <summary>
        /// Drops everything buffered, telling any waiting script caller that
        /// no result is coming. A question of the mod's among it is answered
        /// now as well and not at its deadline: nothing is left that would
        /// put it to a page.
        /// </summary>
        private void clearOutbox()
        {
            if (outbox.Count == 0)
                return;
            var dropped = outbox.ToArray();
            outbox.Clear();
            var unanswered = new List<Action<string>>();
            foreach (Pending item in dropped)
            {
                if (item.RequestId != 0 && pendingRequests.TryGetValue(item.RequestId, out PendingRequest open))
                {
                    pendingRequests.Remove(item.RequestId);
                    unanswered.Add(open.Answer);
                }
                else if (item.Result != null)
                {
                    unanswered.Add(item.Result);
                }
            }
            stopRequestTimerIfIdle();
            // Only now: a handler may call back in.
            foreach (Action<string> reply in unanswered)
                answer(reply, null);
        }

        /// <summary>
        /// Posts the answers that wait for the document now showing and
        /// leaves everything else in the outbox. For a document that is not
        /// the mod's target, which gets nothing else.
        /// </summary>
        private void deliverAnswersToAsker()
        {
            for (int i = 0; i < outbox.Count;)
            {
                Pending item = outbox[i];
                if (item.IsScript || item.Generation == 0 || !isCurrentDocument(item.Generation))
                {
                    i++;
                    continue;
                }
                outbox.RemoveAt(i);
                WebView2Api.Method<WebView2Api.StringDelegate>(webView, WebView2Api.WebView_PostWebMessageAsString)(
                    webView, item.Payload);
            }
        }

        private void flushOutbox()
        {
            if (outbox.Count == 0)
                return;
            var items = outbox.ToArray();
            outbox.Clear();
            foreach (Pending item in items)
            {
                // Bound to a document that has since been replaced: an answer
                // to a question whose asker is gone. Everything else carries no
                // generation and follows the mod's target as always.
                if (item.Generation != 0 && !isCurrentDocument(item.Generation))
                {
                    answer(item.Result, null);
                    continue;
                }
                if (item.IsScript)
                    ExecuteScript(item.Payload, item.Result);
                else
                    // The id and the generation go back with it: flushing can
                    // re-buffer when the page is not ready after all, and an
                    // entry that lost them could no longer be withdrawn on its
                    // deadline or recognised as belonging to a gone document.
                    PostMessageToPage(item.Payload, item.LatestChannel, item.RequestId, item.Generation);
            }
        }

        public void OpenDevTools()
        {
            if (webView == IntPtr.Zero)
                return;
            WebView2Api.Method<WebView2Api.NoArgsDelegate>(webView, WebView2Api.WebView_OpenDevToolsWindow)(webView);
        }

        /// <summary>
        /// Shows the window, and - when the caller asked - says how that
        /// ended. Precedence at every answer: a closed window, then a failed
        /// one, then the display mode, then whether anything changed. The
        /// answer settles exactly once, or not at all once the game is
        /// shutting down, and it never waits on anything but the browser
        /// view being built.
        /// </summary>
        public void Show(Action<VisibilityOutcome> completed = null)
        {
            // Nothing may wake a consumer on the way out, and a window shown
            // now would only be torn down a moment later.
            if (OverlayHost.Stopping)
                return;
            VisibilityCall call = completed == null ? null : new VisibilityCall { Completion = completed };
            supersedeParkedShow();
            OverlayHost.LogDiagnostic("overlay '" + title + "': Show() entered, window="
                + window.ToString("X") + " state=" + state
                + " displayMode=" + OverlayHost.DisplayModeSupported);
            if (closed)
            {
                settleVisibility(call, VisibilityOutcome.Disposed);
                return;
            }
            if (state == CreationState.Failed)
            {
                // Nothing will ever show this window again, and the desired
                // state stays as it was: recording "wanted" here made the
                // next Toggle hide a dead window and fire Closed for it.
                settleVisibility(call, VisibilityOutcome.Failed);
                return;
            }
            desiredVisible = true;
            if (!viewReady)
            {
                // Nothing to show yet - the creation tail shows it once the
                // browser view exists, because desiredVisible is now set, and
                // answers the request then. Deferring on the view rather than
                // on the HWND is deliberate: the HWND exists before the view
                // does, and a Show that ran in between used to put an empty
                // popup on screen and report it as visible.
                OverlayHost.LogDiagnostic("overlay '" + title + "': Show() deferred");
                parkedShow = call;
                return;
            }
            applyShow(call);
        }

        private void applyShow(VisibilityCall call)
        {
            // Reached from Show, which turns itself away while the game quits,
            // and from the creation tail, which is not: a window shown or
            // activated now waits for the game's thread (SetForegroundWindow
            // on a panel sends the game window its deactivation), and would
            // be torn down a moment later. The request is never answered,
            // like every one that is in flight at shutdown.
            if (OverlayHost.Stopping)
                return;
            if (!OverlayHost.DisplayModeSupported)
            {
                // A window over an exclusive-fullscreen game minimises it, and
                // every consumer has more than one show path to remember this
                // on. Refusing here costs a log line; forgetting it once costs
                // the player their raid start. Not a failure - the player can
                // switch back - so the overlay stays alive and simply hidden.
                if (!warnedAboutFullscreen)
                {
                    warnedAboutFullscreen = true;
                    OverlayHost.LogWarning("not showing the overlay: the game is in exclusive fullscreen,"
                        + " where a window over it would minimise it. Use borderless windowed.");
                }
                desiredVisible = false;
                settleVisibility(call, VisibilityOutcome.RefusedFullscreen);
                return;
            }
            // Repositioning on every Show is what reset the window each toggle.
            // A panel keeps the spot the player gave it; only the first show,
            // a spot that ended up off every screen, and HUDs (which follow
            // the game window) position anew. RememberBounds off restores the
            // old recenter-on-every-show behaviour, as its documentation says
            // - unless the mod placed the window itself, which SetBounds
            // promises wins for the rest of the session.
            bool keepSpot = everPositioned && !isOffScreen() && (options.RememberBounds || modPlaced);
            if (options.Transparent || !keepSpot)
                positionOverGame();
            applyPendingBounds();
            everPositioned = true;
            fitToClientArea();
            setControllerVisible(true);
            // The bounds and the browser view took a while above; look again
            // right before the calls that wait for the game's thread. What is
            // left is the time between this test and Windows being asked,
            // which no code can close.
            if (OverlayHost.Stopping)
                return;
            // A HUD must never take the keyboard from the game.
            ShowWindow(window, options.Transparent ? SW_SHOWNOACTIVATE : SW_SHOW);
            if (!options.Transparent)
                SetForegroundWindow(window);
            else
                SetTimer(window, TrackTimerId, TrackIntervalMilliseconds, IntPtr.Zero);
            bool changed = setVisible(true);
            settleVisibility(call, changed ? VisibilityOutcome.Applied : VisibilityOutcome.AlreadyThere);
        }

        /// <summary>
        /// Hides the window; see <see cref="Show"/> for how a request is
        /// answered. A window whose browser view does not exist yet cannot be
        /// showing - Show defers on the same condition - so the request is
        /// already met and answered at once, with nothing parked.
        /// </summary>
        public void Hide(Action<VisibilityOutcome> completed = null)
        {
            if (OverlayHost.Stopping)
                return;
            endDrag();
            VisibilityCall call = completed == null ? null : new VisibilityCall { Completion = completed };
            supersedeParkedShow();
            if (closed)
            {
                settleVisibility(call, VisibilityOutcome.Disposed);
                return;
            }
            if (state == CreationState.Failed)
            {
                // Already hidden by the failure; a dead window is not "there".
                settleVisibility(call, VisibilityOutcome.Failed);
                return;
            }
            desiredVisible = false;
            if (!viewReady)
            {
                settleVisibility(call, VisibilityOutcome.AlreadyThere);
                return;
            }
            if (options.Transparent)
                KillTimer(window, TrackTimerId);
            // Asked before the window goes: once it is hidden the foreground
            // is wherever Windows put it, and this window no longer shows it.
            bool held = holdsForegroundOnExit(OverlayHost.ForegroundWindow(), window);
            setControllerVisible(false);
            // Not over the window any more, and the leave the system may or
            // may not still post for it is not waited for: the first move after
            // Show arms the tracking again.
            pointerOver = false;
            trackingMouseLeave = false;
            ShowWindow(window, SW_HIDE);
            bool changed = setVisible(false);
            // After the controller and the window are hidden, so nothing that
            // they deliver on the way can start a record again.
            KillTimer(window, CursorTimerId);
            clearStuckRecord();
            haveMouse = false;
            // Hand the keyboard back to the game, not to whatever sits behind.
            // A HUD does not take it on its own - the keyboard guard and the
            // window's WM_MOUSEACTIVATE answer see to that - but the game's
            // own thread can bring one to the front, and then the HUD is
            // what holds it. Only a window that holds the foreground gives
            // it back: a panel that was never shown, a second Hide, or a
            // player who has gone to another application must not have the
            // game pulled to the front.
            handForegroundToGame(held);
            Closed?.Invoke();
            settleVisibility(call, changed ? VisibilityOutcome.Applied : VisibilityOutcome.AlreadyThere);
        }

        /// <summary>
        /// A HUD is glued to the game picture, but the game window can move,
        /// change monitor or resolution. A cheap half-second check keeps the
        /// canvas aligned without hooking the game's message loop.
        /// </summary>
        private void followGameWindow()
        {
            if (!isVisible || window == IntPtr.Zero)
                return;
            getBounds(out int x, out int y, out int width, out int height);
            if (!GetWindowRect(window, out WebView2Api.RECT current))
                return;
            if (current.left == x && current.top == y
                && current.right - current.left == width && current.bottom - current.top == height)
                return;

            SetWindowPos(window, IntPtr.Zero, x, y, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
            fitToClientArea();
            notifyPositionChanged();
        }

        /// <summary>
        /// Translates a real mouse message into the browser's input call. The
        /// event kinds mirror the WM codes and the virtual-key flags mirror
        /// the MK_* flags in wParam, so the translation is nearly verbatim;
        /// only the wheel needs work (screen coordinates, delta in the high
        /// word) plus capture and leave bookkeeping.
        /// </summary>
        private void forwardMouse(uint message, IntPtr wParam, IntPtr lParam)
        {
            // A message that is still being dispatched when the game quits:
            // SetCapture and ReleaseCapture below tell the window that loses
            // the capture, and that may be one of the game's thread.
            if (OverlayHost.Stopping)
                return;
            int virtualKeys = (int)((long)wParam & 0xFFFF);
            uint mouseData = 0;
            int x = (short)((long)lParam & 0xFFFF);
            int y = (short)(((long)lParam >> 16) & 0xFFFF);

            if (message == WM_MOUSEWHEEL || message == WM_MOUSEHWHEEL)
            {
                mouseData = (uint)(short)(((long)wParam >> 16) & 0xFFFF);
                // The wheel messages alone carry screen coordinates.
                var point = new POINT { x = x, y = y };
                ScreenToClient(window, ref point);
                x = point.x;
                y = point.y;
            }
            else
            {
                // Moves and buttons are routed by position (or to the capture,
                // and then the point may be outside: a button released after a
                // drag out of the window); the wheel goes to the focus window,
                // which says nothing about where the pointer is. A message that
                // is still dispatched after Hide does not count either.
                pointerOver = isVisible && pointInClient(x, y);
                haveMouse = true;
                lastMouseX = x;
                lastMouseY = y;
                lastMouseKeys = virtualKeys;
            }
            if (message == WM_XBUTTONDOWN || message == WM_XBUTTONUP)
            {
                // Which X button lives in the high word.
                mouseData = (uint)(((long)wParam >> 16) & 0xFFFF);
            }

            switch (message)
            {
                case WM_LBUTTONDOWN:
                case WM_RBUTTONDOWN:
                case WM_MBUTTONDOWN:
                case WM_XBUTTONDOWN:
                    // Capture, so a drag that leaves the window keeps
                    // delivering until the button is released.
                    if (mouseButtonsDown++ == 0)
                        SetCapture(window);
                    break;
                case WM_LBUTTONUP:
                case WM_RBUTTONUP:
                case WM_MBUTTONUP:
                case WM_XBUTTONUP:
                    lastButtonUp = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (mouseButtonsDown > 0 && --mouseButtonsDown == 0)
                        ReleaseCapture();
                    break;
                case WM_MOUSEMOVE:
                    armMouseLeave();
                    break;
            }

            sendMouse((int)message, virtualKeys, mouseData, x, y);
        }

        /// <summary>
        /// Asks the system for WM_MOUSELEAVE once. Without it the browser never
        /// learns the cursor left, hover states stick, and the flag that says
        /// the pointer is over this window is never cleared.
        /// </summary>
        private void armMouseLeave()
        {
            if (trackingMouseLeave)
                return;
            var track = new TRACKMOUSEEVENT
            {
                cbSize = Marshal.SizeOf(typeof(TRACKMOUSEEVENT)),
                dwFlags = TME_LEAVE,
                hwndTrack = window,
            };
            trackingMouseLeave = TrackMouseEvent(ref track);
        }

        private bool pointInClient(int x, int y) =>
            GetClientRect(window, out WebView2Api.RECT client)
            && x >= client.left && x < client.right && y >= client.top && y < client.bottom;

        private void sendMouse(int eventKind, int virtualKeys, uint mouseData, int x, int y)
        {
            if (compositionController == IntPtr.Zero)
                return;
            long point = (uint)x | ((long)y << 32);
            WebView2Api.Method<WebView2Api.SendMouseInputDelegate>(
                compositionController, WebView2Api.Composition_SendMouseInput)(
                compositionController, eventKind, virtualKeys, mouseData, point);
        }

        private void saveBounds()
        {
            if (!remembersBounds || window == IntPtr.Zero)
                return;
            if (!GetWindowRect(window, out WebView2Api.RECT rect))
                return;
            BoundsStore.Save(persistenceKey, new BoundsStore.StoredBounds
            {
                X = rect.left,
                Y = rect.top,
                Width = rect.right - rect.left,
                Height = rect.bottom - rect.top,
            });
        }

        private bool isOffScreen()
        {
            if (window == IntPtr.Zero || !GetWindowRect(window, out WebView2Api.RECT rect))
                return false;
            return !isOnAnyScreen(rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top);
        }

        private static bool isOnAnyScreen(int x, int y, int width, int height)
        {
            var rect = new WebView2Api.RECT { left = x, top = y, right = x + width, bottom = y + height };
            return MonitorFromRect(ref rect, MONITOR_DEFAULTTONULL) != IntPtr.Zero;
        }

        /// <summary>
        /// WebView2 places dialogs, tooltips and accessibility popups relative
        /// to remembered screen coordinates; it asks to be told when they move.
        /// </summary>
        private void notifyPositionChanged()
        {
            if (controller == IntPtr.Zero)
                return;
            WebView2Api.Method<WebView2Api.NoArgsDelegate>(
                controller, WebView2Api.Controller_NotifyParentWindowPositionChanged)(controller);
        }

        public void CloseFromHost()
        {
            endDrag();
            closed = true;
            // Not while the game quits: the window is then left to the thread
            // exit, and the timer handler returns for Stopping anyway.
            if (window != IntPtr.Zero && !OverlayHost.Stopping)
                KillTimer(window, CursorTimerId);
            clearStuckRecord();
            bool wasVisible = isVisible;
            isVisible = false;
            // A Show still waiting for the browser view is answered before
            // the view is torn down, with the one outcome a closed window has.
            VisibilityCall parked = parkedShow;
            parkedShow = null;
            settleVisibility(parked, VisibilityOutcome.Disposed);
            // Each native resource on its own: one failing close must not skip
            // the rest, and every pointer is nulled regardless so a retry can
            // never double-release.
            try
            {
                if (controller != IntPtr.Zero)
                {
                    IntPtr toClose = controller;
                    controller = IntPtr.Zero;
                    // Counted down before the calls that could throw: this view
                    // is gone either way, and leaving the count high would give
                    // every later windowed overlay a second browser it does not
                    // need.
                    if (!usesComposition)
                        OverlayHost.WindowedControllerClosed(windowedInMainEnvironment);
                    WebView2Api.Method<WebView2Api.NoArgsDelegate>(toClose, WebView2Api.Controller_Close)(toClose);
                    Marshal.Release(toClose);
                }
            }
            catch
            {
            }
            try
            {
                // get_CoreWebView2 handed out its own reference; Close() above
                // does not return it.
                if (webView != IntPtr.Zero)
                {
                    IntPtr toRelease = webView;
                    webView = IntPtr.Zero;
                    // The adopted navigation identity dies with the view; a
                    // straggler completion during teardown must not be matched
                    // against it.
                    haveActiveNavigation = false;
                    Marshal.Release(toRelease);
                }
            }
            catch
            {
            }
            try
            {
                if (window != IntPtr.Zero)
                {
                    IntPtr toDestroy = window;
                    window = IntPtr.Zero;
                    byHandle.Remove(toDestroy);
                    if (OverlayHost.Stopping)
                    {
                        // The game is quitting, and its thread may no longer
                        // answer: destroying the window that is the active
                        // one while a second window of the game still exists
                        // makes Windows send the game window the activation
                        // messages and wait for each answer, and the runtime
                        // waits for this thread without a bound (measured,
                        // rows 327-339). Nothing is lost by leaving it: the
                        // browser view is closed above, and Windows destroys
                        // the thread's windows itself when this thread ends,
                        // without a word to the owner. No foreground is
                        // handed over either - that is a call the game's
                        // thread would have to answer as well.
                        OverlayHost.LogDiagnostic("overlay '" + title + "': window left for the thread exit to destroy.");
                    }
                    else
                    {
                        // As in Hide: a window that held the foreground gives it
                        // to the game, asked before it goes.
                        bool held = holdsForegroundOnExit(OverlayHost.ForegroundWindow(), toDestroy);
                        OverlayHost.DestroyWindow(toDestroy);
                        handForegroundToGame(held);
                    }
                }
            }
            catch
            {
            }

            try
            {
                if (compositionController != IntPtr.Zero)
                {
                    IntPtr toRelease = compositionController;
                    compositionController = IntPtr.Zero;
                    // Before the release, for the same reason as above.
                    OverlayHost.ComposedControllerClosed();
                    Marshal.Release(toRelease);
                }
            }
            catch
            {
            }
            releaseDComp();

            controllerCallback?.Dispose();
            keyCallback?.Dispose();
            messageCallback?.Dispose();
            navigationStartingCallback?.Dispose();
            frameNavigationCallback?.Dispose();
            navigationCompletedCallback?.Dispose();
            contentLoadingCallback?.Dispose();
            sourceChangedCallback?.Dispose();
            newWindowCallback?.Dispose();
            permissionCallback?.Dispose();
            processFailedCallback?.Dispose();
            downloadStartingCallback?.Dispose();
            certificateCallback?.Dispose();
            scriptCompletedCallback?.Dispose();
            channelShimCallback?.Dispose();
            foreach (ComCallback callback in userScriptCallbacks)
                callback.Dispose();
            compositionCompleted?.Dispose();
            cursorChangedCallback?.Dispose();
            // On the overlay thread, where it was made. DestroyIcon does not
            // wait for any other thread, so this is also safe while the game
            // quits (measured against a game thread that does not dispatch:
            // probe rows SOB14 and SOB15).
            IntPtr lastCopy = cursorCopy;
            cursorCopy = IntPtr.Zero;
            cursorCopySource = IntPtr.Zero;
            destroyCursorCopy(lastCopy, true);
            // The controller is closed above, so a completion still owed to a
            // caller will never arrive: hand the memory back and answer every
            // waiting script with "no result" instead of leaving it hanging.
            foreach (ScriptCall pending in pendingScripts.ToArray())
            {
                pending.Callback.Dispose();
                if (pending.Settle())
                    answer(pending.Result, null);
            }
            pendingScripts.Clear();
            // Questions the page can no longer answer, for the same reason.
            if (requestTimer != null)
            {
                requestTimer.Dispose();
                requestTimer = null;
            }
            var openRequests = new List<PendingRequest>(pendingRequests.Values);
            pendingRequests.Clear();
            foreach (PendingRequest open in openRequests)
                answer(open.Answer, null);
            clearOutbox();
            OverlayHost.Unregister(this);
            // Same reasoning as in fail(): during shutdown this would only
            // wake a fallback while the game is going away. Closed used to
            // fire here regardless, as the one event with no shutdown gate;
            // since 1.11.0 it keeps the rule the others keep, because a
            // handler is a handler whichever event runs it.
            if (wasVisible && !OverlayHost.Stopping)
            {
                Closed?.Invoke();
                VisibilityChanged?.Invoke(false);
            }
        }

        private bool createWindow()
        {
            // Chroma-key HUD windows get their own class because the class
            // carries the background brush, and theirs must be the
            // transparency key: those are exactly the pixels the chroma key
            // later removes. Composition windows have no redirection surface
            // at all, so the brush - and the special class - are meaningless
            // there. The brush is created once and owned by the class for the
            // rest of the process; one per window would leak a GDI handle.
            bool chromaKeyHud = options.Transparent && !usesComposition;
            string className = chromaKeyHud ? HudWindowClassName : WindowClassName;
            if (chromaKeyHud && hudBrush == IntPtr.Zero)
            {
                hudBrush = CreateSolidBrush(TransparencyKey);
                if (hudBrush == IntPtr.Zero)
                {
                    // Without the key brush the chroma key has nothing to key
                    // out - the HUD would be an opaque sheet. Fail instead.
                    OverlayHost.LogWarning("the HUD key brush could not be created.");
                    return false;
                }
            }
            var windowClass = new OverlayHost.WNDCLASSEX
            {
                cbSize = Marshal.SizeOf(typeof(OverlayHost.WNDCLASSEX)),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(classProc),
                hInstance = OverlayHost.GetModuleHandle(null),
                lpszClassName = className,
                hbrBackground = chromaKeyHud
                    ? hudBrush
                    : (IntPtr)(COLOR_WINDOW + 1)
            };

            if (OverlayHost.RegisterClassEx(ref windowClass) == 0
                && Marshal.GetLastWin32Error() != ERROR_CLASS_ALREADY_EXISTS)
            {
                OverlayHost.LogWarning("could not register the overlay window class.");
                return false;
            }

            // An owned popup rather than a child window: Unity presents through
            // a flip-model swapchain, which does not composite child windows.
            uint style = WS_POPUP;
            if (options.Frame && !options.Transparent)
                style |= WS_CAPTION | WS_SYSMENU | WS_SIZEBOX;

            uint exStyle = WS_EX_TOOLWINDOW;
            byte alpha = opacityAsAlpha();
            if (usesComposition)
            {
                // No redirection surface: the DComp visual is the only pixel
                // source, which is what gives true per-pixel alpha. Interactive
                // HUDs keep receiving mouse messages; display-only ones must be
                // click-through - and WS_EX_TRANSPARENT only makes hit-testing
                // skip a window when WS_EX_LAYERED is set too (measured: the
                // composed HUD swallowed every click without it). Neither
                // variant may take focus. WS_EX_NOACTIVATE is enough for that
                // only while the window has an input state of its own; an
                // owned HUD shares the game's, and there the WM_MOUSEACTIVATE
                // answer and OverlayHost's keyboard guard are what hold.
                exStyle |= WS_EX_NOREDIRECTIONBITMAP | WS_EX_NOACTIVATE;
                if (!options.Interactive)
                    exStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT;
            }
            else if (options.Transparent)
            {
                // Layered for the chroma key; transparent and no-activate so the
                // mouse and the keyboard never leave the game.
                exStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
            }
            else if (alpha < byte.MaxValue)
            {
                exStyle |= WS_EX_LAYERED;
            }

            getBounds(out int x, out int y, out int width, out int height);
            window = OverlayHost.CreateWindowEx(
                exStyle,
                className,
                title,
                style,
                x, y, width, height,
                OverlayHost.GameWindow,
                IntPtr.Zero,
                OverlayHost.GetModuleHandle(null),
                IntPtr.Zero);

            if (window == IntPtr.Zero)
            {
                OverlayHost.LogWarning("could not create the overlay window, win32 error "
                    + Marshal.GetLastWin32Error() + ".");
                return false;
            }

            byHandle[window] = this;

            if (options.Frame && !options.Transparent)
                applyDarkFrame();

            if (usesComposition && !options.Interactive)
            {
                // A layered window shows nothing until its attributes are set;
                // fully opaque here - the per-pixel alpha comes from DComp.
                SetLayeredWindowAttributes(window, 0, byte.MaxValue, LWA_ALPHA);
            }

            if (chromaKeyHud)
            {
                uint flags = LWA_COLORKEY;
                if (alpha < byte.MaxValue)
                    flags |= LWA_ALPHA;
                if (!SetLayeredWindowAttributes(window, TransparencyKey, alpha, flags))
                {
                    // Same reasoning as the brush: no chroma key, no HUD.
                    OverlayHost.LogWarning("the HUD chroma key could not be applied, win32 error "
                        + Marshal.GetLastWin32Error() + ".");
                    return false;
                }
            }
            else if (alpha < byte.MaxValue)
            {
                SetLayeredWindowAttributes(window, 0, alpha, LWA_ALPHA);
            }

            return true;
        }

        /// <summary>
        /// A stock Windows title bar over a game breaks the picture, so the
        /// frame is recolored to a dark game-appropriate grey. Windows 11 takes
        /// the exact colors; Windows 10 only knows its dark mode; anything
        /// older keeps the stock frame. All of it is cosmetic, so every call
        /// may fail freely.
        /// </summary>
        private void applyDarkFrame()
        {
            uint caption = CaptionColor;
            if (DwmSetWindowAttribute(window, DWMWA_CAPTION_COLOR, ref caption, sizeof(uint)) == 0)
            {
                uint text = CaptionTextColor;
                DwmSetWindowAttribute(window, DWMWA_TEXT_COLOR, ref text, sizeof(uint));
                uint border = CaptionColor;
                DwmSetWindowAttribute(window, DWMWA_BORDER_COLOR, ref border, sizeof(uint));
            }
            else
            {
                uint darkMode = 1;
                DwmSetWindowAttribute(window, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(uint));
            }
        }

        private byte opacityAsAlpha()
        {
            double opacity = options.Opacity;
            if (double.IsNaN(opacity) || opacity >= 1.0)
                return byte.MaxValue;
            if (opacity < 0.15)
                opacity = 0.15;
            return (byte)Math.Round(opacity * byte.MaxValue);
        }

        /// <summary>
        /// A composition HUD needs a DComp device (no D3D device required) and
        /// an environment that can create composition controllers. Both checks
        /// are synchronous and cheap, so the mode is known before any window
        /// exists. The device is kept for the wiring later.
        /// </summary>
        private bool tryPrepareComposition()
        {
            try
            {
                if (DCompApi.DCompositionCreateDevice2(IntPtr.Zero, DCompApi.IID_DesktopDevice, out dcompDevice) != WebView2Api.S_OK
                    || dcompDevice == IntPtr.Zero)
                {
                    OverlayHost.LogWarning("no DirectComposition device"
                        + (options.Interactive ? "." : "; the HUD uses the chroma key instead."));
                    return false;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                // Missing dcomp.dll or a Windows too old to export the entry
                // point - either way composition is simply not available here.
                OverlayHost.LogWarning("DirectComposition is unavailable on this Windows"
                    + (options.Interactive ? "." : "; the HUD uses the chroma key instead."));
                return false;
            }

            Guid iid = WebView2Api.IID_Environment3;
            if (Marshal.QueryInterface(OverlayHost.EnvironmentFor(true), ref iid, out IntPtr environment3) != WebView2Api.S_OK
                || environment3 == IntPtr.Zero)
            {
                OverlayHost.LogWarning("this WebView2 runtime cannot host composition"
                    + (options.Interactive ? "." : "; the HUD uses the chroma key instead."));
                releaseDComp();
                return false;
            }
            Marshal.Release(environment3);
            return true;
        }

        /// <summary>
        /// The composed path: the browser draws into a DirectComposition
        /// visual instead of child windows, which is what makes true
        /// per-pixel alpha and input forwarding possible. The controller that
        /// comes back also answers for ICoreWebView2Controller, so the whole
        /// existing configuration path applies unchanged.
        /// </summary>
        private bool createComposedView()
        {
            Guid iid3 = WebView2Api.IID_Environment3;
            if (Marshal.QueryInterface(OverlayHost.EnvironmentFor(true), ref iid3, out IntPtr environment3) != WebView2Api.S_OK
                || environment3 == IntPtr.Zero)
            {
                fail(OverlayFailure.CompositionUnavailable, "the composition environment disappeared.");
                return false;
            }

            compositionCompleted = new ComCallback(WebView2Api.IID_CompositionControllerCompleted, (int result, IntPtr pointer) =>
            {
                if (closed)
                {
                    // The delivered pointer is the COMPOSITION controller,
                    // whose own vtable ends long before the plain controller's
                    // Close slot - calling slot 24 on it would jump into
                    // arbitrary memory. Close through the QI'd controller
                    // interface, like the success path does.
                    if (result == WebView2Api.S_OK && pointer != IntPtr.Zero)
                    {
                        Guid iidClose = WebView2Api.IID_Controller;
                        if (Marshal.QueryInterface(pointer, ref iidClose, out IntPtr asController) == WebView2Api.S_OK
                            && asController != IntPtr.Zero)
                        {
                            WebView2Api.Method<WebView2Api.NoArgsDelegate>(asController, WebView2Api.Controller_Close)(asController);
                            Marshal.Release(asController);
                        }
                    }
                    return WebView2Api.S_OK;
                }
                if (result != WebView2Api.S_OK || pointer == IntPtr.Zero)
                {
                    fail(OverlayFailure.ViewFailed, "the composed browser view failed, hr=0x" + result.ToString("X8") + ".");
                    return WebView2Api.S_OK;
                }

                compositionController = pointer;
                Marshal.AddRef(compositionController);
                // From here the main browser will not create a windowed view;
                // the host needs to know so the next one gets a browser that
                // will.
                OverlayHost.ComposedControllerOpened();

                // The same object speaks the plain controller interface; the
                // QI hands over its own reference, so no extra AddRef here.
                Guid iidController = WebView2Api.IID_Controller;
                if (Marshal.QueryInterface(compositionController, ref iidController, out controller) != WebView2Api.S_OK
                    || controller == IntPtr.Zero)
                {
                    fail(OverlayFailure.ViewFailed, "the composed view does not answer as a controller.");
                    return WebView2Api.S_OK;
                }

                try
                {
                    if (!wireVisualTree())
                    {
                        fail(OverlayFailure.CompositionUnavailable, "the composition visual tree could not be wired.");
                        return WebView2Api.S_OK;
                    }
                    subscribeToCursor();
                    configure();
                }
                catch (Exception ex)
                {
                    fail(OverlayFailure.ViewFailed, "composed configuration threw (" + ex.GetType().Name + ": " + ex.Message + ").");
                }
                return WebView2Api.S_OK;
            });

            int hr = WebView2Api.Method<WebView2Api.CreateControllerDelegate>(
                environment3, WebView2Api.Environment3_CreateCompositionController)(
                environment3, window, compositionCompleted.Pointer);
            Marshal.Release(environment3);
            if (hr != WebView2Api.S_OK)
            {
                fail(OverlayFailure.ViewFailed, "could not request a composed browser view, hr=0x" + hr.ToString("X8") + ".");
                return false;
            }
            return true;
        }

        private bool wireVisualTree()
        {
            int hrTarget = WebView2Api.Method<DCompApi.CreateTargetForHwndDelegate>(
                dcompDevice, DCompApi.Device_CreateTargetForHwnd)(dcompDevice, window, 1, out dcompTarget);
            int hrVisual = WebView2Api.Method<WebView2Api.GetPointerDelegate>(
                dcompDevice, DCompApi.Device_CreateVisual)(dcompDevice, out dcompVisual);
            if (hrTarget != WebView2Api.S_OK || hrVisual != WebView2Api.S_OK
                || dcompTarget == IntPtr.Zero || dcompVisual == IntPtr.Zero)
                return false;

            int hrRoot = WebView2Api.Method<WebView2Api.PutPointerDelegate>(
                compositionController, WebView2Api.Composition_PutRootVisualTarget)(compositionController, dcompVisual);
            int hrSetRoot = WebView2Api.Method<WebView2Api.PutPointerDelegate>(
                dcompTarget, DCompApi.Target_SetRoot)(dcompTarget, dcompVisual);
            int hrCommit = WebView2Api.Method<WebView2Api.NoArgsDelegate>(dcompDevice, DCompApi.Device_Commit)(dcompDevice);
            return hrRoot == WebView2Api.S_OK && hrSetRoot == WebView2Api.S_OK && hrCommit == WebView2Api.S_OK;
        }

        /// <summary>
        /// In visual hosting the browser cannot set the mouse cursor itself;
        /// it announces what it wants and the window applies it (see
        /// <see cref="applyCursor"/>): on WM_SETCURSOR, and straight from here
        /// while the pointer is on this window, so that a pointer that rests
        /// still gets the cursor the page has changed to - without that it
        /// waited for the next mouse move. Only interactive windows listen: a
        /// display-only one is click-through and never asked for a cursor.
        /// </summary>
        private void subscribeToCursor()
        {
            if (!options.Interactive)
                return;
            cursorChangedCallback = new ComCallback(WebView2Api.IID_CursorChanged, (IntPtr sender, IntPtr args) =>
            {
                // Nothing to read from a window that is closed: the controller
                // is gone, and a straggler of the browser may still call.
                if (closed || compositionController == IntPtr.Zero)
                    return WebView2Api.S_OK;
                // The handle first: it is usually alive here - the browser frees
                // it when it announces the next one - but after a button
                // release it was measured freed within a millisecond of the
                // announcement, sometimes already when the library selects it
                // right after this read (see applyCursor), and the order
                // matters: reading the system id before it broke two rows of
                // cursor-image.
                IntPtr handle = IntPtr.Zero;
                int hr = WebView2Api.Method<WebView2Api.GetPointerDelegate>(
                    compositionController, WebView2Api.Composition_GetCursor)(compositionController, out handle);
                WebView2Api.Method<WebView2Api.GetUIntDelegate>(
                    compositionController, WebView2Api.Composition_GetSystemCursorId)(compositionController, out uint cursorId);
                currentCursor = LoadCursor(IntPtr.Zero, (IntPtr)cursorId);
                cursorChanges++;
                // An image of the page (a handle, system id 0): keep a copy of
                // it, made now while the handle is alive, for the case that the
                // browser goes on naming it after it has freed it. Anything else
                // drops the copy. A failed CopyIcon just means there is none.
                IntPtr previousCopy = cursorCopy;
                if (hr == WebView2Api.S_OK && handle != IntPtr.Zero && cursorId == 0)
                {
                    IntPtr copy = CopyIcon(handle);
                    cursorCopy = copy;
                    cursorCopySource = copy != IntPtr.Zero ? handle : IntPtr.Zero;
                }
                else
                {
                    cursorCopy = IntPtr.Zero;
                    cursorCopySource = IntPtr.Zero;
                }
                // The new cursor is shown at once when the pointer is on this
                // window and it is visible, or the window holds the capture. Not
                // otherwise: the cursor belongs to the input queue the game's
                // window shares, and the pointer may be over the game.
                if ((pointerOver && isVisible) || GetCapture() == window)
                    applyCursor();
                // After the new cursor is set: a copy that is still the
                // thread's cursor when it is destroyed stays that cursor, as a
                // destroyed object that is kept alive, until another one
                // replaces it.
                destroyCursorCopy(previousCopy, false);
                // A pointer that rests gets no WM_SETCURSOR, so nothing would
                // notice that the handle just announced is already dead. Look
                // at it again shortly.
                if (options.RecoverStuckCursor && hr == WebView2Api.S_OK && handle != IntPtr.Zero
                    && cursorId == 0 && pointerOver && isVisible)
                    armCursorTimer(RestCheckMilliseconds);
                return WebView2Api.S_OK;
            });
            WebView2Api.Method<WebView2Api.AddEventDelegate>(
                compositionController, WebView2Api.Composition_AddCursorChanged)(
                compositionController, cursorChangedCallback.Pointer, out _);
        }

        /// <summary>
        /// Destroys a copy. One that is the thread's cursor stays selected and
        /// alive as a zombie until another SetCursor on this thread, which is
        /// one object and ends by itself while overlays are answering. When the
        /// window closes, the newest copy is swapped for the arrow first. An
        /// older copy that was destroyed while it was the thread's cursor (the
        /// pointer had left the window and nothing set a cursor since) stays
        /// selected, one object and the old picture, until the next SetCursor
        /// on this thread.
        /// </summary>
        private void destroyCursorCopy(IntPtr copy, bool closing)
        {
            if (copy == IntPtr.Zero)
                return;
            if (closing && GetCursor() == copy)
                SetCursor(LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW));
            DestroyIcon(copy);
        }

        /// <summary>
        /// Sets the cursor the page asks for, on the overlay thread: when the
        /// system asks (WM_SETCURSOR over the client area) and from
        /// CursorChanged while the pointer is on this window. Read here and
        /// not earlier: the header says the HCURSOR "can be freed" by the
        /// browser, so it is the browser's and is used the moment it is read.
        /// Neither getter works off this thread (UI_E_WRONG_THREAD).
        ///
        /// The rule: the cursor on screen is the one the browser last
        /// announced. The browser's own handle is set whenever it is alive,
        /// not a copy of it: that handle is what the browser itself would set,
        /// and the copy exists only for the one case in which that handle
        /// cannot be shown. A handle the browser has freed is not a new
        /// announcement, so it never changes what is shown: if it is still on
        /// screen it stays, and if it is gone the library shows its own copy
        /// of that image, made when the browser announced it. The handle is
        /// usually alive when CursorChanged is delivered and freed when the
        /// next one is, and the browser can go on naming it for a while after
        /// that (with it cleared to NULL first, as 1.13.0 did, for seconds).
        /// Nothing ever sets a NULL cursor: that clear turned a freed image
        /// into the arrow and, on a real display, left the pointer without a
        /// cursor for single frames.
        ///
        /// Whether a handle is alive is told by SetCursor itself, which never
        /// replaces a live cursor with a dead one (FAULT-TESTS rows 340-344).
        /// For a handle that is already the thread's cursor it returns that
        /// handle when it is alive and NULL when it has been destroyed, and
        /// changes nothing either way - a cursor destroyed while it is the
        /// thread's cursor stays that cursor, and stays on screen, until
        /// another one replaces it, so GetCursor() == handle says nothing
        /// about life. For any other handle SetCursor replaces the cursor when
        /// the handle is alive and fails (ERROR_INVALID_CURSOR_HANDLE) without
        /// changing anything when it is not, so GetCursor() afterwards tells
        /// which. The last error is not used.
        ///
        /// The browser answers three ways: a handle (a system cursor and a
        /// CSS image cursor alike, the latter with system id 0), no handle and
        /// system id 0 for `cursor: none` and for a fully transparent image
        /// (answered with the arrow, see below), and a failed call. The handle
        /// is read first and the system id only when it is needed: a freed
        /// handle with a system id gets that system cursor (the id is fresh);
        /// a freed handle without one leaves what is on screen, or shows the
        /// copy if that handle's image is gone from the thread, or the arrow
        /// if there is no copy of it. `none` gets the arrow too: the browser's
        /// answer for it does not change when the pointer returns to a plain
        /// page (FAULT-TESTS row 140), so hiding the cursor left the player
        /// without one over the whole page. A failed call falls back to the
        /// system cursor CursorChanged last reported, the only path before
        /// get_Cursor was bound, and ends at the arrow.
        ///
        /// The handle is not always alive when CursorChanged is delivered.
        /// Measured with a real pointer (runtime 158.0.4370.61, a page of
        /// image cursors, real clicks over 150 s): about 22 ms after a
        /// button release, when the pointer crosses to another cursor region
        /// in the same moment, the browser sometimes announces a handle that
        /// it frees within about a millisecond (alive when the library
        /// copies it, gone when the library selects it right after), and
        /// then announces nothing more: it has moved on to a cursor it never
        /// announced, and get_Cursor goes on returning the freed handle. What
        /// is shown is then the old image or the arrow, the wrong cursor.
        /// That happened up to 4 times in 150 s of real clicks without the
        /// recovery. It lasts until the page's cursor next changes, 5.9 to
        /// 12.2 s in a player's session; on a page with an image cursor in
        /// every region it lasted 102 s and 145 s in two runs, although the
        /// pointer went on changing regions.
        ///
        /// What ended it every time (35 of 35 with real clicks) is a mouse
        /// move to a point outside the page followed at once by a move back
        /// to where the pointer is: the browser then announces twice, the
        /// arrow for the outside point 0.2 to 0.8 ms later and the cursor of
        /// the position, with a live handle, 0.7 to 1.5 ms after the pair. A
        /// leave alone does not end it, and under a held button (the capture)
        /// neither does the outside move. The page sees the pointer leave and
        /// come back, which is why OverlayOptions.RecoverStuckCursor can
        /// switch it off. Counted per nudge on the probe's page (row CC35b):
        /// one mouseleave and one mouseenter on the root element and on the
        /// element under the pointer, one mouseout and one mouseover, one
        /// pointerleave and one pointerenter, one mousemove at the pointer's
        /// position and none for the point outside, the enter about a
        /// millisecond after the leave (0.4 to 1.2 ms in ten pairs). It is
        /// made (nudgeStuckCursor) only for a freed name that has lasted
        /// 100 ms with no newer announcement, because a healthy browser names
        /// a freed handle for a moment as well (1.2% of image announcements,
        /// median 0.1 to 0.2 ms per run, nothing seen between 1 and 100 ms):
        /// acting at first sight gave 39 nudges in 150 s of real clicks,
        /// waiting 100 ms gave one in each of three runs. noteFreedName keeps
        /// the record and its one-shot timer; the timer is also armed after
        /// an announced image, because a resting pointer gets no WM_SETCURSOR
        /// and nothing else would look. No nudge is sent within 50 ms after a
        /// button went up, as a precaution, since the state begins in that
        /// window: one of 19 nudges sent within 50 ms of a release (14.8 ms
        /// after it, in a build that still cleared the cursor to NULL) was
        /// followed by an image that was freed again within 20 ms, and the
        /// next nudge, 167 ms later, ended it. Nudges are at least 500 ms
        /// apart whatever the record, and at most three are sent for one
        /// record. A record starts again with the next freed name, so only
        /// the 500 ms spacing bounds a browser that is stuck again after
        /// every nudge. The move back goes to the last position the page was
        /// sent, or, once the page was told the pointer left (WM_MOUSELEAVE,
        /// Hide, click-through), to where the system says the pointer is;
        /// if that is not over the window, nothing is sent.
        ///
        /// Three counters are always kept (cursorFreedNames,
        /// cursorCopiesShown, cursorNudges), one diagnostic line is written
        /// the first time the copy is shown for a handle, and one for every
        /// nudge.
        /// </summary>
        private void applyCursor()
        {
            freedSeen = IntPtr.Zero;
            showCursor();
            noteFreedName(freedSeen);
        }

        /// <summary>
        /// Keeps the record of the freed name the browser goes on naming:
        /// zero (an answer that was not a freed name) clears it, a handle or
        /// an announcement different from the record's starts a new one and
        /// arms the timer for the persistence time, and the same one after
        /// that time is nudged.
        /// </summary>
        private void noteFreedName(IntPtr freed)
        {
            if (freed == IntPtr.Zero)
            {
                clearStuckRecord();
                return;
            }
            if (!options.RecoverStuckCursor)
            {
                clearStuckRecord();
                return;
            }
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (stuckSince == 0 || stuckHandle != freed || stuckChanges != cursorChanges)
            {
                stuckHandle = freed;
                stuckChanges = cursorChanges;
                stuckSince = now;
                stuckNudges = 0;
                armCursorTimer((uint)StuckPersistMilliseconds);
                return;
            }
            long lasted = ticksToMilliseconds(now - stuckSince);
            if (lasted < StuckPersistMilliseconds)
            {
                armCursorTimer((uint)Math.Max(1, StuckPersistMilliseconds - lasted));
                return;
            }
            nudgeStuckCursor(now, lasted);
        }

        private void clearStuckRecord()
        {
            stuckHandle = IntPtr.Zero;
            stuckChanges = 0;
            stuckSince = 0;
            stuckNudges = 0;
            // stuckLastNudge stays: the spacing of nudges is the window's, not
            // the record's. A nudge itself makes the browser announce, which
            // clears the record, and a browser that goes dead again after each
            // nudge would otherwise be nudged every 150 ms.
        }

        private static long ticksToMilliseconds(long ticks) =>
            ticks * 1000 / System.Diagnostics.Stopwatch.Frequency;

        /// <summary>
        /// Arms the one-shot cursor timer. Never while the game quits: the
        /// window is then left for the thread exit and nothing may be added
        /// to it. SetTimer on this thread's own window does not wait for
        /// another thread. There is one timer id and so one pending deadline:
        /// arming replaces it, and every firing looks at the record again and
        /// arms what is still due.
        /// </summary>
        private void armCursorTimer(uint milliseconds)
        {
            if (closed || OverlayHost.Stopping || window == IntPtr.Zero)
                return;
            SetTimer(window, CursorTimerId, milliseconds, IntPtr.Zero);
        }

        /// <summary>
        /// The recovery: a move to a point outside the page and one back to
        /// where the pointer is (see applyCursor). Only with the pointer over
        /// the visible window and no button down; with a button down it is
        /// asked again later, because under the capture the outside move does
        /// not help and would disturb a drag.
        /// </summary>
        private void nudgeStuckCursor(long now, long lasted)
        {
            if (!options.RecoverStuckCursor || closed || OverlayHost.Stopping || !isVisible
                || !pointerOver || compositionController == IntPtr.Zero || window == IntPtr.Zero)
                return;
            if (mouseButtonsDown != 0)
            {
                armCursorTimer((uint)StuckPersistMilliseconds);
                return;
            }
            if (stuckNudges >= StuckMaxNudges)
                return;
            if (lastButtonUp != 0)
            {
                // Also for a retry: whatever falls due inside the quiet time
                // is asked again for the rest of it.
                long afterUp = ticksToMilliseconds(now - lastButtonUp);
                if (afterUp < ButtonUpQuietMilliseconds)
                {
                    armCursorTimer((uint)Math.Max(1, ButtonUpQuietMilliseconds - afterUp));
                    return;
                }
            }
            if (stuckLastNudge != 0)
            {
                long since = ticksToMilliseconds(now - stuckLastNudge);
                if (since < StuckRetryMilliseconds)
                {
                    armCursorTimer((uint)Math.Max(1, StuckRetryMilliseconds - since));
                    return;
                }
            }
            if (!GetClientRect(window, out WebView2Api.RECT client))
                return;
            int x, y;
            if (haveMouse && pointInClient(lastMouseX, lastMouseY))
            {
                x = lastMouseX;
                y = lastMouseY;
            }
            else
            {
                var point = new POINT();
                if (!GetCursorPos(out point))
                    return;
                ScreenToClient(window, ref point);
                if (!pointInClient(point.x, point.y))
                    return;
                x = point.x;
                y = point.y;
            }
            int keys = lastMouseKeys & ~(MK_LBUTTON | MK_RBUTTON | MK_MBUTTON | MK_XBUTTON1 | MK_XBUTTON2);
            // The record and the timer first: the calls below may deliver
            // announcements before they return.
            stuckNudges++;
            stuckLastNudge = now;
            cursorNudges++;
            if (stuckNudges < StuckMaxNudges)
                armCursorTimer((uint)StuckRetryMilliseconds);
            OverlayHost.LogDiagnostic("overlay '" + title + "': the browser has named a freed cursor for "
                + lasted + " ms; sending a mouse move outside the page and back (attempt "
                + stuckNudges + " of " + StuckMaxNudges + "). The page sees a mouseleave and a mouseenter.");
            sendMouse((int)WM_MOUSEMOVE, keys, 0, client.right + NudgeMargin, client.bottom + NudgeMargin);
            sendMouse((int)WM_MOUSEMOVE, keys, 0, x, y);
        }

        private void showCursor()
        {
            IntPtr handle = IntPtr.Zero;
            int hr = -1;
            bool freedName = false, onThread = false;
            if (compositionController != IntPtr.Zero)
            {
                hr = WebView2Api.Method<WebView2Api.GetPointerDelegate>(
                    compositionController, WebView2Api.Composition_GetCursor)(compositionController, out handle);
                if (hr == WebView2Api.S_OK && handle != IntPtr.Zero)
                {
                    onThread = GetCursor() == handle;
                    IntPtr previous = SetCursor(handle);
                    if (onThread ? previous == handle : GetCursor() == handle)
                        return;
                    freedName = true;
                    cursorFreedNames++;
                }

                uint systemId = 0;
                int hrId = WebView2Api.Method<WebView2Api.GetUIntDelegate>(
                    compositionController, WebView2Api.Composition_GetSystemCursorId)(compositionController, out systemId);
                if (hrId == WebView2Api.S_OK && systemId != 0)
                {
                    IntPtr system = LoadCursor(IntPtr.Zero, (IntPtr)systemId);
                    SetCursor(system != IntPtr.Zero ? system : LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW));
                    return;
                }
                if (freedName)
                {
                    // The three answers below (still on screen, the copy, the
                    // arrow) are what the recovery looks at; a system cursor
                    // named alongside is a live answer and is not.
                    freedSeen = handle;
                    // Still on screen: it stays.
                    if (onThread)
                        return;
                    if (cursorCopy != IntPtr.Zero && cursorCopySource == handle)
                    {
                        SetCursor(cursorCopy);
                        cursorCopiesShown++;
                        if (cursorCopyReported != handle)
                        {
                            cursorCopyReported = handle;
                            OverlayHost.LogDiagnostic("overlay '" + title + "': the browser named a cursor it had already freed; showing the library's own copy of it.");
                        }
                        return;
                    }
                    SetCursor(LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW));
                    return;
                }
                if (hrId == WebView2Api.S_OK && hr == WebView2Api.S_OK)
                {
                    // No handle and system id 0 from two calls that both
                    // worked: `cursor: none`, or a fully transparent image.
                    // Not honoured. Measured with a real mouse (FAULT-TESTS
                    // row 140, CIR4, runtime 158.0.4370.61), the browser goes
                    // on answering this way after the pointer has left the
                    // element for the plain page, so hiding the cursor left the
                    // player without one over the whole page. The arrow is the
                    // one answer that is right in both cases.
                    SetCursor(LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW));
                    return;
                }
            }
            SetCursor(currentCursor != IntPtr.Zero ? currentCursor : LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW));
        }

        private void releaseDComp()
        {
            try
            {
                if (dcompVisual != IntPtr.Zero) { Marshal.Release(dcompVisual); dcompVisual = IntPtr.Zero; }
            }
            catch
            {
            }
            try
            {
                if (dcompTarget != IntPtr.Zero) { Marshal.Release(dcompTarget); dcompTarget = IntPtr.Zero; }
            }
            catch
            {
            }
            try
            {
                if (dcompDevice != IntPtr.Zero) { Marshal.Release(dcompDevice); dcompDevice = IntPtr.Zero; }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Asks the browser to render nothing where the page paints nothing.
        /// Those pixels then show this window's key-color background, which the
        /// chroma key in turn replaces with the game. Needs the Controller2
        /// interface, present in every WebView2 runtime from 2021 on.
        /// </summary>
        private bool applyTransparentBackground()
        {
            Guid iid = WebView2Api.IID_Controller2;
            if (Marshal.QueryInterface(controller, ref iid, out IntPtr controller2) != WebView2Api.S_OK
                || controller2 == IntPtr.Zero)
            {
                OverlayHost.LogWarning("this WebView2 runtime cannot make a HUD transparent; update it.");
                return false;
            }

            try
            {
                // COREWEBVIEW2_COLOR {A,R,G,B} by value; zero is fully transparent.
                int hr = WebView2Api.Method<WebView2Api.PutColorDelegate>(
                    controller2, WebView2Api.Controller2_PutDefaultBackgroundColor)(controller2, 0u);
                if (hr != WebView2Api.S_OK)
                {
                    OverlayHost.LogWarning("transparent background failed, hr=0x" + hr.ToString("X8") + ".");
                    return false;
                }
                return true;
            }
            finally
            {
                Marshal.Release(controller2);
            }
        }

        private IntPtr wndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            // A managed exception must never unwind into native frames.
            try
            {
                if (dragging && handleDrag(message, lParam))
                    return IntPtr.Zero;
                switch (message)
                {
                    case WM_CLOSE:
                        Hide();
                        return IntPtr.Zero;
                    case WM_SIZE:
                        fitToClientArea();
                        return IntPtr.Zero;
                    case WM_MOVE:
                        notifyPositionChanged();
                        break;
                    case WM_EXITSIZEMOVE:
                        // The player finished dragging or resizing: that spot
                        // is the one to reopen at.
                        saveBounds();
                        return IntPtr.Zero;
                    case WM_GETMINMAXINFO:
                        // The same floor the restore path clamps to, so a live
                        // window can never be resized below what a later
                        // session would accept.
                        if (options.Frame && !options.Transparent && lParam != IntPtr.Zero)
                        {
                            Marshal.WriteInt32(lParam, 24, minimumWidth);   // ptMinTrackSize.x
                            Marshal.WriteInt32(lParam, 28, minimumHeight);  // ptMinTrackSize.y
                            return IntPtr.Zero;
                        }
                        break;
                    case WM_TIMER:
                        if (wParam.ToInt64() == TrackTimerId)
                        {
                            followGameWindow();
                            return IntPtr.Zero;
                        }
                        if (wParam.ToInt64() == QueueTimerId)
                        {
                            KillTimer(hwnd, QueueTimerId);
                            if (closed || OverlayHost.Stopping)
                                return IntPtr.Zero;
                            if (targetQueued)
                                handOverOverdueTarget();
                            else if (awaitingNavigationStart && startIsOwed())
                                armQueueTimer();
                            else
                                reconcileSilentMove(true);
                            return IntPtr.Zero;
                        }
                        if (wParam.ToInt64() == CursorTimerId)
                        {
                            // One-shot: stopped first, so whatever the check
                            // arms again is the only timer left.
                            KillTimer(hwnd, CursorTimerId);
                            if (closed || OverlayHost.Stopping)
                                return IntPtr.Zero;
                            if ((pointerOver && isVisible) || GetCapture() == window)
                                applyCursor();
                            return IntPtr.Zero;
                        }
                        break;
                    case WM_MOUSEACTIVATE:
                        // A click into a HUD reaches the page, but it never
                        // activates the HUD. WS_EX_NOACTIVATE alone does not
                        // hold for a window the game owns: the two threads
                        // then share one input state, and the default answer
                        // let the click take the foreground and the keyboard
                        // from the game (measured, probe mode hud-focus). The
                        // other half is OverlayHost's keyboard guard, which
                        // refuses the focus the browser asks for on a press.
                        if (options.Transparent)
                            return (IntPtr)MA_NOACTIVATE;
                        break;
                    case WM_MOUSEMOVE:
                    case WM_LBUTTONDOWN:
                    case WM_LBUTTONUP:
                    case WM_RBUTTONDOWN:
                    case WM_RBUTTONUP:
                    case WM_MBUTTONDOWN:
                    case WM_MBUTTONUP:
                    case WM_MOUSEWHEEL:
                    case WM_MOUSEHWHEEL:
                        if (usesComposition && options.Interactive)
                        {
                            forwardMouse(message, wParam, lParam);
                            return IntPtr.Zero;
                        }
                        break;
                    case WM_XBUTTONDOWN:
                    case WM_XBUTTONUP:
                        if (usesComposition && options.Interactive)
                        {
                            forwardMouse(message, wParam, lParam);
                            // MSDN: X-button messages report handled as TRUE.
                            return (IntPtr)1;
                        }
                        break;
                    case WM_MOUSELEAVE:
                        if (usesComposition && options.Interactive)
                        {
                            trackingMouseLeave = false;
                            pointerOver = false;
                            // The page is told the pointer left, so the place it
                            // was last sent is no longer where the pointer is. A
                            // recovery that falls due when the pointer comes back
                            // (WM_SETCURSOR arrives before the mouse move) then
                            // asks the system for the position instead of
                            // sending the page back to where the pointer left.
                            haveMouse = false;
                            sendMouse(WebView2Api.MouseEventLeave, 0, 0, 0, 0);
                            return IntPtr.Zero;
                        }
                        break;
                    case WM_CAPTURECHANGED:
                        // Windows can revoke capture without a button-up
                        // (Alt-Tab, another SetCapture, WM_CANCELMODE). The
                        // counter must resynchronize or it stays offset for
                        // the window's remaining lifetime, and the page needs
                        // a leave so its pressed/hover state resets too.
                        if (usesComposition && options.Interactive
                            && lParam != window && mouseButtonsDown > 0)
                        {
                            mouseButtonsDown = 0;
                            sendMouse(WebView2Api.MouseEventLeave, 0, 0, 0, 0);
                        }
                        break;
                    case WM_SETCURSOR:
                        // Visual hosting cannot set the cursor itself, so the
                        // window answers for the browser. Only over the client
                        // area: anywhere else the window is not the page.
                        if (usesComposition && options.Interactive
                            && ((int)(lParam.ToInt64() & 0xFFFF)) == HTCLIENT)
                        {
                            // The system asks only the window the pointer is
                            // over; while a capture is held it is documented
                            // to ask nobody (not measured here), which is why
                            // the CursorChanged handler applies the cursor
                            // itself for the window that holds the capture.
                            // So this is also the answer to "is it over this
                            // window" for a pointer that rests under a window
                            // that was just shown: no mouse message comes
                            // until it moves. The leave is asked for here so
                            // the flag does not outlive the pointer.
                            if (isVisible)
                            {
                                pointerOver = true;
                                armMouseLeave();
                            }
                            applyCursor();
                            return (IntPtr)1;
                        }
                        break;
                    case WM_KEYDOWN:
                    case WM_SYSKEYDOWN:
                        // Reached when the frame itself holds the keyboard, for
                        // instance right after dragging the window: neither the
                        // page nor the game sees the key then.
                        onKey(wParam.ToInt32());
                        return IntPtr.Zero;
                }
            }
            catch
            {
            }

            return OverlayHost.DefWindowProc(hwnd, message, wParam, lParam);
        }

        private void setControllerVisible(bool visible)
        {
            if (controller == IntPtr.Zero)
                return;
            WebView2Api.Method<WebView2Api.PutBoolDelegate>(controller, WebView2Api.Controller_PutIsVisible)(
                controller, visible ? 1 : 0);
        }

        private void fitToClientArea()
        {
            if (controller == IntPtr.Zero || window == IntPtr.Zero)
                return;
            if (!GetClientRect(window, out WebView2Api.RECT client))
                return;
            WebView2Api.Method<WebView2Api.PutBoundsDelegate>(controller, WebView2Api.Controller_PutBounds)(
                controller, client);
        }

        private void positionOverGame()
        {
            getBounds(out int x, out int y, out int width, out int height);
            // NOACTIVATE matters for HUDs: SetWindowPos would otherwise
            // activate the window and undo everything WS_EX_NOACTIVATE built.
            // A panel is activated on purpose, in applyShow().
            SetWindowPos(window, IntPtr.Zero, x, y, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
        }

        private void getBounds(out int x, out int y, out int width, out int height)
        {
            // The remembered spot wins - unless it is no longer on any screen
            // (monitor unplugged, resolution changed), then the default takes
            // over so the window cannot get lost. A sub-minimum stored size is
            // clamped rather than rejected: throwing away the position because
            // the size was small would reset exactly the window the player
            // customized most.
            if (remembersBounds
                && BoundsStore.TryGet(persistenceKey, out BoundsStore.StoredBounds stored)
                && stored.Width > 0 && stored.Height > 0
                && isOnAnyScreen(stored.X, stored.Y, stored.Width, stored.Height))
            {
                x = stored.X;
                y = stored.Y;
                width = Math.Max(stored.Width, minimumWidth);
                height = Math.Max(stored.Height, minimumHeight);
                return;
            }

            width = options.Width;
            height = options.Height;

            // Measure the game picture; when that fails (window not found, or
            // gone mid-shutdown) the primary screen stands in, so a default
            // size never collapses to a zero-sized window.
            IntPtr owner = OverlayHost.GameWindow;
            var topLeft = new POINT();
            int clientWidth;
            int clientHeight;
            if (owner != IntPtr.Zero
                && GetClientRect(owner, out WebView2Api.RECT client)
                && ClientToScreen(owner, ref topLeft))
            {
                clientWidth = client.right - client.left;
                clientHeight = client.bottom - client.top;
            }
            else
            {
                topLeft = new POINT();
                clientWidth = GetSystemMetrics(SM_CXSCREEN);
                clientHeight = GetSystemMetrics(SM_CYSCREEN);
            }
            if (options.Transparent)
            {
                // A HUD's natural canvas is the whole game picture; the page
                // decides where on it something appears.
                if (options.Width <= 0)
                    width = clientWidth;
                if (options.Height <= 0)
                    height = clientHeight;
                x = topLeft.x;
                y = topLeft.y;
                return;
            }

            if (options.Width <= 0)
                width = Math.Max(640, (int)(clientWidth * 0.8));
            if (options.Height <= 0)
                height = Math.Max(480, (int)(clientHeight * 0.85));
            // Only a minimum the mod asked for: the library's own floor never
            // applied to the size a mod chose, and does not start to now.
            if (options.MinWidth > 0)
                width = Math.Max(width, options.MinWidth);
            if (options.MinHeight > 0)
                height = Math.Max(height, options.MinHeight);
            x = topLeft.x + Math.Max(0, (clientWidth - width) / 2);
            y = topLeft.y + Math.Max(0, (clientHeight - height) / 2);
        }

        private const string WindowClassName = "WebOverlayWindow";
        private const string HudWindowClassName = "WebOverlayHudWindow";

        /// <summary>
        /// COLORREF (0x00BBGGRR) of rgb(3,1,3): dark enough that antialiased
        /// edges blending towards it stay invisible, and unlikely enough that no
        /// page paints it on purpose.
        /// </summary>
        private const uint TransparencyKey = 0x00030103;

        /// <summary>One brush per process; the HUD window class owns it forever.</summary>
        private static IntPtr hudBrush;

        // COLORREF (0x00BBGGRR): a dark desaturated grey close to the game's
        // own panels (#1B1C17), with the light grey the game uses for text.
        private const uint CaptionColor = 0x00171C1B;
        private const uint CaptionTextColor = 0x00BDCDD0;

        private const uint DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const uint DWMWA_BORDER_COLOR = 34;
        private const uint DWMWA_CAPTION_COLOR = 35;
        private const uint DWMWA_TEXT_COLOR = 36;

        private const int COLOR_WINDOW = 5;
        private const int ERROR_CLASS_ALREADY_EXISTS = 1410;
        private const uint WS_POPUP = 0x80000000;
        private const uint WS_CAPTION = 0x00C00000;
        private const uint WS_SYSMENU = 0x00080000;
        private const uint WS_SIZEBOX = 0x00040000;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        // SetWindowLongPtrW only exists on 64-bit; the game is 64-bit, so the
        // 32-bit fallback other code carries is not needed here.
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

        private const int GWL_EXSTYLE = -20;
        private const uint WS_EX_LAYERED = 0x00080000;
        private const uint WS_EX_TRANSPARENT = 0x00000020;
        private const uint WS_EX_NOACTIVATE = 0x08000000;
        private const uint LWA_COLORKEY = 0x1;
        private const uint LWA_ALPHA = 0x2;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_SIZE = 0x0005;
        private const uint WM_MOVE = 0x0003;
        private const uint WM_TIMER = 0x0113;
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_SYSKEYDOWN = 0x0104;
        private const uint WM_NCDESTROY = 0x0082;
        private const uint WM_EXITSIZEMOVE = 0x0232;
        private const uint WM_GETMINMAXINFO = 0x0024;
        private const int RGN_OR = 2;
        private const uint WM_MOUSEMOVE = 0x0200;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_RBUTTONDOWN = 0x0204;
        private const uint WM_RBUTTONUP = 0x0205;
        private const uint WM_MBUTTONDOWN = 0x0207;
        private const uint WM_MBUTTONUP = 0x0208;
        private const uint WM_MOUSEWHEEL = 0x020A;
        private const uint WM_MOUSEHWHEEL = 0x020E;
        private const uint WM_XBUTTONDOWN = 0x020B;
        private const uint WM_XBUTTONUP = 0x020C;
        private const uint WM_CAPTURECHANGED = 0x0215;
        private const uint WM_MOUSELEAVE = 0x02A3;
        private const uint WM_SETCURSOR = 0x0020;
        private const uint WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const uint GA_ROOT = 2;
        private const uint GW_OWNER = 4;
        private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
        private const uint TME_LEAVE = 0x00000002;
        private const int IDC_ARROW = 32512;
        private const int HTCLIENT = 1;
        private const uint MONITOR_DEFAULTTONULL = 0;
        private const int MinimumWidth = 200;
        private const int MinimumHeight = 150;
        private const int TrackTimerId = 1;
        private const int CursorTimerId = 2;
        private const int QueueTimerId = 3;
        // How long the browser must have named the same freed handle, with
        // no newer announcement, before it counts as stuck. Measured: a
        // healthy browser frees a handle a moment before it delivers the next
        // announcement (1.2% of image announcements, median 0.1 to 0.2 ms per
        // run, nothing seen between 1 and 100 ms); acting at first sight gave
        // 39 nudges in 150 s of real clicks, waiting 100 ms gave one in each
        // of three runs.
        private const long StuckPersistMilliseconds = 100;
        // At least this long between two nudges of one window, whatever the
        // record, and the delay of the retry timer after a nudge.
        private const long StuckRetryMilliseconds = 500;
        private const int StuckMaxNudges = 3;
        // No nudge this soon after a button went up, as a precaution. The
        // state begins about 22 ms after a release when the pointer moves to
        // another cursor region in that time. Of 19 nudges sent within 50 ms
        // of a release (in a build that still cleared the cursor to NULL)
        // one, 14.8 ms after the release, was followed by an image that was
        // freed again within 20 ms; the next nudge, 167 ms later, ended it.
        private const long ButtonUpQuietMilliseconds = 50;
        // A pointer that rests gets no WM_SETCURSOR, so after an announcement
        // of an image the handle is looked at once more after this long.
        private const uint RestCheckMilliseconds = 50;
        private const int NudgeMargin = 40;
        private const int MK_LBUTTON = 0x0001;
        private const int MK_RBUTTON = 0x0002;
        private const int MK_MBUTTON = 0x0010;
        private const int MK_XBUTTON1 = 0x0020;
        private const int MK_XBUTTON2 = 0x0040;
        private const uint TrackIntervalMilliseconds = 500;
        private const int OutboxLimit = 100;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const int SM_CXSCREEN = 0;
        private const int SM_CYSCREEN = 1;
        private const int SM_SWAPBUTTON = 23;
        private const int VK_LBUTTON = 0x01;
        private const int VK_RBUTTON = 0x02;
        private const int SW_HIDE = 0;
        private const int SW_SHOW = 5;
        private const int SW_SHOWNOACTIVATE = 4;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hwnd, int command);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsChild(IntPtr parent, IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hwnd, out WebView2Api.RECT rect);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);

        [DllImport("user32.dll")]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        private static extern IntPtr SetTimer(IntPtr hwnd, int id, uint interval, IntPtr callback);

        [DllImport("user32.dll")]
        private static extern bool KillTimer(IntPtr hwnd, int id);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out WebView2Api.RECT rect);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromRect(ref WebView2Api.RECT rect, uint flags);

        [StructLayout(LayoutKind.Sequential)]
        private struct TRACKMOUSEEVENT
        {
            public int cbSize;
            public uint dwFlags;
            public IntPtr hwndTrack;
            public uint dwHoverTime;
        }

        [DllImport("user32.dll")]
        private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT track);

        [DllImport("user32.dll")]
        private static extern IntPtr SetCapture(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr GetCapture();

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);

        [DllImport("user32.dll")]
        private static extern IntPtr SetCursor(IntPtr cursor);

        [DllImport("user32.dll")]
        private static extern IntPtr GetCursor();

        [DllImport("user32.dll")]
        private static extern IntPtr CopyIcon(IntPtr icon);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

        [DllImport("gdi32.dll")]
        private static extern int CombineRgn(IntPtr destination, IntPtr first, IntPtr second, int mode);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr handle);

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(uint color);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, uint attribute, ref uint value, uint size);
    }
}
