# Changelog

Version-specific changes live here and nowhere else: the GitHub release notes
and the Forge version field are filled from these entries, and `README.md`
describes the library as it is now rather than how it got there.

Each version starts with the short player-facing copy for the Forge version
field, followed by the detailed record for anyone reading the source later.

Minor releases are additive, apart from deliberate exceptions that the entry
marks under "Changed": they add members and otherwise change nothing a consumer
depended on. So a mod gates on "at least X.Y" rather than on presence, and
every entry below names the version a member arrived in - see
[`docs/SOFT-DEPENDENCY.md`](docs/SOFT-DEPENDENCY.md). One thing is not
covered by "additive": a class that implements `IWebOverlay` itself (a test
double) stops compiling on every minor that adds a member to the interface.

## [Unreleased]

### Forge version notes

- Overlay pages that build frames no longer write "blocked navigation to
  about:blank." to the log, and frames a page fills from its own markup
  (`srcdoc`) show their content.
- An overlay whose page tried to open a link it is not allowed to open now
  keeps working with its mod instead of going quiet.
- Fixes a case in which the game stayed in the task manager after quitting:
  an overlay window was the window in front while a second overlay existed.
  The library no longer waits for the game on the way out. Found and measured
  with a stand-in game window; the check in the real game is still to come.
- A HUD whose page uses image cursors (`cursor: url(...)`) no longer shows the
  arrow for seconds at a time, and the cursor now follows the page while the
  pointer rests. Measured with posted window messages. The library also never
  sets a NULL cursor any more, which is what made the pointer vanish for single
  frames; that is a fact of the code, and its check with a real pointer and the
  real game is still to come.

### Fixed

- An iframe could not go to `about:blank` unless its page was loaded with
  `LoadHtml`, and no iframe could go to `about:srcdoc`. The navigation filter
  allowed `about:blank` only while the mod's inline HTML was loaded - a rule
  meant for the top-level inline page that frames shared by accident - and
  `about:srcdoc` nowhere. The browser starts a navigation to `about:blank` for
  every iframe inserted without a URL (an `<iframe>` without `src`, one with
  `src="about:blank"`, one built with `document.createElement`), so a page
  served from `VirtualHosts` or reached with `Navigate` logged "blocked
  navigation to about:blank." once per such frame, whether its `src` was set
  later or not and whatever origin it pointed to (row 284 saw it, rows 288 and
  290 found where it came from). Refusing that first navigation changed nothing
  visible: the frame kept its empty document with the page's origin, fired
  `load`, could be filled by script and loaded a `src` set later. But two
  things broke: a frame emptied again with `src = 'about:blank'` kept its old
  page (under a `LoadHtml` page it was emptied), and a `srcdoc` frame stayed
  blank under every page ("blocked navigation to about:srcdoc."). A frame may
  now always go to `about:blank` and `about:srcdoc`: neither loads anything,
  and both take the origin of the document that navigated the frame, which is
  already running in the overlay - a page could always write the same markup
  into an empty frame itself. The top level keeps the old rule (`about:blank`
  only for the mod's inline page, `about:srcdoc` never), and a frame to an
  origin nobody allowed or to a `data:` URI is refused with a warning as
  before. Measured with the probe mode `frame-blank` on 1.13.0 and on the
  change, with a build that allowed `about:blank` at the top level too as the
  counterproof for the top-level rule. Rows 288-299.

- When the filter refused a navigation the page started itself (a link,
  `location.href`), the overlay forgot its target. The refusal path was
  written for navigations of the mod's own, where a refused first page leaves
  nothing to come back to, and it could not tell them apart. The page stayed
  on screen and kept running, but `ExecuteScript` answered null and `Post` was
  dropped, both as "not the mod's target document"; on a `LoadHtml` page every
  later message from the page was dropped as "dropped a message from
  about:blank." and its own reload was refused; on any other page the next
  reload of the page raised no `PageLoaded` and got no `Retain` values; and
  the mod's next page was counted as a first page, so the `Retain` values of
  the page it replaced ran into it. The target is now forgotten only when the
  refused navigation is the mod's own and still waiting to start - `Navigate`
  or `LoadHtml` with no page shown before, or the replay of a page named
  before the browser existed - which is unchanged. A navigation the page
  started, or a redirect of a navigation that had already started, leaves the
  target as it was. Measured with the probe mode `page-refused` on main
  before the change and on the change, with two counterproof builds (one that
  never forgets on a refusal, one that misses the replayed first page). Rows
  300-312 (row 297 recorded the defect).

- When the filter refused a redirect of a navigation the page started itself
  (a link or `location.href` to a URL whose server answers with a redirect to
  an origin nobody allowed), the page stayed on screen and kept running, but
  the overlay called it not loaded until the next page loaded: `IsPageLoaded`
  was false, sends and scripts waited in the outbox, and the cancelled
  navigation was reported as "the page did not load (...), web error status
  14." about the page that was still showing. A redirect can only be refused
  after its navigation has started, and by then the overlay has stopped
  calling the old page loaded and has moved on to a new document generation.
  The page that stays is now the loaded target again as soon as the redirect
  is refused: what was sent or asked for while the redirect was pending goes
  to it then, an answer to a question it asked before it navigated still
  reaches it, and the cancelled navigation is not reported. `PageLoaded` does
  not fire, because the page never left. While the redirect is pending,
  `IsPageLoaded` still reads false: the overlay cannot know yet that the
  redirect will be refused. The mod's own `Navigate` to such a URL is
  unchanged: it counts as a page that did not load, like any other failed load
  of the URL the mod asked for (row 310). Measured with the probe mode
  `page-refused`, which now also holds a redirect for a second, on main before
  the change and on the change, with three counterproof builds (one that
  judges the answer to the page's question when the mod gives it instead of
  when it is sent, one that does not give the page back its document
  generations, one that does not send what waited). Rows 313-318 (row 309
  recorded the defect).

- A first page the filter refused - the mod's own `Navigate` to a URL with no
  origin to trust, named after `Ready` or before the browser existed - logged
  a second warning after "blocked navigation to ...": "the page did not load
  (inline markup), web error status 14.", naming inline markup the mod never
  asked for. The browser completes a refused navigation as cancelled; with no
  navigation adopted yet, the check that tells the current navigation's
  completion from older ones had nothing to compare against and let it
  through, and the refused page had already been forgotten. The completion of
  a navigation the filter refused before it was ever adopted is now dropped,
  with a diagnostic line. A redirect refused after its navigation was adopted
  is not affected: the mod's own `Navigate` refused at its redirect is still
  reported as a page that did not load, naming the URL it asked for. Measured
  with the probe mode `page-refused` on main before the change and on the
  change, with a counterproof build that also drops the completion of a
  refused redirect. Rows 319-320 (row 312 recorded it).

- A page that sent itself to `about:srcdoc` at the top level
  (`location.href`, `location.replace`, with or without a fragment) was gone,
  but the overlay went on calling it loaded. The filter refuses that
  navigation like any other it does not allow, but for this one URL the
  refusal does not hold: the browser commits its own error page in the page's
  place anyway. The overlay had never adopted the navigation and threw its
  completion away, so `IsPageLoaded` stayed true while `ExecuteScript` and
  `Post` were dropped as "not the mod's target document". When the completion
  of a refused navigation arrives and the browser's source is exactly the
  refused URL, the overlay now takes the page as replaced: `IsPageLoaded` is
  false, sends and scripts wait as for any page that did not load, and one
  warning follows the refusal: "the browser replaced the page with its error
  page for about:srcdoc although the filter refused that navigation; the page
  is not loaded until the mod shows it again." The target stays as it was, so
  the mod's next `Navigate` or `LoadHtml` is a reload of its page or a
  retarget, as after a failed load; nothing is reloaded by itself. A refusal
  that holds leaves the source on the page that stayed and is not affected.
  Measured with the new probe mode `page-replaced` on main before the change
  and on the change, with two counterproof builds (one that forgets the target
  there, one that takes the completion of every refused navigation for a
  replaced page, which `page-refused` catches). Rows 321-326 (row 297
  recorded the defect).
- The game process could stay running after the player quit, for good. When
  the game quit while one overlay window was the active window of the game
  (a shown panel, or a HUD that the game itself had brought to the front) and
  a second overlay of the game existed, destroying that window made Windows
  send the game window its activation messages and wait for each answer, and
  by then the game's own thread no longer answered: the overlay thread sat in
  `DestroyWindow` inside its teardown, and the runtime, which waits for such a
  thread without a bound, never finished exiting. Two HUDs with nothing active
  did not hang, and neither did a single panel. While the game is stopping the
  library now leaves the overlay windows alone - the browser views are closed
  and released as before, and Windows destroys the windows itself when the
  overlay thread ends, which sends the game nothing - and no longer hides,
  shows, activates or hands the foreground over, takes a mouse capture or
  creates a window on the way out. A `Dispose()` during normal play destroys
  its window at once, exactly as before. The plugin also listens to
  `Application.quitting`, so the library is meant to be stopping already when
  a mod disposes its overlays in its own `OnDestroy`, and the thread abort at
  process exit marks the host as stopping as well. With `Diagnose` on, the log
  names each of these signals and how long the overlay thread's teardown took.
  Measured with the new probe mode `shutdown-owner-blocked`, a stand-in game
  window that calls `Shutdown()` and then waits for the overlay thread without
  dispatching: the overlay thread now ends in 9-35 ms in the layouts that held
  it for the whole 3 s wait before, and the layouts that never hung still end
  in time. On a second machine with a real desktop, where the active overlay
  window also is the foreground window, the same layouts end in 5-15 ms with
  the change and are held for the whole wait without it. Not proven by the
  probe, which has no Unity and runs on CoreCLR: the
  `Application.quitting` handler (and its order against a mod's own
  `OnApplicationQuit` and `OnDestroy`) and the thread-abort line; both await
  the in-game test. A call that has passed its check when the quit arrives
  cannot be stopped. Rows 327-339.

- An image cursor of an interactive HUD turned into the arrow for seconds. The
  browser can go on naming a cursor handle (`get_Cursor`) after it freed it,
  until it announces the next change; the library found that handle dead and
  fell back to the arrow for as long as the browser named it. The library now
  tells a live handle from a freed one without changing anything on screen
  (`SetCursor` on the handle that is already the thread's cursor returns that
  handle while it lives and NULL once it is freed), and keeps its own copy of
  the browser's image (`CopyIcon`, destroyed when the next one replaces it and
  when the overlay closes) to show when the handle is freed and no longer on
  screen. A freed handle that is still on screen is left alone, a freed name
  that comes with a system cursor id gets that system cursor, and only a
  freed name the library never saw alive ends at the arrow. `cursor: none` and
  a fully transparent image still show the arrow, as documented. The library
  counts both cases privately and logs one diagnostic line the first time a
  copy is shown for a handle. Rows 340-344, 352-361, 370.

- The pointer vanished for single frames over a HUD with image cursors: the
  library cleared the thread's cursor (`SetCursor(NULL)`) before setting the
  browser's handle again. It never sets NULL now; an answer to `WM_SETCURSOR`
  either sets a cursor or leaves the current one. A display shows this only
  with a real pointer, so the probe checks that no answer leaves the thread
  without a cursor, and the real-pointer mode reads the cursor 1 ms apart.
  Rows 346, 350, 363-369.

- The cursor did not follow the page under a resting pointer: the library set
  the browser's cursor only when Windows asked (`WM_SETCURSOR`, which needs a
  mouse move), so a page whose cursor changed under a still pointer (a hover
  effect, an element that appeared) kept the old one until the next move. The
  library now also applies the browser's announcement at once while the
  pointer is over the HUD (or the HUD holds the mouse capture), and does
  nothing when the pointer is elsewhere, the window is hidden or click-through
  is on. Rows 348-349.

