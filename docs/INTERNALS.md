# Internals

Why the library is built the way it is. Nothing here is needed to use it -
this is for the curious, for reviewers, and for anyone building something
similar.

## How it works, and why it looks like this

- **The bundled `WebView2Loader.dll` is a bootstrapper, not the browser.** It is
  160 KB that locates the WebView2 runtime already installed on the machine,
  loads its client DLL and forwards to it; every browser feature comes from that
  runtime. The runtime itself is a full Chromium build of several hundred
  megabytes which Microsoft distributes rather than letting apps ship it: it is
  in-box on Windows 11, was rolled out to Windows 10 through Microsoft Edge, and
  updates itself through the Edge updater, not through this library. That is
  also why the loader's own version matters so little - it is version-agnostic
  by design and only skips runtimes below its minimum. Which features exist is
  decided per interface at `QueryInterface` time, so an older runtime does not
  fail to load; individual capabilities simply fall back, exactly as HUD
  transparency does when composition support is missing.
- **One browser for the whole game, almost always.** Every WebView2 environment
  starts its own browser process tree and wants its user-data folder to itself,
  so the library keeps a single environment and gives out as many overlay
  windows as mods ask for. There is one exception, forced by the browser: a
  browser that is hosting a transparent overlay refuses to create a windowed
  one (`ERROR_INVALID_STATE`), and environments sharing a user data folder
  share the browser. So when a mod opens a window while another mod's
  transparent overlay is up, that window gets a second browser of its own -
  about six processes and a quarter of a gigabyte, measured, which is why it is
  created only for that case and not up front. Pages in it have their own
  browser profile, so per-origin storage does not carry across (measured,
  row 253).
- **Its own thread.** WebView2 is COM and needs a thread that is STA and pumps
  messages. The game's main thread is neither, so the library runs one.
- **One command queue, drained by that thread, for every overlay of every
  mod.** A handle's `Show`, `Post`, `LoadHtml` and the rest are closures
  queued for the overlay thread; creations sit in a second queue so that a
  browser start, which pumps messages while it waits, never runs another
  creation from inside itself. Commands are drained *before* creations, which
  has a consequence every consumer meets on its first open: the `Show` and
  `LoadHtml` posted right after `Create` run before the window exists, so
  they defer - the window records what was asked and the creation tail
  applies it once the browser view is there (a command that lands while the
  creation is already waiting for its view defers the same way; a
  `SetBounds` does too since 1.12.0, where it used to be dropped). The queue
  is bounded in two tiers since 1.11.0: a share per overlay (1,024 waiting
  commands) under a ceiling for the whole queue (4,096). Fire-and-forget
  commands are refused past either bound - past the share with a warning
  naming the overlay and its mod, at most once a minute; past the ceiling
  with a queue-wide warning that names nobody - so a mod posting in a loop
  costs itself, not the mod next to it, which only waits behind the backlog
  until the whole queue is at its ceiling. Obligations - a `Dispose`, an
  answer owed to the page - are counted against the ceiling but never
  refused and never against a share, since their number is bounded by the
  calls that created them. 1.10.0 had the ceiling alone, and the first mod
  to fill it had every other mod's next command refused; the comment said
  otherwise, which is why this paragraph exists.
- **A handler holds that thread.** Under the default dispatch every event
  handler and every `OnRequest` handler of every overlay runs on the one thread
  that also drains the queue above, so a slow one delays the others rather than
  only itself: a handler that slept 800 ms made another overlay's round trip
  take about 660 ms instead of 50 (rows 258-260). The library does not time
  handlers, interrupt them or log a slow one; the dispatch modes and the deferred
  `OnRequest` exist so that the work can be somewhere else. A request's deadline
  is checked by a sweep that is itself a command on this queue, every 250 ms
  (row 262), and a page's own deadline is a timer in the page (row 261).
