using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace WebOverlay
{
    /// <summary>
    /// SPT 5.0 only. One in-game overlay behind its handle: the counterpart
    /// of <see cref="OverlayWindow"/> for a page that is drawn by the game.
    /// It owns one <see cref="InGameBrowser"/>, for a screen overlay one
    /// <see cref="InGameScreen"/>, and keeps the same contract towards the
    /// page as the window engine: target and reload, outbox, retained values,
    /// requests with deadlines, replies bound to their document, the message
    /// gate, visibility with completions. docs/INTERNALS.md has the rules and
    /// what was measured.
    ///
    /// Threading: the properties marked "any thread" are plain reads of
    /// volatile state. Everything else is main thread only and is reached
    /// through <see cref="InGameHost"/>'s queue or from <see cref="Tick"/>.
    /// The callbacks are invoked on the main thread; the handle decides where
    /// a consumer's handler finally runs. After every callback the view
    /// checks <see cref="IsClosed"/> and stops what it was doing when the
    /// handler closed it.
    /// </summary>
    internal sealed class InGameView
    {
        // Attaching is the wait for the screen item. It comes after Proving
        // and only for an overlay on the screen.
        private enum State { New, Starting, Warming, Registering, Proving, Attaching, Ready, Failed, Closed }

        // What kind of overlay this is, decided once from the options.
        private enum Role { Panel, Hud, Detached }

        /// <summary>A send or a script that waits for the page.</summary>
        private sealed class Pending
        {
            public bool IsScript;
            public string Payload;
            public Action<string> Result;
            public int RequestId;
            // 0: not bound to a document.
            public int Generation;
            public string LatestChannel;
            // Sent before any page was named, see keepForFirstPage.
            public bool Unaimed;
        }

        private sealed class PendingRequest
        {
            public Action<string> Answer;
            public long Deadline;
            // Only an answer on this channel completes it.
            public string Channel;
            // The document it was handed to; 0 while the browser does not have it.
            public int SentTo;
        }

        private sealed class ScriptRun
        {
            public string Script;
            public Action<string> Result;
            public int Generation;
            public long Deadline;
        }

        private const int StartTimeoutMs = 90000;
        private const int WarmTimeoutMs = 10000;
        private const int RegisterFrames = 2;
        private const int HelloAfterFinishedMs = 2000;
        private const int StrangerAskMs = 250;
        private const int ProofTimeoutMs = 10000;
        private const int ScreenTimeoutMs = 10000;
        private const int DefaultRequestTimeoutMs = 5000;
        private const int ScriptTimeoutMs = 10000;
        private const int SweepIntervalMs = 250;
        private const int PictureCheckMs = 1000;
        private const int OutboxLimit = 1024;
        private const int MaxHtmlLength = 1400000;
        private const int ReturnWindowMs = 10000;
        private const int ReturnsBeforeBlank = 3;
        private const int MaxRecoveries = 2;
        private const int RenderOffFrames = 10;
        private const int RevealFrames = 2;
        private const int MinSize = 16;
        private const int MaxSize = 4096;
        private const int EscapeKey = 0x1B;
        private const int StartedWindowMs = 500;
        private const int LoadStartTimeoutMs = 10000;
        private const int LateStartMs = 20000;
        private const int KeyboardWaitMs = 2000;
        // What the hello of a document with a data: or about: address says.
        private const string InlineIdentity = "inline";
        private const string Recreate =
            "Dispose the overlay and create it again; if it repeats, report it with the log.";
        private const string Blank = "about:blank";
        private const string DragRefused = "refused";

        private readonly string title;
        private readonly string owner;
        private readonly OverlayOptions options;
        private readonly InGameOptions inGame;
        private readonly Role role;
        // Every message of the page starts with it; a foreign document or
        // frame is never given it (design section 6).
        private readonly string secret;

        private State state = State.New;
        private volatile bool closedForGood;
        private volatile bool isVisible;
        private volatile bool desiredVisible;
        private volatile bool pageLoaded;
        private volatile bool holdsInput;
        private volatile OverlayFailure failure = OverlayFailure.Unknown;
        private volatile string failureMessage;

        private InGameBrowser browser;
        private InGameScreen screen;
        // The overlay's place among those with the same order number, see Create.
        private long createdSequence;

        // Start-up.
        private long startDeadline;
        private bool warmLoadEnded;
        private int registerFrame;
        private bool bundleRegistered;
        private bool proofHello;
        private long proofStartedAt;
        private long proofFinishedAt;
        private bool channelsBroken;
        private int devToolsId;

        // The browser's own download switch did not keep a page from writing
        // a file into the user's Downloads folder (docs/INTERNALS.md), so the
        // view also tells the browser over the DevTools channel to refuse
        // downloads. It says so again every few seconds: the setting belongs
        // to the browser and not to this view, and whether the browser drops
        // it when another view's channel closes was not measured.
        private const int DenyDownloadsEveryMs = 2000;
        // After the engine closed a browser view: the browser then drops what
        // the other views had ordered (measured for permissions, see
        // docs/INTERNALS.md), and when exactly was not measured.
        private const int HurryAfterCloseMs = 3000;
        private const int HurryEveryMs = 250;
        // Whether the last order to refuse downloads was accepted for sending.
        private bool downloadsDenied;
        // When the orders were last sent; 0 while none are wanted yet.
        private long ordersSentAt;

        // Target and load state (design section 7).
        private string targetUrl;
        private string targetOrigin;
        private string targetHtml;
        // Whether a load of this view has started a document yet. Until then
        // what the mod sent before it named any page stays for the first page,
        // also when the mod names another one first (see keepForFirstPage).
        private bool pageStartedOnce;
        // The retained channels whose value was set before any page was named.
        private readonly HashSet<string> unaimedChannels = new HashSet<string>(StringComparer.Ordinal);
        private bool loadPending;
        private int loadNotBefore;
        private bool awaitingStart;
        private bool pageReady;
        // What the hello of the current document said about it: "inline" or
        // its origin. Null while no hello came.
        private string helloIdentity;
        // Whether a load of this view started the current document, not the page.
        private bool startedByView;
        // An address that is not the target's, reported for the current document.
        private string strayAddress;
        private bool addressAsked;
        private bool strangerNoted;
        private long lastStartedAt = -1;
        // A disallowed address reported without a Started, waiting for one.
        private string unstartedAddress;
        private long unstartedAt;
        private long loadStartDue;
        private long startOverdueUntil;
        // Whether the document that is loaded is markup of the mod, whose
        // address the browser does not report.
        private bool documentIsMarkup;
        private bool markupHandedOver;
        private bool reloadInPlace;
        private long finishedAt = -1;
        private bool loadFailed;
        private bool documentElsewhere;
        private bool gaveUp;
        private int generation;
        private readonly Queue<long> returns = new Queue<long>();
        private string rendererEnd;
        private int recoveries;
        // The load that follows an ended page process has not started yet.
        private bool recovering;

        // Origins, in the form window.origin spells them.
        private readonly HashSet<string> allowedOrigins = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> listedOrigins = new HashSet<string>(StringComparer.Ordinal);
        private string lastOriginUrl;
        private string lastOrigin;
        // Allowed origins for which the registration of the page script failed.
        private readonly HashSet<string> coreStale = new HashSet<string>(StringComparer.Ordinal);

        // Messaging.
        private readonly List<Pending> outbox = new List<Pending>();
        private readonly List<KeyValuePair<string, string>> retained = new List<KeyValuePair<string, string>>();
        private readonly Dictionary<int, PendingRequest> requests = new Dictionary<int, PendingRequest>();
        private readonly List<ScriptRun> scripts = new List<ScriptRun>();
        private int nextRequestId;
        private long nextSweep;
        private int droppedMessages;

        // Visibility.
        private Action<VisibilityOutcome> parkedShow;
        private bool renderingOn = true;
        private int renderOffFrame = -1;
        private int revealFrame = -1;
        private bool parked;
        private bool notedShape;

        // Place and size.
        private int pageWidth;
        private int pageHeight;
        private int? placedX;
        private int? placedY;
        private int? placedWidth;
        private int? placedHeight;
        private long nextPictureCheck;

        // Input (design section 9).
        private bool inputWish;
        private bool keyboardOn;
        private int keyGuardFrame = -1;
        private int closedByKeyFrame = -1;
        // The frame in which a close key took the input; SetInput(true) from it is ignored.
        private int inputKeyFrame = -1;
        // The game could not be held back for this panel; its close keys then hide it.
        private bool inputRefused;
        // The keyboard waits for held keys until this time; -1 while it does not wait.
        private long keyboardDue = -1;
        private int keyboardWaitFrame;
        private int keyboardQuietFrame = -1;
        private bool askingForFocus;
        private int[] closeKeys;

        // Log limits.
        private readonly HashSet<string> warned = new HashSet<string>(StringComparer.Ordinal);
        private int foreignWarnedAt;
        private int noHelloWarnedAt;
        private int droppedSendWarnedAt;
        private int elsewhereWarnedAt;
        private int ignoredAddressWarnedAt;
        private int strangerWarnedAt;
        // The address whose failed load was reported; null after a good load.
        private string reportedFailure;

        /// <summary>
        /// <paramref name="options"/> and <paramref name="inGame"/> are
        /// private copies that nobody else changes. Does nothing but store
        /// them; any thread.
        /// </summary>
        internal InGameView(string title, string owner, OverlayOptions options, InGameOptions inGame)
        {
            this.title = title;
            this.owner = owner;
            this.options = options;
            this.inGame = inGame;
            role = inGame.Surface == InGameSurface.Detached ? Role.Detached
                : options.Transparent ? Role.Hud : Role.Panel;
            secret = InGameScripts.NewSecret();
            desiredVisible = !options.StartHidden;
            // The show that happens by itself is a show like any other, and
            // recording it here lets a SetInput(false) or a Hide that comes
            // before the overlay is ready take it back.
            inputWish = desiredVisible && role == Role.Panel && inGame.TakeInputWhenShown;
        }

#pragma warning disable CS0649 // the handle assigns these and the host counts in Queued
        // Set by the handle before Create is posted; each may be null.
        /// <summary>A message from the page that is not a channel envelope.</summary>
        internal Action<string> MessageReceived;

        /// <summary>A message from the page on a named channel.</summary>
        internal Action<string, string> ChannelMessage;

        /// <summary>
        /// A request from the page: channel, payload, and the reply to call
        /// exactly once with the answer (null for none). The reply may be
        /// called from any thread and at any later time: it does its
        /// once-only check with Interlocked and posts the send to the main
        /// thread as an obligation, where a reply whose document is gone is
        /// dropped.
        /// </summary>
        internal Action<string, string, Action<string>> RequestReceived;

        /// <summary>A hide was applied, or a failure hid a visible overlay.</summary>
        internal Action Closed;

        /// <summary>The overlay became visible or invisible.</summary>
        internal Action<bool> VisibilityChanged;

        /// <summary>The mod's page is live.</summary>
        internal Action PageLoaded;

        /// <summary>Start-up is complete.</summary>
        internal Action Ready;

        /// <summary>The overlay is broken for good.</summary>
        internal Action Failed;

        /// <summary>Pages of this overlay have channels.</summary>
        internal Action ChannelsOk;

        /// <summary>Pages of this overlay have no channels.</summary>
        internal Action ChannelsBroken;

        /// <summary>The texture object was replaced.</summary>
        internal Action TextureChanged;

        /// <summary><see cref="HasInput"/> changed.</summary>
        internal Action<bool> InputChanged;

        /// <summary>Commands of this view waiting in the host's queue; kept by the host with Interlocked. Any thread.</summary>
        internal int Queued;
#pragma warning restore CS0649

        // Any thread.
        /// <summary>The name the mod gave the overlay.</summary>
        internal string Title => title;

        /// <summary>Whether the overlay is shown.</summary>
        internal bool IsVisible => isVisible;

        /// <summary>Whether the overlay is shown or is going to be.</summary>
        internal bool DesiredVisible => desiredVisible;

        /// <summary>Whether the mod's page has finished loading.</summary>
        internal bool IsPageLoaded => pageLoaded;

        /// <summary>Whether the overlay holds keyboard and mouse right now, not whether it was asked to.</summary>
        internal bool HasInput => holdsInput;

        /// <summary>Composition for a transparent overlay, else None.</summary>
        internal OverlayTransparency Transparency =>
            options.Transparent ? OverlayTransparency.Composition : OverlayTransparency.None;

        /// <summary>Why the overlay failed.</summary>
        internal OverlayFailure Failure => failure;

        /// <summary>The sentence behind <see cref="Failure"/>; null while nothing failed.</summary>
        internal string FailureMessage => failureMessage;

        /// <summary>Closed for good (disposed, or failed and cleaned up): the host stops ticking it. Any thread.</summary>
        internal bool IsClosed => closedForGood;

        // Main thread from here on.

        // Failed or disposed: every call is refused. Set before the cleanup
        // runs, so it also covers the time IsClosed is not yet true.
        private bool gone => state == State.Failed || state == State.Closed;

        /// <summary>Starts the browser; the first command the handle posts.</summary>
        internal void Create()
        {
            if (state != State.New || InGameHost.Stopping)
                return;
            // Taken here and not when the screen item is made, which is after a
            // start-up of no fixed length: overlays with the same order number
            // are stacked in the order they were created.
            createdSequence = InGameHost.NextSequence();
            try
            {
                if (!acceptOptions())
                    return;
                noteOptionsWithoutMeaning();
                collectListedOrigins();
                if (!InGameHost.PrepareBrowser(out string refusal))
                {
                    fail(OverlayFailure.EnvironmentFailed, refusal);
                    return;
                }
                startBrowser();
            }
            catch (Exception ex)
            {
                fail(OverlayFailure.EnvironmentFailed, "the game's browser could not be started, because of "
                    + inner(describe(ex)) + "; dispose the overlay and use a window overlay instead.");
            }
        }

        // What this throws reaches the host, which warns once and fails an
        // overlay whose tick keeps throwing (FailFromHost).
        /// <summary>
        /// One frame. Close keys first (so that the way out of a panel is
        /// reached before anything that might throw), then the browser's
        /// poll, the start-up steps, deadlines, the delayed switches of
        /// rendering, the screen item.
        /// </summary>
        internal void Tick()
        {
            if (gone || state == State.New)
                return;
            pollCloseKeys();
            if (gone)
                return;
            switchKeyboardWhenDue();
            pollBrowser();
            if (gone)
                return;
            stepStartup();
            if (gone)
                return;
            keepDownloadsDenied();
            if (state == State.Ready)
            {
                handOverWhenDue();
                watchNavigation();
                tryBecomeReady();
                if (gone)
                    return;
                followGamePicture();
            }
            sweepDeadlines();
            if (gone)
                return;
            switchDelayed();
            screen?.Tick();
        }

        /// <summary>
        /// <paramref name="calledFrame"/> is the frame in which the consumer
        /// made the call. A Show made in the frame in which a close key hid
        /// this overlay is ignored and settles as Superseded, so that a key
        /// that is both the mod's toggle and a close key does not reopen it.
        /// </summary>
        internal void Show(Action<VisibilityOutcome> completed, int calledFrame)
        {
            if (InGameHost.Stopping)
                return;
            Action<VisibilityOutcome> answer = onlyOnce(completed, "a visibility request");
            if (gone)
            {
                answer?.Invoke(goneOutcome);
                return;
            }
            if (calledFrame == closedByKeyFrame)
            {
                answer?.Invoke(VisibilityOutcome.Superseded);
                return;
            }
            supersedeParkedShow();
            desiredVisible = true;
            if (role == Role.Panel && inGame.TakeInputWhenShown)
                inputWish = true;
            if (state != State.Ready)
            {
                parkedShow = answer;
                return;
            }
            applyShow(answer);
        }

        /// <summary>Hides the overlay and takes back the wish for input.</summary>
        internal void Hide(Action<VisibilityOutcome> completed)
        {
            if (InGameHost.Stopping)
                return;
            Action<VisibilityOutcome> answer = onlyOnce(completed, "a visibility request");
            if (gone)
            {
                answer?.Invoke(goneOutcome);
                return;
            }
            supersedeParkedShow();
            desiredVisible = false;
            inputWish = false;
            // Nothing can be on screen before the overlay is ready.
            if (state != State.Ready)
            {
                answer?.Invoke(VisibilityOutcome.AlreadyThere);
                return;
            }
            applyHide(answer, closeKeys);
        }

        /// <summary>Show when the consumer wants it hidden, else Hide; the same guard as <see cref="Show"/>.</summary>
        internal void Toggle(int calledFrame)
        {
            if (calledFrame == closedByKeyFrame)
                return;
            // Against the wish, not against what is on screen: a toggle while
            // the browser starts means "keep it closed".
            if (desiredVisible)
                Hide(null);
            else
                Show(null, calledFrame);
        }

        /// <summary>Loads an http or https page; the same address again is a reload.</summary>
        internal void Navigate(string url)
        {
            if (gone || string.IsNullOrEmpty(url))
                return;
            string origin = originOf(url);
            if (origin == null)
            {
                warnOnce("scheme", "Navigate was rejected, because only http and https addresses can be loaded ("
                    + brief(url) + "); use LoadHtml for markup. The page does not change.");
                return;
            }
            if (refuseUnsafeHttps(url, origin))
                return;
            // Counted from the first page the mod names, whether the overlay
            // could load it yet or not: what the mod sent for a page it then
            // replaced is not for the page that loads.
            bool named = targetUrl != null || targetHtml != null;
            bool retargeting = named
                && !(targetHtml == null && string.Equals(targetUrl, url, StringComparison.Ordinal));
            if (!named)
                keepForFirstPage();
            string previousOrigin = targetOrigin;
            targetUrl = url;
            targetOrigin = origin;
            targetHtml = null;
            returns.Clear();
            allowOrigin(origin);
            // Before Ready the target is only recorded.
            if (state != State.Ready)
            {
                if (retargeting)
                    forgetForRetarget();
                return;
            }
            if (changesFragmentOnly(url))
            {
                // The document stays, so no load events come to wait for.
                // When it was not the target until now, this call makes it the
                // target: what was kept for the old one is not for it, and
                // without a new load nothing else lifts the shut-out.
                if (previousOrigin != origin)
                {
                    forgetPageState();
                    documentElsewhere = false;
                }
                browser.LoadUrl(url);
                return;
            }
            // Forgotten at the call and not when the load starts, so that what
            // the mod sends after this call stays for the new target.
            if (retargeting)
                forgetForRetarget();
            loadTarget();
        }

        /// <summary>Shows markup; identical markup again is a reload.</summary>
        internal void LoadHtml(string html)
        {
            if (gone || html == null)
                return;
            if (html.Length > MaxHtmlLength)
            {
                warnOnce("html", "LoadHtml was refused: the markup has " + html.Length + " characters and the"
                    + " in-game engine takes at most " + MaxHtmlLength + ". Serve a large page from a local server"
                    + " and use Navigate.");
                return;
            }
            bool named = targetUrl != null || targetHtml != null;
            bool retargeting = named
                && !(targetUrl == null && string.Equals(targetHtml, html, StringComparison.Ordinal));
            if (!named)
                keepForFirstPage();
            targetHtml = html;
            targetUrl = null;
            targetOrigin = null;
            returns.Clear();
            if (state != State.Ready)
            {
                if (retargeting)
                    forgetForRetarget();
                return;
            }
            // Forgotten at the call and not when the load starts, so that what
            // the mod sends after this call stays for the new target.
            if (retargeting)
                forgetForRetarget();
            loadTarget();
        }

        /// <summary>A raw message for the page's <c>message</c> listeners; buffered until the page is ready.</summary>
        internal void PostMessageToPage(string message) => sendToPage(message, null, 0, 0);

        /// <summary>A message on a named channel.</summary>
        internal void PostToChannel(string channel, string payload, PostOptions options)
        {
            if (gone || channel == null)
                return;
            if ((options & PostOptions.Retain) != 0)
            {
                remember(channel, payload);
                // The replay at page ready hands it over; buffering it as
                // well would deliver the same value twice.
                if (!pageReady)
                    return;
            }
            sendToPage(ChannelProtocol.Message(channel, payload),
                (options & PostOptions.LatestOnly) != 0 ? channel : null, 0, 0);
        }

        /// <summary>
        /// Asks the page; <paramref name="reply"/> is called exactly once,
        /// with the answer or with null (deadline, page gone, failed,
        /// disposed). A timeout of 0 or less means the default of 5000 ms.
        /// </summary>
        internal void RequestFromPage(string channel, string payload, Action<string> reply, int timeoutMilliseconds)
        {
            Action<string> answer = onlyOnce(reply, "a request");
            if (gone || channel == null)
            {
                answer?.Invoke(null);
                return;
            }
            if (timeoutMilliseconds <= 0)
                timeoutMilliseconds = DefaultRequestTimeoutMs;
            // Never zero: the envelope uses id 0 to mean "no id at all".
            int id = ++nextRequestId;
            if (id == 0)
                id = ++nextRequestId;
            requests[id] = new PendingRequest
            {
                Answer = answer,
                Channel = channel,
                Deadline = InGameHost.NowMs + timeoutMilliseconds,
            };
            // The id travels with the send, so that the deadline can take a
            // question that still waits back out of the outbox. It is bound to
            // no document: like a plain send it follows the target.
            sendToPage(ChannelProtocol.Request(channel, payload, id), null, id, 0);
        }

        /// <summary>
        /// Runs a script in the page. With <paramref name="result"/>: called
        /// exactly once with the result as JSON text, as the window engine
        /// gives it (a script that threw answers the text "null", as there),
        /// or null when there is none to give (the page's policy forbids
        /// eval, in which case the script still runs; the document was
        /// replaced; 10 s after the script was handed to the page; failed;
        /// disposed). Until it is handed over it waits for the page like any
        /// send.
        /// </summary>
        internal void ExecuteScript(string script, Action<string> result)
        {
            Action<string> answer = onlyOnce(result, "a script result");
            if (script == null)
            {
                answer?.Invoke(null);
                return;
            }
            runScript(script, answer);
        }

        /// <summary>A panel's place and size, or a detached overlay's page size; a HUD ignores it.</summary>
        internal void SetBounds(int? x, int? y, int? width, int? height)
        {
            if (gone || role == Role.Hud || (x == null && y == null && width == null && height == null))
                return;
            int? newWidth = width.HasValue ? clampSize(width.Value) : (int?)null;
            int? newHeight = height.HasValue ? clampSize(height.Value) : (int?)null;
            placedX = x ?? placedX;
            placedY = y ?? placedY;
            placedWidth = newWidth ?? placedWidth;
            placedHeight = newHeight ?? placedHeight;
            pageWidth = newWidth ?? pageWidth;
            pageHeight = newHeight ?? pageHeight;
            // Before Ready the values are recorded and applied at the end of
            // the start-up.
            if (state != State.Ready)
                return;
            if (screen != null)
                screen.SetBounds(x, y, newWidth, newHeight);
            else
                resizeDetachedPage();
        }

        /// <summary>
        /// Only the case without area is honoured: a non-empty list whose
        /// rectangles all have no area keeps a screen overlay off the picture
        /// until null or a list with area arrives. The page's own shape
        /// channel is treated the same way.
        /// </summary>
        internal void SetShape(OverlayRegion[] regions)
        {
            if (gone)
                return;
            bool listed = regions != null && regions.Length > 0;
            bool noArea = listed;
            if (listed)
            {
                foreach (OverlayRegion region in regions)
                {
                    if (region.Width > 0 && region.Height > 0)
                        noArea = false;
                }
            }
            if (listed && !noArea && !notedShape)
            {
                notedShape = true;
                OverlayHost.LogInfo?.Invoke("overlay '" + title + "': the in-game engine does not cut an overlay"
                    + " to a shape; only a shape without any area takes it off the screen.");
            }
            parked = noArea;
            screen?.SetParked(parked);
            // A parked panel gives its input back and takes it again when it
            // returns and the wish is still set.
            evaluateInput(closeKeys);
        }

        /// <summary>
        /// Records the wish. The overlay holds input only while the wish is
        /// set, it is ready and it is visible, and a panel only while no shape
        /// parks it; a HUD never does. Every Hide, a failure and a dispose
        /// clear the wish. A SetInput(true) made in the frame in which a close
        /// key took the input is ignored, so that a key that is both the mod's
        /// input toggle and a close key does not take it back.
        /// </summary>
        internal void SetInput(bool on, int calledFrame)
        {
            if (gone)
                return;
            if (role == Role.Hud)
            {
                if (on)
                    diagnose("SetInput has no effect on a HUD.");
                return;
            }
            if (on && calledFrame == inputKeyFrame)
                return;
            inputWish = on;
            if (!on)
                inputRefused = false;
            if (on && holdsInput)
                moveToTop(true);
            else
                evaluateInput(on ? null : closeKeys);
        }

        /// <summary>
        /// From <see cref="InGameFocus"/>: this overlay became the top holder
        /// of input (it gets the keyboard and reacts to close keys) or
        /// stopped being it.
        /// </summary>
        internal void OnFocus(bool top)
        {
            try
            {
                if (top && gone)
                    return;
                // A key press that brought this overlay to the top, by closing
                // the one above it, must not close this one as well.
                if (top)
                    keyGuardFrame = InGameHost.Frame;
                keyboardDue = -1;
                // The page would get a key that is still down, for example the
                // one that closed the overlay above (seen in the game). An
                // overlay that asked for the input itself waits only when such a
                // handover happened in this frame.
                bool wait = top && (askingForFocus
                    ? InGameFocus.HandedOverThisFrame && InGameKeys.AnyKeyHeld()
                    : InGameFocus.HandedOverThisFrame || InGameKeys.AnyKeyHeld());
                if (wait)
                {
                    keyboardWaitFrame = InGameHost.Frame;
                    keyboardQuietFrame = -1;
                    keyboardDue = InGameHost.NowMs + KeyboardWaitMs;
                    return;
                }
                applyKeyboard(top);
            }
            catch (Exception ex)
            {
                warnOnce("focus", "the keyboard could not be handed over (" + describe(ex) + "). " + Recreate);
            }
        }

        /// <summary>Moves the page's pointer; coordinates from 0 to 1.</summary>
        internal void PointerMove(float x, float y)
        {
            if (acceptsPointer(x, y))
                browser.PointerMove(x, y);
        }

        /// <summary>Presses a mouse button on the page.</summary>
        internal void PointerDown(float x, float y, int button)
        {
            if (acceptsPointer(x, y) && button >= 0 && button <= 2)
                browser.PointerDown(x, y, button);
        }

        /// <summary>Releases a mouse button on the page.</summary>
        internal void PointerUp(float x, float y, int button)
        {
            if (acceptsPointer(x, y) && button >= 0 && button <= 2)
                browser.PointerUp(x, y, button);
        }

        /// <summary>Turns the wheel over a point of the page.</summary>
        internal void Scroll(float x, float y, float deltaX, float deltaY)
        {
            if (acceptsPointer(x, y) && float.IsFinite(deltaX) && float.IsFinite(deltaY))
                browser.Scroll(x, y, deltaX, deltaY);
        }

        /// <summary>One synthetic key press.</summary>
        internal void SendKey(string key)
        {
            if (state == State.Ready && browser != null && !string.IsNullOrEmpty(key))
                browser.SendKey(key);
        }

        /// <summary>The page's picture or null; called directly by the handle on the main thread.</summary>
        internal Texture2D Texture
        {
            get
            {
                try
                {
                    return state == State.Ready ? browser?.Texture : null;
                }
                catch (Exception ex)
                {
                    warnOnce("texture", "the page's texture could not be read (" + describe(ex) + "). " + Recreate);
                    return null;
                }
            }
        }

        /// <summary>A new material showing the page or null; called directly by the handle on the main thread.</summary>
        internal Material CreateMaterial()
        {
            try
            {
                return state == State.Ready ? browser?.CreateMaterial() : null;
            }
            catch (Exception ex)
            {
                warnOnce("material", "a material for the page could not be created (" + describe(ex) + "). "
                    + Recreate);
                return null;
            }
        }

        /// <summary>
        /// From the host, when this view's tick kept throwing: fails the
        /// overlay the way any other failure does (input given back, screen
        /// item destroyed, outstanding answers settled, browser disposed,
        /// <c>Failed</c> raised) with <see cref="OverlayFailure.Unknown"/>
        /// and that reason. Never throws.
        /// </summary>
        internal void FailFromHost(string reason)
        {
            try
            {
                fail(OverlayFailure.Unknown, "the overlay stopped working, because " + inner(reason)
                    + "; dispose it and create a new one, or use a window overlay.");
            }
            catch (Exception ex)
            {
                warnOnce("fail", "cleaning up after a failure threw (" + describe(ex) + "). " + Recreate);
            }
        }

        /// <summary>
        /// The handle was disposed: settle what is outstanding (requests and
        /// script results with null, visibility completions with Disposed),
        /// give input back, destroy the screen item, dispose the browser.
        /// Raises no event. Safe to call twice.
        /// </summary>
        internal void CloseFromHost()
        {
            if (state == State.Closed)
                return;
            state = State.Closed;
            pageReady = false;
            pageLoaded = false;
            guard(() => settleEverything(VisibilityOutcome.Disposed), "settling the outstanding answers");
            inputWish = false;
            guard(() => giveInput(null, false), "giving input back");
            isVisible = false;
            guard(destroyScreen, "removing the overlay from the screen");
            guard(disposeBrowser, "disposing the browser view");
            closedForGood = true;
        }

        // ---- Start-up (design section 5) ----

        private bool acceptOptions()
        {
            if (options.VirtualHosts != null && options.VirtualHosts.Length > 0)
            {
                fail(OverlayFailure.VirtualHostFailed, "virtual hosts are not available with the in-game"
                    + " engine; serve the files from a local server, use LoadHtml, or create a window overlay.");
                return false;
            }
            if (options.AcceptCertificates != null && options.AcceptCertificates.Length > 0)
            {
                fail(OverlayFailure.AcceptCertificatesInvalid, "AcceptCertificates cannot be applied by the"
                    + " in-game engine; remove the option, or create a window overlay.");
                return false;
            }
            return true;
        }

        private void noteOptionsWithoutMeaning()
        {
            if (options.DevTools)
                OverlayHost.LogInfo?.Invoke("overlay '" + title + "': DevTools has no effect with the in-game engine.");
            if (options.AllowDownloads)
                warn("AllowDownloads has no effect with the in-game engine, which asks the game's browser to refuse"
                    + " every download.");
            if (options.Interactive)
                warn("Interactive has no effect with the in-game engine; a HUD never takes input here. Use a panel"
                    + " for a page the player clicks.");
        }

        private void collectListedOrigins()
        {
            if (options.AllowedOrigins == null)
                return;
            var remote = new List<string>();
            foreach (string entry in options.AllowedOrigins)
            {
                string origin = originOf(entry);
                if (origin == null)
                    continue;
                listedOrigins.Add(origin);
                allowedOrigins.Add(origin);
                if (origin.StartsWith("https://", StringComparison.Ordinal) && !isLoopback(entry))
                    remote.Add(origin);
            }
            if (remote.Count > 0)
                warn("AllowedOrigins lists " + string.Join(", ", remote) + ". With SPT the game's browser does"
                    + " not check certificates, so such an origin is worth no more than plain http; do not load"
                    + " scripts, styles or frames from it.");
        }

        private void startBrowser()
        {
            browser = InGameBrowser.Create(out string error);
            if (browser == null)
            {
                fail(OverlayFailure.EnvironmentFailed, "the overlay has no browser view, because " + inner(error)
                    + "; dispose the overlay and use a window overlay instead.");
                return;
            }
            browser.Message += onMessage;
            browser.UrlChanged += onUrlChanged;
            browser.Load += onLoad;
            browser.Terminated += onTerminated;
            browser.PopupBlocked += onPopupBlocked;
            browser.TextureChanged += onTextureChanged;
            chooseStartSize();
            state = State.Starting;
            startDeadline = InGameHost.NowMs + StartTimeoutMs;
            browser.Init(pageWidth, pageHeight);
        }

        private void chooseStartSize()
        {
            int width, height;
            if (role == Role.Hud)
            {
                width = UnityEngine.Screen.width;
                height = UnityEngine.Screen.height;
            }
            else
            {
                bool panel = role == Role.Panel;
                width = placedWidth ?? (options.Width > 0 ? options.Width
                    : panel ? UnityEngine.Screen.width * InGameScreen.DefaultWidthPercent / 100 : 1280);
                height = placedHeight ?? (options.Height > 0 ? options.Height
                    : panel ? UnityEngine.Screen.height * InGameScreen.DefaultHeightPercent / 100 : 720);
            }
            pageWidth = clampSize(width);
            pageHeight = clampSize(height);
        }

        private void stepStartup()
        {
            switch (state)
            {
                case State.Starting:
                    stepStarting();
                    break;
                case State.Warming:
                    // After the deadline the start-up goes on all the same.
                    if (warmLoadEnded || InGameHost.NowMs >= startDeadline)
                        registerBundle();
                    break;
                case State.Registering:
                    if (InGameHost.Frame >= registerFrame + RegisterFrames)
                        beginProof();
                    break;
                case State.Proving:
                    stepProving();
                    break;
                case State.Attaching:
                    if (screen.IsReady)
                        finishStartup();
                    else if (InGameHost.NowMs >= startDeadline)
                        fail(OverlayFailure.ViewFailed, "the screen item of the overlay did not start within "
                            + ScreenTimeoutMs / 1000 + " seconds; dispose it and create a new one.");
                    break;
            }
        }

        private void stepStarting()
        {
            InGameInit init = browser.InitState;
            if (init == InGameInit.Failed)
            {
                fail(OverlayFailure.ViewFailed, "the browser view did not start, because " + inner(browser.InitError)
                    + "; dispose the overlay and use a window overlay instead.");
            }
            else if (init == InGameInit.Done)
            {
                if (options.Transparent)
                    browser.MakeTransparent();
                browser.Restrict();
                // A first blank load: the script registration reaches the
                // documents after it (measured, see docs/INTERNALS.md).
                state = State.Warming;
                startDeadline = InGameHost.NowMs + WarmTimeoutMs;
                browser.LoadUrl(Blank);
            }
            else if (InGameHost.NowMs >= startDeadline)
            {
                fail(OverlayFailure.ViewFailed, "the browser view did not start within " + StartTimeoutMs / 1000
                    + " seconds; dispose the overlay and use a window overlay instead.");
            }
        }

        private void registerBundle()
        {
            string[] bundle = InGameScripts.Bundle(Transparency, options.InjectTheme, OverlayHost.DiagnosePage,
                secret, originArray(), options.UserScripts, warn);
            bool sent = browser.SendDevToolsMessage(InGameScripts.PageEnable(++devToolsId));
            // Ordered even when the send before failed: refusing does not
            // depend on the page scripts, and the orders are repeated.
            if (!denyDownloads())
                warn("the game's browser did not take every order to refuse downloads and permission requests,"
                    + " so a download that a page of this overlay starts may be written to the user's Downloads"
                    + " folder for now. The orders are sent again every few seconds.");
            // Channels depend on the core script alone, which comes first.
            sent = sent && browser.SendDevToolsMessage(
                InGameScripts.AddScriptOnNewDocument(++devToolsId, bundle[0]));
            if (!sent)
            {
                reportChannels(false, "the game's browser took no page scripts, so the user scripts are missing and"
                    + " pages of this overlay have neither window.overlay nor the raw bridge"
                    + " (window.chrome.webview); only ExecuteScript and the picture work. " + Recreate);
                if (!gone)
                    beginAttaching();
                return;
            }
            for (int i = 1; i < bundle.Length; i++)
            {
                if (!browser.SendDevToolsMessage(InGameScripts.AddScriptOnNewDocument(++devToolsId, bundle[i])))
                    warnOnce("user script", "the game's browser did not take a user script, so it does not run in"
                        + " the pages of this overlay. " + Recreate);
            }
            bundleRegistered = true;
            registerFrame = InGameHost.Frame;
            state = State.Registering;
        }

        // False when any of the orders was not accepted for sending.
        private bool denyDownloads()
        {
            ordersSentAt = InGameHost.NowMs;
            downloadsDenied = browser != null
                && browser.SendDevToolsMessage(InGameScripts.DenyDownloads(++devToolsId));
            bool permissionsDenied = denyPermissions();
            return downloadsDenied && permissionsDenied;
        }

        // One message per permission: the channel carries no answers, so a
        // name this browser does not know must not take the others with it.
        private bool denyPermissions()
        {
            if (browser == null)
                return false;
            bool all = true;
            foreach (string permission in InGameScripts.DeniedPermissions)
                all &= browser.SendDevToolsMessage(InGameScripts.DenyPermission(++devToolsId, permission));
            return all;
        }

        // Goes on after a send that failed: a later one may get through.
        private void keepDownloadsDenied()
        {
            if (ordersSentAt == 0 || browser == null)
                return;
            int every = InGameHost.BrowserClosedWithin(HurryAfterCloseMs) ? HurryEveryMs : DenyDownloadsEveryMs;
            if (InGameHost.NowMs - ordersSentAt >= every && !denyDownloads())
                warnOnce("orders", "an order to refuse downloads or permission requests could not be sent again,"
                    + " so the refusal may not be in force. It is tried again every few seconds.");
        }

        private void beginProof()
        {
            state = State.Proving;
            proofHello = false;
            proofStartedAt = InGameHost.NowMs;
            proofFinishedAt = -1;
            browser.LoadUrl(Blank);
        }

        private void stepProving()
        {
            long now = InGameHost.NowMs;
            bool givenUp = now - proofStartedAt >= ProofTimeoutMs
                || (proofFinishedAt >= 0 && now - proofFinishedAt >= HelloAfterFinishedMs);
            if (!proofHello && !givenUp)
                return;
            reportChannels(proofHello, "the page script did not report in, so channels and requests from the"
                + " page do not work in this overlay: pages have neither window.overlay nor the raw bridge"
                + " (window.chrome.webview), only ExecuteScript and the picture work. Dispose it and create a new"
                + " one, and report this with the log.");
            if (!gone)
                beginAttaching();
        }

        private void reportChannels(bool available, string problem)
        {
            if (available)
            {
                raise(ChannelsOk, "ChannelsOk");
                return;
            }
            channelsBroken = true;
            warn(problem);
            raise(ChannelsBroken, "ChannelsFailed");
        }

        private void beginAttaching()
        {
            if (role == Role.Detached)
            {
                finishStartup();
                return;
            }
            screen = InGameScreen.Create(browser, "overlay " + title, role == Role.Hud, pageWidth, pageHeight,
                placedWidth != null || options.Width > 0, placedHeight != null || options.Height > 0,
                inGame.Order, createdSequence, out string error);
            if (screen == null)
            {
                fail(OverlayFailure.ViewFailed, "the overlay could not be put on the screen, because " + inner(error)
                    + "; dispose it and use a window overlay instead.");
                return;
            }
            screen.Clicked += onScreenClicked;
            double opacity = double.IsNaN(options.Opacity) ? 1.0 : Math.Clamp(options.Opacity, 0.15, 1.0);
            screen.SetOpacity(opacity);
            screen.SetParked(parked);
            state = State.Attaching;
            startDeadline = InGameHost.NowMs + ScreenTimeoutMs;
        }

        // Design section 5, step 7: the recorded navigation, the parked Show,
        // then Ready.
        private void finishStartup()
        {
            state = State.Ready;
            diagnose("ready.");
            if (screen == null)
                resizeDetachedPage();
            else if (placedX != null || placedY != null || placedWidth != null || placedHeight != null)
                screen.SetBounds(placedX, placedY, placedWidth, placedHeight);
            loadTarget();
            Action<VisibilityOutcome> waiting = parkedShow;
            parkedShow = null;
            if (desiredVisible)
            {
                applyShow(waiting);
            }
            else
            {
                stayHidden();
                waiting?.Invoke(VisibilityOutcome.Superseded);
            }
            if (!gone)
                raise(Ready, "Ready");
        }

        // ---- Failure and cleanup ----

        private void fail(OverlayFailure kind, string message)
        {
            if (gone)
                return;
            state = State.Failed;
            // Before anything can raise Failed: a handler reads these.
            failure = kind;
            failureMessage = message;
            warn(message);
            pageReady = false;
            pageLoaded = false;
            inputWish = false;
            guard(() => giveInput(null, true), "giving input back");
            if (state == State.Closed)
                return;
            guard(destroyScreen, "removing the overlay from the screen");
            bool wasVisible = isVisible;
            isVisible = false;
            if (wasVisible)
            {
                raise(Closed, "Closed");
                raise(VisibilityChanged, false, "VisibilityChanged");
            }
            // A handler that disposed the overlay has had the cleanup done.
            if (state == State.Closed)
                return;
            guard(() => settleEverything(VisibilityOutcome.Failed), "settling the outstanding answers");
            guard(disposeBrowser, "disposing the browser view");
            closedForGood = true;
            raise(Failed, "Failed");
        }

        private void settleEverything(VisibilityOutcome visibility)
        {
            Action<VisibilityOutcome> waiting = parkedShow;
            parkedShow = null;
            waiting?.Invoke(visibility);
            var open = new List<PendingRequest>(requests.Values);
            requests.Clear();
            foreach (PendingRequest request in open)
                request.Answer?.Invoke(null);
            settleScripts();
            clearOutbox();
        }

        private void destroyScreen()
        {
            InGameScreen item = screen;
            screen = null;
            item?.Destroy();
        }

        private void disposeBrowser()
        {
            InGameBrowser view = browser;
            browser = null;
            if (view == null)
                return;
            view.Dispose();
            InGameHost.NoteBrowserClosed();
        }

        // ---- The browser's events ----

        private void pollBrowser()
        {
            if (browser == null)
                return;
            browser.Poll();
            if (gone)
                return;
            if (state != State.Starting && browser.IsDisposed)
            {
                fail(OverlayFailure.ViewFailed, "the browser view was disposed by something else; dispose this"
                    + " overlay and create a new one.");
                return;
            }
            recoverFromRendererEnd();
        }

        private void onMessage(string text)
        {
            try
            {
                if (gone)
                    return;
                // The gate: messages carry no sender in this browser, so only
                // what starts with the secret is the overlay's own page.
                if (text == null || !text.StartsWith(secret, StringComparison.Ordinal))
                {
                    if (++droppedMessages == 1)
                        diagnose("dropped a page message without the overlay's token; further ones are dropped"
                            + " silently.");
                    return;
                }
                string message = text.Substring(secret.Length);
                bool envelope = ChannelProtocol.TryParse(message, out string kind, out string channel,
                    out string payload, out int id);
                bool hello = envelope && kind == ChannelProtocol.KindMessage && channel == InGameScripts.HelloChannel;
                if (state == State.Proving)
                {
                    proofHello |= hello;
                    return;
                }
                // While a navigation of ours has not started, what arrives is
                // from the page being left.
                if (state != State.Ready || awaitingStart || gaveUp)
                    return;
                if (hello)
                {
                    helloIdentity = InGameScripts.HelloIdentity(payload);
                    if (helloIdentity != null)
                        documentIsMarkup = helloIdentity == InlineIdentity;
                    tryBecomeReady();
                }
                else if (envelope)
                {
                    route(kind, channel, payload, id);
                }
                else
                {
                    raise(MessageReceived, message, "MessageReceived");
                }
            }
            catch (Exception ex)
            {
                warnOnce("message", "handling a message of the page failed (" + describe(ex) + "). "
                    + Recreate);
            }
        }

        private void onLoad(InGameLoad load, string why)
        {
            try
            {
                if (gone)
                    return;
                // Noted whatever the state: an address change counts only together with a start.
                if (load == InGameLoad.Started)
                    lastStartedAt = InGameHost.NowMs;
                if (state == State.Warming)
                {
                    warmLoadEnded |= load != InGameLoad.Started;
                }
                else if (state == State.Proving)
                {
                    proofFinishedAt = load == InGameLoad.Started ? -1 : InGameHost.NowMs;
                }
                else if (state == State.Ready && !gaveUp && !loadPending)
                {
                    if (load == InGameLoad.Started)
                    {
                        documentStarted();
                        followUnstartedAddress();
                    }
                    else if (load == InGameLoad.Finished)
                        documentFinished();
                    else
                        documentFailed(why);
                }
            }
            catch (Exception ex)
            {
                warnOnce("load", "handling a load event of the page failed (" + describe(ex) + "). "
                    + Recreate);
            }
        }

        private void onUrlChanged(string url)
        {
            try
            {
                // With a load on its way the document is being replaced anyway.
                if (state != State.Ready || gaveUp || loadFailed || loadPending || string.IsNullOrEmpty(url))
                    return;
                if (targetUrl == null && targetHtml == null)
                    return;
                // The browser's own error page is not a place the page went.
                if (url.StartsWith("chrome-error:", StringComparison.OrdinalIgnoreCase))
                    return;
                // A late report of the blank page from the start-up.
                if (awaitingStart && url == Blank)
                    return;
                if (isAllowed(url))
                {
                    // Another allowed place than the target: noted for the
                    // decision whether this document may become ready.
                    if (!isTargetAddress(url))
                        strayAddress = url;
                    return;
                }
                long now = InGameHost.NowMs;
                // A load of this view is on its way, so the report is about
                // the document being left. Should that load itself end up
                // somewhere else, the check before it becomes ready sees it.
                if (awaitingStart)
                {
                    unstartedAddress = url;
                    unstartedAt = now;
                    return;
                }
                // A real navigation comes with a Started (measured, see
                // docs/INTERNALS.md), and its address can follow as late as
                // the server answers, so a document that is not ready counts
                // as a navigation under way. For a ready document without a
                // Started the report may be made up by the page, so it waits
                // for a Started for a short while.
                if (!pageReady || (lastStartedAt >= 0 && now - lastStartedAt <= StartedWindowMs))
                {
                    returnForAddress(url);
                    return;
                }
                unstartedAddress = url;
                unstartedAt = now;
            }
            catch (Exception ex)
            {
                warnOnce("url", "checking the page's address failed (" + describe(ex) + "). " + Recreate);
            }
        }

        // From a Started: an address that was reported just before it.
        private void followUnstartedAddress()
        {
            string url = unstartedAddress;
            unstartedAddress = null;
            if (url == null || gone || InGameHost.NowMs - unstartedAt > StartedWindowMs)
                return;
            // Before a load of this view started, the report was about the
            // document that load replaces.
            if (!startedByView)
                returnForAddress(url);
        }

        // Per frame: gives up on an address without a Started, and on a load
        // the browser never started.
        private void watchNavigation()
        {
            long now = InGameHost.NowMs;
            if (unstartedAddress != null && now - unstartedAt > StartedWindowMs)
            {
                // While a load of this view waits for its start, the report
                // was about the document being left.
                if (!awaitingStart && OverlayHost.ShouldWarnAgain(ref ignoredAddressWarnedAt))
                    warn("the browser reported the address " + brief(unstartedAddress) + " without a navigation, and"
                        + " it was ignored. If the overlay does not show the mod's page any more, call Navigate or"
                        + " LoadHtml again.");
                unstartedAddress = null;
            }
            if (awaitingStart && !loadPending && now >= loadStartDue)
            {
                awaitingStart = false;
                // A Started that still comes soon belongs to this load.
                startOverdueUntil = now + LateStartMs;
                // After an ended page process this is not only a target that
                // does not load: the view may not load anything any more.
                if (recovering)
                {
                    fail(OverlayFailure.RendererCrashed, "the overlay is dead, because its page process ended and"
                        + " the browser reported no start of the reload within " + LoadStartTimeoutMs / 1000
                        + " seconds; dispose it and create a new one.");
                    return;
                }
                failTarget("the browser reported no start of it within " + LoadStartTimeoutMs / 1000 + " seconds. An"
                    + " address that answers with a download ends like this, because downloads are refused. If it is"
                    + " a page and this repeats, dispose the overlay, create it again and report it with the log");
            }
        }

        // Only noted here: the view may be disposed by the handling, which is
        // better not done from inside the browser's own callback.
        private void onTerminated(string how)
        {
            if (!gone)
                rendererEnd = how ?? "the page's renderer process ended";
        }

        private void onPopupBlocked(string url)
        {
            try
            {
                warnOnce("popup", "the page asked for a new window (" + brief(url) + "), which the in-game engine"
                    + " does not open; show that content inside the page.");
            }
            catch
            {
            }
        }

        private void onTextureChanged()
        {
            try
            {
                if (state == State.Ready)
                    raise(TextureChanged, "TextureChanged");
            }
            catch (Exception ex)
            {
                warnOnce("texturechanged", "reporting a new texture failed (" + describe(ex) + "). " + Recreate);
            }
        }

        private void onScreenClicked()
        {
            try
            {
                if (!gone && holdsInput && InGameFocus.Top != this)
                    moveToTop(false);
            }
            catch (Exception ex)
            {
                warnOnce("click", "handling a click on the overlay failed (" + describe(ex) + "). " + Recreate);
            }
        }

        private void recoverFromRendererEnd()
        {
            string how = rendererEnd;
            if (how == null)
                return;
            rendererEnd = null;
            if (state != State.Ready)
            {
                fail(OverlayFailure.RendererCrashed, "the overlay could not finish starting, because " + inner(how)
                    + "; dispose it and create a new one.");
                return;
            }
            // One end can be reported twice, for the view and for the browser's
            // process. While the load that answers the first report has not
            // started, a further one is the same end: it uses up no recovery
            // and loads nothing. Should that load never start, watchNavigation
            // fails the overlay.
            if (recovering)
                return;
            closeDocument();
            if (gone)
                return;
            // Nothing is loaded again for a view that shows no page of the mod.
            bool again = !gaveUp && (targetUrl != null || targetHtml != null);
            if (!again)
            {
                warn(inner(how) + "; no page is loaded again, because "
                    + (gaveUp ? "the mod's page had been given up before" : "the mod has set none")
                    + ". Call Navigate or LoadHtml to load one.");
                return;
            }
            if (recoveries >= MaxRecoveries)
            {
                fail(OverlayFailure.RendererCrashed, "the overlay is dead, because " + inner(how)
                    + " and this keeps happening; dispose it and create a new one.");
                return;
            }
            recoveries++;
            warn("loading the page again (attempt " + recoveries + "), because " + inner(how) + ".");
            loadTarget();
            // After the call, which clears it for every other caller. A start
            // reported from inside the call leaves nothing to wait for.
            recovering = awaitingStart;
        }

        // ---- Load state (design section 7) ----

        private void loadTarget()
        {
            // A load for another reason, the mod's own call among them, takes
            // the place of the one a recovery waits for.
            recovering = false;
            if (targetUrl == null && targetHtml == null)
                return;
            gaveUp = false;
            // Loading the address that is shown, fragment included, would only
            // move inside the document, so it is reloaded instead. Decided here,
            // while what the current document is is still known.
            // With another load still on its way the browser's address may
            // already be that load's, so nothing is reloaded then.
            reloadInPlace = !awaitingStart && !loadPending && targetUrl != null && targetUrl.IndexOf('#') >= 0
                && !showsMarkup() && sameAddress(browser.Url, targetUrl);
            unstartedAddress = null;
            startOverdueUntil = 0;
            resetDocument();
            awaitingStart = true;
            loadPending = true;
            handOverWhenDue();
        }

        // A page script that was just registered for a new origin gets the
        // same two frames as the first registration before the address is
        // loaded, and a return to the target waits for the next frame.
        private void handOverWhenDue()
        {
            if (!loadPending || InGameHost.Frame < loadNotBefore)
                return;
            loadPending = false;
            awaitingStart = true;
            markupHandedOver = targetHtml != null;
            loadStartDue = InGameHost.NowMs + LoadStartTimeoutMs;
            if (targetHtml != null)
                browser.LoadHtml(targetHtml);
            else if (reloadInPlace)
                browser.Reload();
            else
                browser.LoadUrl(targetUrl);
        }

        private void resetDocument()
        {
            pageReady = false;
            pageLoaded = false;
            helloIdentity = null;
            strayAddress = null;
            addressAsked = false;
            strangerNoted = false;
            finishedAt = -1;
            loadFailed = false;
            documentElsewhere = false;
        }

        private void documentStarted()
        {
            bool own = awaitingStart || InGameHost.NowMs < startOverdueUntil;
            awaitingStart = false;
            startOverdueUntil = 0;
            if (own)
            {
                recovering = false;
                // A page of the mod is on its way: what was sent before any
                // page was named goes to it and counts as its own from here.
                pageStartedOnce = true;
                unaimedChannels.Clear();
            }
            generation++;
            resetDocument();
            startedByView = own;
            documentIsMarkup = own && markupHandedOver;
            settleScripts();
            settleSentRequests();
        }

        private void documentFinished()
        {
            if (awaitingStart || loadFailed)
                return;
            if (finishedAt < 0)
                finishedAt = InGameHost.NowMs;
            tryBecomeReady();
        }

        private void documentFailed(string why)
        {
            if (awaitingStart || loadFailed)
                return;
            if (pageReady)
            {
                diagnose("a load failed while the page stays as it is: " + why);
                return;
            }
            // Not the mod's target: the page went there on its own.
            if (!startedByView)
            {
                returnToTarget("the page went to a document that did not load (" + inner(why) + ")",
                    "Check the link or redirect in the page.");
                return;
            }
            failTarget(why);
        }

        private void failTarget(string why)
        {
            loadFailed = true;
            finishedAt = -1;
            // Once per address until it loads: a mod may retry every second.
            string address = targetUrl ?? "inline markup";
            if (address == reportedFailure)
                return;
            reportedFailure = address;
            warn("the page did not load (" + (targetUrl == null ? address : LogAddress.Of(targetUrl)) + "): " + why
                + ". Call Navigate or LoadHtml again when it can be loaded"
                + (outbox.Count > 0 ? "; " + outbox.Count + " send(s) stay buffered for it" : "") + ".");
        }

        private void tryBecomeReady()
        {
            if (state != State.Ready || pageReady || documentElsewhere || finishedAt < 0 || browser == null)
                return;
            if (helloIdentity != null)
            {
                if (!isTargetIdentity(helloIdentity))
                {
                    // A redirect to another allowed origin must not receive
                    // what was buffered for the target.
                    if (allowedOrigins.Contains(helloIdentity))
                        leaveForElsewhere();
                    return;
                }
            }
            else
            {
                // Without a hello only what the view knows itself is left. The
                // browser's address is not asked for this: after markup it does
                // not say what is loaded (the first session, docs/INTERNALS.md).
                bool late = InGameHost.NowMs - finishedAt >= HelloAfterFinishedMs;
                // Another allowed place than the target was reported for it.
                if (strayAddress != null)
                {
                    if (late)
                        leaveForElsewhere();
                    return;
                }
                if (!startedByView)
                {
                    // Asked early: where the browser shows a place that is not
                    // allowed, no hello is going to come (in the game a second
                    // navigation to the same foreign address brought no report
                    // of the address).
                    if (InGameHost.NowMs - finishedAt >= StrangerAskMs)
                        askAddressOnce();
                    if (late && !gone && finishedAt >= 0)
                        noteStranger();
                    return;
                }
                if (!channelsBroken && !late)
                    return;
                // A load from an address can have ended up somewhere else.
                if (targetUrl != null && !confirmOwnAddress())
                    return;
                if (!channelsBroken && OverlayHost.ShouldWarnAgain(ref noHelloWarnedAt))
                    warn("the page script did not report in after the page loaded, so channels may not work in"
                        + " this document. Load the page again; if it repeats, report it with the log.");
            }
            pageReady = true;
            // Also for a start that was reported too late to count as the
            // view's own: a page of the mod is live from here.
            pageStartedOnce = true;
            unaimedChannels.Clear();
            reportedFailure = null;
            replayRetained();
            flushOutbox();
            if (gone || !pageReady)
                return;
            pageLoaded = true;
            raise(PageLoaded, "PageLoaded");
        }

        // For a document the page went to on its own that said no hello: the
        // browser may report no address change for a second navigation to the
        // same address.
        private void askAddressOnce()
        {
            if (addressAsked)
                return;
            addressAsked = true;
            string url = browser.Url;
            if (!string.IsNullOrEmpty(url) && !url.StartsWith("chrome-error:", StringComparison.OrdinalIgnoreCase)
                && !isAllowed(url))
                returnForAddress(url);
        }

        // Once per document that the page went to on its own and that never
        // said hello.
        private void noteStranger()
        {
            if (strangerNoted)
                return;
            strangerNoted = true;
            if (OverlayHost.ShouldWarnAgain(ref strangerWarnedAt))
                warn("the page loaded another document by itself and the page script did not report in from it, so"
                    + " nothing is sent to that document and PageLoaded is not raised for it. Call Navigate or"
                    + " LoadHtml to load the mod's page again.");
        }

        // For a document this view loaded from an address and that said no
        // hello: false when the browser shows another place than the target,
        // which a redirect can cause.
        private bool confirmOwnAddress()
        {
            string url = browser.Url;
            if (string.IsNullOrEmpty(url) || url.StartsWith("chrome-error:", StringComparison.OrdinalIgnoreCase))
                return true;
            if (!isAllowed(url))
            {
                returnForAddress(url);
                return false;
            }
            if (!isTargetAddress(url))
            {
                leaveForElsewhere();
                return false;
            }
            return true;
        }

        private void leaveForElsewhere()
        {
            documentElsewhere = true;
            // An answer this document still waits for is its own, see
            // deliverReply.
            answerAsker();
            if (outbox.Count == 0)
                return;
            if (OverlayHost.ShouldWarnAgain(ref elsewhereWarnedAt))
                warn("dropped " + outbox.Count + " buffered send(s); the page ended up somewhere else than the"
                    + " mod's target.");
            clearOutbox();
        }

        // Posts the answers that wait for the current document and leaves
        // everything else in the outbox.
        private void answerAsker()
        {
            if (browser == null)
                return;
            for (int i = 0; i < outbox.Count;)
            {
                Pending item = outbox[i];
                if (item.IsScript || item.Generation == 0 || item.Generation != generation)
                {
                    i++;
                    continue;
                }
                outbox.RemoveAt(i);
                browser.PostMessage(item.Payload);
            }
        }

        private void closeDocument()
        {
            pageReady = false;
            pageLoaded = false;
            finishedAt = -1;
            settleScripts();
            settleSentRequests();
        }

        // Design section 7 and M9: a navigation cannot be stopped in this
        // browser, so the document is shut out and the target loaded again.
        private void returnForAddress(string url) =>
            returnToTarget("the page went to " + brief(url) + ", which is not allowed",
                "Add the origin to AllowedOrigins if the page is meant to go there.");

        private void returnToTarget(string happened, string advice)
        {
            closeDocument();
            if (gone)
                return;
            long now = InGameHost.NowMs;
            returns.Enqueue(now);
            while (now - returns.Peek() > ReturnWindowMs)
                returns.Dequeue();
            if (returns.Count >= ReturnsBeforeBlank)
            {
                returns.Clear();
                gaveUp = true;
                loadPending = false;
                awaitingStart = false;
                unstartedAddress = null;
                warn("the mod's page was left " + ReturnsBeforeBlank + " times within " + ReturnWindowMs / 1000
                    + " seconds (last: " + happened + "); showing a blank page until the mod calls Navigate or"
                    + " LoadHtml. " + advice);
                browser.LoadUrl(Blank);
                return;
            }
            if (OverlayHost.ShouldWarnAgain(ref foreignWarnedAt))
                warn(happened + "; loading the mod's page again. " + advice);
            // Not from inside the browser's own callback: the load reports of
            // the foreign document, which arrive in this same frame, then pass
            // unheeded while the load is pending (measured, see
            // docs/INTERNALS.md).
            loadNotBefore = Math.Max(loadNotBefore, InGameHost.Frame + 1);
            loadTarget();
        }

        // ---- Origins (design sections 4 and 7) ----

        // Spelled as window.origin spells it, because the page script compares
        // against that. Only http and https have one here.
        private static string originOf(string uri)
        {
            if (uri == null || !Uri.TryCreate(uri, UriKind.Absolute, out Uri parsed))
                return null;
            if ((parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrEmpty(parsed.Host))
                return null;
            try
            {
                return parsed.Scheme + "://" + HostSpelling.Of(parsed) + (parsed.IsDefaultPort ? "" : ":" + parsed.Port);
            }
            catch (UriFormatException)
            {
                return null;
            }
        }

        private static bool isLoopback(string uri)
        {
            if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri parsed))
                return false;
            string host = HostSpelling.Of(parsed);
            return host == "127.0.0.1" || host == "localhost" || host == "[::1]";
        }

        private bool refuseUnsafeHttps(string url, string origin)
        {
            if (!origin.StartsWith("https://", StringComparison.Ordinal) || isLoopback(url)
                || listedOrigins.Contains(origin))
                return false;
            string reason = "Navigate to " + origin + " was refused: with SPT the game's browser does not check"
                + " certificates, so a remote https page cannot be told from a forged one. List the origin in"
                + " OverlayOptions.AllowedOrigins to load it all the same.";
            // Without a first page the overlay has nothing to show, and the
            // mod's fallback should run.
            if (targetUrl == null && targetHtml == null)
                fail(OverlayFailure.ViewFailed, reason);
            else
                warnOnce("https " + origin, reason);
            return true;
        }

        private void allowOrigin(string origin)
        {
            bool added = allowedOrigins.Add(origin);
            // A known origin is registered again only after its registration failed.
            if ((!added && !coreStale.Contains(origin)) || !bundleRegistered || browser == null)
                return;
            // The registered page script carries the list it was built with,
            // so a longer list needs another copy of it.
            string core = InGameScripts.Core(Transparency, options.InjectTheme, OverlayHost.DiagnosePage,
                secret, originArray());
            if (!browser.SendDevToolsMessage(InGameScripts.AddScriptOnNewDocument(++devToolsId, core)))
            {
                warn("the page script could not be registered for " + origin + ", so pages there have no"
                    + " window.overlay. Navigate to it again to retry. " + Recreate);
                coreStale.Add(origin);
                return;
            }
            // The copy carries every allowed origin, so none is missing now.
            coreStale.Clear();
            loadNotBefore = InGameHost.Frame + RegisterFrames;
            // The new copy is registered behind the user scripts, and the
            // earlier registrations cannot be taken back.
            if (InGameScripts.UserScriptRunsOn(options.UserScripts, origin))
                warnOnce("late origin", "the origin " + origin + " was first named after the overlay had started, so"
                    + " in pages there the UserScripts run before window.overlay exists. List every origin whose"
                    + " user scripts need window.overlay in OverlayOptions.AllowedOrigins when the overlay is"
                    + " created.");
        }

        private string[] originArray()
        {
            var origins = new string[allowedOrigins.Count];
            allowedOrigins.CopyTo(origins);
            return origins;
        }

        // Asked for every send, so the last address is remembered.
        private string documentOrigin(string url)
        {
            if (!string.Equals(url, lastOriginUrl, StringComparison.Ordinal))
            {
                lastOriginUrl = url;
                lastOrigin = originOf(url);
            }
            return lastOrigin;
        }

        private static bool isInlineAddress(string url) =>
            url.StartsWith(Blank, StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

        private bool isAllowed(string url)
        {
            string origin = documentOrigin(url);
            if (origin != null)
                return allowedOrigins.Contains(origin);
            return targetHtml != null && isInlineAddress(url);
        }

        private bool isTargetAddress(string url)
        {
            // The browser reports an empty address for inline markup.
            if (targetHtml != null)
                return string.IsNullOrEmpty(url) || isInlineAddress(url);
            return targetOrigin != null && !string.IsNullOrEmpty(url) && documentOrigin(url) == targetOrigin;
        }

        private bool isTargetIdentity(string identity) => targetHtml != null
            ? identity == InlineIdentity
            : targetOrigin != null && identity == targetOrigin;

        // For a document that became ready: a hello that came late may still
        // say that it is another one.
        private bool isStillTarget() => helloIdentity == null || isTargetIdentity(helloIdentity);

        // Whether the current document is markup, whose address the browser may
        // report as the one before it.
        private bool showsMarkup() => documentIsMarkup;

        private static bool sameAddress(string one, string other) =>
            Uri.TryCreate(one, UriKind.Absolute, out Uri first)
            && Uri.TryCreate(other, UriKind.Absolute, out Uri second)
            && string.Equals(first.AbsoluteUri, second.AbsoluteUri, StringComparison.Ordinal);

        private bool changesFragmentOnly(string url)
        {
            // The document has to be there; it need not be ready.
            if (awaitingStart || loadPending || loadFailed || gaveUp || showsMarkup() || url.IndexOf('#') < 0)
                return false;
            string shown = browser.Url;
            // The very same address is a reload, not a move inside the document.
            return Uri.TryCreate(url, UriKind.Absolute, out Uri wanted)
                && Uri.TryCreate(shown, UriKind.Absolute, out Uri current)
                && wanted.GetLeftPart(UriPartial.Query) == current.GetLeftPart(UriPartial.Query)
                && !sameAddress(url, shown);
        }

        // ---- Messaging (as OverlayWindow has it) ----

        private void sendToPage(string message, string latestChannel, int requestId, int documentOfSend)
        {
            if (gone || message == null)
                return;
            if (documentElsewhere)
            {
                noteDroppedSend("a message");
                return;
            }
            if (!pageReady)
            {
                buffer(new Pending
                {
                    Payload = message,
                    LatestChannel = latestChannel,
                    RequestId = requestId,
                    Generation = documentOfSend,
                });
                return;
            }
            if (!isStillTarget())
            {
                noteDroppedSend("a message");
                return;
            }
            browser.PostMessage(message);
            if (requestId != 0 && requests.TryGetValue(requestId, out PendingRequest sent))
                sent.SentTo = generation;
        }

        private void runScript(string script, Action<string> result)
        {
            if (gone)
            {
                result?.Invoke(null);
                return;
            }
            if (!documentElsewhere && !pageReady)
            {
                buffer(new Pending { IsScript = true, Payload = script, Result = result });
                return;
            }
            if (documentElsewhere || !isStillTarget())
            {
                noteDroppedSend("a script");
                result?.Invoke(null);
                return;
            }
            if (result == null)
            {
                browser.ExecuteJavaScript(script);
                return;
            }
            var run = new ScriptRun
            {
                Script = script,
                Result = result,
                Generation = generation,
                Deadline = InGameHost.NowMs + ScriptTimeoutMs,
            };
            scripts.Add(run);
            browser.ExecuteJavaScript(InGameScripts.WrapForResult(script), raw => scriptAnswered(run, raw));
        }

        private void scriptAnswered(ScriptRun run, string raw)
        {
            try
            {
                // Not in the list any more: it was settled already.
                if (!scripts.Remove(run))
                    return;
                if (InGameScripts.TryReadResult(raw, out string json, out bool evalRefused))
                {
                    settle(run, json);
                    return;
                }
                if (evalRefused && browser != null && run.Generation == generation)
                {
                    // Its effects are still wanted; only the result is lost.
                    browser.ExecuteJavaScript(run.Script);
                    warnOnce("eval", "the page's content security policy forbids eval, so ExecuteScript runs"
                        + " the script but answers null. Allow 'unsafe-eval' in the page to get results.");
                }
                settle(run, null);
            }
            catch (Exception ex)
            {
                warnOnce("script", "reading a script result failed (" + describe(ex) + "). " + Recreate);
            }
        }

        private void route(string kind, string channel, string payload, int id)
        {
            // The whole prefix belongs to the library and never reaches a mod.
            bool reserved = channel.StartsWith(ChannelProtocol.ReservedPrefix, StringComparison.Ordinal);
            if (kind == ChannelProtocol.KindMessage)
            {
                if (!reserved)
                    raise(ChannelMessage, channel, payload, "ChannelMessage");
                else if (channel == ChannelProtocol.ShapeChannel)
                    applyShapeFromPage(payload);
                else if (channel == ChannelProtocol.DiagChannel)
                    OverlayHost.LogPageDiagnostic(title, payload);
                else if (channel == ChannelProtocol.DragChannel)
                    refuseDrag(0);
            }
            else if (kind == ChannelProtocol.KindAnswer)
            {
                // On another channel it stays open for the right answer or the
                // deadline.
                if (requests.TryGetValue(id, out PendingRequest waiting)
                    && string.Equals(waiting.Channel, channel, StringComparison.Ordinal))
                {
                    requests.Remove(id);
                    waiting.Answer?.Invoke(payload);
                }
            }
            else if (channel == ChannelProtocol.DragChannel)
            {
                refuseDrag(id);
            }
            else if (reserved)
            {
                deliverReply(channel, null, id, generation);
            }
            else
            {
                pageAsks(channel, payload, id);
            }
        }

        private void pageAsks(string channel, string payload, int id)
        {
            // The page numbers its questions anew in every document, so the
            // answer is bound to the document that asked.
            int asked = generation;
            int answered = 0;
            Action<string> reply = value =>
            {
                if (Interlocked.Exchange(ref answered, 1) == 0)
                    InGameHost.Post(() => deliverReply(channel, value, id, asked));
            };
            if (RequestReceived == null)
            {
                reply(null);
                return;
            }
            try
            {
                RequestReceived(channel, payload, reply);
            }
            catch (Exception ex)
            {
                warnOnce("request", "a request handler threw (" + describe(ex) + "), and the page was answered with"
                    + " null. Fix the handler of that request.");
                reply(null);
            }
        }

        private void deliverReply(string channel, string value, int id, int asked)
        {
            // A question from before the first document (0) has no document to
            // go back to, and unbound it would reach the next one.
            if (gone || asked == 0 || (pageReady && asked != generation))
                return;
            string answer = ChannelProtocol.Answer(channel, value, id);
            // The document that asked is the one showing and is not the mod's
            // target: a page on another origin the mod allowed, after a
            // redirect or a link. Its answer goes straight to it, as the
            // refusal of a gesture does. The handler has run by now, and
            // dropping the answer gave the page a null at its own deadline for
            // an action that had been carried out. Nothing else of the mod's
            // reaches such a document.
            if (asked == generation && !gaveUp && showsAnotherDocument())
            {
                browser?.PostMessage(answer);
                return;
            }
            sendToPage(answer, null, 0, asked);
        }

        // Whether the current document said that it is another one than the
        // mod's target, on an origin the mod allowed.
        private bool showsAnotherDocument() => documentElsewhere
            || (helloIdentity != null && !isTargetIdentity(helloIdentity)
                && (pageReady || allowedOrigins.Contains(helloIdentity)));

        private void refuseDrag(int requestId)
        {
            warnOnce("drag", "the page asked to move or resize the overlay, which the in-game engine does not"
                + " do; place it with SetBounds.");
            // Straight to the document that asked, also when it is not the
            // mod's target: the page's gesture call has no timer of its own,
            // and this answer carries nothing of the mod's.
            if (requestId != 0 && !gone && browser != null)
                browser.PostMessage(ChannelProtocol.Answer(ChannelProtocol.DragChannel, DragRefused, requestId));
        }

        // "x,y,w,h;x,y,w,h", as the page shim sends it; empty means no shape.
        private void applyShapeFromPage(string payload)
        {
            var regions = new List<OverlayRegion>();
            foreach (string part in (payload ?? "").Split(';'))
            {
                if (part.Length == 0)
                    continue;
                string[] numbers = part.Split(',');
                if (numbers.Length != 4 || !tryNumber(numbers[0], out int x) || !tryNumber(numbers[1], out int y)
                    || !tryNumber(numbers[2], out int width) || !tryNumber(numbers[3], out int height))
                {
                    warnOnce("shape", "ignored a malformed shape from the page; the overlay keeps the shape it had.");
                    return;
                }
                regions.Add(new OverlayRegion(x, y, width, height));
            }
            SetShape(regions.Count == 0 ? null : regions.ToArray());
        }

        private static bool tryNumber(string text, out int value) => int.TryParse(text,
            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value);

        private void remember(string channel, string payload)
        {
            // Set again after a page was named, the value is for that page.
            unaimedChannels.Remove(channel);
            var entry = new KeyValuePair<string, string>(channel, payload);
            for (int i = 0; i < retained.Count; i++)
            {
                if (retained[i].Key != channel)
                    continue;
                // Newest wins and keeps its place.
                retained[i] = entry;
                return;
            }
            retained.Add(entry);
        }

        // Before the outbox, so a send made while the page was loading wins
        // over the older retained value of its channel.
        private void replayRetained()
        {
            foreach (KeyValuePair<string, string> value in retained.ToArray())
                sendToPage(ChannelProtocol.Message(value.Key, value.Value), null, 0, 0);
        }

        private void buffer(Pending item)
        {
            if (item.LatestChannel != null)
            {
                foreach (Pending waiting in outbox)
                {
                    if (waiting.LatestChannel != item.LatestChannel)
                        continue;
                    waiting.Payload = item.Payload;
                    waiting.Unaimed = false;
                    return;
                }
            }
            if (outbox.Count < OutboxLimit)
            {
                outbox.Add(item);
                return;
            }
            warnOnce("outbox", "the outbox is full (" + OutboxLimit + " entries); further sends are dropped until"
                + " the page loads.");
            item.Result?.Invoke(null);
        }

        private void flushOutbox()
        {
            Pending[] items = outbox.ToArray();
            outbox.Clear();
            foreach (Pending item in items)
            {
                // A question or an answer that belongs to a replaced document.
                if (item.Generation != 0 && item.Generation != generation)
                    item.Result?.Invoke(null);
                else if (item.IsScript)
                    runScript(item.Payload, item.Result);
                else
                    sendToPage(item.Payload, item.LatestChannel, item.RequestId, item.Generation);
            }
        }

        private void clearOutbox()
        {
            Pending[] dropped = outbox.ToArray();
            outbox.Clear();
            answerDropped(dropped);
        }

        private void answerDropped(Pending[] dropped)
        {
            foreach (Pending item in dropped)
            {
                // A question of the mod that is dropped here reaches no page,
                // so it is answered now and not at its deadline.
                if (item.RequestId != 0 && requests.TryGetValue(item.RequestId, out PendingRequest unsent))
                {
                    requests.Remove(item.RequestId);
                    unsent.Answer?.Invoke(null);
                }
                item.Result?.Invoke(null);
            }
        }

        private void forgetPageState()
        {
            clearOutbox();
            retained.Clear();
            unaimedChannels.Clear();
        }

        // The mod names its first page. What waits by now was sent before any
        // page was named, and stays for the first page that starts to load,
        // whichever the mod names in the end.
        private void keepForFirstPage()
        {
            foreach (Pending item in outbox)
                item.Unaimed = true;
            unaimedChannels.Clear();
            foreach (KeyValuePair<string, string> value in retained)
                unaimedChannels.Add(value.Key);
        }

        // The mod names another page than the one it named before, and what it
        // sent for that one goes. Until a page of the mod has started to load,
        // what it sent before naming any page stays. Up to 1.15.0 nothing went
        // before the overlay was ready, and the second page received what was
        // meant for the first (the test plugin's retarget-cold step).
        private void forgetForRetarget()
        {
            if (pageStartedOnce)
            {
                forgetPageState();
                return;
            }
            retained.RemoveAll(value => !unaimedChannels.Contains(value.Key));
            Pending[] dropped = outbox.FindAll(item => !item.Unaimed).ToArray();
            outbox.RemoveAll(item => !item.Unaimed);
            answerDropped(dropped);
        }

        private void settleScripts()
        {
            ScriptRun[] open = scripts.ToArray();
            scripts.Clear();
            foreach (ScriptRun run in open)
                settle(run, null);
        }

        // Questions that a replaced document was asked: the next one does not
        // know their ids. Those still in the outbox stay.
        private void settleSentRequests()
        {
            var sent = new List<int>();
            foreach (KeyValuePair<int, PendingRequest> entry in requests)
            {
                if (entry.Value.SentTo != 0)
                    sent.Add(entry.Key);
            }
            var open = new List<PendingRequest>(sent.Count);
            foreach (int id in sent)
            {
                open.Add(requests[id]);
                requests.Remove(id);
            }
            foreach (PendingRequest request in open)
                request.Answer?.Invoke(null);
        }

        // The browser holds on to the callback of a script, and through it to
        // the run, until it answers. A settled run therefore lets go of the
        // mod's callback and of the script text.
        private static void settle(ScriptRun run, string json)
        {
            Action<string> reply = run.Result;
            run.Result = null;
            run.Script = null;
            reply?.Invoke(json);
        }

        private void sweepDeadlines()
        {
            long now = InGameHost.NowMs;
            if (now < nextSweep)
                return;
            nextSweep = now + SweepIntervalMs;
            expireRequests(now);
            expireScripts(now);
        }

        private void expireRequests(long now)
        {
            var due = new List<int>();
            foreach (KeyValuePair<int, PendingRequest> entry in requests)
            {
                if (entry.Value.Deadline <= now)
                    due.Add(entry.Key);
            }
            foreach (int id in due)
            {
                if (!requests.TryGetValue(id, out PendingRequest expired))
                    continue;
                requests.Remove(id);
                // A question nobody waits for any more must not be put to a
                // page that loads later.
                outbox.RemoveAll(item => item.RequestId == id);
                expired.Answer?.Invoke(null);
            }
        }

        private void expireScripts(long now)
        {
            foreach (ScriptRun run in scripts.ToArray())
            {
                if (run.Deadline <= now && scripts.Remove(run))
                    settle(run, null);
            }
        }

        // ---- Visibility (design section 7) ----

        private VisibilityOutcome goneOutcome =>
            state == State.Closed ? VisibilityOutcome.Disposed : VisibilityOutcome.Failed;

        private void supersedeParkedShow()
        {
            Action<VisibilityOutcome> waiting = parkedShow;
            parkedShow = null;
            waiting?.Invoke(VisibilityOutcome.Superseded);
        }

        private void applyShow(Action<VisibilityOutcome> answer)
        {
            bool changed = !isVisible;
            if (changed)
            {
                showSurface();
                isVisible = true;
                diagnose("shown.");
                raise(VisibilityChanged, true, "VisibilityChanged");
            }
            if (!gone)
            {
                // A Show of a panel that holds input already brings it up.
                if (!changed && holdsInput)
                    moveToTop(true);
                else
                    evaluateInput(null);
            }
            if (gone)
                answer?.Invoke(goneOutcome);
            else
                answer?.Invoke(changed ? VisibilityOutcome.Applied : VisibilityOutcome.AlreadyThere);
        }

        private void applyHide(Action<VisibilityOutcome> answer, int[] heldKeys)
        {
            inputRefused = false;
            evaluateInput(heldKeys);
            bool changed = isVisible && !gone;
            if (changed)
            {
                hideSurface();
                isVisible = false;
                diagnose("hidden.");
                raise(VisibilityChanged, false, "VisibilityChanged");
            }
            if (!gone)
                raise(Closed, "Closed");
            if (gone)
                answer?.Invoke(goneOutcome);
            else
                answer?.Invoke(changed ? VisibilityOutcome.Applied : VisibilityOutcome.AlreadyThere);
        }

        private void showSurface()
        {
            renderOffFrame = -1;
            bool wasOff = !renderingOn;
            setRendering(true);
            if (screen == null)
                return;
            // Revealed a little later after a pause, so that no old picture
            // flashes.
            if (wasOff)
                revealFrame = InGameHost.Frame + RevealFrames;
            else
                screen.SetVisible(true);
        }

        private void hideSurface()
        {
            revealFrame = -1;
            screen?.SetVisible(false);
            stayHidden();
        }

        private void stayHidden()
        {
            if (screen == null)
                setRendering(false);
            else
                renderOffFrame = InGameHost.Frame + RenderOffFrames;
        }

        private void setRendering(bool on)
        {
            if (renderingOn == on || browser == null)
                return;
            renderingOn = on;
            browser.SetRendering(on);
        }

        private void switchDelayed()
        {
            int frame = InGameHost.Frame;
            if (renderOffFrame >= 0 && frame >= renderOffFrame)
            {
                renderOffFrame = -1;
                if (!isVisible)
                    setRendering(false);
            }
            if (revealFrame >= 0 && frame >= revealFrame)
            {
                revealFrame = -1;
                if (isVisible)
                    screen?.SetVisible(true);
            }
        }

        // ---- Size ----

        private static int clampSize(int value) => Math.Clamp(value, MinSize, MaxSize);

        private void resizeDetachedPage()
        {
            if (browser != null && (browser.Width != pageWidth || browser.Height != pageHeight))
                browser.Resize(pageWidth, pageHeight);
        }

        private void followGamePicture()
        {
            if (role != Role.Hud || browser == null || InGameHost.NowMs < nextPictureCheck)
                return;
            nextPictureCheck = InGameHost.NowMs + PictureCheckMs;
            int width = clampSize(UnityEngine.Screen.width);
            int height = clampSize(UnityEngine.Screen.height);
            if (width == pageWidth && height == pageHeight)
                return;
            pageWidth = width;
            pageHeight = height;
            browser.Resize(width, height);
        }

        // ---- Input (design section 9) ----

        private void evaluateInput(int[] heldKeys)
        {
            // A Detached overlay has no item that a shape could take off the screen.
            bool wanted = inputWish && state == State.Ready && isVisible && role != Role.Hud
                && !(parked && role == Role.Panel);
            if (wanted == holdsInput)
                return;
            if (wanted)
                takeInput();
            else
                giveInput(heldKeys, true);
        }

        private void takeInput()
        {
            if (!takeFocus(true))
            {
                inputWish = false;
                if (role == Role.Panel)
                {
                    // It stays on the picture without pointer and keyboard, so
                    // the close keys have to hide it.
                    inputRefused = true;
                    keyGuardFrame = InGameHost.Frame;
                    prepareCloseKeys();
                }
                warnOnce("input", "the game's controls could not be held back, so this overlay takes no keyboard"
                    + " and mouse. A game update may have changed them; look for a newer version of the library.");
                return;
            }
            holdsInput = true;
            inputRefused = false;
            keyGuardFrame = InGameHost.Frame;
            prepareCloseKeys();
            // For a panel as well: one shown after a pause takes the pointer
            // only when it appears a few frames later, and until then nothing
            // else keeps clicks from the game's interface.
            InGameScreen.HoldBlocker(this, true);
            if (role == Role.Panel)
            {
                screen.SetPointer(true);
                screen.BringToFront();
            }
            raise(InputChanged, true, "InputChanged");
        }

        private void giveInput(int[] heldKeys, bool notify)
        {
            if (!holdsInput)
                return;
            holdsInput = false;
            keyboardDue = -1;
            guard(() => InGameFocus.Give(this, heldKeys), "releasing the game's controls");
            guard(() => applyKeyboard(false), "taking the keyboard back");
            if (role == Role.Panel)
                guard(() => screen?.SetPointer(false), "taking the pointer back");
            guard(() => InGameScreen.HoldBlocker(this, false), "taking the pointer back");
            if (notify)
                raise(InputChanged, false, "InputChanged");
        }

        // own: asked for by the mod's Show or SetInput, not by a click.
        private void moveToTop(bool own)
        {
            if (takeFocus(own))
                screen?.BringToFront();
        }

        // InGameFocus calls OnFocus from inside Take, which reads the flag.
        private bool takeFocus(bool own)
        {
            askingForFocus = own;
            try
            {
                return InGameFocus.Take(this);
            }
            finally
            {
                askingForFocus = false;
            }
        }

        private void switchKeyboardWhenDue()
        {
            if (keyboardDue < 0 || !holdsInput || InGameFocus.Top != this || InGameHost.Frame <= keyboardWaitFrame)
                return;
            if (InGameHost.NowMs < keyboardDue)
            {
                if (InGameKeys.AnyKeyHeld())
                {
                    keyboardQuietFrame = -1;
                    return;
                }
                // The frame in which a key goes up still reports its release,
                // which the page then got without the press (seen in the
                // game), so one frame without any key passes first.
                if (keyboardQuietFrame < 0)
                {
                    keyboardQuietFrame = InGameHost.Frame;
                    return;
                }
                if (InGameHost.Frame <= keyboardQuietFrame)
                    return;
            }
            keyboardDue = -1;
            applyKeyboard(true);
        }

        private void applyKeyboard(bool on)
        {
            if (keyboardOn == on)
                return;
            keyboardOn = on;
            if (role == Role.Panel)
            {
                screen?.SetKeyboard(on);
            }
            else if (role == Role.Detached && browser != null)
            {
                browser.SetKeyboard(on);
                browser.SetFocused(on);
            }
        }

        private void prepareCloseKeys()
        {
            if (closeKeys != null)
                return;
            var mapped = new List<int>();
            foreach (int key in options.CloseKeys ?? Array.Empty<int>())
            {
                if (InGameKeys.IsMapped(key))
                    mapped.Add(key);
            }
            if (!mapped.Exists(key => !InGameKeys.TypesCharacter(key)))
            {
                bool listed = options.CloseKeys != null && options.CloseKeys.Length > 0;
                warn(!listed
                    ? "CloseKeys is empty. An in-game overlay with input holds the game's controls, so Escape is"
                        + " added as the way out."
                    : mapped.Count == 0
                        ? "none of the CloseKeys can be read in the game, so Escape closes the overlay instead."
                        : "every one of the CloseKeys types a character and closes only with Ctrl or Alt held, so"
                            + " Escape closes the overlay as well. Add a key such as a function key to CloseKeys.");
                mapped.Add(EscapeKey);
            }
            closeKeys = mapped.ToArray();
        }

        private void pollCloseKeys()
        {
            // A panel whose take was refused listens too, while nobody holds input.
            bool refused = inputRefused && !holdsInput && isVisible && !parked && InGameFocus.Top == null;
            if (!refused && (!holdsInput || InGameFocus.Top != this))
                return;
            // Not in the frame the overlay took input or became the top: the
            // press that did that must not close it.
            if (InGameHost.Frame == keyGuardFrame || !InGameKeys.AnyCloseKeyDown(closeKeys))
                return;
            inputWish = false;
            inputKeyFrame = InGameHost.Frame;
            if (role == Role.Detached)
            {
                evaluateInput(closeKeys);
                return;
            }
            closedByKeyFrame = InGameHost.Frame;
            supersedeParkedShow();
            desiredVisible = false;
            applyHide(null, closeKeys);
        }

        private bool acceptsPointer(float x, float y) =>
            state == State.Ready && browser != null && float.IsFinite(x) && float.IsFinite(y);

        // ---- Callbacks and log ----

        // Every answer owed to a mod runs at most once, never during quit, and
        // a throwing handler stays its own.
        private Action<T> onlyOnce<T>(Action<T> callback, string what)
        {
            if (callback == null)
                return null;
            int used = 0;
            return value =>
            {
                if (Interlocked.Exchange(ref used, 1) == 0)
                    raise(callback, value, what);
            };
        }

        private void raise(Action handler, string what)
        {
            if (handler == null || InGameHost.Stopping)
                return;
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                warnHandler(what, ex);
            }
        }

        private void raise<T>(Action<T> handler, T value, string what)
        {
            if (handler == null || InGameHost.Stopping)
                return;
            try
            {
                handler(value);
            }
            catch (Exception ex)
            {
                warnHandler(what, ex);
            }
        }

        private void raise(Action<string, string> handler, string first, string second, string what)
        {
            if (handler == null || InGameHost.Stopping)
                return;
            try
            {
                handler(first, second);
            }
            catch (Exception ex)
            {
                warnHandler(what, ex);
            }
        }

        private void warnHandler(string what, Exception ex) =>
            warnOnce(what, "the handler of " + what + " threw (" + describe(ex) + "); fix that handler. Further errors"
                + " of it are not logged.");

        // For cleanup, where one failing step must not skip the rest.
        private void guard(Action step, string what)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                warnOnce(what, what + " failed (" + describe(ex) + "). " + Recreate);
            }
        }

        private void noteDroppedSend(string what)
        {
            if (OverlayHost.ShouldWarnAgain(ref droppedSendWarnedAt))
                warn("dropped " + what + "; the page is not the mod's target document.");
        }

        private void warn(string sentence) =>
            OverlayHost.LogWarning?.Invoke("overlay '" + title + "' (" + owner + "): " + sentence);

        private void warnOnce(string kind, string sentence)
        {
            if (warned.Add(kind))
                warn(sentence);
        }

        private void diagnose(string line) => OverlayHost.LogDiagnostic("overlay '" + title + "': " + line);

        private static string describe(Exception ex) => ex.GetType().Name + ": " + ex.Message;

        // A reason from elsewhere, made fit to stand inside a sentence of this
        // file: no final period and no capital article.
        private static string inner(string reason)
        {
            string text = (reason ?? "").Trim().TrimEnd('.');
            if (text.Length == 0)
                return "no reason given";
            if (text.StartsWith("The ", StringComparison.Ordinal) || text.StartsWith("A ", StringComparison.Ordinal))
                text = char.ToLowerInvariant(text[0]) + text.Substring(1);
            return text;
        }

        // An address in a log line, without what may be private in it.
        private static string brief(string url) => string.IsNullOrEmpty(url) ? "no address" : LogAddress.Of(url);
    }
}