### Changed

- The shutdown silence (the library accepts every call and delivers nothing,
  and raises no `Failed`, `VisibilityChanged` or `Closed`) is meant to start
  when Unity announces the quit (`Application.quitting`) instead of when the
  plugin's own `OnDestroy` runs. A quit handler of a mod's own, or an `Update`
  frame after that signal, finds `Show`, `Hide` and `Post` silent. Dispose in
  `OnDestroy` as before.

### Documentation and probe

- A new probe mode `cert-iframe` (rows 277-287) measures a cross-origin
  iframe of an accepted self-signed server inside a `LoadHtml` page, a
  virtual-host page and a transparent HUD; `docs/API.md` states what was
  measured (the frame loads, the user scripts reach it, `localStorage` throws
  under a `LoadHtml` parent and works under a virtual-host parent,
  `overlay.send` from inside the frame does not reach the mod).

- New probe mode `cursor-churn` (rows 340-362 and 370): the Win32 facts the
  cursor code relies on, and the cursor of an interactive HUD under churn, at
  once, on a staged freed handle, in a random walk and on close, with posted
  window messages only. A row that could not be judged counts in the exit code.

- New probe mode `cursor-churn-real` (rows 363-369): the same page under the
  real pointer. It needs real input and refuses to run without
  `--yes-real-input`; it moves the pointer only after checking that the window
  under the target belongs to the probe.

- Changed probe mode `cursor-image`: it filters the system's own
  `WM_MOUSELEAVE` after posted moves, which made it fail rows at random, its
  `CI11` checks what it set out to check.

## [1.13.0]

### Forge version notes

- Clicking a button on an interactive overlay in a raid no longer leaves you
  unable to move until you click back into the game.
- Overlays show the mouse cursor their page asks for, including custom image
  cursors. Known limit: an interactive overlay cannot hide the mouse cursor.
  A page that asks for a hidden cursor gets the arrow.
- Overlays that mods leave floating over the game can now let the mouse
  through while you look around and take clicks while the cursor is free.
- Closing or hiding an overlay no longer pulls the game to the front when the
  overlay was not in front itself, for example over another application.
- Mod authors get new options and clearer error messages from overlay pages.
  One change to the messages a page sends to its mod may need a mod update;
  the mod's author will know.
- Known limit: a click on a file input in an overlay opens the system file
  dialog, which takes the keyboard from the game until it is closed.

### Changed

Deliberate behaviour changes, not pure fixes. A mod built against 1.12.0 that
depends on the old behaviour needs a change, and cannot gate on the new
behaviour from 1.12.0 code: it should require 1.13.0.

- An array sent from a page (`overlay.send`, the payload of `overlay.request`,
  the answer of an `overlay.onRequest` responder) used to arrive as
  `String(v)`, comma-joined (`[1,2]` as `1,2`). It now arrives as JSON
  (`[1,2]`). A mod that split the text on commas has to parse JSON instead.
  Nothing changes on the C# side: the mod still receives a string.
- A plain object (one whose prototype is `Object.prototype` or `null`, of this
  frame or another) is sent
  as JSON, which was `[object Object]` before. This also holds for a plain
  object that has its own `toString` or `toJSON`: it used to arrive as the
  result of that `toString`, it now arrives as `JSON.stringify` makes it
  (`toJSON` honoured, a method dropped, so `{ toString() { return 'abc'; } }`
  is `{}` and no longer `abc`). A `Date`, a `Map` or a class instance keeps
  `String(v)`.
- An error thrown by a handler of `overlay.on` or a rejection of an
  `overlay.onRequest` responder used to be swallowed. It is now thrown again
  from a timer and reaches `window.onerror` and the page's diagnostics. A page
  whose `window.onerror` reacts to every error (reloads, shows a banner) now
  sees the errors its handlers always threw.
- Image cursors now take effect over an interactive HUD (see Fixed): a page
  that set one and relied on the arrow showing anyway now shows the image.
  `cursor: none` and a fully transparent image cursor do not: they show the
  arrow, as before 1.13.0. The cursor cannot be hidden over an interactive
  HUD.

### Added

- `OverlayOptions.StartHidden` (default false). The overlay builds its window
  and loads its page, and never shows the window until `Show` is called - not
  for a frame, which a probe polling the window without a break from before
  `Create` confirms. The page does load while hidden, measured: `Ready` and
  `PageLoaded` arrive, its scripts run and its messages reach the mod, so the
  first `Show` is instant; it reports `document.visibilityState` as `hidden`
  and runs no animation frames until shown. Nothing is reported for the hidden
  time: `VisibilityChanged(true)` comes with the first `Show` as an ordinary
  transition, there is no `VisibilityChanged(false)` for a
  window that was never shown (`Closed` follows every `Hide()` once the
  browser view exists, as always; a `Hide()` before that raises nothing),
  `Show(completed)` answers `Applied` and then
  `AlreadyThere`, a `Hide(completed)` before it `AlreadyThere`, and `Toggle()`
  as the first call shows. A `Show` right after `Create` still wins. Panels,
  interactive HUDs and windows in the second browser start hidden alike;
  placing the window, the remembered spot of `RememberBounds` and the HUD's
  follow-the-game timer all wait for the first `Show`. A consumer that
  created and then hid its overlays can drop that and require 1.13.0. Rows
  147-155.
- `IWebOverlay.SetClickThrough(bool)`: lets the mouse through an overlay to
  what is behind it, or takes it back, at run time. The last call wins, it is
  applied on the overlay thread, and a call made before the window exists is
  remembered and applied before the window is first shown; calls made faster
  than the overlay thread runs cost one queued command, never a dropped one.
  Meant for an interactive HUD, which has no other way to do this. When a HUD
  turns click-through it releases a mouse capture it holds and the page is told
  the pointer left, so hover and pressed states clear; the picture and the
  keyboard are not affected. A panel takes the same call (forced through, its
  `Opacity` kept); a display-only HUD ignores it, being click-through for good.
- `OverlayOptions.ClickThroughWhileGameHoldsMouse` (default false), for an
  interactive HUD: click-through while the game holds the mouse - cursor locked
  and hidden, the player looking around - and clickable while it is free. It
  reads the answer `ClickThroughWhenUnfocused` already uses, settled over the
  same number of frames, without that option's foreground test since a HUD
  never takes the foreground; `ClickThroughWhenUnfocused` keeps its meaning
  and still does nothing for a HUD. The two ways combine as one rule: the
  overlay is click-through while `SetClickThrough(true)` was the last call or
  the option says so, so `(true)` forces it and `(false)` only withdraws that
  force. Rows 156-168.
- `OverlayOptions.UserScripts` (default null) and the `UserScript` type: scripts
  of the mod that run in every document before the page's own scripts, which
  is what a consumer used to get by rewriting the served HTML in a proxy.
  They are registered with the browser in array order right behind the page
  shim (so `window.overlay` exists for them), all of them before `Ready`, so
  a navigation the mod starts itself from its Ready handler is ordered behind
  them too, and the first navigation is held
  until the last registration is confirmed, so even the first document - from
  `Navigate` or `LoadHtml` - has them. They apply to documents created after
  registration, which is all of them, and run in child frames and in
  `about:blank` frames unless `TopFrameOnly` or `Origins` says otherwise.
  Origins are compared with `window.origin`; a `LoadHtml` page has the opaque
  origin `"null"`, which only the literal entry `"null"` matches; an
  IPv6 literal is compared in brackets as the page reports it, and an
  empty `Origins` array means no origin (the script is not registered, with
  one warning), `null` any origin. A
  restriction wraps the source in a guarded block (an unrestricted script is
  passed through untouched, strict mode and global `let` included). A refused
  registration is a warning and the rest carry on, as with the page shim; at
  most 32 scripts of 1,048,576 characters are used, anything else is skipped
  with a warning. The list is copied at `Create`. Needs no new interop slot.
  Rows 180-203.
- `OverlayOptions.AcceptCertificates` (default null) with the
  `AcceptedCertificate` type (`Authority`, `Sha256`) and
  `OverlayFailure.AcceptCertificatesInvalid`: lets one overlay load a server
  whose TLS certificate the browser cannot verify. An entry is an exact
  `host:port` (host case-insensitive, the port always written, `443` standing
  for an address without one) and an optional pin, the SHA-256 of the
  certificate's DER bytes as 64 hex digits in either case, with `:` or spaces
  between the bytes allowed. A request is accepted only if it is `https`, its
  authority is an entry and, for a pinned entry, the certificate matches; for
  an authority that is listed but whose certificate is not the pinned one the
  library answers "cancel" itself (which also keeps the browser's interstitial
  and its "continue anyway" off the screen), and for any other server it
  touches nothing, so the load fails exactly as before. The decision is made
  for every request the overlay makes, measured for the page, a script, an
  image, `fetch` and an `EventSource` stream. Every authority has to be
  covered by `AllowedOrigins` as `https://host:port` (a later `Navigate` does
  not count, so the check does not depend on timing); an entry that is null,
  malformed, outside `AllowedOrigins` or whose pin is not a fingerprint -
  an empty string included - fails the overlay at `Create` with
  `AcceptCertificatesInvalid` and a message naming the entry, the way an
  unservable virtual host fails it, because ignoring such an entry or reading
  a bad pin as none are the quiet, weaker readings. An entry without a pin
  logs one warning per overlay: any process that takes that port over can
  pose as the server. A runtime without `ICoreWebView2_14` leaves the overlay
  working as it did without the option, with one warning. Uses
  `ICoreWebView2_14` (slot 106) and four members of its event arguments and
  the certificate, all proven by rows. Rows 204-226.
- Demo plugin: the F8 glass panel now shows the 1.13.0 behaviour of an
  interactive HUD, so an in-game test can see it. Its buttons have a CSS image
  cursor (a data: URL PNG with a hotspot and the `pointer` keyword as
  fallback); the panel is created with `ClickThroughWhileGameHoldsMouse`, so
  looking around in a raid works over it and it takes clicks while the cursor
  is free; and a new hotkey, "Force glass click-through" (F9 by default,
  configurable), flips `IWebOverlay.SetClickThrough` on it and tells the page.
  The switch is a hotkey and not a button because a forced panel cannot be
  clicked. The panel explains all of this in its own text. No library change; the demo needs
  1.13.0 anyway, as its dependency names the library's exact version.

### Fixed

Every entry below is fixed in 1.13.0: a consumer's own workaround for it can go
once the mod requires 1.13.0, and not before. (A 1.12.1 was committed in
between and never published; its two entries are the first two here.)

- An interactive HUD took the keyboard and the foreground from the game on
  every click, although its documentation promised the opposite. A HUD is
  owned by the game window, which lives on another thread, and Windows gives
  an owner and an owned window on different threads one shared input state -
  where `WS_EX_NOACTIVATE` does not hold. Two things moved the keyboard, each
  enough on its own: Windows' default answer to the click
  (`WM_MOUSEACTIVATE`), and the browser focusing its own child window for
  every press forwarded to it. A HUD now answers the click as not activating,
  and a hook on the overlay thread - the keyboard guard - refuses a HUD the
  keyboard focus and any activation that is not a click's. The page still
  gets every mouse button, hover, `focusin` and `document.hasFocus()`, and
  the wheel through Windows' "scroll inactive windows" setting; keys go to
  the game, so a text field in a HUD shows focus but cannot be typed into, as
  `Interactive` always said. A guard that cannot be set is reported once as a
  warning. Measured on 1.12.0 and on the build with the guard using the same
  probe, each half taken away again as a counterproof, and with the workaround
  a third-party mod ships for it applied on top. Rows 116-127.