- **`Hide` is two switches, and neither stops the page.** The browser view is set
  invisible and the window is hidden. The hidden window alone makes the page report
  `hidden` and draw no frame (row 149, measured with the view's switch left
  out); the library does both. The page's scripts keep running, throttled by the browser to about one
  timer tick a second (row 243), so nothing the library does stops JavaScript -
  which is why parking a HUD with an empty shape, which leaves the page
  rendering (row 245), is a different trade and not a cheaper `Hide`.
- **Every callback-taking call settles exactly once.** Script results,
  request answers and visibility answers all follow one shape: a once-only
  call object held by the window, answered on every path that gives up on it
  - the completion, a failure, a close, and for script and request answers a
  retarget - and delivered through the handle's result path, which survives
  `Dispose` and goes quiet only during shutdown; a queue refusal is answered
  by the handle itself, before the window is involved. A visibility answer additionally has a
  precedence (`Disposed` over `Failed` over `RefusedFullscreen` over
  `Superseded` over the two normal outcomes) and one parking slot per window
  for the creation gap; a newer request settles the parked one as
  superseded, so at most one ever waits.
- **While the game quits, the overlay thread never makes a call that waits for
  the game's thread, and so it does not destroy its windows.** The windows are
  owned by the game window and live on the overlay thread, and an owner and its
  owned windows on different threads share one input state. Destroying (or
  hiding, or deactivating) the window that is the active one while a second
  window of the game still exists makes Windows send the game window the
  activation messages one after the other - `WM_WINDOWPOSCHANGING`,
  `WM_WINDOWPOSCHANGED`, `WM_ACTIVATEAPP`, `WM_NCACTIVATE`, `WM_ACTIVATE`,
  `WM_IME_SETCONTEXT`, `WM_IME_NOTIFY`, `WM_SETFOCUS` - and wait for each
  answer. In the quit the game's thread is inside its window procedure and
  answers none of them, so the overlay thread sat in `DestroyWindow` inside a
  `finally`; the runtime aborts background threads at exit, defers an abort
  inside a `finally`, cannot interrupt a native call and waits for the thread
  without a bound, so the process never ended (rows 327-339). The browser's
  `Controller.Close`, the release of the composition and DirectComposition
  objects, the dispatcher window and the keyboard hook do not wait (measured),
  so teardown keeps all of that and skips only the `DestroyWindow` of the
  overlay windows while `OverlayHost.Stopping` is set: Windows destroys the
  windows of an exiting thread itself, in a few milliseconds and without a
  word to the owner. The rule for new code: while stopping, nothing on the
  overlay thread may activate, focus, show, hide, destroy, re-parent or
  re-own a window, take or release a capture, send a message to a window of
  the game or move a window in z-order - gate it on `OverlayHost.Stopping`
  (`CloseFromHost`, `fail`, `applyShow`, `createCore`, the drag and mouse
  paths are the places that have it). Calls that only read, `PostMessage`, and
  `SetWindowPos` with `SWP_NOACTIVATE | SWP_NOZORDER` are fine (row 337). The
  host is meant to learn about the quit early, from `Application.quitting`,
  and also on the thread abort (a defensive line: the thread waits in
  `GetMessage`, which an abort may not wake, so it is not known to be
  reached); neither is proven outside the game. The plugin never pumps
  messages on Unity's thread to make this work, because that would run the
  game's window procedure again in the middle of its quit. What no code can
  close: a call that passed its `Stopping` test just before the quit arrived
  and is already waiting inside Windows. The early signal makes that rare. Also
  not measured: windows owned by an overlay window (DevTools, a file dialog)
  at the quit. Measured on CoreCLR with a window of a thread that ends
  without destroying it: Windows destroys it without entering its window
  procedure (no `WM_DESTROY`, no `WM_NCDESTROY`), so the managed thunk of the
  class procedure is not entered at the thread exit; this was not measured
  under Mono.
