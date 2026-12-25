# API reference

Everything a consuming mod calls, and the rules that make calling it safe.
The task-oriented walkthroughs are in [RECIPES.md](RECIPES.md); this file is
the contract. It covers both builds of the library, for SPT 4.1 and for SPT
5.0; what differs is in [On SPT 5.0](#on-spt-50). Minor releases are additive, apart from deliberate exceptions that the
CHANGELOG entry marks as Changed (1.13.0 and 1.14.0 have some, see
[the CHANGELOG](../CHANGELOG.md)) - the version each member arrived in
is in [SOFT-DEPENDENCY.md](SOFT-DEPENDENCY.md), together with the pattern for
using the library as an optional dependency.

## On SPT 5.0

The library has one build per SPT line, from the same sources: SPT 4.1
(BepInEx 5, Mono, `net472`) and SPT 5.0 (BepInEx 6, IL2CPP, .NET 10). 1.15.0
is the first version with a 5.0 build. Assembly name (`Anvil-WebOverlay`),
namespace (`WebOverlay`), plugin GUID (`com.anvil.weboverlay`) and public API
are the same, with these differences in types of BepInEx:

- `WebOverlayPlugin.CloseKeysFor` takes
  `BepInEx.Unity.IL2CPP.Configuration.KeyboardShortcut` on 5.0 and
  `BepInEx.Configuration.KeyboardShortcut` on 4.1. `VirtualKey` takes
  `UnityEngine.KeyCode` in both.
- `WebOverlayPlugin` itself derives from `BasePlugin` (and so has a public
  `Load()`) instead of `BaseUnityPlugin`. A mod has no reason to call it.

Since 1.16.0 the 5.0 build also has something the 4.1 build does not: pages
that the game draws itself, without a window. It is an addition with types of
its own, described in [In-game overlays on SPT 5.0](#in-game-overlays-on-spt-50).
What the other sections say about an overlay's window, thread or browser
profile is about window overlays.

What changes is your plugin around the calls:

| | SPT 4.1 | SPT 5.0 |
|---|---|---|
| Target | `net472` | `net10.0` |
| Plugin class | `BaseUnityPlugin`, `Awake()` | `BasePlugin`, `public override void Load()` |
| Log | `Logger` | `Log` |
| `Update`, `OnDestroy` | on the plugin class | on a `MonoBehaviour` of your own with the constructor `(IntPtr pointer) : base(pointer)`, added with `AddComponent<T>()` |
| Minimum version | `[BepInDependency("com.anvil.weboverlay", "1.15.0")]` | `[BepInDependency("com.anvil.weboverlay", ">=1.15.0")]`; without `>=` it means exactly that version |

[`WebOverlay.Demo50/DemoDriver.cs`](../WebOverlay.Demo50/DemoDriver.cs) is
such a component. A plugin class on 5.0 has no `StartCoroutine`; the demo
polls a list from its `Update` where the 4.1 build runs a coroutine. The
library's own events are ordinary .NET events and are subscribed the same way
in both builds. The one threading rule that matters more on 5.0 is in
[The library's thread on SPT 5.0](#the-librarys-thread-on-spt-50).

**Which measurements apply.** Figures and probe rows in this file come from the
4.1 build (the probe at the desk and the game test) unless they say SPT 5.0. On
SPT 5.0 only the library's own test plugin, demo and in-game template were run,
on one machine, in `FullScreenWindow` at 1920x1080 and 100% display scaling.
Other scaling, more than one monitor, image cursors, the mouse passing through
an interactive overlay while the game holds it, the fault tests and multiplayer
setups of any kind were not measured there. In exclusive fullscreen there was
one run: the window test plugin declined with its own message and no window HUD
appeared. That is said of window overlays; in-game overlays were run in
exclusive fullscreen, see
[In-game overlays on SPT 5.0](#in-game-overlays-on-spt-50).

## Lifecycle and threading

`WebOverlays.Create` returns `null` when overlays are known to be unavailable,
and otherwise a handle whose browser is still starting: creation is
asynchronous and never blocks Unity's thread. Failures that surface later -
no WebView2 runtime, a browser that will not start, a dead browser process -
raise the handle's **`Failed`** event; dispose the handle there and use your
fallback. **`Failure`** says which of those it was, so you can tell the user
what to do about it, and `FailureMessage` carries the exact sentence:

```csharp
overlay.Failed += () =>
{
    switch (overlay.Failure)
    {
        case OverlayFailure.RuntimeMissing: /* "install the WebView2 runtime" */ break;
        case OverlayFailure.CompositionUnavailable: /* "no glass HUD on this system" */ break;
        case OverlayFailure.RendererCrashed: /* "the page died - reopen it" */ break;
        default: /* overlay.FailureMessage has the details */ break;
    }
};
```

`Ready` fires once the view is fully set up; **`PageLoaded`** (and
`IsPageLoaded`) fires once the page you targeted is live, on every navigation.
Messages or scripts sent before that wait in a bounded outbox, so posting right
after `Create` is fine - only a consumer that streams should hold off while
`IsPageLoaded` is false rather than fill the outbox.

Events arrive on the overlay thread - except a latched `Ready`/`Failed`
subscribed after the fact, which runs on the subscribing thread. Either queue
what a handler learns and touch game state from `Update()`, or set
**`DispatchOnMainThread`** and skip that boilerplate: the library then delivers
every event from its own `Update`, so handlers may touch Unity objects
directly. The cost is up to one frame of delay - a late `Ready`/`Failed`
subscription included, which then also arrives from the next frame instead of
inside the `+=` - and events still queued when you `Dispose` the handle are
dropped.

<a id="the-librarys-thread-on-spt-50"></a>

### Window overlays: the library's thread on SPT 5.0

In-game overlays differ: their events arrive on the game's main thread unless
they ask for `Manual`, see [Threading and events](#threading-and-events).

The default, `EventDispatch.OverlayThread`, is the same in both builds. On SPT
5.0 the library's thread is **not attached to the game's IL2CPP runtime**: it
has no thread object of that runtime, and in the one run that asked it had none
before or after it called into the game. In the test, calls made from it returned (`Time.frameCount`,
`Screen.fullScreenMode`, `Camera.main`, `GameObject.Find`, `new GameObject`
with `Object.Destroy`, 20000 reads of `Application.productName` and a few
more), the game kept running and quit normally. That shows that such a call
did not end the process in those runs. It does not show that it is safe: the
runtime's collector stops and scans only the threads it knows, so an object of
the game that only this thread holds is not protected.

So the rule is a hard one on 5.0: **a handler on the library's thread must not
touch game or Unity objects.** Queue what you learn and act in your own
`Update`, or use `EventDispatch.MainThread` or `EventDispatch.Manual`. A log
line written from that thread arrived in the log.

With `MainThread` on 5.0 the events are delivered from the `Update` of a
component the library adds. If that component cannot be added, the library
logs one warning, main-thread events are not delivered at all and the cursor
handling does not work; the events never
fall back to the library's thread.

One thing to know before doing real work in a dispatched handler: it runs
inside **this library's** `Update`, so a profiler bills the time to the library
rather than to your mod, and where it lands in the frame depends on plugin load
order. Keep such handlers short - or take
`Dispatch = EventDispatch.Manual` and call `PumpEvents()` from your own
`Update`, which delivers the same events at the point you choose and on your
own frame budget. Nothing arrives until you pump, so a mod that stops pumping
stops hearing - with one exception: after `Dispose`, the pending answers of a
`Manual` handle (script results, visibility answers) are not held for a pump
that will not come. An answer that is still outstanding is delivered on the
library's thread, in both builds; on SPT 5.0 that is the unattached thread
described above, so such a callback must not touch game or Unity objects. An
answer already waiting in the queue goes out inside `Dispose()`, on the thread
that called it.

<a id="one-thread-for-every-overlay"></a>

### One thread for every window overlay

In-game overlays do not use this thread; see
[Threading and events](#threading-and-events).

The overlay thread is shared. One thread serves every overlay of every mod in
the game, and it also does the library's own work: building windows, posting to
pages, settling visibility calls. With the default dispatch (`OverlayThread`)
every handler the library calls - `ChannelMessage`, `MessageReceived`,
`KeyPressed`, `PageLoaded`, `Closed`, `VisibilityChanged` and the handler of
`OnRequest` - runs on it, and while one of them runs nothing else happens for
any overlay. Measured with a handler that sleeps 800 ms (rows 258 and 260): another
overlay's round trip, about 50 ms normally, took about 660 ms when the sleep
was in a `ChannelMessage` handler and about 710 ms when it was in an
`OnRequest` handler that answered by returning.

So, in a handler on the default dispatch, **do no file I/O, no waiting on the
network or another thread, no parsing or building of anything big**, and take
no lock another thread may hold. How much is "big" is not measured: the limits
on the size of a message are not either. Where the work has to happen:

- **Events that touch Unity** want `Dispatch = EventDispatch.MainThread`, or
  `Manual` and your own `PumpEvents()` call. Dispatch is chosen per overlay, not
  per kind of event, and it moves the `OnRequest` handler with the rest: under
  `MainThread` a handler that reads a file stalls the game's frame, inside the
  library's `Update`, and under `Manual` it stalls whoever pumps. Measured: the
  same sleeping handler under `Manual` ran on the pumping thread and the other
  overlay's round trip stayed at 50 ms (row 259).
- **A question that takes time** is answered with the deferred form,
  `OnRequest(channel, (payload, reply) => ...)`: the handler starts the work on
  a worker and returns, and `reply` is called from the worker whenever the
  answer is ready. Measured with an 800 ms answer from a worker: the other
  overlay's round trip stayed at 50 ms and the page got its answer after
  805 ms (row 260). The recipe is
  [RECIPES.md](RECIPES.md#work-for-the-page-without-stalling-the-shared-thread).

The limits of a request, from the code and measured where a row says so:

| Direction | Deadline | At the deadline |
|---|---|---|
| The page asks (`overlay.request(channel, payload)`) | 5000 ms, or the third argument in milliseconds | The page's own timer, which runs in the page and not on the overlay thread, settles the promise with `null`. The mod's handler is not stopped, and its reply, whenever it comes, is dropped: it finds no promise waiting. Measured with a 400 ms deadline and a reply after 1000 ms: `null` after 401 ms, once, nothing later (row 261). |
| The mod asks (`Request(channel, payload, answer)`) | 5000 ms, or the fourth argument | A sweep that runs every 250 ms on the overlay thread answers `null` once the deadline has passed, so the answer comes between the deadline and the deadline plus 250 ms, later still while the thread is busy (the sweep waits in the same queue). Measured with 500 ms: `null` after 504 ms, the callback called once. The page's responder is not cancelled: it runs to its end and its answer is ignored (row 262). |

While an overlay is hidden the page's timers are throttled (see Hide, parking
and cost), so the page's deadline timer is throttled too and a page request
may resolve `null` later than its deadline; that was not measured.

A handler that is late is therefore never interrupted - it runs to its end -
and a late answer is never delivered to anybody; what a late handler can do is
hold the shared thread while it runs.

## The types

`InGameOverlays`, `IInGameOverlay`, `InGameOptions` and `InGameSurface` (SPT 5.0
only, 1.16.0) are listed in
[In-game overlays on SPT 5.0](#in-game-overlays-on-spt-50).

`WebOverlays` (static):

| Member | Meaning |
|---|---|
| `Create(title, options)` | New overlay handle, or null when overlays are already known to be unusable. Asynchronous - see above. |
| `IsAvailable` | Kicks off the browser start (side effect!) and reports whether overlays are still plausible. |
| `RuntimeVersion` | The installed WebView2 runtime version, once known. |

`OverlayOptions`:

| Option | Default | Meaning |
|---|---|---|
| `Width`, `Height` | 0 | Pixels; 0 means 80% / 85% of the game window (HUDs: the whole game picture). |
| `MinWidth`, `MinHeight` | 0 | The smallest the window may become - the size it opens at, the player's resizing, a page's `beginResize`, `SetBounds` and a remembered size; 0 means the library's floor of 200 x 150. Not for HUDs, which follow the game window, and not larger than the screen. 1.12.0. |
| `Frame` | true | Title bar with close button, recolored to a dark game tone. Without it the page provides its own: `overlay.beginMove()` / `beginResize(edge)`, see [RECIPES.md](RECIPES.md#a-frameless-window-the-player-moves). |
| `CloseKeys` | Escape | Virtual-key codes that hide the overlay while it has the keyboard. Put your own toggle key here (`WebOverlayPlugin.CloseKeysFor`), since the game cannot see it while the overlay is focused. Only keys that type no character, or any key with Ctrl/Alt held, arrive - a plain letter types into the page (rows 103-107, 114-115). |
| `ContextMenu` | false | Allow the browser's right-click menu. |
| `DevTools` | false | Allow F12 developer tools and browser accelerator keys. |
| `Opacity` | 1.0 | Whole-window fade, 0.15-1.0. |
| `Transparent` | false | HUD: unpainted pixels show the game (see [RECIPES.md](RECIPES.md#translucency-and-huds)). |
| `Interactive` | false | The HUD receives mouse input - clickable glass (see [RECIPES.md](RECIPES.md#translucency-and-huds)). The keyboard and the foreground stay with the game; before 1.13.0 a click took them. A file input in the page is the exception, as are the other popups of the browser: see [Popups, file inputs and DevTools](#popups-file-inputs-and-devtools-in-an-interactive-hud). The cursor over it is the one the page asks for, CSS image cursors included since 1.13.0; `cursor: none` and a fully transparent image cursor are not honoured: the cursor cannot be hidden over an interactive HUD (see [The mouse cursor](#the-mouse-cursor)). A page with image cursors can see a recovery that the library makes (`RecoverStuckCursor`, 1.14.0). |
| `AllowedOrigins` | null | Extra origins allowed for navigation and messages. A document on an allowed origin (one of these, or the origin of an address you passed to `Navigate`) can call your `OnRequest` handlers and read what they return, also when it is not your target (see [When the page navigates by itself](#when-the-page-navigates-by-itself)). An iframe may also always go to `about:blank` and `about:srcdoc` (after 1.13.0, see [Frames that load nothing](#frames-that-load-nothing)). |
| `RememberBounds` | true | Reopen at the position and size the player left the window at, across sessions. |
| `PersistenceKey` | assembly/title | Storage key for the remembered bounds. |
| `DispatchOnMainThread` | false | Raise this overlay's events from the game's main thread (see above). |
| `Dispatch` | OverlayThread | Where events arrive: `OverlayThread`, `MainThread`, or `Manual` with `PumpEvents()`. On SPT 5.0 an `OverlayThread` handler must not touch game or Unity objects (see [The library's thread on SPT 5.0](#the-librarys-thread-on-spt-50)). |
| `InjectTheme` | false | Put the library palette on the page as CSS variables (see [`docs/STYLE.md`](STYLE.md)). |
| `FreeCursorWhileShown` | false | Hand the cursor back while this overlay is up and the game is unfocused. |
| `ClickThroughWhenUnfocused` | false | Let the mouse reach the game while the game is in front - needed for a panel over the middle of the screen; a HUD uses `ClickThroughWhileGameHoldsMouse` instead (see [TROUBLESHOOTING.md](TROUBLESHOOTING.md#the-mouse-stops-turning-the-player)). |
| `ClickThroughWhileGameHoldsMouse` | false | For an `Interactive` HUD: let the mouse through to the game while the game holds it (cursor locked, the player looking around) and take clicks while the cursor is free. The HUD's counterpart of `ClickThroughWhenUnfocused`, which does nothing for a HUD (see [Click-through at run time](#click-through-at-run-time)). 1.13.0. |
| `RecoverStuckCursor` | true | For an `Interactive` HUD whose page uses CSS image cursors: when the browser keeps naming a cursor image it has already freed, send it one mouse move just outside the page and one back, so that the pointer shows the page's cursor again. The page sees the pointer leave and come back: one `mouseleave` and one `mouseenter` (on the root element and on the element under the pointer), about a millisecond apart, and one `mousemove` at the same position, roughly 100 to 200 ms after a button release (where it was measured; it can also come while the pointer rests). `false` switches it off. See [The mouse cursor](#the-mouse-cursor). 1.14.0. |
| `VirtualHosts` | null | Folders served as `https://<host>/`, so the page can load real files (see [RECIPES.md](RECIPES.md#pages-with-real-files)). |
| `AllowDownloads` | false | Let pages start downloads. Blocked by default, each blocked download one warning naming the URL (shortened since 1.16.0, see [Addresses in log lines](#addresses-in-log-lines)): a page over a game has no business writing files to the player's disk (see [Downloads](#downloads)). On a pre-2021 runtime downloads stay browser-managed either way, and the log says so. 1.10.0. |
| `StartHidden` | false | Build the window and load the page, but never show the window until `Show()`. `Ready` and `PageLoaded` arrive while it is hidden; `VisibilityChanged` says nothing until a real transition (see [Starting hidden](#starting-hidden)). 1.13.0. |
| `UserScripts` | null | Scripts of the mod that run in every document before the page's own scripts: an array of `UserScript` (`Source`, `TopFrameOnly`, `Origins`), registered in order right after the page shim (see [User scripts](#user-scripts)). 1.13.0. |
| `AcceptCertificates` | null | Servers whose self-signed certificate this overlay accepts: an array of `AcceptedCertificate` (`Authority` as `host:port`, `Sha256` pin), each covered by `AllowedOrigins`; an entry that cannot be applied fails the overlay with `AcceptCertificatesInvalid` (see [Accepting a self-signed certificate](#accepting-a-self-signed-certificate), which also says what the browser remembers). 1.13.0. |

`IWebOverlay`:

| Member | Meaning |
|---|---|
| `Show()`, `Hide()`, `Toggle()` | Visibility. `IsVisible` reads the current state. |
| `Show(completed)`, `Hide(completed)` | The same, with an answer: an `Action<VisibilityOutcome>` settled exactly once - `Applied`, `AlreadyThere`, `RefusedFullscreen`, `Superseded`, `Failed`, `Disposed` or `QueueRefused` (see below). 1.11.0. |
| `Navigate(url)`, `LoadHtml(html)` | Set the page; the URL's origin becomes trusted. A `LoadHtml` page has an opaque origin: no `localStorage`, `sessionStorage` or cookies, and 2 MB at most (see [RECIPES.md](RECIPES.md#pages-with-real-files)). An in-game overlay takes 1,400,000 characters at most, and refuses a `Navigate` to a remote `https` address whose origin is not in `AllowedOrigins` (see [Differences to a window overlay](#differences-to-a-window-overlay)). |
| `Post(message)`, `ExecuteScript(script)` | Send to the page; buffered until it finished loading. |
| `Post(channel, payload)` | Send on a named channel; arrives at the page's `overlay.on(channel, ...)`. |
| `Post(channel, payload, options)` | The same, `Retain`ed for pages that load later or only worth sending while `LatestOnly` (see below). |
| `TryPost(...)` | The three `Post` overloads with an answer: true when the command entered the library's queue, false when it did not and will not (see below). 1.11.0. |
| `PumpEvents()` | Deliver this overlay's waiting events, for `Dispatch = Manual`. |
| `Request(channel, payload, answer)` | Ask the page a question; answered exactly once, `null` when there is no answer (see [Named channels and request/reply](#named-channels-and-requestreply)). |
| `OnRequest(channel, handler)` | Answer questions the page asks with `overlay.request(...)`; null removes the handler. Take `(payload, reply)` instead of returning a value when the answer is not ready yet. Since 1.16.0 a handler that has not started when you dispose the handle is not called. |
| `Transparency` | Which transparency this overlay got: `Composition`, `ChromaKey` or `None`. |
| `ExecuteScript(script, result)` | Same, and hands back what the script evaluated to, as JSON. |
| `OpenDevTools()` | Opens the browser developer tools (with `DevTools = true`). |
| `SetBounds(x, y, w, h)` | Move or resize at runtime; null keeps a value, and a call naming nothing does nothing. Not persisted, but it holds for the session: called right after `Create` it is applied when the window appears (a spot on no screen falls back to the default), and it survives `Show` with `RememberBounds` off (both 1.12.0). For a window the player moves, use the page's `beginMove` instead. |
| `SetShape(regions)` | Cut the overlay down to these rectangles - picture and mouse both (see [Shapes](#shapes) and [RECIPES.md](RECIPES.md#shaping-a-hud-and-moving-a-window)). Called right after `Create` it is applied before the window is first shown (1.13.0; dropped before). |
| `SetClickThrough(through)` | Let the mouse through this overlay to what is behind it, or take it back; the last call wins and it works before the window exists. For an `Interactive` HUD that is sometimes a window and sometimes not; combines with `ClickThroughWhileGameHoldsMouse` as one rule (see [Click-through at run time](#click-through-at-run-time)). 1.13.0. |
| `IsPageLoaded` | Whether the page you targeted has finished loading. |
| `Failure`, `FailureMessage` | Why `Failed` fired, as a cause you can act on plus the exact sentence. |
| `MessageReceived` | The page called `postMessage` with something that is not channel traffic. Overlay thread. |
| `ChannelMessage` | The page called `overlay.send(channel, payload)`. Overlay thread. |
| `KeyPressed` | A key pressed in the overlay that did not close it - the same key classes as `CloseKeys`. The place for a hotkey that can be rebound at runtime, or one whose close the page animates first. Overlay thread. |
| `Closed` | Fires on every hide or close - not only on destruction - once the browser view exists; a `Hide()` before that raises nothing. Overlay thread. |
| `VisibilityChanged` | The overlay became visible or invisible; only on real changes. Overlay thread. |
| `PageLoaded` | Your page is live; fires again on every navigation. A [move inside a page](#moving-inside-a-page-with-a-fragment) is none, though such a call raises it in some cases. In a window overlay a navigation of the page's own that ends without a new document [raises none either](#when-the-page-navigates-by-itself). Overlay thread. |
| `Ready`, `Failed` | Latched creation outcome - see above for threading. |
| `ChannelsFailed` | The channel shim could not be installed: everything built on `window.overlay` is dead, while the window, raw `Post`/`MessageReceived` and scripts keep working (an [in-game overlay](#differences-to-a-window-overlay) has no raw bridge then either). Latched like `Failed`. 1.10.0. |
| `ChannelsAvailable` | Whether `window.overlay` will exist in this overlay's pages: null until known, then true or false for the overlay's lifetime. 1.10.0. |
| `Dispose()` | Destroys the overlay window. |

`OverlayFailure`: `RuntimeMissing` (no WebView2 runtime - the user installs
it), `LibraryIncomplete` (`WebView2Loader.dll` missing next to this library -
reinstall it), `EnvironmentFailed` (the shared browser did not start - no
overlays this session), `VirtualHostFailed` (a folder in
`OverlayOptions.VirtualHosts` could not be served - the overlay refuses to
continue rather than let the page's host name reach the network), `WindowFailed` / `ViewFailed` (this overlay could not
be built), `CompositionUnavailable` (transparency cannot be delivered here - a
solid panel would still work), `RendererCrashed` (the browser or its renderer
died after bounded reload attempts - creating it again may work), `AcceptCertificatesInvalid` (an entry of
`OverlayOptions.AcceptCertificates` could not be applied as written - a mistake
of the mod, 1.13.0; see [Accepting a self-signed certificate](#accepting-a-self-signed-certificate)).

**After `Failed`.** A failed overlay answers the scripts and requests that are
still open with `null`, and answers later ones with `null` at once (1.16.0; up
to 1.15.0 a buffered script stayed open until the overlay was closed, and an
open request waited for its deadline). So do not ask again from inside a `null`
answer without a pause: on a failed overlay the next answer is `null` straight
away, and the two would chase each other. After `Failed`, `Dispose()` the
handle and create a new overlay if you want to try again.

Every event above is delivered from the game's main thread instead when the
overlay was created with `DispatchOnMainThread = true`, and waits for your own
`PumpEvents()` call with `Dispatch = EventDispatch.Manual`. That includes the
latched `Ready` and `Failed`: outside the default overlay-thread mode, even a
late subscription is queued rather than run inside the `+=`, so do not read
your fallback flag on the frame you subscribed.

`ExecuteScript(script, result)` answers the callback exactly once - with the
JSON the script evaluated to, or `null` when it could not run at all (a page
that is no longer your target, an overlay that failed or closed, a rejected
call, a renderer that crashed under it, a script dropped before it reached a
page). A script with a result waits for your page like any send, also while
there is no page yet. In a window that wait, and the run after it, have no
time limit of their own: the callback is answered once the script has run, was
dropped, or the overlay failed or closed. An
[in-game overlay](#differences-to-a-window-overlay) additionally answers
`null` 10 seconds after the script was handed to the page. That holds even if you dispose the
handle while the script is still running: closing the overlay answers whoever
is waiting, rather than leaving them waiting forever - with
`EventDispatch.Manual` too, where the answers owed at that moment go out on the
spot rather than into a queue nobody will pump again. While the handle is
alive, though, a Manual overlay hands you its answers on `PumpEvents()` like
everything else, so keep pumping while you wait for one. The one case where
nothing is delivered is the game shutting down. A script that throws is reported by the browser as the JSON
`"null"`, which is indistinguishable from a script that really evaluated to
null.

While you have named no page, such a script has no deadline of its own in either
engine, and a timeout of your own does not take it back: it stays waiting and
can still run on a page you name later. `Dispose()` drops it, and it is
answered `null`.

`VisibilityChanged` is the event to use for "is my overlay showing": it fires
only on real transitions, including the `false` when a failure hides the
overlay - but not while the game is shutting down, where the library stays
quiet so nothing starts a fallback on the way out. `Closed` also fires for
your own `Hide()`, so it cannot tell a player closing the window from the mod
closing it; that will narrow in a future major version. Since 1.11.0 it keeps
the same shutdown silence as the others.

The shutdown silence begins when Unity announces the quit
(`Application.quitting`, which the library listens to), not only when the
library's own `OnDestroy` runs. In the game test on a second machine the
library's test plugin logged `Application.wantsToQuit`,
`OnApplicationQuit`, `Application.quitting`, `OnDisable` and `OnDestroy`
in this order, in one frame on the main thread, in all 49 logged sessions.
Its `Application.quitting` line followed `OnApplicationQuit` by 18 to
43 ms in the 26 sessions of builds without a wait. From that line,
`OnDisable` and `OnDestroy` followed 0.4 to 0.6 s later in the main menu
(45 sessions) and about a second later in a raid (4 sessions). With the
wait described below that line came later by the length of the wait plus
1 to 4 ms in the 14 sessions where the second stage ran or the wait ran
out. In the 19 main-menu sessions with a wait `OnDestroy` followed that line by
416 to 485 ms (420 to 562 ms in the 26 without a wait). So dispose in
`OnDestroy` as before and do not start anything from a quit handler of your own.
In `OnApplicationQuit` the library is not stopping yet, so the silence does not
cover that handler; what disposing there cost in the test is under "What to do"
below. In the test on SPT 5.0 the order was `Application.wantsToQuit`, then
`OnApplicationQuit` of components 3 to about 40 ms later (3 to 20 ms for the
first of them), then
`Application.quitting`, then `OnDestroy` 140 ms to 1.3 s after that, all in one
frame on the main thread; `OnApplicationQuit` and `OnDestroy` are there those
of your own component, and the library reacts at `Application.quitting` as on
4.1. From the quit signal on, `WebOverlays.IsAvailable` is false and `Create`
returns null, `Show`, `Hide` and `Toggle` do nothing, `IsVisible` keeps the
value it had until `Dispose`, and no event, visibility answer or script result
arrives. Since 1.16.0 that includes what was already queued when the game began
to shut down and is pumped or drained only afterwards. A null from `Create` or a missing answer at that point means the game
is quitting: a watchdog on a request must not open a fallback then. While the
library is stopping it also leaves your overlay windows to the operating system
instead of destroying them: `Dispose()` still frees everything, only the window
itself goes with the thread a moment later.

What the test showed about the hang. With the released 1.13.0 the game process
stayed, not responding, after a quit in 5 of 5 test sessions of three layouts,
all with a framed panel that had been shown in front of the game and two HUDs:
panel created first with disposal in `OnDestroy` (2 of 2), panel created last
with disposal in `OnApplicationQuit` (2 of 2), and `Dispose()` of all overlays
followed by `Application.Quit()` in one frame (1 of 1).
With the panel created last and disposal in `OnDestroy` the game ended in
3 of 3, and with two HUDs and no panel in 3 of 3. That last set is the one
a report of the hang describes; three sessions do not show that it cannot
hang. Why the creation order matters is not known. No stack of a hung
process was taken, so the cause was not observed in the game. At the desk
(probe rows 327 and 329, a stand-in game window) the hang appeared when the
overlay that was disposed was the active window and a second overlay
existed. All overlays in the game test were
those of the library's own test plugin; no other mod's overlay was run.

What the library does now. When the game announces the quit it waits for its
overlay thread, for at most two seconds: 250 ms plainly, then in a loop that
lets Windows deliver the messages other threads SENT to the game's thread. It
dispatches no posted message and removes none. The two seconds bound the
library's own waiting, checked in steps of at most 5 ms; how long the game's
window procedure takes for a delivered message is not in the library's hands.
With 1.14.0 the game ended by itself in 14 of 14 test sessions (the test ran the
sources of 1.14.0 in a build made before the version number was raised; where
this file says 1.14.0 about the game test it means that build, see
[INTERNALS.md](INTERNALS.md#what-was-measured-in-the-running-game)). That is not
"the reported hang is cured": 9 of the 14 are main-menu sessions in layouts and
quit forms that hung 1.13.0 or the build without the wait (7 with early
disposal, 2 with disposal in `OnDestroy`), 1 is a raid session with early
disposal (no hung control), 2 are two HUDs without a panel (a set in which
1.13.0 also ended, 3 of 3, so they show nothing about the wait), 1 is the
overlay thread put to sleep and 1 a raid without overlays. In 7 of them (6 in
the main menu, 1 in a raid) the library's result line named the second stage, so
the overlay thread was still running after the 250 ms; in all 7 the mod had
disposed its overlays before the quit was announced. The test plugin logged
three focus callbacks, `OnApplicationPause(false)`,
`Application.focusChanged(true)` and `OnApplicationFocus(true)`, raised from
inside the library's handler for `Application.quitting`: 259 to 277 ms after the
quit was announced in the main menu in 6 sessions, and 280 to 317 ms in the one
raid session; the same three were logged in an eighth such session, with default
logging. They are consistent with the game's own window procedure running inside
the quit; the logs do not show which messages were delivered. A consumer that
disposed early can therefore see its own handlers for `OnApplicationPause`,
`Application.focusChanged` and `OnApplicationFocus` run during the quit, nested
in the library's handler for `Application.quitting`. Other mods' scripts get the
same Unity callbacks; that was not observed. In the one session with the thread
asleep the second stage ran to the bound and no focus callback was logged, so
they do not come with every second stage. In the 7 main-menu sessions with the
second stage (6 with the result line, 1 with default logging) the log holds no
line of level Error, Warning or Fatal after the quit began.

What to do. With the wait (1.14.0 and an early build of it), where the
consumer disposed made no difference in the test sessions to whether the game
ended; it changed how long the quit took. Disposing in `OnDestroy`, or not at
all, with the thread not blocked on purpose: the overlay thread was gone within
5 to 18 ms after the quit was announced in 7 sessions (4 with 1.14.0, 3
with the early build), the second stage was not entered and no focus callback
was logged. Disposing before the quit is announced, in `OnApplicationQuit`
or right before `Application.Quit()`: the quit took about 0.3 s longer and
the test plugin logged the three focus callbacks, in 13 sessions (8 with
1.14.0, 5 with the early build; 11 in the main menu, 2 in a raid).
The game ended in all 13. Windows disposed before the announcement are
closed the normal way: the build that left its windows to the thread exit
but had no wait hung in 5 sessions of 5 with early disposal, and in those
sessions the windows were closed while the library was not yet stopping.
Each case ran a few times only, and only the library's test plugin was
tested, so none of this is a promise for other mods. Disposing in
`OnDestroy` as before avoids the extra time and the nested callbacks in
these tests.

When the wait runs out. The bound only stops the wait. If the overlay
thread is still running after two seconds the library logs a Warning and
the rest of the quit follows about two seconds after the announcement
(2 sessions, one with 1.14.0 and one with an early build, in which
the test plugin had put the overlay thread to sleep on purpose: the
Warning came 2002 and 2001 ms after the quit line, the test plugin's
`Application.quitting` line 2003 and 2005 ms). It ends no hang by itself:
a thread that the game's thread cannot free may still keep the process
alive. In those 2 sessions a thread abort ended the sleep (3134 ms after
the quit line with 1.14.0, about 3.1 s with the early build) and
the game ended. The library aborts no thread; the abort is taken to be the
runtime's shutdown. The same sleep also ended without the wait (one
session each with the build without it and with 1.13.0), so this case says
nothing in favour of the wait. A thread blocked in native code was not
tested.

If a quit still hangs. Set `Diagnostics > Log cursor state = true`,
reproduce it and look at the log. The line "the game announced the quit"
names the foreground, active, focus and capture windows at that moment.
The result line says which stage ended the wait; if the library gave up
after two seconds, the Warning says so and the line "input state at the
give-up" follows. 1.13.0 writes none of these lines, and without the
setting only the Warning is written. The full account is in
[INTERNALS.md](INTERNALS.md), section "What was measured in the running
game".

**The quit on SPT 5.0.** Seven sessions on one machine, with the library's
test plugin and demo only; the game process ended by itself in all seven. Where
the consumer disposed nothing early, the overlay thread ended 12, 4 and 4 ms
after the quit was announced (one more such quit ran without diagnostics and
has no figure). An earlier one, with a build that still called `Thread.Join` in
the wait, took 22 ms. No focus signal was logged during the wait in these runs.
In two later sessions, with the build that carries the number 1.15.0, the thread
ended after 15 and 23 ms and the game ended by itself.
The 5.0 build does not use `Thread.Join` for the wait: on
.NET 10 a `Join` from a thread in a single-threaded apartment, which the game's
main thread is there, lets Windows deliver messages sent to it, and in one run
a focus signal was raised from inside it in the stage that is meant to deliver
nothing. The build looks at `Thread.IsAlive` and sleeps a millisecond instead.
With that, in one run with early disposal (the test plugin's
`OnApplicationQuit`, panel in front of the game), the thread ended 283 ms after
the announcement, in the stage that lets sent messages through, after 12
wake-ups for a message, and the focus signal came from inside that stage. What
the library does if the two seconds run out was not exercised on 5.0, and
.NET 10 has no thread abort, so the 4.1 outcome with the sleeping thread is not
expected there; what happens instead was not measured.

**Visibility answers (1.11.0).** `Show(completed)` and `Hide(completed)` say
how the request ended, exactly once - or, only once the game is shutting
down, not at all. The answer travels like a script result: overlay thread,
main thread, or your next `PumpEvents()`, and it is still delivered after
`Dispose()`. `Applied` means the overlay is now in the requested state and was
not before; `AlreadyThere` that it already was, with no event raised;
`RefusedFullscreen` that the game is in exclusive fullscreen and the overlay
stays hidden and alive (on SPT 5.0,
[in-game overlays](#in-game-overlays-on-spt-50) were run in that mode);
`Superseded` that a newer `Show`, `Hide` or `Toggle`
replaced the request while it waited for the browser view; `Failed` and
`Disposed` what they say, with `Disposed` winning over everything the request
may have done; `QueueRefused` that the library's command queue refused it
(see the flood note below) and nothing will happen - retry in a later frame,
not from inside the callback. Two things
to know: every consumer's *first* request waits for the browser view and is
answered before `Ready` - whether it ran before the creation or while the
creation was waiting for the view - and `Applied` then means the native
window, ahead of `PageLoaded`; and there is no order promise between the
answer and the `VisibilityChanged` it caused - under `Manual` dispatch a
pump that finds both waiting delivers the answer first, and one may find
only the event. Use the answer for the request you made and the event for
transitions you did not ask for.

Windows keep the spot the player gave them: toggling does not recenter, and
the position and size survive restarts (`%LOCALAPPDATA%\WebOverlay\window-bounds.txt`).
A remembered spot that is no longer on any screen falls back to the centered
default, HUDs always follow the game window instead, and `RememberBounds =
false` restores the old center-on-every-show behaviour - unless the mod placed
the window with `SetBounds`, which holds for the session (1.12.0).

## Shapes

`SetShape` (and the page's `overlay.setShape`) cuts the window to a set of
rectangles; what lies outside is neither drawn nor hit, because both come from
one window region. What a caller can rely on, each point checked against the
code and a probe row:

- **Null or an empty list is the whole window.** It is also how a shape is
  taken off again.
- **A rectangle with no area is nothing.** `new OverlayRegion(0, 0, 0, 0)` -
  or a width or height of 0, or a negative one, which counts as 0 - leaves the
  overlay with nothing drawn and nothing hit. That is not the same as "no
  shape", and the library never confuses the two: a mod can park a window this
  way and it will not cover the picture or take the mouse. From the page, an
  element that measures 0 x 0 does the same, so a list of elements that are
  all hidden cuts everything away, while an empty list or `null` restores the
  window.
- **The shape survives** navigation, `Hide`, `Show` and `SetBounds`: it is
  part of the window, not of the page. It is not stored for the next session.
- **It does not follow a change of size.** Rectangles are in the window's
  pixels and the window keeps its region when it is resized, including a HUD
  following a new game resolution, where nothing is scaled and nothing is set
  again. Set the shape again after one.
- **Units.** From C#, pixels of the window, measured from the top-left of the
  page, so a framed window keeps its title bar. From the page, CSS pixels or
  elements, which the shim multiplies by `devicePixelRatio`. Whether the three agree on
  a display scaled to 125 or 150 percent is not measured here; `SetBounds` on a
  HUD and `requestFullscreen` in a shaped HUD are not measured either.
- **A list the library cannot read is ignored** (a shape from the page), never
  applied as "no shape": see [RECIPES.md](RECIPES.md#shaping-a-hud-and-moving-a-window).
- **Before the window exists (1.13.0).** A `SetShape` right after `Create`
  is kept and applied the moment the window is created, which is before it can
  be shown, so the very first visible frame already has the shape. The last
  call wins, as on a live window; a list followed by `null` leaves the whole
  window. Before 1.13.0 such a call was dropped, and a window that should have
  been parked covered the picture until the next call.

## Click-through at run time

A panel in the middle of the screen takes the mouse the game needs to turn the
player, and so does an interactive HUD there: Windows hands mouse movement to
whatever window is under the pointer. `ClickThroughWhenUnfocused` has always
solved that for panels, by a rule about the foreground. A HUD never takes the
foreground, so that rule does nothing for one, and 1.13.0 gives it two ways
of its own (before it, a mod found the window by class and title and wrote
the window style itself):

- **`OverlayOptions.ClickThroughWhileGameHoldsMouse`** - the rule is built in:
  click-through while the game holds the mouse (cursor locked and hidden),
  clickable while it is free. It uses the same per-frame answer as
  `ClickThroughWhenUnfocused`, so the same settling applies: a change has to
  last several frames before the window follows it, and two parties writing
  the cursor in turn change nothing. It works only while the library's Unity
  plugin runs its per-frame pass, which is also what reads the cursor; in a
  host without the plugin the option does nothing and the HUD stays
  clickable.
- **`IWebOverlay.SetClickThrough(bool)`** - the mod decides. The last call
  wins, it is applied on the overlay thread, and a call made before the window
  exists is applied before the window is first shown. Any number of calls
  between two frames of the overlay thread cost one queued command.

How they combine is one rule: **the overlay is click-through while
`SetClickThrough(true)` was the last call, or while the automatic option says
so.** `SetClickThrough(true)` therefore forces it, whatever the cursor does,
and `SetClickThrough(false)` only withdraws that force: with the option set it
decides again, and without it the window takes the mouse. A new overlay
behaves as if `SetClickThrough(false)` was the last call.

Which windows it applies to:

| Window | `SetClickThrough` | Automatic option |
|---|---|---|
| Interactive HUD | yes | `ClickThroughWhileGameHoldsMouse` |
| Panel | yes, the same rule; it keeps its `Opacity`, and being forced through also stops its own click from bringing it to the front | `ClickThroughWhenUnfocused` |
| Display-only HUD (`Transparent` without `Interactive`) | ignored: it is click-through for good | none |

`ClickThroughWhileGameHoldsMouse` has no effect on a panel, and
`ClickThroughWhenUnfocused` none on a HUD; each keeps its own meaning.

What the switch does, each point measured in `hud-clickthrough`:

- The click finds the window below. The picture and the keyboard do not
  change: the keyboard stays with the game as it does for any HUD. The
  interactive HUD is still created without `WS_EX_LAYERED`; it is added when
  the HUD goes click-through (`WS_EX_TRANSPARENT` alone does not take a
  composed window out of hit-testing - measured) and taken off again when it
  does not, so the style returns bit for bit.
- A HUD that turns click-through lets go of a mouse capture it holds and
  tells the page the pointer left, so hover and pressed states clear. A press
  that was in progress does not get its button-up.
- Only a change of what is wanted writes the style, and only the two bits it
  owns: every other bit is left as it is, and nothing is written again per
  frame. A mod that still sets those two bits itself is not corrected until
  the library's own wish changes, so it should move to this API and stop.
- The style is written on the overlay thread. The per-frame pass the plugin
  runs on the main thread only posts the change; writing a style from there
  makes the main thread wait for the overlay thread, which it did while holding
  the lock the overlay thread takes to unregister a window.
- With the game window known to the library (measured with a stand-in game
  window in the probe, row 411) the HUD is owned by it, and a click through
  the HUD finds that window. For an interactive HUD the browser also keeps a
  top-level window of its own (class `Chrome_WidgetWin_1`, title
  `about:blank`) at the HUD's rectangle. It is not the library's window and
  it sits under every application window, just above the desktop, so a click
  finds it only where no other window lies under the HUD (row 412). Measured
  on runtime 158.0.4370.61; other runtime versions were not measured.

## Starting hidden

`OverlayOptions.StartHidden` (1.13.0) is for an overlay that is created early
and shown later - a minimap built at start-up, a panel behind a hotkey -
without the `Create` followed by `Hide` that was the only way before. Without
it, a new overlay shows itself as soon as its browser view exists, unless a
`Hide` arrives first.

- **The page loads while hidden.** `Ready` and `PageLoaded` arrive, `IsPageLoaded`
  turns true, the page runs its scripts and its messages arrive, so the first
  `Show` is instant. The page does not render while the window is hidden: it
  reports `document.visibilityState` as `hidden` and runs no animation frames,
  and renders again after `Show`.
- **The window is never visible before `Show`**, not even for a frame: it is
  created hidden and nothing shows it until a `Show` reaches the overlay.
  `IsVisible` is false.
- **Events.** Nothing is reported for the hidden time. `VisibilityChanged(true)`
  comes with the first `Show`, as an ordinary transition; there is no
  `VisibilityChanged(false)` for a window that was never shown, and none when
  it is disposed that way. `Closed` is silent until then too, but it fires on
  every `Hide()` once the browser view exists - `Ready` is about to be raised,
  whether or not the page has loaded - so a `Hide()` on a never-shown overlay
  still raises it. A `Hide()` before the view exists answers `AlreadyThere` and
  raises nothing.
- **Answers.** `Show(completed)` answers `Applied` the first time and
  `AlreadyThere` after; `Hide(completed)` before the first `Show` answers
  `AlreadyThere`. A `Show` made right after `Create`, before the view exists,
  is honoured and shows the overlay as soon as the view does; a `Hide` after
  it undoes that. `Toggle()` as the first call shows.
- **What waits for the first `Show`:** placing the window, taking the
  remembered spot of `RememberBounds` (the first `Show` opens at it), the
  HUD's follow-the-game timer, and everything `FreeCursorWhileShown` and
  `ClickThroughWhenUnfocused` do for a shown window. A `SetBounds` or
  `SetShape` made before it is applied as always.
- **Panels and HUDs alike.** An interactive or display-only HUD starts hidden
  the same way, and so does a window that needs the library's second browser
  because a HUD is up.
- A gating mod needs 1.13.0: on an older library the option is missing, which
  is a compile error for a build against it and a missing member by reflection.

## Hide, parking and cost

What `Hide()` does is the same whether the mod calls it, the player presses
Escape or a close key, or the frame's close button is clicked. It sets the
browser view invisible and hides the window, stops a HUD's follow-the-game
timer, raises `Closed`, and gives the front to the game if this window held it.
The window handle stays the same and the page stays loaded: nothing is
navigated, the document and its scripts' variables live on. `Show` reverses it.

What the page does meanwhile, measured on a panel and on an interactive HUD
alike (rows 243-244, runtime 158):

- **It keeps running.** Its scripts run and messages go both ways - the mod's
  questions were answered while hidden - but `document.visibilityState` is
  `hidden`.
- **It draws nothing.** No animation frame: none in 2 s hidden against 65 shown,
  and none 12 s later either.
- **Its timers are throttled by the browser.** A 50 ms `setInterval` ticked
  about 41 times in 2 s while shown, 2 times in 2 s right after `Hide` and 3
  times in 3 s after twelve seconds hidden - about once a second. A page that
  must stay current while hidden should take its values from the mod's
  messages, which still arrive, not from timers or `requestAnimationFrame`.
- After `Show` it reports `visible` and draws frames again (about 50 in the next 1.5 s, row 244).

**Parking** is the other way to keep a HUD out of the player's way: leave it
shown and cut it to nothing with `SetShape(new[] { new OverlayRegion(0, 0, 0, 0) })`
(see [Shapes](#shapes)). The window takes no mouse and shows no pixel, it stays
ready to be shown again by `SetShape(null)` without a `Show`, and the shape
survives navigation, `Hide` and `Show`. Measured (row 245): a parked HUD is
still a visible window, reports `visible`, and its page keeps drawing frames at
the full rate (66 in 2 s) and running timers at full rate. So parking keeps
a HUD instantly available at the price of a page that never stops drawing,
and `Hide` is the one that stops the drawing (the page's scripts keep running,
throttled to about one timer tick a second - row 243). What either costs in processor or
graphics time, or what a parked window means for driver-level frame generation
(see [TROUBLESHOOTING.md](TROUBLESHOOTING.md#the-game-stutters-while-a-window-is-up-at-unchanged-frame-rate)),
is not measured here.

What `Show` and `Hide` cost the game's frame is not measured either. What is
known is what they move: a panel's `Show` takes the foreground and the keyboard
from the game and its `Hide` gives them back; a HUD's neither (see
[RECIPES.md](RECIPES.md#translucency-and-huds)). `StartHidden` only moves the
cost of building the window and loading the page out of the first `Show`; a
panel shown later still takes the foreground and the keyboard. A mod that
cannot accept that focus change for a panel uses an interactive HUD.

**What a browser costs.** All overlays share one browser, with one exception:
a browser that is hosting a transparent overlay refuses to create a windowed
one, so a window created while a HUD is up gets a second browser of its own.
Measured (row 34): one more process and 53 MB for a window and a HUD in one
browser; about six processes and 258 MB when the window had to get the second
one. The library creates that browser only when a windowed overlay is wanted
while a transparent one is up and no windowed overlay is alive in the first
browser (from the code: with a window already there, a later one is created in
the same browser), and not before. The order of creation is the whole
question: a window created before the first HUD is in the first browser
(row 33). Pages in the second browser have their own storage (see
[What pages share](#what-pages-share)).

## User scripts

`OverlayOptions.UserScripts` (1.13.0) is for code that has to be in place before
the page's own scripts run - patching `requestAnimationFrame`, `alert`,
`confirm`, `Storage` or the first click handler before the page can capture the
original. `ExecuteScript` is too late for that, and rewriting the served HTML
in a proxy is the work this replaces.

```csharp
new OverlayOptions
{
    UserScripts = new[]
    {
        new UserScript(adapterSource),
        new UserScript(topOnlySource) { TopFrameOnly = true },
        new UserScript(hostSource) { Origins = new[] { "https://yourmod.assets" } },
    },
}
```

- **Order.** The library registers its own page shim first, then your scripts
  in array order, all issued back to back before `Ready`, and holds the first
  navigation until the last registration is confirmed. A navigation of your own
  - a `LoadHtml` or `Navigate` from the `Ready` handler included - is ordered
  behind every registration, because the browser applies them in the order
  they were made. So `window.overlay` already exists for your
  script (unless the shim itself was refused, see `ChannelsAvailable`; an
  in-game overlay has one more case, see
  [Differences to a window overlay](#differences-to-a-window-overlay)), a script
  sees what the earlier ones left on `window`, and the very first document -
  from `Navigate` or `LoadHtml`, even called right after `Create` - already has
  all of them. `Ready` does not wait; it never meant "the page is loaded".
- **Every document, nothing already open.** Each document the overlay loads
  from then on gets them, before any script of the page, including its own
  inline scripts at parse time. A document that is already open is not touched.
- **Frames.** Unless an entry says otherwise a script also runs in every iframe
  the page has, and in the `about:blank` frames it builds - once per frame,
  with that frame's own `window`. `TopFrameOnly = true` limits it to the
  top-level document. Without a restriction a script - and `window.overlay`
  with it - also runs in third-party iframes the page embeds.
  Measured for a cross-origin iframe of an accepted self-signed server
  (`https://127.0.0.1:<port>`, see
  [Accepting a self-signed certificate](#accepting-a-self-signed-certificate))
  embedded in a `LoadHtml` page, in a page of a virtual host and in a
  transparent HUD (rows 280 and 283): a script with `Origins` = that origin
  runs in the frame before the frame's own inline script, after the
  unrestricted script before it in the array; a `TopFrameOnly` script does not
  run there; a script with `Origins` = `["null"]` runs in the opaque parent and
  not in the frame. The page shim runs in that frame as well - `window.overlay`
  and `window.chrome.webview` exist - but `overlay.send` and
  `chrome.webview.postMessage` called from inside it did not reach the mod, and
  the library logged nothing about it (row 281). The frame talks to the page
  that embeds it with `postMessage`, and that page forwards with `overlay.send`.
- **Origins.** `Origins` lists `scheme://host[:port]` entries (http or https;
  case, a trailing path and a default port are ignored, an internationalised
  host is compared as punycode, an IPv6 literal in brackets as `http://[::1]:8080` (written the way the browser writes it, whatever spelling the runtime's `Uri` gives),
  user info makes an entry unusable); the script runs only
  in a document whose `window.origin` is one of them. Null means any origin; an
  empty array means no origin, so the script is not registered and one warning
  names it, the same as an array of only invalid entries (a list a mod builds
  from its configuration must not widen when it is empty). `window.origin`, not `location.origin`, is what is compared: a blank
  iframe has the origin of the page that made it, and that is the one that
  counts. A page loaded with `LoadHtml` has an opaque origin, which is the
  string `"null"`: no http(s) entry matches it, and the literal entry `"null"`
  does. It matches the sandboxed frames of any site too, so it admits more
  than the page you loaded. An entry that is not an origin is
  skipped with a warning that names its position and does not quote it; a script left with none is not registered.
- **How a restriction works.** The browser offers no per-frame switch for these
  scripts, so a restricted script is wrapped as
  `if (<check>) { <your source> }`. An unrestricted script is handed over
  untouched. The difference shows in two places: `"use strict"` no longer leads
  a wrapped script, and a `let`/`const`/`class` in it is local to the block -
  assign to `window` to share a value.
- **When a registration fails.** The library logs a warning naming the entry
  by its position in your array (1-based, skipped entries counted) and
  goes on with the next one; the overlay does not fail and the first navigation
  is still released. The window works and the page may still be useful, which
  is also how a refused page shim is treated. Syntax errors are not found at
  registration: the script just throws, in every document, to the page's
  console (DevTools). A script that throws does not stop the ones after it.
- **Limits.** At most `OverlayOptions.MaxUserScripts` (32) entries and
  `OverlayOptions.MaxUserScriptLength` (1,048,576) characters each, measured
  on the source. A null, empty or blank entry, a longer one and a surplus one
  are skipped with a warning. A script of exactly the limit was measured to run.
- **Copy.** The array, the entries and their `Origins` are copied at `Create`;
  editing them afterwards changes nothing.
- **Not a place for secrets.** The text is visible to the page and in DevTools,
  and runs in documents of any origin the overlay is allowed to show.

## Accepting a self-signed certificate

WebView2 refuses a server whose certificate it cannot verify, which is what the
SPT server presents on the player's own machine: the page does not load, with
no way for the mod to say "this one is mine". `OverlayOptions.AcceptCertificates`
(1.13.0) is that way. It replaces the loopback HTTP proxy that two mods had each
written to reach such a server.

```csharp
new OverlayOptions
{
    AllowedOrigins = new[] { "https://127.0.0.1:6969" },
    AcceptCertificates = new[]
    {
        new AcceptedCertificate("127.0.0.1:6969",
            "9F:2C:...")   // SHA-256 of the certificate, see below
    },
}
```

- **What is accepted.** A request is let through only if it is `https`, its
  authority equals an entry and, for an entry with a pin, the certificate the
  server presented has that fingerprint. The authority is compared as
  `host:port`: the host without case, an internationalised name as punycode,
  the port as a number - so `443` is written out and matches an address with
  no port (`https://host/`). An IPv6 host is written in brackets (`[::1]:6969`)
  and compared in its short lower-case form, without a zone id; the library writes the address itself, so this holds on every runtime. `http`, another port, another host and a
  wildcard are all different servers. Nothing else changes: any other
  certificate error loads as it always did, which is not at all.
- **Every request, not only the page.** The decision is made for each request
  the overlay makes. Measured for the page itself, a script, an image, `fetch`
  and an `EventSource` stream, all from the accepted server. The browser asks
  once per host and certificate (see below), so the later requests usually
  never reach the library at all.
- **The pin.** `Sha256` is the hash of the certificate's DER bytes - the value
  `openssl x509 -fingerprint -sha256` prints, and what `SHA256` over
  `X509Certificate2.RawData` gives. 64 hexadecimal digits in either case; `:` and spaces between bytes
  are ignored. Anything else, an empty string included, is not "no pin" but an
  error (below). Several entries with the same authority are alternatives, which
  is how a certificate is replaced without a release; one of them without a pin
  makes the others moot. When a listed server presents another certificate, the
  library answers "cancel" and writes one warning per authority and
  fingerprint (the first 16 per overlay, then one line saying the rest are
  not logged) that names the fingerprint it saw - the quickest way to find the
  right value for a pin.
- **Without a pin** the overlay trusts whatever answers on that authority. On a
  machine with other users or other software, if the server is down or restarted
  on another port, any process that takes that port over (for a remote host:
  anyone who can answer for it) can pose as the server and read everything the
  page sends. The library logs one warning per
  overlay naming such entries. Pin the certificate unless the server's
  certificate really is not stable. An accepted certificate is accepted
  whatever its error - wrong name or expired included - because the pin or the
  port is what the mod vouches for.
- **Allow-list.** Each authority must be in `AllowedOrigins` as
  `https://host:port`, because a page that cannot be navigated to cannot use
  the entry. A consumer that so far only called `Navigate` to the server must
  also list it in `AllowedOrigins`, or the overlay fails at `Create`. Only the option counts, not a URL given to `Navigate`, so whether
  the options are valid never depends on timing.
- **An entry that cannot be applied fails the overlay** at `Create`: `Failed`
  fires with `OverlayFailure.AcceptCertificatesInvalid` and
  `FailureMessage` names the entry (by position, 1-based) and the reason - a
  null entry, a malformed authority (a URL, a wildcard, user info, no port), an
  authority missing from `AllowedOrigins`, a pin that is not a fingerprint. An
  authority that could not be parsed is not quoted. It
  is refused rather than ignored or loosened because the quiet readings are the
  weak ones: a typo in a pin must not become "no pin". No browser is started and
  nothing reaches the server.
- **A runtime without `ICoreWebView2_14`** (older than the one the library is
  built against) leaves the overlay working as it did without the option, and
  logs one warning that the option has no effect. Gate on the runtime, not only
  on the library version, if the page cannot work without it.
- **Copy.** The array and its entries are copied at `Create`.

### A frame of an accepted server inside your own page

A mod that shows the server's own web page inside a page of its own (an iframe
instead of a proxy) was measured with a server of the probe's own, one
certificate per scenario, rows 277-287 (`cert-iframe`):

- **It loads.** A page loaded with `LoadHtml` (opaque origin), a page of a
  `VirtualHosts` host and a transparent HUD with `Interactive = false` all
  embedded `<iframe src="https://127.0.0.1:<port>/...">` when that authority is
  in `AllowedOrigins` and `AcceptCertificates` with the right pin. The frame's
  own script, image, `fetch` and `EventSource` worked, and the library logged
  the pinned acceptance for it (rows 277, 279, 283, 284).
- **Without the entry it does not.** A frame of a server in `AllowedOrigins`
  but not in `AcceptCertificates` showed nothing: no request reached the server
  and the page got no message from it. The parent's iframe `load` event still
  fired once (the browser's error page), so do not take `load` as proof that the
  server's page is there; have the frame announce itself (row 278).
- **Storage depends on the parent.** Under a `LoadHtml` parent, reading
  `window.localStorage` and `sessionStorage` in the cross-origin frame throws
  `SecurityError` (a cookie set with `SameSite=None; Secure` could be read back
  in the same document), so a page of the server that keeps its state in
  `localStorage` loses it there. Under a parent served from `VirtualHosts`
  (`https://<host>`) `localStorage` worked, and its value was still there after
  the parent set the frame's `src` again and in the frame of a new overlay
  (rows 282 and 285). If the frame needs storage, serve the parent from a
  virtual host.
- **Messages.** An opaque parent can only be addressed with the target origin
  `'*'` (`postMessage(x, 'null')` throws `SyntaxError`); the frame checks the
  parent with `e.source === parent` and `e.origin === 'null'`. The parent
  addresses the frame with its exact origin and checks `e.origin` and
  `e.source` of what it receives. A message sent with a wrong target origin was
  not delivered in either direction, and a message the parent posted to
  itself was rejected by such a check (rows 286 and 287). `overlay.send` called
  inside the frame did not arrive at the mod (row 281); the probe did not
  separate the library dropping it from the browser not delivering it.
- **Up to 1.13.0 a virtual-host parent with an iframe logged a warning.** The
  library wrote "blocked navigation to about:blank." once per frame build (row
  284); the frame loaded and worked. The cause is the parent, not the server:
  the probe's parent inserts the iframe without `src` and sets it from script,
  and the browser starts a navigation to `about:blank` for every iframe
  inserted without a URL, which 1.13.0 refused on every page but a `LoadHtml`
  one. Since 1.14.0 a frame may always go to `about:blank`
  and `about:srcdoc`, and nothing is logged (rows 288-299; see
  [Frames that load nothing](#frames-that-load-nothing)).
- As with any accepted certificate, the browser's memory of it is shared (next
  section): a counter-proof for a frame needs a server whose certificate
  nothing in the browser session accepted before.

### What the browser remembers - a security property

When the library answers "allow", the browser remembers that answer for the
host and that certificate **for the rest of its session**, and does not ask
again. Whether the runtime also keeps the decision in the user data folder
across a restart was not measured (every probe run uses a fresh certificate),
and the profile does persist, so assume it may. It was measured, in one browser with several overlays, that this memory
does not belong to the overlay that caused it:

| Question | Measured |
|---|---|
| Another overlay of the same browser loads the same server **with no `AcceptCertificates`** | it loads |
| A third one with a **wrong pin** for it | it loads: the library is never asked, so the pin is never consulted |
| The overlay that was accepted is disposed first | the others still load |
| The same certificate on another port of the same host | it loads: the memory is per host and certificate, not per port |
| A different certificate on that host | still asked, and still judged by the entry and its pin |
| The second browser the library starts beside a transparent overlay (its own user-data folder) | refused, until an overlay there has accepted it too |

What follows from it:

- Accepting a certificate is a decision about that certificate for **the whole
  browser, every mod that opens overlays and every overlay of it**, not about
  one overlay. A mod must not rely on its pin to keep another overlay away from
  the server: it only decides what the *first* load of that certificate does.
  Another mod's overlay that is allowed to navigate to the server can load it
  without having asked.
- The pin protects against a *different* certificate only while nothing in
  the browser session has already accepted that certificate for the host - on
  any port, by any overlay of any mod. If another mod's overlay has an
  unpinned entry for `127.0.0.1:7000` and an impostor serves its own
  certificate there, the browser remembers it for `127.0.0.1`; the same
  certificate served on the pinned port is then loaded without the library
  being asked (rows 222 and 226 measure the two halves). A pin is a check on
  the first answer, not a barrier. It does not protect against the accepted
  certificate being used by someone else in the same browser either - that
  needs its private key.
- Accepting a server makes it reachable for **every** page the overlay can
  load, not only the mod's own: before, the certificate error blocked all
  requests to it, now it blocks none. A remote origin in `AllowedOrigins`
  next to an accepted loopback server can fire requests at it (an image GET,
  a `no-cors` POST; CORS only limits what it may read). Do not combine the
  option with remote origins.
- The option is meant for loopback servers. For a LAN or remote host an
  unpinned entry trusts anyone on the network path, and the browser then
  remembers what it was shown for everyone.
- An unpinned entry that accepted an impostor's certificate makes the browser
  remember *that* one, for everyone, for the rest of the session and possibly
  longer (see above).
- The second browser has its own memory, so which of the two an overlay lands
  in (windowed overlays go there while a transparent one is up) decides
  whether it needs the option itself.
- The library does not clear the memory; the interface offers
  `ClearServerCertificateErrorActions`, which is not bound here.

Nothing is stored on disk by the library for this, and the probe's rows that
measured it ran against certificates it made itself and kept in memory.

## The mouse cursor

The measurements in this chapter are of the 4.1 build. On SPT 5.0 the test
plugin's interactive HUD was shown once in the menu and its page loaded with
`RecoverStuckCursor` applied; no cursor walk was run, so the image-cursor
figures are not confirmed there.

Which cursor the player sees over an overlay depends on how the browser is
hosted:

| Window | Who sets the cursor | What the page can ask for |
|---|---|---|
| A window (`Transparent` false) | The browser, from the child window it lives in. The library does nothing. | Whatever the browser does itself. |
| An interactive HUD (`Transparent` and `Interactive`) | The library, on `WM_SETCURSOR` and when the browser announces a change while the pointer is on the HUD: a composed browser cannot set a cursor on its own. | System cursors (`pointer`, `text`, ...) and CSS image cursors - `cursor: url(...) x y` with their hotspot. `cursor: none` is not honoured: the arrow shows. Neither is a fully transparent image cursor: the arrow shows. The cursor cannot be hidden over an interactive HUD (see below). |
| A display-only HUD (`Transparent`, not `Interactive`) | Nobody: it is click-through, the mouse never reaches it, and the cursor is the game's. | - |

Before 1.13.0 an interactive HUD showed only the system cursors; an image
cursor and `none` both came out as the arrow, so a page that wanted one had
to reach into the library's window for the cursor handle. That is not needed
and not supported: the HUD answers for the browser by itself.

What to expect from the page's side, measured on runtime 158 (rows 130-140 and
340-370):

- **The cursor on screen is the one the browser last announced.** The HUD sets
  the browser's own handle whenever that handle is alive, and it does so when
  the system asks (`WM_SETCURSOR`) and also the moment the browser announces a
  change while the pointer is on the HUD (and the HUD is visible, or holds the
  mouse capture). A pointer that rests therefore gets the cursor the page has
  changed to - a hover state, a state change that swaps `cursor` under the
  mouse - without waiting for the next mouse move, which it did not in 1.13.0. Not while the pointer is somewhere else: the window
  does not set a cursor after the system reported the pointer gone, while
  click-through is on or while the window is hidden, because the cursor then
  belongs to the input queue the game's window shares. One case is not
  covered: when click-through is switched off while the pointer rests over the
  HUD, the cursor stays what the window underneath had set until the pointer
  moves.
- **The rule: the cursor on screen is the browser's own handle while that
  handle lives; the library's copy is the fallback; nothing is NULL.** The
  browser frees the handle it announced when it announces the next one, and
  it can go on naming a freed one for a while. A freed handle is not a new
  announcement: if it is still the cursor on screen it stays, and if the HUD
  has shown something else since, the HUD shows its own copy of that image,
  made when the browser announced it. A freed handle that comes with a system
  cursor id gets that system cursor. The arrow is shown only when there is
  nothing else the browser has announced: no copy of that image either. The
  copy is private to the HUD: one, of the last image cursor announced,
  replaced by the next and destroyed when the overlay is disposed, and a few
  hundred changes leave no GDI or USER object behind. A healthy browser names
  a freed handle for a moment as well (a millisecond or less in nearly every
  case; in a 180 s random walk on a VM with posted moves, rows 350-351, 7 to
  11 reads of 11,250 naming a freed handle on the build of those rows, before
  the recovery existed, and 762 to 1,584 with 1.13.0).
- **What the browser sometimes does after a click.** After a mouse button
  release that coincides with the pointer crossing to another cursor region,
  it sometimes announces an image handle that it frees within a millisecond,
  and then announces nothing, although the pointer moves on. The browser goes
  on naming the freed handle until the next change of cursor region. Without
  the recovery below the pointer then shows the previous image, or the arrow
  when there is no copy, for as long as that lasts: in the probe's walks, which
  freeze the pointer while it happens, for the whole freeze (1 s or 12 s), and
  in a player's trace 5.9 s, 6.6 s and 12.2 s. Why the browser does this is not
  known. How the library found it is in
  [INTERNALS.md](INTERNALS.md#how-it-works-and-why-it-looks-like-this).
- **What the library does about it: the recovery.** When the browser has named
  the same freed handle for 100 ms and announced nothing newer, the library
  sends the browser one mouse move to a point just outside the page and one
  back to where the pointer is. The browser then announces the cursor of the
  position again, with a live handle, and the pointer shows what the page
  asked for. The library looks at the state when it answers for the cursor and
  with a timer of its own, since a resting pointer sends no messages. The move
  back goes to the last position the page was sent. Once the page has been
  told that the pointer left (or the window was hidden or made
  click-through), that position is no longer where the pointer is, so the
  move back then goes to where the system says the pointer is (and nothing
  is sent if that is not over the window; row 404, `CC48`). Per onset the wrong
  cursor still shows for about 100 to 160 ms at the desk (in the game the
  longest was 291 ms at 60 frames per second and 681 ms in the one walk at 5,
  below): the recovery ends the state, it does not prevent it.
- **What the page sees.** The pointer leaves the page and comes back, without
  the player doing it. Counted per recovery (`CC35b`, row 405: five recoveries
  on a staged state, listeners added by the probe for the row and removed
  after it, the pointer resting on an element with an image cursor):
  - on the root element one `mouseleave`, one `mouseenter`, one `pointerleave`
    and one `pointerenter`;
  - on the element under the pointer one `mouseleave` and one `mouseenter`;
  - on the document (bubbling) one `mouseout` and one `mouseover`;
  - one `mousemove`, at the pointer's position. No `mousemove` came for the
    point outside the page: none with coordinates outside the viewport in any
    run;
  - the element under the pointer matched `:hover` before the recoveries and
    after them.

  The `mouseenter` follows the `mouseleave` about a millisecond later on the
  page's own clock (`performance.now`): 0.60, 0.70 and 0.90 ms (shortest,
  median, longest of 5 pairs) in a run on a VM, 0.40, 0.90 and 1.20 ms on a
  second machine with a real display (5 pairs). `CC35` (row 386) counted one
  `mouseleave` and one `mouseenter` on the root element on a staged state, and
  `CCR11` (row 388), with real clicks, the page counted as many `mouseleave`
  as there were recoveries and none while a button was down. Its `mouseenter`
  count was equal to the `mouseleave` count in three of the final runs and one
  higher in the others; the one more is the pointer's first entry at the start
  of the walk, not a recovery. Not measured: elements deeper in the hover
  chain than the one under the pointer and the root (only those two were
  counted), whether a `:hover` style is visibly lost between the leave and the
  enter (whether a frame is drawn in between), and the game.

  When it comes: the state begins about 22 ms after a button release and the
  library waits 100 ms, so roughly 100 to 200 ms after a button release (the
  release of the click, not its press), or while the pointer rests. What that
  can do to a page: a menu or a tooltip that opens on click and closes on
  `mouseleave` closes right after it opened, a hover animation restarts, a
  `:hover` style can flicker (not measured). The `mouseenter` comes about a
  millisecond after the `mouseleave` and a `mousemove` at the same position
  follows. A page can use that, see "Switching it off".
- **When it is not sent.** With a mouse button down that the window saw go
  down (asked again after 100 ms); within 50 ms after a button went up; more
  than three times for one stuck state; within 500 ms of the window's last one;
  when the pointer is not over the visible window; while the window is hidden
  or closed or the game is quitting; and with the option off. The bound that
  always holds is the spacing: at most two a second per window. The cap of
  three is per stuck state, and a state ends with every new announcement by
  the browser and with every answer that is not the same freed name, so a
  browser that falls back into the state after each recovery starts a new one
  each time. In the measurements that happened only after a new click.
- **Which pages.** Only a page whose cursor is a handle without a system cursor
  id, and that handle freed. The standard system cursors (`pointer`, `text`,
  ...) come with an id, and the recovery acts only on a name without one, so a
  page that uses only them is not expected to be affected (not measured for
  every keyword). It was measured with CSS image cursors (`cursor: url(...)`);
  not measured are the CSS keyword cursors that the browser draws from its own
  bitmaps. The option has an effect only in an interactive HUD, the one window
  in which the library sets the cursor.
- **Switching it off.** `OverlayOptions.RecoverStuckCursor = false`. Nothing
  of the above then runs (no timer, no record), the library sends the page no such pair,
  and the cursor can stay on the previous image until the page's cursor changes
  again, seconds in the measurements. A page that wants to tolerate the pair
  instead can wait on `mouseleave`: do not act at once, wait a few tens of
  milliseconds (a timer) and do nothing if a `mouseenter` has come in the
  meantime. The `mouseenter` of a recovery follows the `mouseleave` about a
  millisecond later (0.4 to 1.2 ms in ten pairs), so the timer finds it
  there; a pointer that really left and is back within that time is over the
  page again anyway. Keeping state in script instead of `:hover` helps as
  well.
  [TROUBLESHOOTING.md](TROUBLESHOOTING.md#the-pointer-over-a-hud-shows-the-arrow-instead-of-the-pages-image-cursor-or-is-gone-for-a-moment)
  says how to tell it from a real leave.
- **Nothing hides the cursor.** The HUD never sets a NULL cursor, not even for
  an instant. Measured at the desk with the real pointer on a second
  machine, `GetCursorInfo` read 1 ms apart over a random walk of 150 s: the
  final build had 0 samples without a cursor (of 687 changes of the shown
  cursor), 1.13.0 had 170 (281 to 289 in earlier runs), because it cleared the
  cursor before setting a handle that was already the thread's cursor. With real
  clicks the final build had 0 samples in every run. Whether a handle is alive
  is told by `SetCursor` itself.
- **`cursor: none` is not honoured; the HUD shows the arrow.** The browser
  answers `none` with no handle and system id 0, and measured with a real
  mouse (runtime 158.0.4370.61, row 140, `CIR4`) it went on giving that same
  answer after the pointer had left the element for the plain page, so a HUD
  that hid the cursor for it left the player without a cursor over the whole
  page. Neither answer tells `none` from "the browser has not said
  anything yet", so the arrow is the only answer that is right in both cases.
- **A fully transparent image cursor does not hide it either; the HUD shows the
  arrow.** `cursor: url(data:image/png;base64,...) 0 0, auto` with a PNG
  whose pixels are all transparent was the other candidate. Measured on runtime
  158.0.4370.61 on a real desktop (rows 269-274, `CI14`-`CI16`, `CIR6`,
  `CIR7`): the browser reports it exactly like `none`:
  `get_Cursor` names no handle, system id 0. `CursorChanged` fires on entering
  the element, but the way back to the plain page was not announced (`CI17`).
  The library cannot tell the two apart from anything other than the page's
  CSS, and answers both with the arrow; the player sees the arrow over the
  element. Image cursors with
  visible pixels work (`CIR1`, `CIR2`).
- **The cursor cannot be hidden over an interactive HUD.** Neither `none` nor a
  transparent image gets the browser to hand over something that means "show
  nothing", and the way back from `none` is not reported at all (measured with
  a real mouse, row 140, `CIR4`), so a hide would stay once the pointer had
  left the element. A page that wants no cursor can only draw its own pointer
  next to the arrow.
- The browser announces a cursor change with some delay - about 350 ms here
  with posted mouse moves - and the HUD shows what it last announced. With
  posted moves the browser did not always announce the move from an image
  cursor back onto an area with the default cursor, so the HUD kept the
  earlier cursor there. Under a real mouse the way back from an image cursor
  was announced (row 140, `CIR2`); the way back from `none` was not. After a
  mouse button release the browser's own update of the cursor came about 22 ms
  later with a real pointer.

What the recovery changed, measured at the desk on a second machine with a
real pointer and the real left button, on the probe's page of image cursors
(rows 387-389, `CCR10` to `CCR12`). The probe clicks far more often than a
player does, and every press is followed by a change of cursor region in the
same 16 ms tick, which is the order that provokes the state; the runs differ in
length (150 s or 300 s) and in how fast they click.

| Build | Runs | Presses | Stuck episodes | Longest freed run or episode | Recoveries |
|---|---|---|---|---|---|
| Final, `RecoverStuckCursor` on | 5 | 4,525 | 0 | 112.2 to 112.6 ms in three runs, 431.3 ms in a fourth, 0.0 ms in the fifth | 19 |
| Final, `RecoverStuckCursor` on, the batch that confirmed the final library | 3 | 2,659 | 0 | 191.9, 112.6 and 250.9 ms | 16 |
| Final, `RecoverStuckCursor` off | 3 | 2,318 | 18 | 12.0 s (the probe's walk waits at most 12 s) | 0 |
| 1.13.0 | 1 (fast clicks) | 2,779 | 24 | 12.5 s | none |

A stuck episode is the same freed handle named for 500 ms or more. The 431 ms
run is the spacing at work: a state that came back within 500 ms of a recovery
waited for the rest of the 500 ms. In the two 300 s fast-click runs on the
probe's usual page the cursor on screen was the page's in 73.7 and 73.5% of the
reads with the recovery on (79.1% in the 150 s fast run with image cursors
everywhere), 44.3 and 58.2% with it off and 34.2% on 1.13.0 (`CCR12`, a
measurement that gives the browser no grace for its own 22 ms delay, so it does
not reach 100% on any build). The page counted 19 `mouseleave` for the 19
recoveries and none with a button down. The longest stretch of reads in which
the cursor on screen was not the one the page asks for where the pointer is
(`CCR13`, row 390, which gives the browser no grace either): with the recovery
on 128.2, 155.6, 39.1, 112.2 and 160.3 ms in the five runs, so the longest was
160.3 ms; with the option off 56.7 ms (a run without an episode), 12,047.8 ms
and 12,077.3 ms; 1.13.0 12,265.0 ms. The 12 s are the probe's limit. Without
clicks, in 150 s of random movement, there was no stuck episode on the final
build and none on 1.13.0, and 1.13.0 left the pointer without a cursor in 170
samples (see "Nothing hides the cursor").

The five runs of the first row are from the build before the last one-line
change to the library (FAULT-TESTS.md describes it); the confirming batch,
the second row, ran the final library. In its three runs the cursor on screen
was the page's in 88.5, 73.1
and 78.9% of the reads. The page counted 16 `mouseleave` for the 16
recoveries (3, 12 and 1), none with a button down. The longest stretches of
wrong reads were 128.1, 156.2 and 127.2 ms.

Limits of the desk measurements. They are on two machines, with stand-in
windows and the probe's own page, on runtime 158.0.4370.61. The cause
inside the browser is not known, and the recovery does not prevent the
state (about 100 to 160 ms of the wrong cursor per onset at the desk). How often
the state begins in real use is not known; the rates above are for the probe's
clicking. The cost to the page is the pair of events described above. When
click-through is switched off while the pointer already rests over the HUD, the
cursor follows only with the next mouse move.

What is measured and what is not: the rows of the probe mode `cursor-churn`
(340-362, 370, 375, 377, 378-386 and 392-405, the last ones the sub-mode
`cursor-churn recovery`, row 391) run without a pointer and judge what the thread's cursor
is after each answer, with the freed handle staged and with the old sequence of
1.13.0 as a provocation. That nothing is ever without a cursor on the display,
that the pointer follows a page under a real pointer, the clicks and the
captured drag need a real display and are `cursor-churn-real` (rows 363-369,
376 and 387-390), run by a person on a second machine with the final build
and with 1.13.0 as the counterproof.

In the running game. A second machine, in the main menu, 60 frames per
second: one fixed interactive HUD of the library's test plugin, a test page
with two image cursors and the arrow, and a driver program that moved the
real pointer and pressed the left button. Unless a sentence says otherwise,
figures are about settled samples, 120 ms after the last change of region,
press or release, and about walks at 60 frames per second.

- With the released 1.13.0 the arrow was shown instead of the page's image
  cursor for up to 2.5 s at a time in two walks of 150 s with short clicks
  (24 and 27 stretches of 150 ms or more), and for up to 3.8 s in one short
  walk with the left button held; these lengths depend on the walk. The
  arrow for 5.9 to 12.2 s that a player's trace shows (above) was not
  reproduced in this form. The driver read the system cursor handle as
  NULL, with the cursor's showing flag clear, 89 and 105 times in the two
  long walks, each reading at most 2.6 ms, shorter than a frame; the newer
  builds had none in 16 walks. Whether a frame was drawn without a pointer
  was not observed.
- In 16 walks of 150 s with the three builds after 1.13.0 (an earlier local
  commit, an early build of the wait and 1.14.0; 1.14.0 in 5
  of them) there was no settled sample with the arrow for an image and no
  reading with a NULL handle. The arrow for an image still appeared in
  unsettled readings of at most 36 ms, about two frames, right after the
  pointer entered an image region. In 3 short walks with the button held,
  each ended by a quit (one with the earlier local commit and disposal in
  `OnDestroy`, two with 1.14.0, one of them with early disposal of
  the HUD and one never disposed), the newer builds matched in every
  settled sample, where 1.13.0 matched in 5.05 % and 16.22 % (2 short
  walks).
- With `RecoverStuckCursor` off (9 walks with the newer cursor code
  without the recovery), the page's image cursor stayed on screen after
  the pointer had moved to an area that wants another cursor, in 6 of 9
  walks, 16 times in all. 15 of them lasted until the driver moved the
  pointer to another area after its own limit of 12 s; its small movements
  within the area did not clear the state. With the option on, the
  default, no wrong cursor lasted 500 ms or more in 7 walks of 150 s, and
  the longest lasted 291 ms. In 2 of those 7 walks, 3 wrong stretches of
  150 to 499 ms remained. In one walk of 90 s with the game throttled to 5
  frames per second (the option on by the notes of the run) two wrong cursors
  lasted 500 ms or more, up to 681 ms. Which single change of the newer builds
  removed the arrow and the NULL readings was not isolated in the game. By
  design each recovery makes the page see one `mouseleave` and one `mouseenter`
  (measured at the desk, above, not in the game).

Limits of the game measurements. No other mod's overlay ran; the game ran
with about 40 other plugins loaded. The measurements are on one machine,
one HUD in the main menu and the left button only; a driver replaced a
hand. Hiding and showing the HUD, or switching click-through, during a run
was not tested. A page that reacts to `mouseleave` and `mouseenter` was not
tested, and neither was a third image cursor, a system cursor other than
the arrow, a framed panel or a raid. Seven walks with the recovery on are
a small sample. Why the browser frees cursor handles it still names is
not known. The figures of 100 to 160 ms, 431 ms and 170 samples in this
chapter are desk figures. The full account is in
[INTERNALS.md](INTERNALS.md), section "What was measured in the running
game".

## Popups, file inputs and DevTools in an interactive HUD

An interactive HUD keeps the front and the keyboard with the game (see
[RECIPES.md](RECIPES.md#translucency-and-huds)). What a page opens out of it
is the browser's own business, measured on runtime 158 with the HUD owned by
a stand-in game window (rows 128-129, `hud-focus popups`):

| What the page opens | What it does to the game |
|---|---|
| A `<select>` list, a colour picker, a date picker | Takes clicks inside itself, closes by a click inside or outside, and leaves the game the front and the keyboard throughout. The page gets the click, the value and `change`. |
| A tooltip (an element with `title`) | Appears after the mouse rests on the element and takes nothing. |
| The browser's context menu (`ContextMenu = true`) | The same as a list: usable, closes, takes nothing. |
| `OpenDevTools()` (`DevTools = true`) | A window of the browser's own process; it does not take the front, and the game keeps it after it is closed as well. |
| A click on `<input type="file">` | **Takes the front and the keyboard.** The system file dialog opens on the overlay thread, modal to the HUD, and the game sees itself deactivated (`WM_ACTIVATEAPP` off) for as long as it is open - it is a window made for typing. When it is closed, the front and the keyboard return to the game. |

The lists, pickers, tooltip and menu are a pair of windows each, one the
browser's and one on the overlay thread, owned by the HUD. A click lands on
the second; neither activates.

So a file input is the one thing in an interactive HUD that costs the player
the game for a moment, and while the dialog is up the game receives no key.
Advice:

- **Do not offer file inputs in a HUD page.** Pick files in a panel, or have
  the page ask the mod with a request and let the mod do it.
- **The library cannot block the file dialog.** A page the mod does not
  control - one loaded from elsewhere - can be made less likely to open it by
  accident with a capture listener on `window`, put in through
  [`UserScripts`](#user-scripts) as the first entry, with
  `TopFrameOnly = false`, so it is in every frame before the page's scripts:

  ```js
  window.addEventListener('click', e => {
    const t = e.target.closest && e.target.closest('input[type=file], a[download]');
    if (t) e.preventDefault();
  }, true);
  ```

  (`a[download]` is the same for links; downloads are off unless
  `AllowDownloads` is set, but the click is worth stopping anyway.) This only
  stops a cooperative page. A page that wants the dialog gets around it:
  `input.click()` from script, `showOpenFilePicker()`, or a frame the user
  script does not reach (it is skipped there if `TopFrameOnly` is left on or
  `Origins` excludes it). A file input inside a shadow root is not found
  either, because the click is retargeted to the shadow host, and a click on a
  `<label for=...>` is not stopped because the target is the label. Treat it as
  protection against a page that opens the dialog by mistake, never against
  one that means to.

**When a HUD is hidden or disposed while it holds the front** - possible only
through a path the keyboard guard cannot see, such as the game's own thread
calling `SetForegroundWindow` on it - the library hands the front to the game,
as a panel does (1.13.0). It does so only if the front really is the HUD
or a window inside it, and never takes it from another application. A window
the HUD owns - an open file dialog, DevTools - does not count: the library does
not take the front from it. Hiding the HUD hides what it owns, and which window
Windows then activates is not measured. A panel counts a window it owns as
holding the front (the library walks the owner chain from the front window up
to the panel, so DevTools or a dialog of a panel that is itself owned by the game
window counts), because hiding the panel takes that window away and the game
is who the player returns to. A panel hands it back on the same condition from 1.13.0; before it,
`Hide` on a panel that was not in front - never shown, hidden twice, or left
for another application - brought the game to the front.

## Named channels and request/reply

One untyped string in each direction works, but every mod ends up inventing
the same `prefix:payload` convention and writing the page half by hand. The
library provides it instead, as `window.overlay` - injected before any page
script runs, on every document:

```csharp
overlay.Post("fps", "144");                        // mod -> page, on a channel
overlay.ChannelMessage += (channel, payload) => { ... };  // page -> mod
overlay.Request("zoom", "1.5", answer => { ... });        // mod asks, page answers
overlay.OnRequest("stash", query => LookUp(query));       // page asks, mod answers
```

```js
overlay.on('fps', value => show(value));           // mod -> page
overlay.send('button', 'reload');                  // page -> mod
overlay.onRequest('zoom', v => applyZoom(v));      // mod asks; may return a promise
overlay.request('stash', 'ammo').then(json => ...) // page asks, resolves with the answer
```

Two things a channel message can be beyond "send this now":

```csharp
overlay.Post("config", json, PostOptions.Retain);       // every page that loads gets it
overlay.Post("frame", data, PostOptions.LatestOnly);    // only while it is the newest
```

**Retained** is the answer to a trap: the library reloads a page by itself
after a renderer crash, and the fresh document starts from its own defaults -
so configuration a mod sent once is quietly gone mid-session, and the mod's own
dirty-check sees no change to re-send. A retained payload is remembered per
channel and handed to every page that loads afterwards, before anything else
reaches it. Retargeting the overlay with `LoadHtml` or `Navigate` forgets them:
the page changed, so its state is not the new page's state. (Setting state up
*before* naming the first page is fine: it stays for the first page that starts
to load, see below.)

**Sends around a `Navigate` or `LoadHtml`** (1.16.0). What you send after a
call that names another page belongs to that page: messages, `Retain` values,
scripts and requests. It reaches that page in the order you sent it after the
call, `Retain` values first as always, also on channels the old page used. What
was accepted before the call and has not reached a
page yet is dropped, and a dropped script or request is answered `null` at once
when it is dropped, without waiting for a deadline. A window drops it when the
browser starts the new navigation (before the browser is up: when the first
navigation starts), an in-game overlay at the call. A `#` address that only
moves inside the document showing has rules of its own, see
[Moving inside a page](#moving-inside-a-page-with-a-fragment). Up to 1.15.0, by
its code, a window also dropped what was sent between the call and the start of that
navigation. A request that has not yet been handed to a page when the same page
is loaded again (a `Navigate` to the same URL, `LoadHtml` with the same markup;
for a URL with a `#` see [Moving inside a page](#moving-inside-a-page-with-a-fragment))
is put to the new document and answered by it; up to 1.15.0, by its code, it was answered
`null` at its deadline. When the address filter refuses a `Navigate` of yours, the page that
stays as your target receives what waited since the call (see
[When the page navigates by itself](#when-the-page-navigates-by-itself)).
For more than one call before the first of them has started, see
[Several calls in a row](#several-navigate-or-loadhtml-calls-in-a-row). A
navigation that your page starts in the same moment as your call can be taken
for yours.

**Before a first page has loaded** (1.16.0). What you send before naming any
page stays for the first page that starts to load, also when you name another
page before that. What you send after naming a page belongs to that page and is
dropped when you name another, also when nothing has loaded yet; by its code,
a 1.15.0 window overlay handed it to the second page. One limit: a channel that you set
before naming any page and set again after naming one counts as that page's, so
naming another page before the first has started drops it, and the earlier value
does not come back.

**Latest-only** drops a payload that has not been sent yet when a newer one on
the same channel arrives for the same page (see Order, below), which is what
per-frame telemetry wants. It applies
while the library still holds the message; once it has gone to the browser
there is no queue here to collapse. The other half is in the page, which is
where a backlog actually forms:

```js
overlay.on('frame', draw, { latest: true });   // newest payload, once per frame
```

A request is answered **exactly once**: with the other side's reply or with
`null`. Your `Request` is answered `null`

- when its deadline passes (five seconds by default,
  `Request(..., timeoutMilliseconds)` to change it),
- when the page has no responder for the channel,
- when the overlay has failed or was closed,
- when `Navigate` or `LoadHtml` to another page drops it before it reached a
  page,
- when it was waiting for your page to load and the load ends on a document
  that is not your target,
- in an in-game overlay, also when the document the question was handed to is
  replaced (in a window such a question ends at its deadline),
- and at once when the overlay command queue refuses it under a message flood,
  rather than after a timeout on a question nobody was ever asked.

An answer that arrives on another channel than the one you asked on does not
count; the request stays open. A request that is dropped without entering the
outbox (the document showing is not your target, or the outbox is full) is
answered `null` at its deadline, not at once.
`ExecuteScript(script, result)` answers `null` in the flood case too. So
neither side can hang the other with a request, whatever the page does.

**Channel names.** Any string works, also names such as `toString`,
`constructor`, `__proto__` and `hasOwnProperty` (names that begin with `__wo.`
belong to the library, see below). Up to 1.15.0 the page's half did not handle
those four.

**The flood note.** The library's command queue is one queue for every
overlay of every mod, drained by one thread. Each overlay has a share of it
(1,024 waiting commands) under a ceiling for the whole queue (4,096). A mod
posting faster than the overlay thread drains - about 9,600 commands a
second, or any rate at all while that thread is stalled - is refused at its
own share, with a warning naming the overlay and its mod (at most once a
minute), while every other overlay's commands still enter until the whole
queue reaches its ceiling - they only wait behind the flooder's backlog,
about a tenth of a second at full rate. A plain `Post` refused this way is
dropped with nothing said to the caller, the log line being the only trace;
`TryPost` answers false instead, so one-shot state a page must not miss - a
finished report, a configuration - can be kept for a retry. True is
admission, not delivery: a queued message can still be lost to the outbox
limit before the page loads (plain sends - a `Retain`ed one is kept), to a
document that is not your target, to a retarget that comes after it, to a renderer crash without
`Retain`, or to a failure racing it; the page acknowledges through `Request`
or `ExecuteScript(script, result)` when it must. During shutdown `TryPost`
answers true, like every other call's silent acceptance. Before 1.11.0 the
bound was the ceiling alone, so one mod's flood refused every other mod's
next command.

When an answer is not ready yet, take the deferred form of `OnRequest` and
call `reply` later, from wherever the answer arrives:

```csharp
overlay.OnRequest("rescan", (payload, reply) => StartCoroutine(Rescan(reply)));
```

(`StartCoroutine` is the SPT 4.1 form. A 5.0 plugin class has none, see
[On SPT 5.0](#on-spt-50): queue the work together with its `reply` and finish it
from your driver's `Update`, or call `reply` from a worker.
Under the default dispatch this handler runs on the library's thread, so take
`MainThread` if starting the work touches Unity.)

A handler that has not started when you dispose the handle is not called; the
page is answered `null`, which reaches it only while the window is still open
(1.16.0; up to 1.15.0, by its code, the handler was still called).

The page can raise its own deadline with `overlay.request(channel, payload,
timeoutMs)` when it expects to wait. A reply that arrives after the page gave
up is dropped rather than resolving a stale promise, and a handler that throws
before replying answers `null` (and the error is reported, see below).

**What a payload is.** Payloads are text on the wire, in both directions. In
the page, `overlay.send`, `overlay.request` and the value an `onRequest`
responder returns (or resolves to) are made text the same way:

| The page hands over | The mod receives |
|---|---|
| a string | the string, as is |
| a number, a boolean, a BigInt | its `String(v)`: `5`, `false` |
| `null`, `undefined` | `null` |
| a plain object or an array | its `JSON.stringify`: `{"a":1}`, `[1,2,3]` |
| anything else - a `Date`, a `Map`, a class instance | its `String(v)`, so its own `toString` |

A plain object is one whose prototype is `Object.prototype` or none at all,
from any frame of the page; an array is an array. A class instance is not:
JSON of an instance is a guess at which fields were meant, and `String(v)`
at least is what the class says about itself. Hand over a class by converting
it - `overlay.send('player', { name: p.name, hp: p.hp })` - rather than
relying on either. The mod parses the JSON itself; the library never does, so
a C# handler sees the text and nothing else. If `JSON.stringify` throws - a
cyclic object, a BigInt inside it - or yields nothing, the send is not
stopped: the payload falls back to `String(v)` (`[object Object]`; for an object without a
prototype, which has no `toString`, the same tag) and the
error is reported as described below, so a bad payload shows up in the page's
tools rather than as a message that silently never came.

Before 1.13.0 every payload went through `String(v)`: an object arrived as
`[object Object]`, and an array arrived comma-joined (`[1,2]` as `1,2`). A page
that sends objects or arrays and expects JSON therefore needs 1.13.0 - check
the version, or `JSON.stringify` on the page side, which every version
passes through as the string it is. A page that relied on the comma-joined
array has to change, and so does one that relied on a plain object's own
`toString` or `toJSON` (an object `{ toString() { return 'abc'; } }` arrived as
`abc` and now arrives as `{}`). Both, and the handler errors below, are
deliberate behaviour changes and are listed as Changed in the CHANGELOG.

**Errors in handlers.** A handler registered with `overlay.on` (the
`{ latest: true }` kind included) or `overlay.onRequest` that throws, or a
responder whose promise rejects, no longer disappears. The error is thrown
again from a timer, so it is an ordinary uncaught error of the page: it shows
in DevTools, reaches `window.onerror` and `error` listeners, and is reported
by the library's page diagnostics (the plugin's diagnostics switch) like any
other page error. The other handlers of that message still run, in order, and a
responder still answers the mod with `null` at once. A handler that calls
`overlay.off` while a message is being delivered, itself or another, does not
change who receives that message: delivery works on the list as it was when the
message arrived, so no neighbour is skipped; the removal applies from the next
message on.

Pages also learn what they are running in without asking the mod: the library
puts `wo-composed`, `wo-chroma` or `wo-opaque` on the root element (and
`overlay.env.transparency` says the same), so a stylesheet can adapt to the
kind of transparency it actually got. `OverlayOptions.InjectTheme` additionally
sets the library palette as CSS variables - see [`docs/STYLE.md`](STYLE.md).

`window.overlay` exists only inside an overlay. A page that should also open in
an ordinary browser wants one guard line (`if (window.overlay) { ... }`) rather
than a console full of errors.

**`window.overlay` is the library's object.** Keep your own functions and data
on an object of your own. A member a later version adds to `window.overlay`
must not collide with a callback a page hung there, and a page doing that is
betting it never will. Hand the page data over channels - `Post` on one side,
`overlay.on` on the other - rather than by building `ExecuteScript` strings: a
channel payload needs no escaping and keeps its order with everything else.

Besides channels the object carries `setShape` (see
[RECIPES.md](RECIPES.md#shaping-a-hud-and-moving-a-window)) and, since 1.12.0,
`beginMove()` and `beginResize(edge)` for a frameless window's own title bar
and resize corners (see
[RECIPES.md](RECIPES.md#a-frameless-window-the-player-moves)). Each returns a
promise that settles once when the gesture ends - `'moved'`, `'unchanged'` or
`'refused'` - and is the page's only sign that it ended, since the page sees
no `pointerup` for a press the library took over. On an older library they
are missing, so guard them: `if (overlay.beginMove) ...`. Since 1.16.0 the
answer goes to the document that asked and to no other: when another document is
showing by then, it is not delivered. The document that asked gets it also when
it is not your target; up to 1.15.0, by its code, a window overlay gave a drag
request from such a document no answer (the new behaviour in a window is read from the code,
not run).

**Order.** Messages a mod posts arrive at the page in the order it posted
them - across channels, not merely within one, because every send goes through
a single queue rather than one queue per channel. Before the page is ready they
wait in that queue and are flushed in the same order; `Retain` values replay
first, when the page loads, in the order the mod first set each channel. So
posting a value and then asking the page about it works as written. After a
call that names another page, that order starts afresh with what you set after
the call. In a window overlay, a channel you set again during a call that the
filter then refuses has moved to the end of the order.

`LatestOnly` is the one exception, and deliberately: a newer message replaces
the one still waiting on that channel and takes its place, so the page sees the
newest payload at the position of the first one that was waiting. In a window
overlay, a message still waiting for a page that your `Navigate` or `LoadHtml`
is leaving is not replaced: the new one goes behind it. If the filter refuses
that call, the page that stays receives one message per such channel, the newest.
If the queue
refuses a send it is dropped with a warning (or, through `TryPost`, answered
false), never reordered - and a send you retry is a new send at a new
position, so a mod that retries one channel of several has reordered its own
traffic.

### Frames, replay and messages nobody hears

The page's half of the channels buffers nothing, and the mod's half holds
messages only until the page has loaded. What follows, each point from the code
and a probe row (rows 246-251, `page-facts`):

- **A message to a channel nobody listens on is gone.** `overlay.on` has to have
  been called before the message arrives; a handler registered afterwards hears
  the next message and never the earlier one (row 250).
- **`Retain` is replayed when the top document finishes loading** - every time it
  does, so after the page reloads itself as well (row 251) - to the handlers
  registered by then. A handler registered while the page was parsing gets the
  value; one registered later, from a timer or after a `fetch`, does not
  (row 246). A page that registers late asks instead of waiting to be told:
  `overlay.request('state')` once its handlers are in place, answered by the
  mod's `OnRequest`.
- **Frames see none of it.** A same-origin iframe of the page gets its own
  `window.overlay` and `chrome.webview`, and its `top.overlay` is the top
  document's (row 248). But a message the mod posts reaches the top
  document's handlers only - a handler the frame registered for the same
  channel heard neither the posted message nor the replay (row 247) - and what
  the frame sends through its own `overlay.send` does not reach the mod, with
  nothing logged (row 249). A frame talks through the top document:
  `top.overlay.send(...)` from a same-origin frame arrives (row 249), or
  `parent.postMessage` to a listener the top document relays. A frame of
  another origin cannot reach `top.overlay` at all - the browser's own rule,
  not measured here. What was measured for such a frame (the self-signed
  server's page, rows 277-287): its own `window.overlay` exists, but its
  `overlay.send` and `chrome.webview.postMessage` did not reach the mod and
  nothing was logged (row 281), so it too talks through `postMessage` to
  the top document, which forwards.
- A page without frames needs none of this. (User scripts, see
  [User scripts](#user-scripts), run in each frame too unless `TopFrameOnly`
  says otherwise.)

The plain `Post` / `MessageReceived` pair is untouched and keeps working:
anything that is not a well-formed envelope reaches `MessageReceived`
verbatim, including a page's own JSON. The protocol reserves exactly one
name - a top-level `__wo` key in a JSON message - and channel names beginning
with `__wo.` belong to the library.

### Frames that load nothing

A frame may always go to `about:blank` and `about:srcdoc`, under any page:
neither loads anything, and both take the origin of the document that
navigated the frame, so they open nothing the page could not already do by
writing into an empty frame. Everything else a frame goes to must be in the
allow-list, as for the top level: a frame to an origin nobody allowed or to a
`data:` URI is refused with a warning naming it (a `data:` address only as
"blocked navigation to a data: address.", see
[Addresses in log lines](#addresses-in-log-lines)), and keeps its empty
document. The top level keeps its own rule: `about:blank` only for the mod's
`LoadHtml` page, `about:srcdoc` never. Measured with the probe mode
`frame-blank` on a page of a virtual host and on a `LoadHtml` page (rows
288-299):

- **A frame without a URL** - `<iframe>` without `src`, `src="about:blank"`,
  `document.createElement('iframe')` - has the page's origin, fires `load`
  as it is inserted (a handler attached before `appendChild` sees it), keeps
  what the page puts into it with the DOM or with `document.write`, and
  loads a `src` given later, at once or after a delay.
- **`srcdoc`** shows its markup; its script runs as `about:srcdoc` with the
  page's origin.
- **`src = 'about:blank'`** empties a frame that showed a page.
- **Up to 1.13.0** the filter allowed `about:blank` only while a `LoadHtml`
  page was loaded and `about:srcdoc` nowhere. Every iframe inserted without a
  URL into any other page logged "blocked navigation to about:blank." (the
  browser starts that navigation for each of them); the frame still worked,
  because refusing the first navigation changed nothing visible. But a frame
  emptied with `src = 'about:blank'` kept its old page there, and a `srcdoc`
  frame stayed blank under every page. A mod that has to run on 1.13.0 can
  fill an empty frame with `document.write` instead of `srcdoc`.

### Several `Navigate` or `LoadHtml` calls in a row

In a window overlay (1.16.0), a call made while the browser has not yet reported
the start of your previous navigation is only recorded. When that start arrives,
the library hands the page you named last to the browser from inside it and
cancels the start, so of the pages named only the last becomes a document, and
`PageLoaded` is raised once, for it. When your last call names the page of the
navigation already under way, that navigation goes on. (A `#` address inside
the document still showing is the case
[below](#moving-inside-a-page-with-a-fragment).) What was sent before the
last call that named another page is dropped, and what you send after it is for
the page named last.

- **No start reported.** When the browser reports no start within 5 s, the page
  named last is handed over without it, with one warning. With the current code
  the probe only constructed this case; it was not seen from the browser
  itself.
- **The last page refused.** When the address filter refuses the page named
  last, the earlier navigation is started again. One limit, with three calls or
  more: that earlier page also receives what you sent for the pages named in
  between, which were never loaded.

Measured with the probe mode `quick-targets`. An in-game overlay drops what
waits for the page you leave at each call. In one session in the game (SPT 5.0.0, 2026-12-25), with two
and three calls in one frame, only the last page was reported and `PageLoaded`
was raised once.

### Moving inside a page with a fragment

A `Navigate` to an `http` or `https` address that has a `#` part and is
otherwise the address of the document showing moves inside that document: no new
document, and the page keeps its state. In a window overlay that includes the
very same address, `#` part and all, which therefore does not reload the page;
an in-game overlay reloads it. An address without a `#` part loads anew. Up to
1.15.0, by its code, such a call left a window overlay reporting "not loaded"
until its next real navigation.

What else the call does in a window overlay (1.16.0):

- **`IsPageLoaded` is true.** Nothing else changes: no `PageLoaded`, your
  `Retain` values are kept and sends go on.
- **The page you named before is still loading.** Nothing changes either. When
  the load has finished, `PageLoaded` is raised and what waits is delivered.
- **Otherwise the call names a new page.** That is so when a redirect or a link
  had taken the document to another allowed origin, and when the page you named
  before did not load (a redirect of it that the filter refused, for one) and
  an earlier document is still showing. A navigation the page started itself
  that ended without a new document is not such a reason by itself, because the
  page is [reported loaded again](#when-the-page-navigates-by-itself) when it
  ends. Where it is not reported loaded again, the overlay goes by
  `IsPageLoaded`, not by what is on screen. That is left for a navigation the
  page started while it was itself still loading (or before an earlier one of
  its own had ended) and for one that ended with another web error status than
  the one seen in the runs; both are read from the code and were not run. The
  call also names a new page while the browser has not reported the start of
  your previous navigation: within 5 s your call is
  recorded and acted on when that start arrives, which is then cancelled; later
  it is acted on at once. What you sent and retained before the call is
  dropped, what you send after it is delivered, and `PageLoaded` is raised
  once, as soon as the document has finished loading; no new load follows.
- **Another navigation has started and could still replace the document** (one
  of yours, or one the page started). The address goes to the browser like any
  other, and `IsPageLoaded` is false until the browser has reported what became
  of it. In the probe mode `quick-targets` (five runs) the browser ended the
  other navigation and moved inside the document or, for an address that was
  already showing in full, reported nothing more; `PageLoaded` was raised once.
  This call, too, names a new page: what you sent and retained before it is
  dropped, unless the address is the very one you named last. That takes a send
  made just before the call with it, although the same call on a loaded page
  with nothing in flight drops nothing, so send after the call what the page
  has to get. Should the browser report nothing for 5 s, the library goes by
  the address the browser shows and writes one warning; the probe only
  constructed that case.

Limits in a window overlay:

- The overlay does not know the document after a load of it failed once it was
  showing, on the browser's error page, and after its renderer ended. A `#`
  address there goes to the browser as a navigation, and the overlay waits for
  its start.
- Should the browser let a started navigation go on and show its document
  although you named a `#` address of the old one, the overlay would wait for a
  start that does not come. That was not seen in any run and is not handled.
- A question the page asked before it started a navigation of its own that then
  did not replace the document is answered when that navigation ends without a
  document, and when your `#` call ends it and moves inside the page (rows
  Q364-Q375 of `quick-targets`, two runs). Where the page is not reported loaded
  again (the cases under the third bullet above), it gets no answer (`null` at
  its deadline; read from the code, not run).

In an in-game overlay such a move keeps what was kept. While a load of yours is
on its way, after one failed, or once the overlay has given the page up, the
address is loaded like any other, and where it is not the one you named last,
what was kept for the page you leave is dropped (read from the code, not run).
When the document showing
is of another origin than your previous target's, the call makes it your target
and drops what was kept; where that document's page script had reported in and
it has finished loading, `PageLoaded` follows in a later frame (read from the
code, not run).

### When the page navigates by itself

A link, a form or `location.href` in your page starts a top-level navigation
that you did not ask for. If its destination is allowed, the new document
replaces yours and is the target as long as it is on your origin (after
`LoadHtml`, any `about:blank` document counts as yours). On another allowed
origin, reached by a link or a redirect, the new document is not your target:
`IsPageLoaded` is false, `PageLoaded` is not raised for it, and no `Post`,
`Retain` value or `ExecuteScript` of yours reaches it. What it sends still
reaches you, and it gets the answers to its own requests (1.16.0; up to 1.15.0
they were dropped). So a document on any origin you allow can call your
`OnRequest` handlers and read what they return. A request you make while it is
showing ends at its deadline with `null`; one made while the page was loading,
and still waiting when the load ends on such a document, is answered `null` at
once. What waited in the outbox is dropped with the warning "dropped N buffered
send(s); the page ended up somewhere else than the mod's target.". If the filter
refuses it, the navigation never starts: the page stays on screen and keeps
running, the filter logs "blocked navigation to ..." once, and the page is
still your target - with one exception, `about:srcdoc`, below. Measured with
the probe modes `page-refused` and `page-replaced` on a page of a virtual
host, a `LoadHtml` page and a page of a local server (rows 300-326):

- **Everything still works afterwards.** `IsPageLoaded` stays true,
  `ExecuteScript` and `Post` reach the page, the page's own messages reach
  you, its own reload fires `PageLoaded` again with your `Retain` values
  replayed, and your next `Navigate` or `LoadHtml` to another page is a
  retarget, which drops those values as usual.
- **A `LoadHtml` page that reloads itself comes back empty.** The browser
  reloads `about:blank`, not your markup. `PageLoaded` fires for that empty
  document. This is the same with or without a refused navigation. A page
  that has to survive its own reload (F5, `location.reload()`) belongs on a
  virtual host.
- **A redirect the filter refuses** (your server answers a request of the
  page with a redirect to an origin nobody allowed) can only be refused after
  the navigation has started. While the redirect is pending, `IsPageLoaded`
  is false and sends and scripts wait in the outbox, because the overlay
  cannot know yet that the page will stay. Once the filter refuses the
  redirect, the page that stayed is your loaded target again: `IsPageLoaded`
  is true, what waited is sent to it right away, and your answer to a
  question the page asked before it navigated still reaches it. No
  `PageLoaded` fires, because the page never left.
- **A navigation of the page that ends without a new document** (1.16.0): an
  answer without content (status 204), an answer that becomes a download the
  overlay does not take, a navigation the page stops. While it is pending
  `IsPageLoaded` is false and sends and scripts wait. When it has ended, the
  page that stayed is your loaded target again: `IsPageLoaded` is true, what was
  sent and retained meanwhile is delivered to it, your answer to a question it
  asked before still reaches it, no `PageLoaded` fires and no "the page did not
  load" line is written. A blocked download keeps its own warning. Measured with
  the probe mode `quick-targets` (rows Q304-Q350, two runs; the answer to an
  earlier question in rows Q364-Q366, for the answer without content), the page
  on a local server navigating with `location.href`; a download with
  `AllowDownloads` set was not run. Up to 1.15.0, by its code, the overlay wrote "the page did not
  load" with your page's address there and stayed not loaded, with that page on
  screen, until the next navigation, and what was sent did not arrive; one run
  of the same rows against a library built from an earlier commit of this
  version (`bdce308`) showed that. This is for a navigation the page started
  from a loaded page, and for an end with web error status 9, the status of
  every such end seen in the runs; with another status the overlay writes "the
  page did not load" and stays not loaded, as before (read from the code, not
  run). A `Navigate` of yours that ends without a document is a page that did
  not load, as before.
- **A `Navigate` of yours that the filter refuses** leaves the page showing,
  and your target is what it was before the call. When that is the page
  showing, since 1.16.0 it receives what waited since the call, `Retain` values
  set since then included; up to 1.15.0, by its code, it stayed waiting for
  another load. When its load finished while your call was pending, that is
  reported now: `PageLoaded` once, and `Retain` values and what waits are
  delivered. When the filter also refused, during your call, a redirect of a
  navigation that loaded page had started itself, the page stays loaded without
  a second `PageLoaded`. When the page you named before the call did not load
  and an earlier document is showing, that document gets none of this and what
  waits stays for the page you named. A page that stays after a redirect or a
  link took it elsewhere gets the answers it asked for; the rest of what waited
  is dropped. `about:srcdoc` is the exception (below). A refused call made
  while a navigation your loaded page started has not yet shown its document
  ends that navigation in the browser, and the page stays loaded (rows Q352-Q360
  of `quick-targets`, two runs). It then also gets the `Retain` values you set
  after its navigation started and before your call (row Q357a, two runs). One
  limit: made while a navigation of yours has
  started and not yet shown its document, the refused call ends that one as
  well. The page you named before the call is then not loaded and only the
  "blocked navigation to ..." line is written; name the page again (seen in five
  runs, and stated by rows Q361-Q363 in two further runs).
- **Your own `Navigate` to a URL that redirects that way** is a page that
  did not load, like any failed load: the warning "the page did not load
  (...)" names the URL you asked for (shortened, see
  [Addresses in log lines](#addresses-in-log-lines)), `IsPageLoaded` stays false and sends
  wait for a page that loads. The old page stays visible, but it is no
  longer your target, and its `Retain` values were dropped when your
  navigation started, as for every retarget.
- **`about:srcdoc` replaces your page although it is refused.** It is the
  one URL for which the refusal does not hold: the browser shows its own
  error page instead ("can't reach this page", titled `about:srcdoc`), and
  your page unloads. The overlay sees it when that navigation completes:
  `IsPageLoaded` turns false, the refusal is followed by the warning "the
  browser replaced the page with its error page for about:srcdoc ...", and
  sends and scripts wait as for a page that did not load. Your target stays:
  `Navigate` to the same URL or `LoadHtml` with the same markup shows your
  page again, and what waited reaches it along with your `Retain` values;
  naming another page is a retarget. Nothing is reloaded for you. A frame
  may load `about:srcdoc`; only the top level may not.
- **Up to 1.13.0** the overlay forgot its target when the filter refused a
  navigation the page started. The page stayed on screen and kept running,
  but `ExecuteScript` answered null and `Post` was dropped, both with "the
  page is not the mod's target document". A `LoadHtml` page's own messages
  were dropped as "dropped a message from about:blank.", and its reload was
  refused. A page of a virtual host lost `PageLoaded` and its `Retain`
  values on its next reload. Your next page was counted as a first page, so
  it received the `Retain` values meant for the page before it. A refused
  redirect of the page's own navigation also left `IsPageLoaded` false and
  a warning that the page did not load. A page sent to `about:srcdoc` left
  `IsPageLoaded` true although it was gone, and scripts and sends were
  dropped as "not the mod's target document".

### Addresses in log lines

Logs get passed around, so since 1.16.0 the library prints an address
shortened:

- A web address (`http`, `https`, `ws`, `wss`, `ftp`), and any other with `//`
  after its scheme: scheme, host, port and path in your spelling, a query as
  `?...`, no fragment, no user name and no password.
- A file in any spelling (a `file:` address, a drive path, a share path):
  `file:` and the last part of its path, without the folders or a computer name,
  or `file:` alone. The other spellings of a share and encoded separators are
  read the same way.
- A `data:` address: `a data: address`. An `about:` address: as it is.
- An address without `//`: its scheme only (`a javascript: address`), and only
  for `javascript`, `mailto`, `tel`, `sms`, `urn`, `view-source`, `filesystem`
  and the web schemes.
- A `blob:` address: `blob:` and the inner address by these rules, or
  `a blob: address` when the inner one starts with `blob:` again.
- What cannot be read with confidence: `an unreadable address`. That includes
  some correct but unusual addresses, such as `localhost:8080/page.html` without
  a scheme, or an address with user information and an `@` in its path.

Tabs and line breaks are dropped, and a result over 200 characters is cut and
ends in `...`. Only the printed text changes: what the library compares and
allows is the address as you wrote it. Up to 1.15.0 the address was printed as
it was, some lines cut to a length.

Since 1.16.0 a warning about a rejected option entry (a `UserScript.Origins`
entry, a `VirtualHosts` entry, a malformed `AcceptCertificates` authority) names
the entry by position and the reason. Text that could not be parsed is not
printed; a host or authority that passed the check is still printed. A
malformed move, resize or shape request of a page is not quoted either, except a
short word of lower-case letters and `-`. Error texts of the browser and the
page diagnostics are not shortened.

This shortens what a log shows; do not rely on it to keep a secret out. Known
and left: the path of a web address and the last part of a file path are printed
whatever they hold; an `about:` address is printed whole; and a user name or
password that the browser itself would read as a host or a path is printed as
the browser reads it. The scheme of an address with `//` is printed as written.
In a `file:` address only encoded separators are decoded: an encoded `#` or `?`
is printed with what follows it in the last part, and behind a device prefix
whose `?` or `.` is itself encoded a computer name can be printed. A page
addressed as `file:///.../index.html#/route` is shown as `file:` alone.

<a id="what-pages-share"></a>

## What window overlays' pages share

In-game overlays share one profile with the game's shop instead, see
[Differences to a window overlay](#differences-to-a-window-overlay).

All window overlays of the game use one browser profile, a folder the library
creates under `%LOCALAPPDATA%\WebOverlay\BrowserData` and never clears. What
follows is the consequence, measured where a row says so (`page-facts`):

- **Pages of one origin share `localStorage` and its events.** Two panels
  loaded from the same virtual host see each other's keys, and the second's
  write arrives in the first as a `storage` event (row 252). The origin of a
  page served from `VirtualHosts` is `https://<host>`, so two mods that pick the
  same host name share storage, and a mod's own overlays share it on purpose or
  by accident. Use a host name that is yours (`yourmod.assets`) and keys that
  say what they are. IndexedDB, cookies and the Cache API belong to the same
  profile and are not measured here. A page from `LoadHtml` has no storage
  at all (see [RECIPES.md](RECIPES.md#pages-with-real-files)).
- **The second browser has its own profile.** A window created while a HUD is up
  lives in it (see [Hide, parking and cost](#hide-parking-and-cost)), in a
  folder of its own beside the first. A page there does not see what a page in
  the first browser stored for the same origin, and neither hears the other's
  `storage` events (row 253). Which browser an overlay lands in depends on the
  order in which overlays - of any mod - were created, so a page that must
  find its storage again cannot count on it for a window. The library does not
  expose which one it got; keep a setting that matters in the mod's own config
  and hand it to the page.
- **The profile outlives the session.** The library never clears the folder, so
  what the browser keeps there stays for the next start, and so does a stale
  copy of a file if the browser decides to keep one. Whether storage survives a
  restart is how every Chromium profile behaves and was not run here as a
  restart; the cache half is below.

**Cache.** The library sets nothing about caching: no cache is cleared, none
is switched off. Measured (row 254): a script under a virtual host that was
rewritten on disk was read again on a reload of the same overlay and by a new
overlay of the same browser - 'v1', then 'v2', 'v2', as a script tag and as a
`fetch` - so within one session no stale copy of a virtual host's file was
seen. Whether one can appear after a restart, or for a page the browser
loads from a real server (a proxy, a `Navigate` to `http`), follows the
server's own caching headers and was not measured. A mod that ships an update
and cannot afford a stale script puts the version in the asset URL
(`app.js?v=1.4.0`, or a file name that changes), which costs nothing and
needs no knowledge of how the browser caches.

## Script dialogs

The library turns the browser's own script dialogs off
(`AreDefaultScriptDialogsEnabled` false - a dialog the page opened would freeze
the page's UI) and registers no handler for them, so the page is answered as if
the player had dismissed them. Measured in a panel and in an interactive HUD
(rows 239-242, `script-dialogs`, no input of any kind):

| The page calls | It gets | Takes |
|---|---|---|
| `alert(text)` | `undefined`, at once | 1-2 ms |
| `confirm(text)` | `false` | 1-17 ms |
| `prompt(text, default)` | `null`, not the default | 0-1 ms |
| `beforeunload` handler that asks to stay | ignored: the navigation proceeds | - |

The page runs on afterwards and the overlay keeps answering. No warning is
logged (row 242; other log levels and the mod's events were not
counted), so a page that relies on a `confirm` to guard a
destructive step has no guard here: it must ask in its own markup. The
`beforeunload` row ran without user activation, which is the condition under
which the browser itself ignores such a handler; what one does after a real
click is not measured. A page that needs a dialog draws one in the page - in a
HUD the page is not where the keyboard is, so the dialog must work with the
mouse.

## Downloads

Downloads are refused unless `AllowDownloads` is set; the browser's own bar never
appears. A navigation of your page's own that turns into a blocked download
[leaves a window overlay loaded](#when-the-page-navigates-by-itself). Every blocked download that reaches the library is a warning of its own
naming the URL (shortened, see [Addresses in log lines](#addresses-in-log-lines)), and the library collapses nothing and remembers nothing: a
second overlay, or the mod loading the page again, logs the same URL again
(rows 255-257). Three scripted clicks on the same `data:` link in one loaded
page produced one line; other URLs and other triggers were not measured, so do
not count on the log staying short. The same holds over an interactive HUD, whose page is unharmed by the
refusal. What a real click on a download link does, and what the browser shows
with `AllowDownloads = true` over a HUD, is not measured. A download is not the
file dialog of `<input type="file">`: that one is in
[Popups, file inputs and DevTools](#popups-file-inputs-and-devtools-in-an-interactive-hud).

## In-game overlays on SPT 5.0

Arrived in 1.16.0, in the build for SPT 5.0 only. An in-game overlay shows a
page that is rendered by the browser the game ships (the one behind the game's
own shop) and drawn by the game itself: over the game's picture, or on an
object of your own. There is no window. It is an addition: it does not change
how a window overlay works, the build for SPT 4.1 has none of the types below,
and no browser of the game is started and nothing is drawn with it unless a mod
calls `InGameOverlays.Create`.

What you get back is an `IInGameOverlay`, which is an `IWebOverlay`:
`Navigate`, `LoadHtml`, `Show`, `Hide`, `Toggle`, channels and requests,
`ExecuteScript`, `UserScripts`, the events, and the page's own
`window.overlay`. Not all of them behave as they do in a window; read
[Differences to a window overlay](#differences-to-a-window-overlay) before
you choose.

The library ships no part of that browser; it uses what is in the game
folder. Whether a mod may use the game's browser this way is a question of
that component's licence terms, which the mod author has to judge; the library
makes no statement about it.

### Window overlay or in-game overlay

| You want | Take |
|---|---|
| The page to be part of the game's picture | An in-game overlay. It needs no window over the game and was run in exclusive fullscreen (below). By the way it is drawn, recordings or streams of the game are what it is for too; that was not tried. |
| The page on an object in the game world, or inside an interface of your own | An in-game overlay with `InGameSurface.Detached`. |
| The same mod for SPT 4.1 and 5.0 | A window overlay. The 4.1 build has none of the in-game types, so code that names them does not compile there: keep it in a file only your 5.0 project compiles, or inside `#if` with a symbol your 5.0 project defines. |
| `VirtualHosts`, `AcceptCertificates`, DevTools, downloads, or a browser profile apart from the game's | A window overlay. |
| A window the player moves and resizes, or a see-through HUD that takes clicks | A window overlay. |
| A navigation you did not allow to be stopped before it happens | A window overlay. |
| A remote `https` page whose certificate is checked | A window overlay. |

A mod can use both kinds. The in-game engine does not use the WebView2 runtime
that window overlays need (read from the code). Window overlays next to in-game
overlays were run: in one session a click-through HUD and a framed panel were on
screen together with in-game ones, and after they were closed an in-game panel
took a real click; in a later one a window panel was shown in front of an
in-game screen on a quad. By the way they are drawn, a window overlay lies over every in-game
overlay, whatever its `Order`. What input, close keys and the cursor do while
both kinds are up was not run.

**Exclusive fullscreen.** A window overlay cannot be shown there, so for
players who use that mode take the in-game engine. It was run there on one
machine (Direct3D 11, one display of 1920x1080 at 60 Hz), in three sessions:

- A HUD that existed when the mode was switched on in the game's settings
  stayed visible and kept being fed.
- In the menu a panel passed the test plugin's self-test (23 of 23 checks),
  took a real click at the right page coordinate, typed text and the wheel,
  and Escape closed it.
- In that mode the resolution was changed to 2560x1440 and to 1280x720, and
  the HUD followed.
- After Alt+Tab away and back, HUD and panel were alive, the HUD was fed, the
  panel still had input and the textures were the same objects.
- In a Factory raid a HUD and a detached quad were visible (at 2560x1440 the
  quad was softened in places by the game's post-processing), and a shown
  panel took a real click and closed on Escape.
- The game's shop, open when the mode was switched on by the test plugin,
  stayed and took a click on a category, with a HUD drawn over it.

The self-test has grown since that run: in a later session, not in exclusive
fullscreen, it passed 38 of 38 checks on a panel, 33 of 33 on a HUD and 33 of
33 on a detached overlay.

### Moving a window overlay in-game

Nothing has to move: window overlays keep working, and there is no global
switch. A mod can use both kinds, for example an in-game HUD and a window the
player places himself. Choose per page with the table above, then check:

- **Dependency.** Build for SPT 5.0 (`net10.0`), reference
  `Anvil-WebOverlay.dll` with `<Private>false</Private>`, and with a hard
  dependency require `[BepInDependency("com.anvil.weboverlay", ">=1.16.0")]`.
  The calls below need no package beyond those of the
  [5.0 quickstart](../README.md#quickstart-for-spt-50).
- **Creation.** `WebOverlays.Create(title, options)` becomes
  `InGameOverlays.Create(title, options)`. The field can stay an
  `IWebOverlay`; `IInGameOverlay` is needed only for what it adds (see
  [IInGameOverlay](#iingameoverlay)). Ask `InGameOverlays.IsAvailable` for this
  path; the display mode check (`WebOverlayPlugin.IsDisplayModeSupported`)
  belongs to the window path.
- **Page source.** `LoadHtml` can stay while the page fits in 1,400,000
  characters. For files, put everything into one page or serve the folder from
  a local server of your own. `VirtualHosts` and `AcceptCertificates` make the
  overlay fail, and `file:` addresses are refused. List in `AllowedOrigins` at
  `Create` every origin whose user scripts need `window.overlay`.
- **Data and trust.** The browser profile is the game's, shared with its shop,
  so do not expect the cookies or `localStorage` of a window overlay to come
  with you. Certificates are not checked for this browser, and a navigation
  cannot be stopped before it happens. Prefer local pages of your own, load
  nothing from another machine, and do not add an origin to `AllowedOrigins` as
  a replacement for a trust check you had before.
- **Threads.** A window overlay raises events on the library's thread by
  default, an in-game overlay on the game's main thread. Move blocking file and
  network work out of handlers. With `Manual`, keep calling `PumpEvents()`.
  Handlers shared by both kinds can set `DispatchOnMainThread = true`.
- **Input and layout.** There is no frame or title bar. `RememberBounds`,
  `PersistenceKey`, `FreeCursorWhileShown`, the click-through options and
  `SetClickThrough` do nothing, `SetShape` cuts nothing out, and the page's
  `beginMove()` and `beginResize()` answer `'refused'`. A `Transparent` overlay
  takes no input, `Interactive` or not. `SetBounds` of a panel counts picture
  pixels from the top left. `KeyPressed` is never raised: poll your hotkey in
  Unity, list it as a close key too, and mind that the player may be typing.
  With an overlay on an object, ask `PanelCovers` before a press or a wheel
  step, end what you began with `PointerUp`, and handle `TextureChanged` and
  the life of your material.
- **Lifetime.** Handle a null handle, `Failed`, and `ChannelsFailed` if the
  page exchanges messages. Subscribe before `LoadHtml` or `Navigate`. The page
  is there at `PageLoaded` or after a handshake of your own. When you name
  several pages in a row, send an action only after the page it is meant for
  has answered. `Dispose` raises nothing here, so restore your own state where
  you call it.
- **Before you release.** Try a normal start, the engine not available,
  exclusive fullscreen, Escape, hiding and showing after a while, changing
  pages, loading the same page again and closing while it loads. With an
  optional dependency, also without the library and with 1.15.0.

The full list is in
[Differences to a window overlay](#differences-to-a-window-overlay).

**Addresses that change.** If your mod takes addresses from a setting or a
server, decide which kinds are allowed before you move. A later `Navigate` that
the in-game engine refuses only logs a warning and the old page stays, so do
not record the new address as shown until `PageLoaded` or your page confirms it.

**Choosing at run time.** For a local page that does not need a window, with a
hard dependency. The handle is hidden on purpose: subscribe, load, then `Show`
if the player still wants it, and add your hotkey to `CloseKeys`. On a later
`Failed` or `ChannelsFailed`, dispose that handle and create once more with
`tryInGame` false; if that fails too, use your own interface.
[`examples/spt50/InGamePlugin.cs`](../examples/spt50/InGamePlugin.cs) does the
choice and the fallback as a whole plugin.

<!-- migration50-factory:begin -->
```csharp
using System;
using WebOverlay;

internal static class PanelFactory
{
    // For a local, self-contained page that does not need a window.
    public static IWebOverlay Create(bool tryInGame, Action<string> unavailable)
    {
        var options = new OverlayOptions
        {
            Width = 720,
            Height = 460,
            StartHidden = true,
            DispatchOnMainThread = true,
        };
        if (tryInGame && InGameOverlays.IsAvailable)
        {
            var panel = InGameOverlays.Create("My panel", options);
            if (panel != null)
                return panel;
        }
        if (WebOverlayPlugin.IsDisplayModeSupported && WebOverlays.IsAvailable)
        {
            options.FreeCursorWhileShown = true;
            options.ClickThroughWhenUnfocused = true;
            var window = WebOverlays.Create("My panel", options);
            if (window != null)
                return window;
        }
        unavailable("No overlay can be shown; use the mod's own interface.");
        return null;
    }
}
```
<!-- migration50-factory:end -->

With an optional dependency do not copy this class: it names library types
outside a gate. See
[In-game overlays behind the gate](SOFT-DEPENDENCY.md#in-game-overlays-behind-the-gate).

### Creating one

`InGameOverlays` (static):

| Member | Meaning |
|---|---|
| `IsAvailable` | Whether an in-game overlay can be created right now: false before the library has started, while the game quits, when the game's browser is not there, and after the library has given up on that browser until the game is restarted. Asking does not start the browser, and true does not show that the browser will start. |
| `PanelCovers(Vector2 screenPoint)` | Whether an in-game panel that takes the pointer, of any mod, covers that point of the screen; see [IInGameOverlay](#iingameoverlay). Main thread only. |
| `Create(title, options = null, inGame = null)` | A new `IInGameOverlay`, or null. Any thread. Returns at once; the browser starts over the next frames, and `Ready`, `PageLoaded` or `Failed` say how it went. A plugin's `Load` is not too early: in one run a HUD created there was ready at the thirteenth frame, and the game's shop worked afterwards. |

`options` is the same `OverlayOptions` a window takes; `inGame` is an
`InGameOptions`. `Create` returns null when `IsAvailable` is false, with one
exception: after the library has given up on the game's browser for the
session, it returns a handle that raises `Failed` with `EnvironmentFailed` and
a message that says the game has to be restarted. So on `Failed`, log
`Failure` and `FailureMessage`, `Dispose()`, and fall back; and dispose in
your driver's `OnDestroy`. Require the version with
`[BepInDependency("com.anvil.weboverlay", ">=1.16.0")]`; a mod with a soft
dependency reads
[In-game overlays behind the gate](SOFT-DEPENDENCY.md#in-game-overlays-behind-the-gate)
first. The project is set up as for any 5.0 mod, see
[Quickstart for SPT 5.0](../README.md#quickstart-for-spt-50).

The samples show only the calls. A 5.0 plugin gets no Unity messages itself,
so call them from a driver component of your own, as
[`examples/spt50/InGamePlugin.cs`](../examples/spt50/InGamePlugin.cs) does;
that file is a whole plugin with a window as the fallback. Its panel was run in
the game once: the hotkey opened and closed it, the button got its answer and
Escape closed it. That run was made before the file got its `ChannelsFailed`
fallback and the handling that gives an object its own material back; those, its
window fallback and its outlines for the other two shapes were only compiled.

**A panel on a hotkey.** It takes keyboard and mouse while it is shown.

<!-- api50-panel:begin -->
```csharp
private IInGameOverlay panel;

// From your driver's Update.
private void UpdatePanel()
{
    if (!Input.GetKeyDown(KeyCode.F9))
        return;
    if (panel != null)
    {
        panel.Toggle();
        return;
    }
    if (!InGameOverlays.IsAvailable)
        return; // or open a window with WebOverlays.Create

    var created = InGameOverlays.Create("My panel", new OverlayOptions
    {
        Width = 900,
        Height = 600,
        CloseKeys = new[] { 0x1B, WebOverlayPlugin.VirtualKey(KeyCode.F9) },
    });
    if (created == null)
        return;
    created.Failed += () =>
    {
        Log.LogWarning("panel failed (" + created.Failure + "): " + created.FailureMessage);
        created.Dispose();
        if (ReferenceEquals(panel, created))
            panel = null;
    };
    created.LoadHtml("<!doctype html><body style='background:#10110d;color:#d0cdbd'>"
        + "<h1>Hello</h1><input placeholder='type here'></body>");
    panel = created;
}
```
<!-- api50-panel:end -->

**A HUD.** `Transparent` on the screen covers the whole picture and never takes
input.

<!-- api50-hud:begin -->
```csharp
private IInGameOverlay hud;

private void OpenHud()
{
    if (hud != null)
        return; // one overlay only
    hud = InGameOverlays.Create("My HUD", new OverlayOptions { Transparent = true });
    if (hud == null)
        return;
    var created = hud;
    created.Failed += () =>
    {
        Log.LogWarning("HUD failed (" + created.Failure + "): " + created.FailureMessage);
        created.Dispose();
        if (ReferenceEquals(hud, created))
            hud = null;
    };
    // The page below uses overlay.on, so it is no use without the channels.
    created.ChannelsFailed += () =>
    {
        Log.LogWarning("HUD has no page channels");
        created.Dispose();
        if (ReferenceEquals(hud, created))
            hud = null;
    };
    hud.LoadHtml("<!doctype html><body style='margin:0;background:transparent;color:#fff'>"
        + "<div id='n' style='position:absolute;top:24px;right:24px'></div>"
        + "<script>overlay.on('ammo', function (v) {"
        + " document.getElementById('n').textContent = v; });</script></body>");
    hud.Post("ammo", "30", PostOptions.LatestOnly);
}
```
<!-- api50-hud:end -->

An overlay on the screen belongs to no scene. In one run a HUD and a panel that
were created in the main menu were used in a Factory raid without being created
again, and in another a panel that was open when the raid ended stayed on the
raid end screen. So one `Create` is enough for a session, and a HUD is then
over everything the game shows, its menus included: show and hide it yourself.
[What a HUD has to decide for itself](RECIPES.md#what-a-hud-has-to-decide-for-itself)
is written for window HUDs; what it says about when a HUD should be seen holds
here too, what it says about the window does not.

**A detached overlay on an object of your own.** The library draws nothing.
You put the picture on the object, tell the page where the pointer is, and say
when the overlay has input. A panel drawn over your object gets the same click,
so the sample starts no press and sends no wheel while
`InGameOverlays.PanelCovers` returns true for the mouse position.

<!-- api50-detached:begin -->
```csharp
private IInGameOverlay page;
private GameObject quad;
private Material material;
private bool pressed;
private float lastX, lastY;

private void OpenPage()
{
    if (page != null)
    {
        Dress(); // one overlay only; this also rebuilds an object a scene change took
        return;
    }
    page = InGameOverlays.Create("My screen",
        new OverlayOptions
        {
            Width = 1280,
            Height = 720,
            CloseKeys = new[] { 0x1B, WebOverlayPlugin.VirtualKey(KeyCode.F10) },
        },
        new InGameOptions { Surface = InGameSurface.Detached });
    if (page == null)
        return;
    page.Ready += Dress;
    page.TextureChanged += Dress;
    page.Failed += () =>
    {
        Log.LogWarning("screen failed: " + page?.FailureMessage);
        ClosePage();
    };
    page.LoadHtml("<!doctype html><body style='background:#10110d;color:#d0cdbd'>"
        + "<input placeholder='type here'></body>");
}

// Ready and TextureChanged arrive on the main thread, where CreateMaterial
// works.
private void Dress()
{
    Camera camera = Camera.main;
    if (camera == null)
        return; // open it where there is a world to put it in
    Material next = page?.CreateMaterial();
    if (next == null)
        return;
    if (quad == null)
    {
        quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
        // It must not push the player or catch the game's rays.
        UnityEngine.Object.Destroy(quad.GetComponent<Collider>());
        Transform view = camera.transform;
        quad.transform.position = view.position + view.forward;
        quad.transform.rotation = view.rotation;
        quad.transform.localScale = new Vector3(0.8f, 0.45f, 1f);
    }
    quad.GetComponent<Renderer>().sharedMaterial = next;
    if (material != null)
        UnityEngine.Object.Destroy(material);
    material = next;
}

// From your driver's Update.
private void UpdatePage()
{
    Camera camera = Camera.main;
    if (page == null)
        return;
    if (quad == null || camera == null)
    {
        // The object or the camera is gone: release the button and give the
        // game its controls back. OpenPage builds the object again.
        if (pressed)
        {
            pressed = false;
            page.PointerUp(lastX, lastY, 0);
        }
        if (page.HasInput)
            page.SetInput(false);
        return;
    }
    if (Input.GetKeyDown(KeyCode.F10))
        page.SetInput(!page.HasInput);
    if (!page.HasInput)
    {
        // The input went away while the button was down: release it.
        if (pressed)
        {
            pressed = false;
            page.PointerUp(lastX, lastY, 0);
        }
        return;
    }

    // Where the mouse ray meets the quad's plane, in the quad's own space.
    Vector3 mouse = Input.mousePosition;
    Ray ray = camera.ViewportPointToRay(
        new Vector3(mouse.x / Screen.width, mouse.y / Screen.height, 0f));
    var plane = new Plane(quad.transform.forward, quad.transform.position);
    bool inside = false;
    if (plane.Raycast(ray, out float distance))
    {
        Vector3 hit = quad.transform.InverseTransformPoint(ray.GetPoint(distance));
        // The page counts 0 to 1 from its top left corner.
        float x = hit.x + 0.5f;
        float y = 0.5f - hit.y;
        inside = x >= 0f && x <= 1f && y >= 0f && y <= 1f;
        if (inside)
        {
            lastX = x;
            lastY = y;
        }
    }
    if (inside)
    {
        page.PointerMove(lastX, lastY);
        // A panel drawn over the quad gets the same click: start no press and
        // send no wheel there.
        bool covered = InGameOverlays.PanelCovers(new Vector2(mouse.x, mouse.y));
        if (!covered && Input.GetMouseButtonDown(0))
        {
            pressed = true;
            page.PointerDown(lastX, lastY, 0);
        }
        float wheel = Input.mouseScrollDelta.y;
        if (!covered && wheel != 0f)
            page.Scroll(lastX, lastY, 0f, -wheel * 100f);
    }
    // A press that began on the page is released there, also when the mouse
    // has left it since.
    if (pressed && !Input.GetMouseButton(0))
    {
        pressed = false;
        page.PointerUp(lastX, lastY, 0);
    }
}

private void ClosePage()
{
    page?.Dispose();
    page = null;
    pressed = false;
    if (quad != null)
        UnityEngine.Object.Destroy(quad);
    if (material != null)
        UnityEngine.Object.Destroy(material);
    quad = null;
    material = null;
}
```
<!-- api50-detached:end -->

The samples compile against the library; they were not run as written. What
was seen with a quad in the world in a raid:

- With the material from `CreateMaterial()` the page was upright and readable.
  The quad is part of the scene: the player's weapon was drawn in front of it,
  and the game's own image effects lay over it (its blur over part of it).
- The test plugin found the pointer on the quad itself and called
  `PointerMove`, `PointerDown`, `PointerUp` and `Scroll`: the click and the
  wheel steps arrived in the page where they were aimed.
- A transparent page was see-through (seen with a probe before the library's
  code was written, as are the next two points).
- A ray from the camera's position hit the player's own collider first. A mod
  that finds the pointer with `Physics.Raycast` has to leave that collider out;
  the sample above asks no collider.
- On a canvas in the menu, the browser's texture drawn with Unity's default
  texture coordinates came out upside down, and a `RawImage` with `uvRect` =
  `(0, 1, 1, -1)` showed it upright but darker than the page's colours. How the
  colours of `CreateMaterial()` come out on an interface of your own was not
  tried.

A scene change takes your object with it (and whatever hangs under the camera);
a mod that keeps the overlay across one builds the object again. The overlay
itself lives on, and if it had input at that moment it still has it (read from
the code, not run): give the input back as the sample does, or dispose the
overlay.

### InGameOptions and InGameSurface

Both arrived in 1.16.0.

| `InGameOptions` | Default | Meaning |
|---|---|---|
| `Surface` | `InGameSurface.Screen` | Where the picture goes, see the next table. |
| `TakeInputWhenShown` | true | A panel takes keyboard and mouse when it is shown and gives them back when it is hidden. With false that is left to `SetInput`. No effect on a HUD or a detached overlay. |
| `Order` | 0 | The place among the in-game overlays on the screen: a higher number is drawn over a lower one. Within one number HUDs are below panels, otherwise the later created is over the earlier, and a panel that takes input or is clicked moves in front of the other panels with the same number. |

| Surface | Who draws | Page size | Input |
|---|---|---|---|
| `InGameSurface.Screen`, `Transparent` false: a **panel** | The library, over the game's picture, centred unless `SetBounds` places it | `Width` x `Height`; 0 means 80% of the picture's width and 85% of its height, following the picture | With `TakeInputWhenShown` or `SetInput` |
| `InGameSurface.Screen`, `Transparent` true: a **HUD** | The library, over the whole picture | The game's picture; `Width`, `Height` and `SetBounds` do nothing | Never |
| `InGameSurface.Detached` | Nobody but you: `Texture` or `CreateMaterial()` | `Width` x `Height`; 0 means 1280 and 720 | With `SetInput` only |

Sizes are kept between 16 and 4096 pixels. There is no frame and no title bar
in any of them.

**Where a panel is.** For a panel, `SetBounds` x and y are pixels of the game
picture, counted from its top left, not desktop coordinates. The library keeps
the place you asked for and works out the real one from it, at creation, at
`SetBounds` and after every change of the picture's size. A panel that fits the
picture is kept wholly on it. One that is larger than the picture in one
direction covers the picture in that direction, and what does not fit is cut
off. A panel that had to move returns towards the asked place when the picture
grows, as far as it fits. A place you never gave stays centred. A width or
height you never gave (neither in `OverlayOptions` nor with `SetBounds`) is 80%
of the picture's width or 85% of its height and follows the picture; a size you
gave is in pixels and is not scaled with the picture. A page pixel is a picture
pixel: the game's interface scale is not applied (read from the code), so what
reads well at 1920x1080 is small at 4K. The largest picture that was run is
2560x1440; the library asks for a page of at most 4096 pixels a side, and a HUD
on a wider picture was not run.

Seen in the game: a panel with no size and no place was 1536x918, centred, at
1920x1080, and 1024x612, centred, after the picture changed to 1280x720. A
900x600 panel sent to x 2000, y 100 on a 1280x720 picture was drawn at 380,100,
and at 1020,100 after the picture went back to 1920x1080. A centred 900x600
panel at 1280x720 in exclusive fullscreen was drawn at 190,60.

### IInGameOverlay

It is an `IWebOverlay` and adds these, all since 1.16.0:

| Member | Meaning |
|---|---|
| `Texture` | The page's picture, a `Texture2D`; null until `Ready`, and after a failure or `Dispose`. The library owns it: do not destroy it. Main thread only. |
| `CreateMaterial()` | A new material that shows the page the right way up; null until `Ready`. You own it and destroy it. Main thread only. |
| `TextureChanged` | The texture object was replaced, which a change of size can do; a material made before keeps the old one. In the one resize that was looked at the object stayed, and the event was not raised in a session with changes of the HUD's size, a renderer crash and a raid. Handle it all the same. |
| `HasInput` | Whether this overlay holds keyboard and mouse right now. |
| `SetInput(on)` | Take them or give them back. No effect on a HUD. While the overlay is hidden or not ready the wish is kept and applies once it shows; `Hide`, a failure and a close key take the wish back. |
| `InputChanged` | `HasInput` changed, with the new value. Not raised by `Dispose`. |
| `PointerMove(x, y)` | Where the pointer is. `x` and `y` run from 0 to 1 over the page, origin top left. |
| `PointerDown(x, y, button)`, `PointerUp(x, y, button)` | Button 0 is the left one, 1 the right one, 2 the middle one. |
| `Scroll(x, y, deltaX, deltaY)` | The wheel at that point. Deltas in page pixels, positive `deltaY` scrolls down. Only the vertical axis was measured: three calls of 120 scrolled a list by 360 pixels in one run. |
| `SendKey(key)` | One key press: a single character, or a name as `KeyboardEvent.key` has it (`Enter`, `Backspace`, `Tab`, `ArrowLeft`). For keys the mod makes up itself; typed keys arrive without it. In one run `"a"` typed `a`, `"B"` typed a capital `B` while the page's key event reported `b`, and `"Backspace"` removed a character. |

The pointer members and `SendKey` are meant for detached overlays. On the
screen the library feeds mouse and keyboard itself. They do not ask whether the
overlay has input: a pointer call reaches the page of any overlay that is
`Ready` (read from the code).

**A panel over your object.** A mod that feeds the pointer of a detached overlay
itself should start no press and send no wheel while
`InGameOverlays.PanelCovers(Input.mousePosition)` returns true: a panel drawn
there gets the same click. The point is in the pixels `Input.mousePosition`
gives, origin bottom left. Only panels that take the pointer count: not HUDs,
not hidden or parked panels, not panels without input, and not a panel that was
just shown and has not appeared yet. Call it on the game's main thread; on any
other thread, and before the in-game engine has started, it returns false. The
test plugin's self-test asked it in the game at a panel of 600 x 400 (true at
the centre and just inside each edge, false just outside each edge and after
`Hide`). It was not run with real pointer input, nor with a picture size that
differs from the window's. In the frames before a panel appears, one that has
taken input already holds the game's interface back from clicks, but that does
not stop your own `Input` reads: `PanelCovers` is still false there, so a feed
like the one above passes a click on to your object (read from the code).

### Threading and events

- `Texture` and `CreateMaterial()` are for the game's main thread. Off it they
  return null, with one warning.
- Every other member may be called from any thread and returns at once. The
  work is done later on the game's main thread, never inside the call: do not
  expect `IsVisible` or `HasInput` to have changed when `Show()` or
  `SetInput(true)` returns. Use `VisibilityChanged`, `InputChanged` or
  `Show(completed)`.
- Events arrive on the game's main thread, so a handler may touch Unity
  objects. That holds for the default `OverlayThread` as well as for
  `MainThread`; `DispatchOnMainThread` changes nothing here. With `Manual` they
  wait for your `PumpEvents()`. A `Ready` or `Failed` subscribed after the fact
  arrives later in the same way, never inside the `+=`.
- With `Manual`, one run saw no event for 11 seconds while the overlay's state
  already said the page was loaded; one `PumpEvents()` call then delivered
  `VisibilityChanged`, `Ready`, `PageLoaded` and the queued channel messages,
  in that order, inside the call.
- `PumpEvents()` delivers the answers that waited when it began; an answer that
  arrives while it runs comes with the next call. After `QueueRefused`, retry
  in a later frame, not from inside the callback: a refusal can be answered at
  once.
- `OnRequest` handlers and the answers of `Request`, `ExecuteScript` and
  `Show(completed)` arrive on the game's main thread too, also under the
  default dispatch (with `Manual` they wait for `PumpEvents()`). A handler
  written for a window overlay that reads a file would hold up the game's frame
  here.
- Such a handler runs inside the library's frame, so keep it short.
- The command queue is the in-game engine's own, apart from the window
  overlays': 1,024 waiting commands per overlay, 4,096 in all. Past that a
  command is dropped with a warning, and `TryPost` answers false. `Hide()`,
  `Dispose()`, `SetInput(false)`, `PointerUp` and answers are not refused.
  Answers are not counted against these limits, the `null` for a refused request
  or script included. Do not ask again from inside such a `null`; try again in a
  later frame and send less.

### Input

A HUD never takes input. A panel takes it when shown (`TakeInputWhenShown`) or
through `SetInput`; a detached overlay only through `SetInput`. It has it while
the wish is set, the overlay is ready and visible, and, for a panel, no shape
without area parks it.

- **While any in-game overlay has input** the game's own controls are held back
  (commands that end something already begun still go through), the cursor is
  free, and clicks beside a panel do not reach the game's interface: an
  invisible layer over the whole picture takes them. Measured in the menu, in a
  raid and on the raid end screen. The layer is there from the moment an overlay
  takes input, also for a panel that has not appeared yet.
- **Unity's `Input` is not held back.** Your plugin, and every other plugin that
  polls keys, still sees what is typed into the page. That is why a mod's
  hotkey works while its panel is open, and why a hotkey that is a letter
  would fire while the player types.
- **A panel without input** takes neither clicks nor keys: the mouse goes to
  what is under it, and its close keys do nothing (the case in the last point
  of this list is different).
- **Close keys** (`CloseKeys`, Escape by default) act while the overlay is the
  top holder of input. They hide a panel; on a detached overlay they only give
  the input back. The game did not see that key press in the test: the
  inventory did not open and the menu stayed. A key that types a character (a
  letter, digit, space, punctuation) counts only with Ctrl or Alt held, and not
  while AltGr is held, so typing does not close the page. Any other key counts
  by itself. If none of your close keys can count on its own, Escape is added,
  with a warning. An empty or null list gets Escape too, with a warning of its
  own, because an overlay with input holds the game's controls; a window
  overlay honours an empty list. Seen with an empty list: the warning when the
  overlay first took input, and Escape closed it.
- **A hotkey that is also a close key.** A `Show`, `Toggle` or `SetInput(true)`
  made in the frame in which that key closed the overlay is ignored (a
  `Show(completed)` answers `Superseded`), so one press closes and the next
  opens. Seen with F7 and `Toggle`. Listing the hotkey is also worth it because
  the game gets its controls back only after the close keys have been let go,
  or after two seconds.
- **Several overlays with input** form a stack. Typing goes to the top one, a
  click on a lower panel makes it the top, and a close key acts on the top
  only. When the top one closes, the next gets the keyboard once no key is held
  any more (it waits two seconds at most). A click does not lift a panel over
  one with a higher `Order`, although the typing then goes to the clicked one.
- **A detached overlay with input** gets the keyboard through the browser's own
  keyboard listener; the pointer is yours to feed. If the input goes away while
  a mouse button is down on the page, send the `PointerUp` yourself, as the
  sample does. The invisible layer (canvas
  sorting order 29000) also covers an interface of your own below that order:
  give a canvas that must stay clickable a higher one.
- **The wheel over a panel**: one notch scrolled 104 page pixels. A drag
  reaches the page and does not scroll it.
- **The game window losing focus** is not told to the page. In one run with
  Alt+Tab (task switcher open) it got no `blur`, `document.hasFocus()` stayed
  true and `document.visibilityState` stayed `visible`. A key that is down at
  that moment gets no `keyup`: with Alt+Tab in exclusive fullscreen the page
  saw `keydown` for Control and Alt and no `keyup`. Do not rely on `keyup` to
  end a held action. Before the first click in a panel `hasFocus()` was false.
- **When the game's controls cannot be held back** (a game update changed what
  the library uses), the panel is shown, takes no input, and its close keys
  still hide it, with a warning. This was not provoked in the game.

### Differences to a window overlay

**Options that have no meaning here** and are accepted and ignored: `Frame`,
`MinWidth`, `MinHeight`, `ContextMenu`, `RememberBounds`, `PersistenceKey`,
`FreeCursorWhileShown`, `ClickThroughWhenUnfocused`,
`ClickThroughWhileGameHoldsMouse` and `RecoverStuckCursor`. `DevTools` is
ignored with one Info line; `AllowDownloads` and `Interactive` are ignored with
a warning each (the engine asks the browser to refuse downloads in any case, see below, and a HUD
never takes input, so use a panel for a page the player clicks).

**Options that make the overlay fail:** `VirtualHosts` (`Failed` with
`VirtualHostFailed`; serve the files from a local server, use `LoadHtml`, or
use a window overlay) and `AcceptCertificates` (`Failed` with
`AcceptCertificatesInvalid`). Both failures were seen in the game.

**A page with files of its own.** Without `VirtualHosts` there are two ways.
Put everything into the one string for `LoadHtml`: styles and scripts inline,
images as `data:` addresses, at most 1,400,000 characters in all; such a page
is not a secure context. Or serve the folder yourself from `http://127.0.0.1`
on a port of your own and `Navigate` there; the library's test plugin serves
its test page that way, two fixed answers from a small listener on its own
thread, not a folder. `Navigate` takes only `http` and `https` addresses, so a
`file:` address is refused with a warning.

**Options that work:** `Width`, `Height`, `Transparent`, `Opacity` (0.15 to 1,
for overlays on the screen; 0.5 on a panel was seen half see-through, and on a
detached overlay the material is yours), `StartHidden`, `CloseKeys`,
`AllowedOrigins`, `UserScripts`, `InjectTheme` (the page read the theme's
colour in the game), `Dispatch`. `Transparent` on the screen always makes a
HUD: there is no see-through panel.

**Members without effect or with less of it:**

- `OpenDevTools()` does nothing but one Info line, `SetClickThrough` does
  nothing, and `KeyPressed` is never raised.
- `SetShape` does not cut anything out. Only a shape without any area acts: it
  takes a panel or HUD off the screen (and a panel gives its input back until
  the shape has area again; such an overlay takes no pointer). Another shape
  is ignored with one Info line.
- The page's `overlay.beginMove()` and `beginResize()` answer `'refused'`, with
  one warning (seen in the game). The answer goes to the document that asked,
  also when it is not your target. Place a panel with `SetBounds`.
- `SetBounds` places and sizes a panel, sizes the page of a detached overlay
  and does nothing to a HUD. For a panel x and y are pixels of the game picture
  and a panel that fits is kept wholly on it (see
  [InGameOptions and InGameSurface](#ingameoptions-and-ingamesurface)). It holds for the life of the overlay and is not
  saved for the next game session.
- `Dispose()` raises nothing: no `Closed`, `VisibilityChanged` or
  `InputChanged`, where a window overlay raises `Closed` and
  `VisibilityChanged(false)` for a visible overlay under the default dispatch.
  Requests, script results and visibility answers that are still owed are
  given.
- A handle disposed before the library has run its queued creation starts no
  browser. That run is on the game's main thread and can come later in the same
  frame as `Create`; after it, `Dispose` closes the browser that was started (one
  still starting is closed when its start-up is over). The callback of a
  `Show(completed)` made on a handle that was disposed at once answers
  `Disposed` (seen in the game, after other overlays had already been created in
  that process).

**When the page channels fail.** `ChannelsFailed` is raised when the game's
browser does not take the library's page script, or when that script does not
report in. Pages then have neither `window.overlay` nor the raw bridge
(`window.chrome.webview`); `ExecuteScript` and the picture still work. That
differs from a window, where raw `Post` and `MessageReceived` keep working. A
user script that the browser does not take only logs a warning. If your page
needs channels, fall back on `ChannelsFailed` as you do on `Failed`, as the
template does. None of this was provoked in the game.

**There is no** DevTools and no popup: a page that asks for a new window gets
none, with one warning.

**Dialogs.** In one run `alert` returned at once, `confirm` returned false,
`prompt` returned null and nothing was shown. A click on a file input gave the
page the input's `cancel` event, and no file dialog appeared.

**Downloads.** The engine asks the game's browser to refuse every download. The
browser's own download switch was not enough: with it alone, a link with a
`download` attribute wrote a file into the Windows user's Downloads folder.
With the additional order, five tries in one session with an earlier build of
the engine wrote no file: links with a `download` attribute to a `data:` address (from a
panel and from a HUD), to a `blob:` address and to the page's own local `https`
address, and a frame sent to a `data:` address (that last one was never seen
writing a file without the order). A download started by a server's answer was
run with a local test server: after a click on a link to an attachment the
server served it, no file was written and the page kept `window.overlay`; a
`Navigate` straight to the attachment wrote no file either and ended as a load
that did not start (see below). Both times the Downloads folder's modification
time changed although no file remained, so the browser appears to create
something there and remove it. Not measured: whether the order also reaches the
game's own shop pages while an in-game overlay lives (the shop opened and its
category lists worked with the orders in force; no download was tried there),
and whether the browser drops it when another view closes
(the library repeats it, see the next paragraph). The library logs nothing when
a download is refused. If an order to refuse downloads or permissions is not
taken for sending when the overlay starts, it warns "the game's browser did not
take every order to refuse downloads and permission requests, so a download that
a page of this overlay starts may be written to the user's Downloads folder for
now. The orders are sent again every few seconds." When a later repeat fails, it
warns once for that overlay: "an order to refuse downloads or permission
requests could not be sent again, so the refusal may not be in force. It is
tried again every few seconds." Neither warning was provoked.

**Permissions, passwords, autofill.** A window overlay denies permission
requests and switches password saving and autofill off. The in-game engine
tells the game's browser to refuse these permissions: geolocation,
notifications, camera, microphone, clipboard reading, MIDI (with and without
system-exclusive messages), display capture, accelerometer, gyroscope,
magnetometer, ambient light sensor, idle detection, local fonts and window
management. Writing to the clipboard is left alone, as a window overlay's page
may do that too. It sends nothing for password saving and autofill, and those
were not looked at.

- The setting is browser-wide: while an in-game overlay exists it also applies
  to the game's own browser pages, the shop.
- The browser gives no answer to these orders, so a permission name it does not
  know fails without the library being able to tell.
- The browser drops such settings made through one view when that view closes,
  also for the others. The engine sends its orders again every 2 seconds, also
  after a send that failed, and
  every 250 ms for 3 seconds after it has disposed one of its views. A view the
  game itself closes is not noticed; there the 2 second repeat applies.

Measured on a page from `http://127.0.0.1`: every permission in the list read
`denied`, except the ambient light sensor, which this browser could not be
asked about. Clipboard writing read `granted` and persistent storage, which is
not in the list, `prompt`. A notification request answered `denied` and a
geolocation request ended with error code 1, each after 11 ms; reading the
clipboard and a microphone request were rejected with `NotAllowedError`; a
camera request ended with `NotFoundError`, because the machine has no camera,
so it says nothing about the refusal. After the settings were reset by hand the
page read `granted` for the accelerometer and `prompt` for ten others (camera,
microphone, geolocation and notifications among them), and about 0.6 s later
`denied` again. While a second panel
was disposed, a page that read its states every 50 ms for 5 seconds saw nothing
but `denied`. A page loaded with `LoadHtml` is not a secure context and read
`denied` for every queried permission, also for clipboard writing and
persistent storage, so it shows nothing about the orders. Writing to the
clipboard from a real click in a panel succeeded; from a script without a
click, while the page did not have focus, it was rejected, which is the
browser's own rule.

**Certificates.** SPT switches certificate checking off for the game's browser
when the shop is first opened, for the whole browser and for the rest of the
session. The browser's start-up settings can only be set before its process
starts, and the shop would stop working otherwise, so the library runs that
one-time step of SPT early, before the first in-game overlay, and says so in
one Info line. An in-game overlay therefore cannot tell a genuine remote
`https` page from a forged one:

- `Navigate` to an `https` address that is not on this machine (`127.0.0.1`,
  `localhost`, `[::1]`) is refused unless its origin is in `AllowedOrigins`.
  Refused as the first target it is `Failed` with `ViewFailed`.
- That refusal covers the page's own address only. Scripts, styles, images,
  requests, frames and redirects that a page takes from a remote `https`
  address are neither filtered nor checked, listed or not: do not load any from
  another machine. A listed remote `https` origin is worth no more than plain
  `http`.
- An `https` server on this machine, such as SPT's with its self-signed
  certificate, loads with no option (SPT's own page at `127.0.0.1` loaded in one
  run). Nothing pins it: whatever answers on that port is trusted.

**The shop step.** When a browser process of the game already runs, the library
does not run that step; if SPT has not run it either, one warning per game
session says so. When SPT's step is not what the library knows, or throws when
the library runs it, the overlay is `Failed` with `EnvironmentFailed` and a
message that says what to do, mostly to open the shop once and create the
overlay again. These error paths were run outside the game only.

**One browser profile** for all in-game overlays and the game's shop: cookies,
local storage and cache are shared among them. Window overlays keep their own,
separate profiles. Use a port of your own for a local server, and store nothing
there that another mod must not read.

**A navigation cannot be stopped in this browser.** A window overlay refuses a
navigation that is not allowed and the page stays. It also holds frames to the
allow-list; an in-game overlay does not, so a frame goes wherever the page
sends it. For the page itself, the library shuts the new document out once the
browser reports it (takes nothing from it, sends nothing to it), logs a warning
that names the address (shortened, see
[Addresses in log lines](#addresses-in-log-lines)), and loads your page again.

- The foreign document is on screen for the frames in between: about 50 ms in
  the test, and 0.3 s for a second navigation to the same address, for which
  the browser reports no address. A send or script made before the report
  arrives can still reach it.
- A user script without `Origins` is registered for every new document, so it
  runs in such a document too. Put no secrets in one.
- When your page is left three times within ten seconds, the third time ends
  in a blank page and a warning, until you call `Navigate` or `LoadHtml`.
  `Failed` is not raised. Going to a document that does not load counts too.
- A page can make this browser report an address it never
  went to. For a loaded page the library acts on a reported address only
  together with a navigation the browser also reported, and otherwise ignores
  it with a warning.
- Another document of your own origin that the page loads by itself (a link,
  `location.reload()`) is accepted when the library's page script reports in
  from it. A document that never reports in gets nothing sent and no
  `PageLoaded`, with a warning.

**Pages and scripts:**

- `LoadHtml` takes at most 1,400,000 characters; more is refused with a
  warning. Serve a large page from a local server.
- `ExecuteScript(script, result)`: a script that throws answers the text
  `"null"`. The answer is null (no text) when the page's
  Content-Security-Policy forbids `eval` (the script then runs once, with one
  warning), when the document was replaced, 10 seconds after the script was
  handed to the page, when the call failed, when the script was dropped before
  it reached your page, or when the overlay failed or was disposed. Until it is
  handed over it waits for your page like any send, and the 10 seconds have not
  begun; while you have named no page, that wait has no deadline of its own.
- Where `eval` is allowed, a script run for its result runs inside an `eval`,
  so its top-level `let`, `const` and `class` do not become globals of the page
  (`var` and function declarations do). Where the policy refuses `eval`, the
  script runs unwrapped.
- `UserScripts` find `window.overlay` when the page is from `LoadHtml`, from an
  origin in `AllowedOrigins` at `Create`, or from a `Navigate` made right after
  `Create`. When a later `Navigate` is the first to name an `http` or `https`
  origin that is not listed, the user scripts run there before `window.overlay`
  exists, and the library warns once per overlay if a user script can run on
  that origin. So list in `AllowedOrigins` at `Create` every origin whose user
  scripts need it. Seen: with such a late origin the user script found
  `window.overlay` undefined, a script run later found it, and the warning was
  logged; with the origin listed the user script found it, with no warning.
  If the registration of the page script for such a later origin fails, pages
  there have no `window.overlay` and a warning says so; the next `Navigate` to
  that origin tries again (not provoked).
- A frame of the page gets no `window.overlay`; in a window it gets its own,
  although what it sends does not arrive there either.
- A hidden overlay's page reports `document.visibilityState` as `hidden` and
  runs no animation frames. A plain `overlay.on(channel, fn)` handler went on
  getting every message in one run; a handler registered with
  `{ latest: true }` waits for an animation frame and got none until `Show()`;
  timers ran about once a second. The texture of a hidden detached overlay is
  not updated; hide your object yourself.
- The library's test pages reported 59 to 61 animation frames per second, with
  the game at about 120 frames per second in the menu and at about 200 in a
  raid, so a HUD's animation steps at about half the game's rate or less in
  those two cases; how far its picture lags behind the game was not measured.
- Retained values and buffered sends are kept across a reload of the same
  target. When you load another one, what you sent before that call is dropped
  at the call and what you send after it is for the new page. What you sent
  before naming any page is kept until a first page has started to load (see
  [Named channels and request/reply](#named-channels-and-requestreply)).
- `Navigate` to the loaded address with only the part after `#` changed moves
  inside the document, without `PageLoaded`; the very same address again
  reloads it. One case is different: when such a move is made on a document of
  another origin than your previous target, that document becomes your target
  and what was kept for the old one is forgotten; where its page script had
  reported in and it has finished loading, `PageLoaded` follows in a later
  frame (read from the code, not run).
- A load the browser never starts is reported after 10 seconds as a failed
  load, with a warning. A `Navigate` to an address that answers with a download
  ends like this, because downloads are refused: seen after 10.2 seconds, with
  no file in the Downloads folder. In another run the next page load after it
  worked at once.

**Failures.** `Failure` is `EnvironmentFailed` (no browser, or the shop step
above did not go through), `ViewFailed` (this overlay could not be built, or a refused
first address), `VirtualHostFailed`, `AcceptCertificatesInvalid`,
`RendererCrashed` or `Unknown` (the overlay's per-frame work kept failing). A
page process that ends is answered by loading the page again on the same view,
up to two times in an overlay's life; a further end fails the overlay with
`RendererCrashed`. While such a reload has not been reported as started, a
further report is taken as the same end: it is not counted and loads nothing. A
reload whose start the browser does not report within 10 s of being handed to it
fails the overlay with `RendererCrashed` too. An overlay with no page to load
again (none was set, or the page had been given up) gets a warning that says so,
and no attempt is counted; seen with an overlay that was never given a page,
where a `Navigate` afterwards loaded its page. The library gives up on
the browser for the session only when creating a browser view fails; a part
missing in a later call costs that call, with one warning. `Transparency` is
`Composition` for a `Transparent` overlay and `None` otherwise.

**What this recovery relies on.** It reloads the view whose page process ended.
The documentation of the browser's maker says that such a view is no longer
usable and is to be destroyed. The library goes on using it because, as run
here, the view did load the page again. This was run on one test machine
(SPT 5.0.0, Direct3D 11, one display of 1920x1080) with one build of the game,
and with ends provoked through the browser's DevTools message `Page.crash`. In a
run of 2026-12-25 (main menu and hideout) a panel's page process was ended three
times, about 5 s and 2.7 s apart: after each of the first two the library warned
and `PageLoaded` followed 50 ms later; the third failed the overlay, with
`Failed` (`RendererCrashed`), `Closed`, `InputChanged(false)` and
`VisibilityChanged(false)` in the same frame. There was one warning per end. The
recovery is tied to that observed behaviour, and an update of the game or of its
browser can change it. No run is recorded of the page process of a HUD or of a
detached overlay ending, of a failed browser process, of an end that was not
provoked, or of a reload that never starts. The 10 s watch covers the start of
the reload alone: a reload that is reported as started and then does not finish
has no deadline of its own and does not fail the overlay.

**Before the overlay is `Ready`** there is no reload. The listener for a view's
page process is registered when that view has started, and the one for the
browser process when the first view of the game run has started. A start failure
of the browser process before that listener is registered is left to the
start-up path: the overlay fails with `ViewFailed` when the start-up task
reports a failure, or after 90 s when the task has not ended. A process end that
is reported to an overlay that is not `Ready` yet fails it with
`RendererCrashed`. None of the failures in this paragraph was provoked; what it
says is read from the code.

### What it costs

Frame times in a Factory raid, in windows of 5 s. Each row is one reading:

| | Frame time |
|---|---|
| First session: no HUD | 5.2 ms (190.9 fps) |
| First session: a full-screen HUD, one message per frame | 5.4 ms (185.2 fps) |
| A later raid: no overlay visible | 5.5 ms (182 fps) |
| The same raid: a full-screen HUD that is not fed | 5.5 ms (181.9 fps) |
| The same raid: that HUD, one message per frame | 5.78 ms (172.9 fps) |
| Fifth session: a fed HUD, a detached quad and a hidden panel | mean 4.9 ms (203 fps), 95th percentile 5.1 ms, slowest 5.6 ms; no reading without overlays |

In the first build of the engine, the first panel of a session was `Ready` 37
frames after `Create` (about 0.35 s), later ones after 18 frames. What a panel
or a detached overlay alone costs per frame, and what any of them costs in
memory, was not measured.

In exclusive fullscreen, in a Factory raid with a fed HUD, a detached quad and
a hidden panel, one reading each: at 2560x1440, 5 s windows, 102.7 fps (mean
9.7 ms, 95th percentile 9.9 ms) against 106.6 fps (mean 9.38 ms, 95th
percentile 9.75 ms) without any overlay; in another session at 1920x1080, 10 s
windows, 177.4 fps (mean 5.6 ms, 95th percentile 5.8 ms, slowest 8.8 ms)
against 181.2 fps (mean 5.52 ms, 95th percentile 6.27 ms, slowest 19.8 ms).

### What was not tested

The measurements in this chapter were made on one machine (SPT 5.0.0,
Direct3D 11, one monitor of 1920x1080, display scaling 100 %) with no overlay or
interface of another mod opened or used, most of them once, in borderless
fullscreen unless they say otherwise. Some come from a probe that ran before the library's code was
written; the others from eighteen sessions in the game with the library and its
test plugin, with builds of different stages of the engine. The ninth session
also ran the template `examples/spt50/InGamePlugin.cs` in place of the test
plugin. The tenth ran the self-test, the provoked page process ends and the
library demo's in-game overlays in the main menu and the hideout; it entered no
raid. The eleventh, a short run in the main menu, ran the self-test and opened
the demo's F6 in-game panel and F10 window panel. It ran the code as committed
except for the address formatter. The twelfth, also a short run in the main
menu, ran the code as committed: the self-test passed 38 of 38 checks on a
panel, 33 of 33 on a HUD and 33 of 33 on a detached overlay, the demo's F6 and
F10 panels were opened and clicked, and the test plugin's format check of the
address formatter ran. The thirteenth ran the library built from the commit of
that code in one Factory raid with the AI amount set to none: the self-test
passed 38 of 38, 33 of 33 and 33 of 33 checks there, and the demo's F6 panel,
F5 HUD and F3 screen were shown in the raid. Another installed mod drew its
minimap in a corner of the picture during that raid; it was not operated.
The fourteenth to the eighteenth ran builds with the changes that followed a
later review, most of them in the window engine. Their in-game part was the
self-test and the test plugin's navigation steps, in the main menu and, in the
sixteenth and the eighteenth, in a Factory raid with the AI amount set to none;
the eighteenth ran the code as committed, and the self-test passed 38 of 38,
33 of 33 and 33 of 33 checks in its raid.
Exclusive fullscreen was run in three sessions. Fourteen other plugins
were loaded in each of the last ten sessions and three in the two before them;
of these only the one that drives the tests was used. What carries no figure and
no "seen" or "measured" may be stated from the code alone.

Not tested: recording or streaming of the game's picture, more than one
monitor, display scaling other than 100 %, HDR, a picture larger than
2560x1440, a game process without graphics (a headless client), another mod
that starts the game's browser before the library does, `Create` during a raid
load, the error paths of the shop step in the game, a panel larger than the
picture, `SetBounds` with negative values, a default-size panel when the
picture grows, a detached overlay across a resolution change beyond the one to
2560x1440 in exclusive fullscreen, a camera request on a machine with a camera,
the ambient light sensor, a purchase, a download or any page of the game's shop
beyond its category lists and offers while an in-game overlay lives, opening the shop
while already in exclusive fullscreen (it was opened in borderless and stayed
usable after the switch), other mods that draw their own interface, multiplayer
setups, AltGr with close keys, a failed input lock, `TextureChanged` ever being
raised, the exact moment at which the browser drops its settings when a view
closes, whether it drops the download order then, and whether a browser process
stays behind after the game quits (in the quits with in-game overlays alive the
game itself was gone within 5 s).

Also not run in the game: a real click or wheel over a panel that covers a
detached overlay's object; a reload after a page process end that never starts,
or that starts and does not finish; a failed browser process; an ended page
process of a HUD or of a detached overlay;
a failed subscription to the browser's process event; the browser refusing page
scripts, a user script or the page script for a new origin; a refused download
or permission order; the drag refusal reaching a document that is not your
target; a fragment-only `Navigate` onto a document of another origin; the
template's material restore and `ChannelsFailed` fallback (compiled only);
`Dispose` in the frames before a panel appears; shortened addresses in the
in-game engine's warnings; `PanelCovers` with a picture size that differs from
the window's; the demo's in-game overlays in exclusive fullscreen,
their `Failed` and `ChannelsFailed` handlers and its screen across a scene
change; and whether a handle disposed at once starts no preparation on a fresh
process. The full record is in
[INTERNALS.md](INTERNALS.md).