- A mod that ships that workaround can keep its `MA_NOACTIVATE` answer and
  its refusing hook - like the library's, they only refuse - or drop them
  once it requires 1.13.0. While its hook is installed it is asked first, so
  with **Diagnostics / Log cursor state** on the library logs no refusal for
  what the mod's hook already turned down. The guard sees what the overlay
  thread does; code that calls `SetForegroundWindow` on a HUD from the game's
  thread still brings it to the front, and the library never does that.
- `SetShape` called right after `Create` was dropped, exactly as `SetBounds`
  was until 1.12.0: commands run before creations, so the window did not exist
  yet and the call returned without remembering anything. A consumer that
  parks a window with a zero-size rectangle immediately after `Create` could
  therefore get a window covering the picture, depending on timing. The shape
  is now kept and applied the moment the window is created, which is before it
  can be shown, so the first visible frame already has it - for a list, for a
  zero-size rectangle (nothing shown) and for a call that follows a list with
  `null` (the whole window, last call wins). A shape set once the window
  exists behaves as before and a shape still survives navigation, `Hide` and
  `Show`. Rows 141-146. A mod that held its `SetShape` back until `Ready` to be
  safe can call it right after `Create` once it requires 1.13.0.
- An interactive HUD showed the arrow for a CSS image cursor and for
  `cursor: none`. A composition-hosted window cannot let the browser set the
  cursor, so it answers `WM_SETCURSOR` for it - and the answer came from the
  system cursor id alone, which is 0 for both. It now asks the browser for
  its cursor handle (`ICoreWebView2CompositionController::get_Cursor`, vtable
  slot 7) when it answers, on the overlay thread, which is where the call is
  allowed. The handle is the browser's: the header says it can be freed, so
  it is set at once, never kept and never destroyed - nothing leaks, measured
  over 160 changes and 480 answers. A handle the browser names but has
  already freed is detected after it is set and falls back to the system
  cursor, then the arrow - never to a hidden cursor. `cursor: none` (no
  handle, system id 0) is not honoured and gets the arrow: a first version
  hid the cursor for it, and measured with a real mouse (row 140, `CIR4`,
  runtime 158.0.4370.61) the browser went on giving that answer after the
  pointer was back on the plain page, which left the player with no cursor
  over the HUD. A fully transparent image cursor does not hide it either:
  measured on a real desktop (rows 269-274), the browser reports it like
  `none` (no handle, system id 0) and the player sees the arrow. The cursor
  cannot be hidden over an interactive HUD; see `docs/API.md`. A call that
  fails keeps the old path.
  The window answers only over its client area now; elsewhere the system
  does. Only interactive HUDs are affected: a display-only HUD is
  click-through and never asked for a cursor, and a window with a frame
  hosts the browser in a child window that sets the cursor itself. A consumer
  read the cursor through private fields to get this and can drop that once
  it requires 1.13.0. Rows 130-140.
- The per-frame click-through pass wrote the window style from the main thread
  while holding the lock of the window list. A style written from another
  thread sends messages to the window's thread and waits for them, and the
  overlay thread takes the same lock when a window unregisters - so a window
  closing at the wrong moment could leave both threads waiting for each other.
  Derived from the code and measured only as far as the wait itself (a style
  write from the main thread takes as long as the busy overlay thread does,
  row 164); the deadlock was not reproduced. The pass now only posts the change
  and the style is written on the overlay thread; nothing else about
  `ClickThroughWhenUnfocused` changed. A mod that wrote the style itself from
  a worker thread to avoid the wait can move to `SetClickThrough` (see Added)
  once it requires 1.13.0.
- Three defects of the page's `window.overlay`, found by a consumer that
  worked around each in its own page, and that page can drop each workaround
  (copying the handler list, catching errors to log them, stringifying objects
  itself) once the mod requires 1.13.0; on an older library the workaround
  stays. Rows 169-179.
  - A handler that removed itself with `overlay.off` during delivery made the
    next handler of that channel miss the message, because delivery walked the
    live list. It now walks a copy taken before the first call, so a removal
    applies from the next message on.
  - An error thrown by a handler - of `overlay.on`, the `{ latest: true }` kind
    too - was swallowed, as was the reason a responder of `overlay.onRequest`
    rejected with. It is now thrown again from a timer, so DevTools,
    `window.onerror` and the page diagnostics see it as an ordinary page
    error, and the other handlers still run. A failing responder still answers
    the mod `null` at once.
  - `overlay.send(channel, {a: 1})` arrived as `[object Object]`. Plain
    objects and arrays are now sent as JSON text, for `send`, for the payload
    of `request` and for what a responder answers; strings, numbers and
    booleans are as before and `null`/`undefined` are `null`. A `Date`, a
    `Map` or a class instance keeps `String(v)`. `JSON.stringify` throwing (a
    cycle, a BigInt) falls back to `String(v)` and reports the error as above
    instead of breaking the send.
  - The array case and the other observable changes are listed under Changed.