- **A HUD's cursor is the browser's own handle, set by the library, and never
  NULL.** In visual hosting the browser cannot set the cursor: it raises
  `CursorChanged`, and the library reads the handle (`get_Cursor`, slot 7) and
  sets it. The handle is the browser's and is alive when `CursorChanged` is
  delivered; the browser frees it when it delivers the next one, and can go on
  naming it for a while after that, which the header warns about ("the HCURSOR
  can be freed", so keep a copy if you do more than set it at once). The rule the
  code follows is that the cursor on screen is the one the browser last
  announced: the browser's own handle is set whenever it is alive (copies set in
  its place made the browser announce the next image cursor 0.8 s late), a
  freed handle is not a new announcement and so changes nothing - what is on
  screen stays, or the library's own copy of that image, made when it was
  announced, is shown if it is gone - and nothing ever sets a NULL cursor.
  Liveness is told by `SetCursor` itself, which never replaces a live cursor with
  a dead one: for the handle that already is the thread's cursor it returns that
  handle when it is alive and NULL when it was destroyed (a cursor destroyed
  while it is current stays current, and on screen, until another replaces it, so
  `GetCursor() == handle` proves nothing); for any other handle it replaces the
  cursor when the handle is alive and fails, changing nothing, when it is not
  (rows 340-344). 1.13.0 found out by clearing the cursor to NULL first and
  setting the handle again: that clear turned a freed image into the arrow
  and left the pointer missing for single frames on a real display (rows
  363-369 are the real-pointer rows), and the browser then went on naming freed
  handles for seconds (why is not known; it stopped when the clear was removed,
  measured). The cursor is also applied from `CursorChanged` itself while the
  pointer is on the window (the window knows that from a private flag set by
  a mouse message with a point inside the client area while the window is
  visible, or by the system's own `WM_SETCURSOR` for the client area - which
  also arms `TrackMouseEvent`, so the flag does not outlive the pointer - and
  cleared by `WM_MOUSELEAVE`, a message with a point outside (a button released
  after a drag out of the window), click-through and `Hide`, because the cursor belongs to the input queue the game's window
  shares and the pointer may be over the game), so a pointer that rests gets
  the page's new cursor without waiting for a move. It is an overlay-thread
  call that waits for nobody: `SetCursor`, `GetCursor`, `CopyIcon` and
  `DestroyIcon` do not wait for the game's thread, which is what the quit rule
  above asks of everything the overlay thread does while the host is stopping.
- **Owned popup windows, not child windows.** Unity presents through a
  flip-model swapchain, which does not composite child windows.
- **A frameless window moves under a capture of its own, not the system's
  move loop.** The page's `beginMove`/`beginResize` arrive as a request on
  a reserved channel after the press; the window checks the physical primary
  button is still down (a late message must not take the mouse for a gesture
  nobody is making), takes the mouse from the browser's child window with
  `SetCapture`, checks the button once more, and places itself from
  `GetCursorPos` against the start rectangle on every `WM_MOUSEMOVE` until
  the button comes up. The system's modal loop would have done the move, but
  a frameless window is a bare `WS_POPUP` with no sizing border for it to
  resize; one mechanism for both halves is one mechanism to prove. The end
  saves bounds exactly like `WM_EXITSIZEMOVE` does for a framed window - if
  the window moved at all - and answers the page's request with the outcome,
  bound to the asking document like every other answer. That answer is the
  page's only sign of the end: once the capture is ours, the browser tells
  the page nothing about the press (measured, row 110). One thing learnt on
  the way:
  Windows enforces a sizable window's minimum track size on `SetWindowPos`
  too, so a framed window gets `MinWidth`/`MinHeight` twice - which is why
  the row proving the library's own clamp uses a frameless one.
- **Hand-built COM vtables instead of Microsoft's managed wrapper.** The wrapper
  cannot be used under Unity's Mono: the SDK marks inherited vtable slots with
  `_VtblGap`, Mono ignores those markers, and native calls then land on the
  wrong function - measured, it kills the process with no managed exception.
  Function pointers taken from delegates work reliably, so every interface used
  here is bound by explicit slot number, taken from the official `WebView2.h`.
  Members of versioned interfaces (`ICoreWebView2Controller2` and later) are
  reached only via an explicit `QueryInterface` plus an absolute slot counted
  through every inherited member - and each such slot must be proven by an
  observable effect before it is trusted; see `WebOverlay/Interop/WebView2Api.cs`.