- `Hide` on a panel called `SetForegroundWindow` on the game whenever the
  panel's view existed, whether or not the panel held the front. A panel that
  was already hidden, one that was never shown (`StartHidden`) and one the
  player had left for another application therefore pulled the game over
  whatever was in front - reproduced without input, three rows failing on the
  unchanged build (rows 233-235). A window now asks, before it goes, whether
  the foreground is itself or inside it, and hands it to the game only then.
  The same rule applies to a HUD, which never gave anything back before ("it
  never had it"): a HUD can hold the front through a path the keyboard guard
  cannot see, the game's own thread calling `SetForegroundWindow` on it, and
  is then hidden or disposed like a panel - the game gets the front and the
  keyboard. A window the HUD owns, such as an open file dialog, is not "inside"
  it and the library does not take the front from it (hiding the HUD hides it
  too; what Windows activates then is not measured). For a panel an owned
  window - DevTools, a file dialog - does count (the owner chain is walked up
  to the panel; the panel is itself owned by the game, so the root owner would
  never be the panel), so a panel hidden with its own
  DevTools in front still gives the game the front, as before (rows 238, 263);
  another application's window and the game's own are never taken from. Disposing a window follows the same rule. Measured on the
  unchanged build, Windows' own rule hands an owned window's front to its owner
  when it goes, so the HUD rows (227, 230) pass there too: the explicit call
  makes that independent of what else is in the z-order, it is not what fixes a
  failure that was seen. Rows 227-238 and 263-264 (237 needs real input; it ran
  on a second machine with a real desktop and passed in both passes). The HUD
  half is a defensive change: no failing baseline exists for it, on either
  machine. The panel's owned window (row 238, `HB11`) is the part that did
  fail on a real desktop, against the first 1.13.0 build; it is fixed in this
  release. A mod that guarded its own `Hide` against pulling the game
  to the front can drop that once it requires 1.13.0.

- **Bounded log lines for what a page can trigger.** A certificate error of
  an authority `AcceptCertificates` does not cover is logged once per
  authority, at most 16 times; for an https authority the page's path is not
  written, any other URI is shortened to 200 characters. The budget is shared
  and first come, so a page can use it up and hide a real misconfiguration
  from the log: the line is a diagnostic hint, nothing depends on it. The
  existing warnings for a blocked download and a blocked navigation shorten the
  URL to 200 characters. A page decides how many requests it makes and how
  long their URLs are, so what reaches the log is bounded here (row 267).

- **An IPv6 `AcceptCertificates` authority matches.** The authority key keeps
  the brackets of an IPv6 host, writes it in its short lower-case form and cuts
  a zone id, on both sides of the comparison, so `[::1]:6969` equals what the
  request URI gives. Checked in row 218 (the rules themselves, no browser); no
  row serves a real https page from an IPv6 address.
- **IPv6 origins no longer depend on the runtime.** `Uri.Host` spells an IPv6
  literal differently per runtime - .NET Framework 4.8 gives the expanded
  form (`[0000:0000:0000:0000:0000:0000:0000:0001]` for `[::1]`) where .NET 9
  gives `[::1]` - and the browser's `window.origin` follows the URL Standard
  (`[::1]`, lower case, the first longest run of two or more zero pieces
  written as `::`, no embedded IPv4 notation, no zone). The library now parses
  the address itself and writes it that way, in the `UserScript.Origins`
  comparison, in the `AcceptCertificates` key and its log text and in the
  navigation filter's origin, so the comparison is the same on every runtime
  the library runs on, the game's Mono included. Rows 275-276 (the spellings
  that differ between runtimes, through reflection, against the URL Standard's
  strings and the page's own `window.origin` for `[::1]`).

### Notes

- `docs/API.md` now spells out what `SetShape` means: null or an empty list is
  the whole window, a rectangle with no area is nothing, the shape survives
  navigation, `Hide`, `Show` and `SetBounds`, it is not scaled when the game
  changes its resolution (set it again), and what units each side uses. Each
  point was checked against the code; none changed.
- Measured while building the above: `WS_EX_TRANSPARENT` alone does not take
  the interactive HUD - created without `WS_EX_LAYERED`, as it still is - out of
  hit-testing; both bits are needed, so the library sets both when a HUD goes
  click-through and clears both when it comes back, which restores the style
  it was created with. Only these two bits are written, only when what is
  wanted changes, and never again per frame. A mod that sets them itself on our
  window meanwhile is not corrected until the library's own wish changes, so
  it should move to this API and stop. The picture stays through the switch
  and back: measured on a second machine with a composited desktop (row 158);
  on a desktop that is not composited `hud-clickthrough` reports that row
  `INCONCLUSIVE`.
- Measured with `AcceptCertificates`: the browser remembers "always allow" for
  a host and a certificate for the rest of its session, and the memory is not
  the overlay's. A second overlay of the same browser loads the same server
  without the option, a wrong pin in it is never consulted because the browser
  does not ask again, the memory outlives the overlay that caused it, and it
  is per host and certificate, not per port. That is measured within one
  browser session; whether the runtime keeps the decision in the profile across
  a restart with the same user data folder was not measured (every probe run
  uses a fresh certificate), so treat "for the session" as the least it does. The second browser the library
  starts beside a transparent overlay has its own session and refuses the
  server. A different certificate on the same host is still checked, so a
  stand-in server needs the real certificate's private key to profit. The
  library does not clear the memory (`ClearServerCertificateErrorActions` is
  not bound). Rows 220-226. The pin is therefore a check on the first answer
  only: a certificate another overlay or mod has already had accepted for the
  host, on any port, loads without the library being asked. Accepting a
  server also opens it to every page the overlay may load, so do not combine
  the option with remote `AllowedOrigins`; and a server that so far was only
  reached through `Navigate` must be listed in `AllowedOrigins` as well, or
  the overlay fails at `Create`.
- Measured and now documented (`docs/API.md`, `docs/RECIPES.md`,
  `docs/TROUBLESHOOTING.md`; rows 128-129): from an interactive HUD owned by
  the game, a `<select>` list, colour and date pickers, a tooltip and the
  context menu open, take clicks inside and close without taking the front or
  the keyboard from the game; a real click on `<input type="file">` opens the
  system file dialog on the overlay thread, modal to the HUD, which takes both
  until it is closed and then hands them back; `OpenDevTools` opens a window of
  the browser without taking the front. The library cannot block that
  dialog. `docs/API.md` gives a capture listener, installed through
  `UserScripts` (`TopFrameOnly = false`), that stops a cooperative page from
  opening it by accident; a page that wants to can get around it, and it
  covers neither shadow DOM, label clicks nor `showOpenFilePicker`. No behaviour changed.

- Version note: 1.12.1 - the keyboard guard for interactive HUDs - was committed
  and never published on its own. Its two entries are the first two under Fixed
  and its Forge note the first of the Forge notes. The library was built
  with that version number (`PluginVersion`), and a copy may have been handed
  out privately: it has the keyboard guard and none of the other 1.13.0
  members, nothing should depend on it, and a mod that needs the guard
  requires 1.13.0.
- Written down from measurements, no behaviour changed (rows 239-262, modes
  `script-dialogs` and `page-facts`; details in `docs/API.md`,
  `docs/RECIPES.md`, `docs/INTERNALS.md` and `docs/TROUBLESHOOTING.md`):
  - Script dialogs: `alert` returns `undefined` at once, `confirm` `false`,
    `prompt` `null`, in a panel and in an interactive HUD; no warning is logged; a `beforeunload` handler does not hold a
    navigation back (measured without user activation only).
  - One thread serves every overlay of every mod: a handler on the default
    dispatch that slept 800 ms made another overlay's round trip take about
    660 ms instead of 50, `Dispatch = Manual` and the deferred `OnRequest`
    answered from a worker did not. The limits of a request: the page's
    deadline is 5000 ms unless it passes one and a late reply is dropped; the
    mod's `Request` deadline is 5000 ms unless it passes one, checked by a
    sweep every 250 ms, and a late answer is ignored.
  - `Hide` leaves the page running: scripts and the message bridge continue,
    timers are throttled to about one tick a second, no frame is drawn. A HUD
    parked with a 0 x 0 shape keeps drawing frames at the full rate. A second
    browser costs about six processes and 258 MB (row 34, older).
  - The shim buffers nothing and drops a message to a channel with no handler;
    `Retain` is replayed on every load of the top document, to the handlers
    registered by then; a same-origin frame has its own `window.overlay`, hears
    nothing the mod posts and reaches the mod only through `top.overlay`.
  - Pages of one origin share `localStorage` and its events; a window in the
    second browser sees other storage; a virtual host's file changed on disk was
    read again within the session; the library does nothing about the cache.
  - Blocked downloads: every one that reaches the library is a warning of its own
    and nothing is collapsed; the browser itself hands over only the first of
    several scripted downloads from one loaded page. The XML documentation of
    `AllowDownloads` said blocked attempts are logged "once each", which read
    as once per URL or once per overlay; it now says what the code does.
- New recipes in `docs/RECIPES.md`: a modal interactive HUD (what frees the cursor
  for a HUD, what stays the mod's job, what to release on `Failed`, `Closed` and
  at raid end), what 1.13.0 offers instead of each workaround, and answering
  the page from a worker without holding the shared thread.

## [1.12.0]

### Forge version notes

- A frameless window can now be moved and resized from its own page, natively
  and remembered like a framed one, and a window a mod places itself stays
  where it was put. Shaped by the first third-party mod built on the library:
  every change here answers something its code had to work around. Nothing
  changes for a mod that does not use the new members or call `SetBounds`.

### Added

- The page's `overlay.beginMove()` and `overlay.beginResize(edge)` - a
  frameless window's own title bar and resize corners. Called from a
  pointerdown handler, they hand the gesture to the library, which takes the
  mouse from the browser and places the window from the cursor's screen
  position until the button is released: no round trip through the mod per
  mouse movement, independent of Unity's `Screen` size, held to the minimum
  size, and the end of a gesture that moved the window remembered exactly
  like the end of a frame drag. Each call returns a promise that settles once
  when the gesture ends - `'moved'`, `'unchanged'` or `'refused'` - because
  the page itself is told nothing: once the library holds the mouse, the
  browser sends it no `pointerup`, `pointercancel` or `lostpointercapture`
  (measured). Refused: a request that arrives with the button already up, one
  made while another gesture runs, an unknown edge (warned once per overlay),
  a HUD's page, and touch or pen presses - mouse only. Rows 93-99 and
  108-111, with real mouse input on one monitor.

- `OverlayOptions.MinWidth` / `MinHeight` - the smallest the window may
  become: the size it opens at, the player resizing a framed window, a page's
  `beginResize`, `SetBounds` and a remembered size. 0 keeps the library's
  floor of 200 x 150. Not for HUDs, and not larger than the screen.

### Fixed

- `SetBounds` called right after `Create` was dropped: commands run before
  creations, so the window did not exist yet, and a mod's chosen spot never
  arrived. It is now applied when the window first appears - a spot on no
  screen falling back to the default, as a remembered one does - and two
  early calls each keep what the other named. Rows 100, 112 and 113.

- With `RememberBounds` off, every `Show` re-centred the window, undoing a
  `SetBounds` - although its documentation has always said a mod's spot wins
  for the rest of the session. It now does; a call that names nothing does
  not count. Rows 101 and 111.

  Both are behaviour changes for a mod that calls `SetBounds`, made because
  the documented promise is the contract and the code broke it: such a mod
  now gets its window where it put it, where 1.11.0 dropped or undid the
  call. No shipping consumer of ours calls `SetBounds`; the first third-party
  one did, and lost its saved position on every open to both.

### Changed

- The quickstart and `examples/PanelPlugin.cs` make their hotkey a close
  key, and the template says why it calls the overlay's `Toggle()` rather
  than keeping a flag. Both gaps showed up together in a third-party mod
  built from the quickstart: its hotkey could not close the window it had
  opened, and after Escape the next press did nothing, because its own
  "open" flag never heard about the close. `AGENTS.md` gains the matching
  rules, and three more: no `SetBounds` from mouse events, no callbacks of
  the page's own on `window.overlay`, no settings in `localStorage` of a
  `LoadHtml` page.

- The XML documentation of `CloseKeys`, `KeyPressed`, `LoadHtml`,
  `SetBounds`, `Frame` and `CloseKeysFor` says what a consumer reading
  IntelliSense needs. Only keys that type no character, or keys with Ctrl or
  Alt held, ever reach the library from a focused overlay - measured for a
  plain letter, Ctrl and Alt with that letter, F8, F9, F10 and an arrow
  (rows 103-107 and 114-115), the rest being WebView2's documented rule. So a
  plain letter hotkey cannot close one, although `CloseKeysFor` promised
  "the same press closes it again". A close key hides the window without
  asking the mod, and an inline page has no storage at all, which a
  `try`/`catch` turns into silence. `TROUBLESHOOTING.md` gains the three
  symptoms.

- `docs/TROUBLESHOOTING.md` names driver-level frame generation (AMD Fluid
  Motion Frames, Lossless Scaling, NVIDIA Smooth Motion) as a cause of
  stutter at unchanged frame rate while any overlay window is up - the first
  field report of its kind, from a QuestMarkers player - with the likely
  mechanism and the player-side fix. Nothing in the library changes: a
  separate window over the game cannot avoid it, and the README's
  requirements point there.

### Notes

- Rows 93-115. Counterproofs, fault put back and row watched failing: the
  drag request unrouted (rows 93 and 95), the resize minimum removed (row
  94), the save at the end of a gesture removed (row 95), the button check
  removed (row 97's refusal), the pending `SetBounds` dropped (row 100), the
  old `Show` condition restored (row 101), the library floor instead of the
  mod's minimum (row 102), a press without movement saving (row 108), the
  promise left unsettled at the end of a gesture (row 109), an empty
  `SetBounds` opting out of re-centring (row 111), early calls overwriting
  instead of merging (row 112), and the fallback for an early spot on no
  screen removed (row 113). Row 102's first version passed with its fault in
  place, because Windows enforces a framed window's minimum track size on
  `SetWindowPos` as well; it now uses a frameless window. The first versions
  of rows 112 and 113 passed with theirs in place too, because the window was
  created before the calls arrived; they now hold the overlay thread while
  the calls are queued. Rows 96, 98 and 99
  have no counterproof, nor do the once-per-overlay warning, the re-check of
  the button after taking the mouse, and pending bounds being ignored on a
  HUD. Rows 103-107, 110 and 114-115 measure the browser, not a fix, and have
  no counterproof by nature.

## [1.11.0]

### Forge version notes

- A mod can now ask whether a message entered the library's queue
  (`TryPost`) and how a `Show` or `Hide` ended (`Show(cb)` / `Hide(cb)`), a
  flooding mod is refused at its own share of the command queue instead of
  every mod's, the exclusive-fullscreen refusal is no longer dead by
  construction in the game, and the library is quieter on the way out.
  Nothing changes for a well-behaved mod that does not use the new members.

### Added

- `IWebOverlay.TryPost` - the three `Post` overloads with an answer: true
  when the command entered the library's command queue, false when it did
  not and will not (disposed handle, or the queue refused it). Consumer
  wishlist entry 28. True is admission, not delivery - the XML doc lists what
  can still lose a queued message - and false means retry later, never fall
  back. During shutdown the answer is true, like every other call's silent
  acceptance: two methods giving opposite answers to one question would have
  been the trap. Rows 79-80.

- `IWebOverlay.Show(Action<VisibilityOutcome>)` and
  `Hide(Action<VisibilityOutcome>)` - the visibility commands with an answer,
  settled exactly once: `Applied`, `AlreadyThere`, `RefusedFullscreen`,
  `Superseded`, `Failed`, `Disposed` or `QueueRefused`. Consumer wishlist
  entry 29. The answer travels like a script result (main thread, manual
  pump, delivered after Dispose), a request made before the browser view
  exists waits for it and is answered before `Ready` - which is every
  consumer's first request, whether it runs before the creation or while the
  creation waits for the view - and there is deliberately no order promise
  between the answer and the `VisibilityChanged` it caused: under manual
  dispatch a pump that finds both waiting delivers the answer first.
  `VisibilityChanged` itself is untouched. Rows 84-92.

- `examples/` - three copy templates sized like a real first plugin, compiled
  verbatim by the same check that holds the quickstart: `PanelPlugin.cs` (a
  hotkey window with raid-suitable options), `HudPlugin.cs` (a transparent
  click-through HUD, with the hideout decision as a comment), and
  `WebOverlayGate.cs` (the complete soft-dependency gate, so nobody has to
  build it from prose again - `docs/SOFT-DEPENDENCY.md` now points at it
  instead of at files in other repositories).
- `AGENTS.md` - an imperative contract for AI coding agents building a
  consumer mod, which a first-contact assessment identified as the actual
  reader of this repository: do this, never do that, copy a template, ignore
  the historical reports. The README links it.
- A **Used by** section in the README naming the shipping consumers -
  CraftQueue, ModProfiler, QuestMarker, RaidReviewOverlay, ScopeRangefinder's
  studio next. A library without visible users reads as a library without
  users.

### Fixed

- The command queue's bound is per overlay first. 1.10.0 bounded the queue
  at 4,096 and said a flooding mod "costs itself, not every mod in the
  process" - which was true of the heap and false of the isolation: the
  queue is one queue for every overlay of every mod, so the first mod to fill
  it had every other mod's next `Show`, `Hide`, `LoadHtml` or `Post` refused,
  and its one warning named nobody. Now each overlay has a share of 1,024
  under the kept ceiling of 4,096; a flooder is refused at its share with a
  warning naming the overlay and its mod - repeated at most once a minute
  while the flood lasts, and again for a flood an hour later - obligations
  (a Dispose, a page answer) never count against a share, and the ceiling
  still holds above every share, refusing with the queue-wide warning that
  names nobody. What a neighbour cannot be spared is the wait behind the
  flooder's backlog - one queue, one thread, about a tenth of a second at
  the measured rate. Latent rather than observed: every shipping consumer
  throttles. Rows 81-83; row 78 re-proven against the share.

- The exclusive-fullscreen refusal fires in the game. The plugin's probe read
  `Screen.fullScreenMode` on the overlay thread, and that is not one of
  Unity's thread-safe bindings (`get_width` is marked `IsThreadSafe`;
  `get_fullScreenMode` is not); the throw was swallowed as "supported", so
  `Show()` never refused anything in the game - rows 31 and 49 replace the
  probe in a non-Unity host and proved only the seam, and every consumer
  still guarded on the main thread, which is why nobody noticed. The plugin's
  `Update` now caches the answer and the probe returns it; a probe that
  throws is said under Diagnose. `WebOverlayPlugin.IsDisplayModeSupported`
  reports the cached value and is safe from any thread. Reasoned from the
  binding metadata, not measured in the game, which apparently never enters
  the mode - the row is in the manual section.

- Quiet shutdown holds on every settle path. `Closed` fired for a visible
  window torn down on the way out, the one event without the gate; a
  `Show()`/`Hide()` still queued when shutdown began ran and raised; a script
  answer settled by the closing went out inline; and main-thread dispatch
  tested the pump before the shutdown flag, so after the plugin took the pump
  away every event and answer fell through to inline delivery on the overlay
  thread. All four keep the rule now: nothing wakes a consumer during
  shutdown. Row 92 and the extended row 21 (Q3, Q4).

- A `Show()` in the moment between the window and the browser view showed
  an empty popup and reported it visible before `Ready`. `Show` and `Hide`
  now defer on the view rather than on the window, so the window appears
  with its browser view rather than as a bare popup. Not exercised by the
  probe: the moment is a few hundred milliseconds inside creation, and
  nothing in the public API distinguishes a window shown before its view
  from one shown with it. Row 85 exercises the same deferral for the other
  ordering, commands queued before the creation runs.

- `Show()` on a failed overlay recorded "wanted" and was swallowed, so the
  next `Toggle` hid a dead window and fired `Closed` for it; the comment
  promised a re-run that only creation performs. The desired state is left
  alone on a failed overlay, and a `Show(cb)` there answers `Failed`. Row 89.

### Changed

- The README quickstart creates its overlay with raid-suitable options -
  size, `FreeCursorWhileShown`, `ClickThroughWhenUnfocused`,
  `DispatchOnMainThread`, each with the reason in a comment - instead of a
  bare `new OverlayOptions()`. The bare form was the file people (and
  agents) actually paste, and every one of its defaults was a documented trap
  the demo already avoided. `OverlayOptions` itself now carries the same
  guidance as a class-level doc comment, because a consumer referencing the
  installed DLL reads IntelliSense, not GitHub.
- The dated review reports left the repository (`docs/reviews/` is ignored
  now): for a newcomer they read as a list of current bugs, and for a coding
  agent as findings to "fix" - both wrong, since what came of them is in the
  changelog and the fault table. `INTERNALS.md` says where the history went.
- The roadmap section is gone. The library is feature-complete; anything new
  starts as a consumer wish, the way everything here has.
- One last wording slip in the `WebOverlays` class comment - the game is
  Escape From Tushonka, and the XML file ships that sentence into
  IntelliSense.

### Notes

- Rows 79-92, and row 78 re-proven. Counterproofs, in the ledger's own
  convention of putting the fault back: the handle discarding the host's
  answer (row 79), the share raised to the ceiling (row 81), the run-time
  disposed check removed (row 84), the failed-first precedence removed (row
  89), and `Closed` ungated again (row 92 and Q3). Not counterproven on its
  own: the "never answered during shutdown" half of row 92, which two gates
  guard - the window's settle helper and the handle's - so removing either
  alone proves nothing.
- The first design for entry 29 - visibility made un-droppable by letting the
  handle own the desired state - was refuted before it was built: the window
  changes that state itself on the close key, on `WM_CLOSE` and on the
  fullscreen refusal, and every toggle consumer would have needed two key
  presses. The record is in the wishlist answers; the refused design is
  written down so it is not rediscovered.


## [1.10.0]

### Forge version notes

- A hardening release. Downloads are now blocked by default (a page over a
  game has no business writing files), a mod can finally tell when its
  channels are dead, and several ways a misbehaving page or mod could confuse
  the library are closed. Nothing changes for a well-behaved mod.

### Added

- `IWebOverlay.ChannelsFailed` and `ChannelsAvailable` - the consumer finally
  learns when the channel shim could not be installed. The overlay itself
  keeps working (window, raw `Post`/`MessageReceived`, scripts); what is dead
  is everything built on `window.overlay`, and until now the only trace was a
  log line the mod never saw. Latched exactly like `Failed`, so a late
  subscription still hears it; `ChannelsAvailable` is null until the answer
  is in, then true or false for the overlay's lifetime.

- `OverlayOptions.AllowDownloads`, default **false** - and the default is the
  point: a page-initiated download is now cancelled, its UI suppressed, with
  one warning naming the URL. This is a deliberate tightening of a security
  default, the one kind of behaviour change a minor release makes: every page
  here is the mod's own, and a mod that wants bytes on disk serves them from
  a virtual host or fetches them itself. On a runtime from before 2021 there
  is no download control; downloads then stay browser-managed and the log
  says so. One new proven vtable slot (add_DownloadStarting, absolute slot 75
  on ICoreWebView2_4 - row 77).

### Fixed

- Navigation completions are matched by WebView2's own NavigationId, not by
  position alone. The observable defect: a page-initiated navigation that the
  origin filter refuses used to have its cancellation reported as *the page
  still on screen* having failed to load - a false failure report about a
  healthy document (row 74; the counterproof shows the false report without
  the check). The positional guard stays; the identity check rides on top,
  and falls open on a runtime whose args refuse the id rather than strand
  the page.

- The overlay thread's command queue is bounded (4096, like the main-thread
  event queue): a consumer posting in a hot loop now costs itself dropped
  commands and one warning, not every mod in the process an unbounded heap.
  Obligations are never dropped - a `Request` or `ExecuteScript` refused by a
  full queue is answered `null` immediately, keeping "answered exactly once"
  true under flood, and disposals always run. Creations stay unbounded,
  deliberately: each pending entry is a consumer-held handle, so the consumer
  pays first, and refusing one would need a failure path into a window that
  does not exist yet - past 64 the backlog is named in the log instead.

- `BoundsStore` honors the mutex it takes. On a two-second timeout it used to
  write anyway - without the lock, which is the torn file the mutex exists to
  prevent - and then release a lock it never took. Now: one warning, no
  write, and the next save works (row 72).

### Notes

- Rows 72 to 78. Every fix has a counterproof - the fault put back, the row
  watched failing - with two honest exceptions written into the rows
  themselves: the adverse completion ordering behind the NavigationId check
  could not be provoked across mod-issued navigations on runtime 151 (row 73
  is regression coverage; row 74 is the deterministic flavour, and it bites),
  and the shim-failure rows run through a test seam, because a real browser
  never rejects the library's own shim on demand (row 75 proves the signal
  path).


### Changed

- Packaging no longer touches the live installation, and no longer trusts one:
  both builds run with `DeployToSpt=false`, and the quickstart check compiles
  against the freshly built DLL in an isolated SPT-shaped staging structure
  rather than against whatever happened to be deployed. An updated outside
  assessment caught both halves - a packaging run used to deploy as a side
  effect, and the check used to prove the wrong binary. Verified by running
  the chain and watching the live DLL's hash and timestamp not move.
- The README inside a release zip has its links pinned to that release's tag
  at packaging time, so a v-old zip never shows v-new documentation. The
  repository copy keeps pointing at `main`, which is what a browsing reader
  wants.
- The dated review reports moved to `docs/reviews/`, and their
  historical-snapshot banners no longer claim every finding was addressed -
  the open ones recur in newer reports until a release closes them, and the
  banner now says so.
- The real-files recipe is complete end to end: where the folder lives
  relative to the mod DLL, the csproj lines that copy the page files to the
  build output, and the layout the release zip needs - plus the reason to map
  `web/` rather than the plugin folder itself.
- Installation links the actual download; problem reports have an explicit
  destination (GitHub issues), and security-sensitive ones a private one -
  the repository's *Report a vulnerability*, which is enabled.


## [1.9.1]

### Forge version notes

- Documentation release: a landing page a newcomer can act on, a quickstart
  that really compiles, and IntelliSense for the API. Nothing in the library's
  behaviour changed.

### Changed

- The README is a landing page again instead of a 750-line reference: what the
  library is, a compatibility box, installation, a quickstart, the demo, and a
  map of the documentation. The reference moved next door -
  `docs/API.md` (members, options, events, channels, threading, ordering),
  `docs/RECIPES.md` (HUDs, shaping, real files and fonts, preview,
  performance, security), `docs/TROUBLESHOOTING.md` (by symptom, ending in
  what a useful bug report contains), and `docs/INTERNALS.md` (how it works,
  and the review history). The content itself moved rather than being
  rewritten; every "see above" that the split severed now points at the file
  it means.

- The quickstart is a complete plugin - reference block, hotkey, failure
  handling, `Dispose` on shutdown - and it is not trusted but extracted:
  `tools/Check-Quickstart.ps1` reads the two marked blocks out of the README
  and compiles them verbatim against a real SPT installation. An outside
  assessment found the previous example produced six compiler errors as
  pasted, defined a method nothing called, and disposed nothing; each of
  those is now either in the example or impossible to reintroduce silently.
  The check was proven the same way as every other one here: break the
  example, watch it fail, restore it.

- Review reports under `docs/` are marked as what they are - dated snapshots
  of the commit in their header, whose findings the following releases fixed.
  `docs/INTERNALS.md` says where the current truth lives instead.

### Added

- `Anvil-WebOverlay.xml` ships in the release zip next to the DLL, so a
  consumer referencing the installed library gets the documentation comments
  as IntelliSense rather than as a website.

### Notes

- The build is warning-clean again: generating the XML surfaced one cref that
  named a member `IWebOverlay` does not declare, and four fields of the
  settings-menu attribute bag that only reflection ever reads.

## [1.9.0]

### Forge version notes

- Mods can now serve their page and their fonts from separate folders, instead
  of mapping a whole plugin directory to keep the fonts working.
- A new setting reports what a mod's page says went wrong inside itself - a
  script error, or a font that would not load. Off by default, behind Advanced.

### Added

- `VirtualHost.Access`, taking `HostAccess.DenyCors` (the default, and what
  every mapping has always had), `Deny` or `Allow`.

  Web fonts are fetched in CORS mode by specification, so under the default a
  `@font-face` on a second host of your own is refused - the page renders in a
  fallback and nothing says so. The only way out was one host for everything,
  which for one consumer meant mapping its whole plugin folder, DLL and user
  JSON included. Its own review flagged that and it could not be fixed.

  It is an enum rather than a flag because there are three kinds and the
  stricter one has been asked for too. `Allow` is not free: it is the folder
  answering `Access-Control-Allow-Origin: *` to every origin in the overlay,
  including any remote origin in `AllowedOrigins`, so it wants a folder holding
  only what the page may read.

- `Diagnostics / Log page problems` - a script error, an unhandled rejection, a
  console error or a font that would not load, reported from inside the page and
  written to the log, rate-limited, with the window named. Off by default and
  behind Advanced, like its neighbour. The hooks are part of the script a
  window is created with, so switching it on reaches windows opened afterwards -
  not one already on screen, and not merely its next page.

  Nothing inside a document reached the log before this. `Failed` and
  `FailureMessage` describe the window; the page could be rendering in the wrong
  font, having thrown on every frame, and the only report was a player saying it
  looked wrong.

### Changed

- The README states the channel ordering guarantee, which was never written
  down: sends are ordered across channels and not merely within one, because
  every one of them goes through a single queue. `Retain` replays first,
  `LatestOnly` keeps the position of the message it replaces.
- The default window geometry is documented where someone deciding not to set a
  size will read it - on `Width` and `Height` themselves. 80% by 85%, centred,
  is exactly where a first-person game reads the mouse, and it cost the
  1.8.6-1.8.8 series to find.
- `docs/SOFT-DEPENDENCY.md` names the straddle body that three consumers had
  each arrived at independently, extends its version table to patch granularity,
  and says which versions were never released. It also states the half of the
  rule that is easier to miss: a version gate answers whether a member
  *behaves*, not whether it exists - `ClickThroughWhenUnfocused` existed two
  releases before it worked.