- **A HUD is composed, not drawn into its window.** The browser renders into a
  DirectComposition visual instead of a child window
  (`WS_EX_NOREDIRECTIONBITMAP`), which is what makes true per-pixel alpha and
  forwarded mouse input possible at all. One trap worth knowing if you build
  something similar: `WS_EX_TRANSPARENT` only takes a window out of hit-testing
  when `WS_EX_LAYERED` is set as well, so a display-only HUD carries both -
  learned from a release where it swallowed every click. The same holds for an
  interactive HUD, which is created without `WS_EX_LAYERED`: when it must let
  the mouse through at run time (`SetClickThrough`), the library adds both
  bits and takes both off again, because `WS_EX_TRANSPARENT` alone leaves it
  hit (measured, row 157). Those writes happen on the overlay thread; a style
  written from another thread sends messages to the window's own thread and
  waits for it.
- **The chroma key is what older systems fall back to.** DWM applies
  `LWA_COLORKEY` to a window's classic redirection surface, which Chromium's
  GPU compositing bypasses - so keying the page's own pixels does not work
  (measured). What does work: `DefaultBackgroundColor` alpha 0 makes the
  browser render nothing where the page paints nothing, those pixels show the
  window's key-color background brush, and the chroma key replaces exactly
  them with the game. Hit-testing reads the same surface, which is why such a
  HUD is click-through everywhere and cannot be selective.

- **A certificate the library accepts is accepted for the browser, not for
  the overlay.** `AcceptCertificates` answers the browser's
  `ServerCertificateErrorDetected` with "always allow", and the browser keeps
  that answer for the host and the certificate for its whole session - across
  overlays, past the overlay's own disposal, and across ports - and never asks
  again, so a later overlay's pin is not consulted for a certificate already
  accepted - by any overlay of any mod, on any port of the host (rows
  220-226). The handler decides synchronously, from the request
  URI and the SHA-256 of the DER bytes inside the certificate's PEM text, and
  answers "cancel" itself only for a listed authority with the wrong
  certificate; for everything else it leaves the default, so the option
  changes nothing it was not asked to. The pure part - parsing, matching,
  hashing - is `CertificateRules`, without COM, so what a mistake could turn
  into a hole reads in one file.

One caution: WebView2 transparency has regressed before in runtime updates
(opaque instead of transparent, runtime 145.x, fixed since). If a HUD suddenly
shows a dark background after a Windows update, suspect the runtime first.

## The proof behind it

[`tools/Probe`](../tools/Probe) is a host that drives the built DLL outside
the game. It is the proof behind every hand-bound vtable slot in this library
and the source of every row in [FAULT-TESTS.md](FAULT-TESTS.md); it ships in
no release. A slot number read off a header is a guess until something observable
changes because of it. `tools/Audit-SoftDependency.ps1` is the same idea
pointed at consumers: the soft-dependency rules are mechanical, so the build
enforces them.

## Review history

The library was reviewed repeatedly during development - code reviews,
regression reviews per release, and two outside first-contact assessments.
Those reports are dated snapshots of the commits named in their headers and
live outside the repository; what came of them is recorded where it belongs:
fixes in [CHANGELOG.md](../CHANGELOG.md), measurements in
[FAULT-TESTS.md](FAULT-TESTS.md). The `CONSUMER-API-WISHLIST` pair in this
folder is the one piece of that history kept here, because its answers
explain several API decisions. None of these files describes the
current state. What is true now lives in three places: this
documentation, [FAULT-TESTS.md](FAULT-TESTS.md) for what is measured, and
[CHANGELOG.md](../CHANGELOG.md) for how it got here.