- `tools/Audit-SoftDependency.ps1` ships here now rather than in a consumer. It
  is the build-time check for the rule above, and it gained the missing half:
  a gate body that may be inlined carries its library references into a caller
  that is not the gate, so it must be `NoInlining` - proven by removing the
  attribute from a real consumer and watching the audit fail.

  That new check was written on PowerShell 7 and died on Windows PowerShell
  5.1, which is the host the documented csproj snippet actually invokes:
  `MethodImplAttributes` is backed by `UInt16`, and 5.1 throws
  `InvalidCastException` on `-band` over such an enum. So a consumer wiring it
  in as told got a failing build step rather than an audit. Both sides are cast
  to `int` now, and the check is re-proven on 5.1 the same way it was on 7 -
  reported from another session, where it actually bit.

  The same script then refused to start at all on a machine whose BepInEx came
  from the release page: a download carries a `Zone.Identifier` stream, and
  `Add-Type -Path` will not load a DLL marked that way - `operation is not
  supported`, 0x80131515, naming `Mono.Cecil.dll` rather than anything the
  consumer did. It reads as a broken script on a machine where nothing is
  wrong. The assembly is loaded from its bytes now, which have no zone to
  check; proven by writing the stream onto a copy and watching the old line
  fail and the new one pass against that same file, on both hosts.

### Notes

- Rows 63 to 71. Two of them settle questions this repository had been carrying
  as comments: that the ordering guarantee is what the README now claims, and
  that `DENY_CORS` rather than `DENY` is the right default, because an inline
  page really cannot reach a `Deny` folder. Row 70 is the original bug, now one
  log line.

## [1.8.10]

### Forge version notes

- Fixed: a half-transparent panel turned solid the first time the mouse was
  handed back to the game, and stayed solid.

### Fixed

- `ClickThroughWhenUnfocused` discarded `Opacity`. Letting the mouse through
  means making the window layered, and a layered window paints nothing until
  its attributes are set - so they were set, to fully opaque. Nothing writes
  the alpha again after the window is created, so the fade was gone for the
  session. It now writes the alpha the mod asked for.

- A navigation the origin filter refused threw away the target of the page
  that was still on screen. The browser accepts the request and only the
  filter turns it down, so the old document stays - but the overlay then
  reported `IsPageLoaded` false about a window that was showing a page,
  buffered every send into nothing, and counted the next `LoadHtml` as a first
  page rather than a retarget, which let that buffer run into it. It now
  restores the previous target, exactly as it already did when the browser
  refused the request outright. A first navigation still has nothing to come
  back to and still forgets.

- The diagnostic line that names the foreground window asked whether that
  window wanted the cursor, not whether it was one of ours. A panel that had
  only asked for click-through was reported as some other application's
  window - in the one line written to identify it.

### Notes

- Rows 59-62. Both fixes were checked by putting the fault back: without them
  row 59 reports `IsPageLoaded=False` with sends vanishing, and rows 61-62
  report alpha 255 for a panel that asked for 128 and never get it back.

## [1.8.9]

### Forge version notes

- The one setting this library shows is now behind the settings menu's Advanced
  switch, where a diagnostic belongs. Players see nothing from it.

### Changed

- `Diagnostics / Log cursor state` is marked advanced. It answers one kind of
  bug report - "the mouse stopped working while a panel was open" - and is of
  no use to anyone not writing that report. It is also the only setting this
  library binds, so an ordinary player's settings menu now shows nothing from
  it at all, which is the right amount for a library that consumers install on
  a player's behalf.

  It stays rather than being removed: this release series exists because that
  bug could not be told apart from correct behaviour without knowing which
  window the system had in front, and the switch is what answered it.

## [1.8.8]

### Forge version notes

- Fixed: with a panel open, a menu that shows the mouse pointer made the
  library rewrite the window twice per frame for as long as the menu was up.

### Fixed

- `ClickThroughWhenUnfocused` acted on a contested reading of the cursor. When
  two parties write it in the same frame - a configuration menu showing the
  pointer, the game hiding it again - the answer alternates at frame rate, and
  1.8.7 dutifully rewrote the window's extended style each time: two
  `SetWindowLongPtr` calls plus a `SetLayeredWindowAttributes`, about a hundred
  times a second, on a window owned by another thread.

  Neither reading is wrong. The state is contested, and the honest answer to a
  contested state is to keep the last settled one, so the belief now changes
  only after the same answer has held for eight frames - about a tenth of a
  second, below noticing, and an alternating answer never gets a run that long.

- The per-frame pass ran twice per frame. `Update` and `LateUpdate` both called
  the same routine, and the click-through check, the mouse observation and the
  diagnostic line rode along with it. `LateUpdate` exists only for the fallback
  that keeps writing the cursor; a second look in the same frame learns nothing
  and doubled the cost of everything above.

### Changed

- The cursor diagnostic holds itself to one line per second and says how many
  changes it skipped. It printed on every change, which is correct until
  something changes every frame - and then the instrument that was supposed to
  explain the flood becomes it. The switch stays off by default.

### Notes

- Rows 57 and 58: an answer that alternates on every frame leaves the window
  style untouched, and a change that settles still takes effect. The probe
  gained a way to ask for frames, because a rule expressed in frames cannot be
  tested by a single call.

## [1.8.7]

### Forge version notes

- Fixed: a panel that lets the mouse through could not be clicked again
  afterwards. It now only does so while the game has the mouse, so in menus it
  behaves like any other window.

### Changed

- `ClickThroughWhenUnfocused` now engages only while the game actually holds
  the mouse - cursor hidden or locked, the way it is while the player is
  looking around.

  As shipped in 1.8.6 the option cost a clickable window outright: once the
  panel lost the foreground, nothing could give it back but its hotkey. That
  was never the intent. The trap it exists for is the game reading mouse
  movement at the centre of its own window, and a game showing a free cursor -
  a menu, the stash, a trader - is not doing that. There is nothing to hand
  over then, so nothing is handed over and the panel stays a mouse target.

  The library cannot see Unity, so the plugin installs the test as
  `OverlayHost.CursorCapturedProbe`, the same bridge shape as
  `MainThreadPumpAvailable` and `DisplayModeProbe`. No probe means "assume
  captured": the state that keeps the player able to turn, which is the failure
  worth defaulting against.

### Notes

- Row 56: another window in front but the cursor free - nothing passes through
  and the panel is usable on the next click.
- Rows 54 and 55 measured less than they claimed. The probe focused the other
  window, which also raised it *above* the overlay, so the click landed behind
  because nothing was in the way - not because the overlay let it past. Both
  rows passed while proving nothing. The probe now raises the other window
  without focus, so the overlay stays on top exactly as an owned window sits
  above the game, and the rows fail if the click stops passing through.

## [1.8.6]

### Forge version notes

- Fixed: a mod's panel covering the middle of the screen could stop the mouse
  from turning the player, with no way to tell why. Mods can now let the mouse
  through to the game while the game is in front.

### Added

- `OverlayOptions.ClickThroughWhenUnfocused` - while the game is the window in
  front, the mouse passes through the overlay to the game instead of landing on
  it. Off by default.

  It exists for a trap that took a whole evening to find and is invisible from
  inside the library: the game locks the cursor to the centre of its own window
  while it has focus, and Windows delivers mouse movement to whatever window
  sits under the pointer - so a panel covering that point receives the movement
  and the player cannot turn. Nothing reports an error, because nothing is in
  error: the cursor state is correct, the game has the foreground, the input
  simply arrives somewhere else. Holding a mouse button restores it, because
  that gives the game window a capture, which is what made it look like a
  cursor problem for so long.

  The cost is that the panel can no longer be clicked to bring it back to the
  front, since a click is mouse input like any other; its hotkey still works.
  Pointless for a HUD, which never takes the foreground.

### Notes

- Probe mode `click-through`, rows 53-55: with the overlay in front the page
  gets a real click; with another window in front the same click reaches the
  window behind and the page does not see it; focusing the overlay again gives
  it back. That last pair also settles a doubt the implementation raised - the
  browser's own child window does not swallow the click.

## [1.8.5]

### Forge version notes

- Fixed: with a mod's panel open the mouse could stop working - no cursor, and
  the game would not turn with it either - until the panel was closed again.

### Fixed

- `FreeCursorWhileShown` never fired for a panel that was shown and focused in
  one go, which is what opening one normally does. Whether an overlay wants the
  cursor was decided by `window == foreground` **and** the library's own record
  of having shown it - and `Show()` makes the window visible and takes the
  foreground *before* it writes that record. Asked once per frame, the gap in
  between is easy to hit: the library then said "not one of mine" about a
  window sitting in front of the player, never asked for the cursor, and the
  cursor stayed captured for as long as the panel was up. A mod muting game
  input meanwhile - the usual thing to do while a panel has focus - left the
  mouse dead in both directions.

  Being the foreground window is now the whole test. Windows does not give the
  foreground to a hidden window, so the second condition never added anything
  except the race.

  Found by reporting rather than reading: three passes over this code produced
  three wrong answers, and the switch added in 1.8.4 printed the window handles
  and the lifecycle that made it obvious. That reporting stays.

## [1.8.4]

### Forge version notes

- Fixed: after closing an overlay, the mouse could be left invisible without
  the game taking it back, so looking around stopped working until the game
  was refocused.

### Fixed

- Handing the cursor back is checked, one frame later, and repaired if the game
  did not complete it. Asking the game for the cursor rather than overruling it
  is what stopped the flicker in 1.8.3, and it works because the game writes
  the cursor state only when the live state disagrees with what it wants. The
  cost of that is a state the game agrees with by accident, which it therefore
  never corrects - and "hidden but not captured" is exactly such a state: the
  pointer is invisible and the mouse moves it instead of turning the player, so
  the game appears frozen to the mouse while the keyboard still works. It is
  reachable because the lock mode and the visibility are set by different
  parties at different moments; the game reapplies the lock from the *current*
  visibility when its window regains focus, which is the same moment this
  release happens. The library now looks once, after giving the cursor back,
  and captures the mouse itself if nothing else did. One write, only when that
  state is actually observed, and a warning the first time - so a report of it
  says whether this is what happened rather than leaving it to be inferred.

## [1.8.3]

### Forge version notes

- The mouse cursor no longer flickers while an overlay that frees it is open.

### Fixed

- `FreeCursorWhileShown` asks the game to show the cursor instead of overruling
  it every frame. The game decides once per frame what the cursor state should
  be and writes it only when the live state disagrees, so setting
  `Cursor.visible` is precisely what makes it disagree - the two then alternate
  at frame rate, which is the flicker. Worse, the game's write swaps the cursor
  bitmap for a transparent one, which forcing the property never restores. The
  library now sets the game's own "show the cursor" flag, once per change of
  state rather than once per frame; the game then agrees, stops writing, and
  the single write it did perform restored visibility, lock mode and bitmap
  together. Released again when no overlay wants it and when the plugin shuts
  down.

  Found and read out of the game's own code: it uses the same flag where its
  world needs a cursor mid-raid. Reached by reflection, so this library still
  references nothing but BepInEx and Unity, and a game without it falls back to
  the previous behaviour rather than breaking. The flag is global and has no
  counter - two mods using it will take the cursor from each other, which the
  README says.

- A page the mod asks for once, not twice. The usual consumer shape is a
  `Ready` handler that calls `LoadHtml`, and that work item runs before the
  browser confirms the channel shim - so the deferred first navigation started
  the same document a second time: two generations, `PageLoaded` twice, the
  page's own first scripts twice. The debt to the shim is settled by whichever
  navigation actually reaches the browser first.
- Page state is dropped when a navigation *starts*, not when it is asked for.
  The browser can accept a request that this library's own origin filter then
  refuses - a URL with no origin to trust, a host whose folder mapping failed -
  and the page on screen stays exactly where it was. Forgetting its retained
  state and its outbox at the moment of the request threw that away anyway,
  which is the same silent loss as a synchronously rejected navigation, reached
  through the asynchronous refusal instead. A refused navigation now leaves
  neither the target nor the state behind, and the overlay stops waiting for a
  start that will never come.
- Should the game refuse to take the cursor back, `FreeCursorWhileShown` falls
  back to setting it directly instead of believing the game still holds it -
  which would have left the player without a cursor, the exact opposite of the
  fallback the bridge documents.
- Retargeting means the browser had actually taken the previous page, not
  merely that a target had been recorded. A page named while the browser is
  still starting is only written down, and replacing a note is not leaving a
  page - so state the mod set up beforehand still belongs to whichever page
  finally loads. This surfaced as a race introduced by the change above: with
  the first navigation now waiting for the shim, whether that state survived
  depended on which of the two won, and that is not something a consumer
  should be able to observe.

### Notes

- Probe rows C0-C2 in `api17` cover the fallback: outside the game the bridge
  reports itself unavailable and refuses quietly instead of throwing at a
  caller that only wanted a cursor. Row 41 covers the retarget rule, and is
  what caught the race; rows 50-52 and the new `ready-load` mode cover the
  refused navigation and the single first page. Both were verified by watching
  them fail first - `ready-load` reports two `PageLoaded` without the fix.

## [1.8.2]

### Forge version notes

Nothing changes for players - this release is for the mods that use the
library.

- Fixed: an answer the game was too busy to deliver could be dropped instead of
  arriving late.
- Fixed: a page that reloads no longer receives an answer meant for the page
  before it.

### Fixed

- `EventDispatch.MainThread` could drop a script result or a page answer
  silently. The main-thread queue reports a full queue as delivered, and the
  result path believed it - so a stalled frame loop swallowed the answer. This
  is the same broken promise 1.8.1 closed for `EventDispatch.Manual`, in the
  half that was missed: answers now pass the limit, which cannot run away
  because the number outstanding is bounded by the calls that asked.
- A question belongs to the document that asked it. The page numbers its
  questions from 1 again in every new document and matches an answer on that
  number alone, so a reply the mod took its time over - the deferred
  `OnRequest`, or any reply at all under main-thread dispatch - could resolve
  whichever question the *next* document happened to number the same. Replies
  are now bound to the document that asked, in the mod's hands and in the
  outbox, and dropped when that document is gone. The host-to-page direction
  was never affected: those ids never restart.
- A late `NavigationCompleted` from a navigation that had already been replaced
  was taken at face value. It could mark the page the mod is waiting for as
  loaded, flush the outbox into a document on its way out, and report a
  superseded navigation's cancellation as a failure of the new one. A
  completion arriving before its own navigation has started is now ignored.
- The first navigation waited for nothing: the channel shim is installed
  asynchronously, and the browser only promises it is in place once the
  completion has run. The mod's own first page could therefore have come up
  without `window.overlay` - which its first script may use. Only the
  navigation waits; `Ready` and the window do not, since `Ready` has never
  meant "the page is loaded".
- A request that timed out while still waiting for the page could be put to
  that page anyway once it loaded, running a handler with side effects for an
  answer nobody was listening for. The question is now withdrawn with its
  deadline.
- `ExecuteScript` and `Post` on an overlay whose window had already closed
  buffered into an outbox nobody would ever flush, leaving a script caller
  waiting until the handle was disposed. They are answered at once, as they
  already were on a failed overlay.
- Creating a windowed overlay may have to start a second browser, and waiting
  for one pumps messages - which can run that overlay's own close. Creation now
  asks again afterwards whether anyone still wants it, instead of building a
  view for a window that has gone.
- `Navigate` to the page already showing counted as a retarget and threw away
  the retained state, while the same page reloading itself kept it. Two routes
  to the same visible outcome, two different results. A navigation to the
  current target is a reload.
- The demo plugin declared its dependency on the library without a minimum
  version while using API from 1.7.0 - the failure would have arrived at JIT
  time, long after BepInEx called the dependency satisfied. It now names the
  version, from the library's own constant.

### Changed

- The virtual-host documentation said cross-origin requests to the mapped
  folder are denied. That is true of `fetch` and XHR and not of ordinary
  sub-resource loads: another origin allowed in the same overlay can still pull
  a file in as a script, image or iframe. The wording is corrected in all four
  places it appeared. The access kind stays `DENY_CORS` rather than the
  stricter `DENY`, deliberately - an inline `LoadHtml` page has an opaque
  origin, so under `DENY` even the mod's own markup could not reach its assets.
- The README's links point at the repository rather than at neighbouring files,
  since it also ships inside the release zip where nothing else does.

### Notes

- Probe mode `generation`, rows 48-49; two half-written assertions in existing
  modes finished rather than deleted. `docs/FAULT-TESTS.md` now says how each
  row is evidenced, because one row was claiming a proof the probe does not
  perform.

## [1.8.1]

### Forge version notes

Nothing changes for players - this release is for the mods that use the
library.

- Fixed: a mod's settings could still be lost after a page reload, in the one
  case 1.8.0 did not cover - when a page the mod asked for was refused by the
  browser.
- Fixed: a rare crash when the second browser had to be started more than once.
- Fixed: a page that simply is not there - a typo in a file name - now says so
  in the log instead of leaving the overlay to sit there looking slow.
- Fixed: an overlay that has died no longer reports itself as showing a page.

### Fixed

- A navigation the browser refuses now leaves the overlay exactly as it was.
  `Navigate` and `LoadHtml` used to drop the buffered sends and the retained
  state *before* the call that turned out to be rejected, so the page that
  stayed on screen lost the state belonging to it, and the next reload - the
  library's own after a renderer crash, or the page calling `location.reload()`
  - handed it its defaults while the mod still believed its configuration was
  up. That is precisely the silent loss `PostOptions.Retain` exists to prevent,
  reached through a failed attempt instead of a reload. A *successful* retarget
  still forgets, as documented.
- A page named before the browser exists is navigated to once the view is
  created, and that attempt could be refused too - the oversized inline page, a
  URL the browser will not take. Its result was never looked at, so the refused
  page stayed the overlay's target: every send buffered into nothing,
  `IsPageLoaded` stayed false for good, and the mod's next `LoadHtml` looked
  like a retarget away from it and threw out state that had never belonged to
  any page. The overlay now goes back to "no page named", which is what it is.
- The completion handler of a second-browser attempt that timed out is handed
  to the leak list before the next attempt overwrites the field. It stays
  registered with a browser that may still answer, and the managed object it
  calls through was only kept alive by that field - so a retry could leave the
  first handler's thunks to be collected while native code could still call
  them. Reachable since 1.7.0, when a failed spare stopped being remembered so
  the next overlay would try again.
- The XML documentation for replaying retained state sat above
  `forgetPageState`, which does the opposite; `SetBounds` carried a second
  stray summary block in the same shape, from 1.6.0. Both merged into the
  member they describe.
- A navigation that fails outright - a file missing behind a mapped folder, a
  host that will not answer - produced no output whatsoever. A typo in a page
  name was indistinguishable from a slow load: `IsPageLoaded` stayed false, the
  outbox filled quietly, and nothing anywhere said why. It is now one warning
  naming the page and the browser's own error status. Only a warning: the
  target stands, because it still is the target, and the mod may fix the URL
  and try again.
- `fail()` left `pageReady` and `pageLoaded` set, so `IsPageLoaded` went on
  claiming a page was live on an overlay that had just died - the one flag a
  streaming consumer reads before sending. It now retires the page, answers
  every script caller still waiting (they will never get a value now), and
  refuses later sends with that same answer instead of buffering them into a
  page that no longer exists.
- A renderer crash left the scripts that were running in it unanswered until
  the handle was disposed, although the reload starts a document that never saw
  them. They are answered when the crash is handled.
- A reload after a renderer crash that the browser refuses outright ends the
  overlay with `RendererCrashed` instead of leaving it quietly blank with no
  `Failed` and no further attempt. The same refusal on the creation path is
  deliberately *not* a failure: the mod named a page the browser will not take,
  which is a content bug in the mod rather than a broken window, and the next
  `LoadHtml` loads fine. Failing there would destroy a working overlay over one
  bad page. The difference is what there is to go back to - on the crash path
  the page was live and now there is nothing.
- `EventDispatch.Manual` could swallow an answer. Results travelled the event
  queue, which is dropped when the handle is disposed - correct for events,
  which are documented as droppable, and a broken promise for an answer, which
  is documented as always arriving. Answers now have a queue of their own:
  never dropped on overflow, drained first by `PumpEvents()`, and handed over
  on the spot when the handle is disposed, since nobody pumps a handle they
  have thrown away.
- A `Create` and a `Dispose` posted in that order could arrive the other way
  round, because commands and creations have had separate queues since 1.7.0
  and commands are drained first. The overlay then built a window and a browser
  view whose owner was already gone and whose close had been and gone. Creation
  now stops when the handle is already closed.
- A second browser that can never start was asked for again by every windowed
  overlay, each time holding the creation queue for the full timeout. It is
  now asked for at most three times, and the wait for it is ten seconds rather
  than thirty - it is optional, and the browser it clones is already running.
- The documentation for the latched `Ready` and `Failed` claimed a late
  subscription runs inside the `+=`, carving out only `DispatchOnMainThread`.
  With `EventDispatch.Manual` it waits for the consumer's own pump, which
  matters to a soft-dependency gate deciding whether to fall back. Corrected
  here, in the README, and in `docs/SOFT-DEPENDENCY.md`, along with the
  threading sentences on `ExecuteScript` and `Request`.

### Repository

Nothing here changes the shipped DLL.

- `tools/Probe` - the standalone host that drives the built DLL outside the
  game, previously a throwaway harness kept out of the tree. Every row of
  `docs/FAULT-TESTS.md` is one of its modes, and every hand-bound vtable slot
  in this library was proven by one of them. `fault-loader` and `failure-kind`
  now stage their own incomplete plugin folder instead of depending on how the
  harness happened to be laid out.
- `preview` - the mode for mod authors rather than for the library: it shows a
  page in a real overlay, feeds it channel messages, prints what it sends back
  and screenshots the result, so a HUD can be built without launching a raid.
  `tools/Probe/sample-page.html` is a worked example.
- `docs/SOFT-DEPENDENCY.md` - the rules for depending on this library without
  requiring it, including the version gate that additive minors make necessary.
- The README says what a HUD has to decide for itself: it floats over the
  game's own screens, and the hideout passes every obvious "am I in a raid"
  test.

### Notes

- Probe rows 40-45. Rows 40-41 cover the delivery fixes, each with its control
  case beside it, so what the row measures is the rejection rather than the
  reload; 42-43 the reported navigation failure; 44-45 the answers a Manual
  overlay owes across a disposal.
- The error status on a failed navigation is read through a hand-bound vtable
  slot, proven the way every other slot here was: the neighbouring slot returns
  sequential navigation ids (2, then 3) while this one returns differing
  statuses - `UNKNOWN` (0) for a file missing behind a mapped folder,
  `CONNECTION_ABORTED` (9) for a connection nothing answers. A wrong slot could
  produce neither.


## [1.8.0]

### Forge version notes

Nothing changes for players - this release is for the mods that use the
library.

- A mod's settings survive a page reload: after a browser hiccup the overlay
  comes back the way it was instead of falling back to its defaults.
- Overlays that stream live data (markers, telemetry) can keep up instead of
  falling behind when the game stutters.

### Added

- `Post(channel, payload, PostOptions.Retain)` - the payload is remembered per
  channel and replayed to every page that loads afterwards, before anything
  else reaches it. The library reloads a page by itself after a renderer crash,
  and a fresh document starts from its own defaults, so configuration sent once
  was quietly lost mid-session with the mod's dirty-check none the wiser.
  Retargeting the overlay forgets them; setting state up before naming the
  first page does not.
- `PostOptions.LatestOnly` - a payload still held by the library is replaced by
  a newer one on the same channel, and `overlay.on(channel, fn, { latest: true })`
  hands the page the newest payload once per frame rather than the backlog.
  Once a message has gone to the browser there is no queue here to collapse,
  which is why the page has a half of this.
- `OverlayOptions.Dispatch` with `EventDispatch.Manual` and
  `IWebOverlay.PumpEvents()`: events wait until the consumer asks, so they run
  inside its own `Update`, at the point it chooses, on its own frame budget.
  `DispatchOnMainThread` keeps working as the older way of saying
  `EventDispatch.MainThread`.

### Fixed

- Messages and retained state set up before the first `LoadHtml` or `Navigate`
  are no longer discarded by it. Only a real retarget - away from a page that
  existed - forgets what was meant for the page being left.

## [1.7.0]

### Forge version notes

Nothing changes for players - this release is for the mods that use the
library.

- Overlays can be told to hand the mouse cursor back while they are open, so a
  window opened during a raid can actually be used instead of leaving the
  cursor captured by the game.
- The library now refuses to open a window over a game in exclusive fullscreen
  rather than relying on every mod to check first, which is what used to
  minimise the game.
- Fixed: a mod's window failed to open while another mod's transparent overlay
  was on screen. Two mods that use the library at the same time no longer
  interfere with each other.

### Added

- `OnRequest(channel, (payload, reply) => ...)` for answers that are not ready
  yet: reply once, later, from wherever the answer arrives.
- `IWebOverlay.Transparency`, and the same fact for the page without any mod
  code - `wo-composed` / `wo-chroma` / `wo-opaque` on the root element and
  `overlay.env.transparency` - so a stylesheet can adapt to the kind of
  transparency it actually got.
- `OverlayOptions.InjectTheme`, putting the library palette on the page as CSS
  variables, documented in `docs/STYLE.md`.
- `OverlayOptions.FreeCursorWhileShown`, releasing the cursor while such an
  overlay is the window in front - the library undoing its own side effect,
  since a framed overlay takes the foreground while the game keeps the mouse
  captured. The condition is the foreground window as the system reports it,
  not Unity's idea of focus, which does not have to agree.
- `WebOverlayPlugin.VirtualKey(KeyCode)` and `CloseKeysFor(KeyboardShortcut)`,
  the table two consumers had each written for themselves.

### Fixed

- A windowed overlay could not be created while the only live overlays were
  transparent ones - it failed with `ViewFailed` and `ERROR_INVALID_STATE`.
  A browser hosting visual (composed) views refuses to create a windowed one,
  and two environments sharing a user data folder share the browser, so the
  library now gives such a windowed overlay a browser of its own. Present since
  1.2.0; in practice one mod's HUD broke another mod's panel, which is exactly
  the QuestMarkers and ModProfiler combination.

  The second browser is created only when that collision actually happens and
  takes the windowed overlay, because it costs about six processes and a
  quarter of a gigabyte (measured). A game whose mods only use HUDs, only use
  windows, or open the window first never pays for it - measured at one extra
  process and 53 MB for a window plus a HUD in that order. While that browser
  starts, only overlay *creation* waits: an overlay that is already up keeps
  answering. A browser that fails to start is not remembered, so the next
  overlay tries again instead of inheriting the defect for the session.

- A browser data folder that cannot be created is refused by the library
  instead of by the browser. Told to use a folder it cannot create, WebView2
  puts a modal error box on the player's screen - not something a mod should be
  able to cause. Both folders are now made and checked here first, and a
  failure is a log line and a classified failure instead.

### Changed

- `Show()` refuses exclusive fullscreen itself, logging once, instead of
  leaving it to every consumer's every show path. `IsDisplayModeSupported`
  stays public for a mod that wants to explain the situation in its own
  interface.
- `DispatchOnMainThread` now says in its documentation whose frame budget a
  dispatched handler spends: it runs inside this library's `Update`, so a
  profiler bills it here and its position in the frame follows plugin load
  order.
- The demo derives its close keys from the configured hotkey rather than
  hard-coding them, frees the cursor, takes the theme, and shows a deferred
  answer.

## [1.6.0]

### Forge version notes

Nothing changes for players - this release is for the mods that use the
library.

- Pages can be built like ordinary web apps: a mod can serve its own folder as
  https://yourmod.assets/, so scripts, fonts and images load normally and the
  page gets working storage.
- Named channels with request/reply: page and mod can ask each other a question
  and await the answer, instead of every mod inventing its own convention. A
  question is always answered, so neither side can leave the other hanging.
- A mod can read values back out of its page, and gets events for "my page is
  live" and for real visibility changes, plus the option to receive everything
  on the game's main thread.
- Failures now say why, so a mod can tell you "install the WebView2 runtime"
  instead of showing a generic error.
- Interactive HUDs can be cut down to the rectangles they actually use, so a
  HUD can cover the screen while the game stays clickable everywhere else;
  windows can also be moved and resized at runtime.

(The entry above covers 1.4.0 to 1.6.0, because those two versions were never
published to the Forge separately.)

### Added

- Named channels and request/reply in both directions: `Post(channel, payload)`
  and `ChannelMessage`, `Request` and `OnRequest` on the mod side;
  `overlay.on`, `send`, `onRequest` and `request` in the page, provided by a
  shim injected before any page script runs
  (`AddScriptToExecuteOnDocumentCreated`, v1 slot 27). A request is answered
  exactly once - the reply, `null` when no handler takes that channel, `null`
  on timeout, `null` when the overlay closes with the question still open.
- `SetShape` and `overlay.setShape`, cutting an overlay down to a set of
  rectangles, and `SetBounds` for runtime move and resize.

### Changed

- Framing lives in a JSON envelope with one reserved key (`__wo`) and a
  reserved channel prefix (`__wo.`); anything that is not a well-formed
  envelope still reaches `MessageReceived` verbatim, a page's own JSON
  included.
- The demo's glass panel uses channels and asks the game for its frame rate;
  the F10 panel keeps using plain strings, so both styles are visible.

### Fixed

- A shape the library cannot read is ignored instead of clearing the shape,
  which would have handed a full-screen interactive HUD back the whole mouse.
- Reserved channels are filtered as a prefix rather than by one known name,
  and a request on one is answered rather than left open.
- Shape rectangles are offset from the client to the window origin, so a
  framed overlay keeps its title bar.

### Notes

- Selective mouse transparency - keeping the picture and giving up only the
  mouse - was measured to be impossible on Windows: `HTTRANSPARENT` passes a
  click only to windows of the same thread, and a window region routes clicks
  across processes but clips the picture. `SetShape` therefore governs picture
  and mouse together. See `docs/CONSUMER-API-WISHLIST-ANSWERS.md`, entry 7.

## [1.5.0]

### Forge version notes

- For mod authors: ExecuteScript can now hand back what the script evaluated
  to, so a mod can read state out of its page without building a round trip by
  hand.
- New VisibilityChanged event that reports only real show/hide changes - the
  existing Closed event also fires for a mod's own Hide and cannot tell the two
  apart.
- Nothing changes for players.

### Added

- `ExecuteScript(script, result)` returning the script's value as the JSON the
  browser produced, answered exactly once - including when the overlay is
  disposed while the script is still running.
- `VisibilityChanged`, raised only on real transitions.

### Changed

- Hand-built COM callbacks are freed when the last reference goes, instead of
  being leaked for the process lifetime, which is what makes per-call
  completion handlers affordable.
- Script results are delivered even after the handle is disposed - unlike an
  event, a result is a promise to one caller - and suppressed only while the
  game is shutting down, as `VisibilityChanged` now is too.

## [1.4.0]

### Forge version notes

- For mod authors: overlays can serve a folder of real files as
  https://yourmod.assets/ - scripts, fonts and images load normally, and such a
  page also gets working localStorage (an inline page has none).
- Failed now says why: a cause a mod can act on plus the exact message.
- New PageLoaded event and IsPageLoaded, and an option to receive all events on
  the game's main thread.
- Nothing changes for players.

### Added

- `OverlayOptions.VirtualHosts`, mapping folders to `https://<host>/`
  (`ICoreWebView2_3`, slot 71, `DENY_CORS`). A page that navigates there gets a
  real origin, and with it same-origin assets, working storage isolated per
  host, and no 2 MB document limit.
- `Failure` and `FailureMessage` on the handle, classified across every failure
  site, with the shared start recording its own cause.
- `PageLoaded` and `IsPageLoaded`, and `OverlayOptions.DispatchOnMainThread`.

### Changed

- The library core stays free of Unity: the main-thread queue lives in the
  host, and the plugin drains it from its own `Update`, so the empirical probe
  can still drive the real DLL outside the game.

### Fixed

- A virtual-host mapping that cannot be applied fails the overlay and keeps the
  origin filter closed, instead of letting the page's host name reach the
  network.
- A rejected `Navigate` or `LoadHtml` restores the previous target, so the
  overlay does not report "not loaded" forever while the old page is still on
  screen.

## [1.3.0]

### Forge version notes

- Demo: F7 shows a Three.js WebGL compass cube coupled to the player camera -
  overlays run full WebGL2, so 3D HUDs are possible. The library itself is
  unchanged.
- README now documents measured performance: ~0.5 ms message round trip,
  ~9,600 messages/s, visible changes within 1-2 display frames.

### Added

- Demo: a Three.js compass cube (F7) fed by one camera message per frame,
  with Three.js r149 embedded in the demo assembly.
- README sections on measured messaging performance and on WebGL support.

### Fixed

- Demo key toggles work while movement keys are held; BepInEx's
  `KeyboardShortcut.IsDown` blocks whenever any unrelated key is down.

## [1.2.1]

### Forge version notes

- Fixed: the transparent display-only HUD had stopped being click-through in
  1.2.0; it ignores the mouse again.

### Fixed

- `WS_EX_TRANSPARENT` only takes a window out of hit-testing when
  `WS_EX_LAYERED` is set as well, which the composed window was missing. The
  1.2.0 release was withdrawn in favour of this one; its tag stands.

## [1.2.0]

### Forge version notes

- HUDs are now composition hosted (Windows 8+, 2021+ WebView2): true per-pixel
  alpha - rgba() glass, soft shadows and clean antialiasing blend with the
  game. Older systems keep the chroma-key fallback.
- New Interactive option: a transparent HUD can receive mouse input - HTML
  buttons, hovers and wheel scrolling work while the game keeps the keyboard.

### Added

- Composition hosting through DirectComposition and
  `ICoreWebView2Environment3`, with the chroma key kept as the fallback.
- `OverlayOptions.Interactive`, forwarding mouse input to the page.

### Notes

- Superseded by 1.2.1, which fixes click-through for display-only HUDs.

## [1.1.0]

### Forge version notes

- Windows now remember their position and size: toggling no longer recenters,
  and the spot survives restarts. A spot that ends up off-screen (monitor
  changes) falls back to the centered default. Mods can opt out or set their
  own storage key (RememberBounds / PersistenceKey).

### Added

- Bounds persistence in `%LOCALAPPDATA%\WebOverlay\window-bounds.txt`, shared
  safely across mods and game instances, with `RememberBounds` and
  `PersistenceKey` to control it.

## [1.0.1]

### Forge version notes

- Packaging and logging polish; no functional changes.

### Fixed

- Every file in the release zip lives inside the plugin folder, so a blind
  extraction leaves nothing in the game root.
- Log lines no longer repeat the plugin name BepInEx already prints.

## [1.0.0]

### Forge version notes

- First release.

### Added

- Overlay windows over the game with HTML content, two-way messaging,
  transparent HUDs, and the security defaults the README describes.
