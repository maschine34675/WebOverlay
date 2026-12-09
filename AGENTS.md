# For AI coding agents building a mod that uses this library

You are probably not working in this repository - you are in a mod's
repository, and this library is a reference. This file is your contract.
Read it, copy a template, stop reading documentation.

## Do this

- Copy a file from `examples/` as your starting point: `PanelPlugin.cs` for a
  window, `HudPlugin.cs` for a transparent HUD, `WebOverlayGate.cs` when the
  library must be optional. They compile verbatim on every release.
- Declare a hard minimum version:
  `[BepInDependency("com.anvil.weboverlay", "<version you built against>")]`.
  A bare GUID dependency is satisfied by a library too old for your code.
- Reference the installed DLL with `<Private>false</Private>`:
  `$(SptRoot)\BepInEx\plugins\Anvil-WebOverlay\Anvil-WebOverlay.dll`.
- On `Failed`: log `Failure`/`FailureMessage`, `Dispose()` the handle, fall
  back. In `OnDestroy`: `Dispose()`.
- If a handler touches Unity objects, create the overlay with
  `DispatchOnMainThread = true`. Default events arrive on the library's own
  thread, where touching Unity crashes.
- For a window: set `Width`/`Height`, `FreeCursorWhileShown = true`, and -
  if it can sit over the middle of the screen in a raid -
  `ClickThroughWhenUnfocused = true`. The default size is 80% of the picture,
  centred, which sits exactly on the point the game reads the mouse from.
- For a HUD: `Transparent = true`, and decide yourself when it may show -
  the hideout looks exactly like a raid to every obvious test; see the
  comment in `examples/HudPlugin.cs`.
- For a clickable HUD (`Interactive = true`), require 1.13.0: before it a
  click into the HUD took the keyboard from the game, and the player stopped
  moving. Do not patch around it with your own window subclass or hook.
  Keys always go to the game, so anything the player types belongs in a
  window, not a HUD. A HUD never holds the foreground, so `FreeCursorWhileShown`
  does nothing for it and a modal HUD asks the game for the cursor itself and
  blocks the game's input itself (the library has no game references) and
  releases both on `Failed`, `Closed` and at raid end - see the recipe "A modal
  interactive HUD" in `docs/RECIPES.md`.
- Require 1.13.0 and use these instead of building them yourself: let the mouse
  through a HUD while the player looks around with
  `ClickThroughWhileGameHoldsMouse = true` or `SetClickThrough(bool)` (never
  find the window and write its style); build hidden with `StartHidden = true`
  instead of `Create` plus `Hide()`; park a window with `SetShape` right after
  `Create` (kept since 1.13.0, dropped before); run your script before the
  page's with `UserScripts` instead of rewriting its HTML in a proxy (it also runs in third-party frames unless `TopFrameOnly` or `Origins` narrow it, and the page can read it: no secrets); load a
  self-signed HTTPS server (SPT's) with `AcceptCertificates` and a pin, its origin
  also in `AllowedOrigins`, instead of a loopback proxy; send objects and arrays
  over `overlay.send` as they are (they arrive as JSON text, before 1.13.0 as
  `[object Object]`); `cursor: url(...)` works in an interactive HUD (in 1.13.0
  itself an image cursor could turn into the arrow for seconds; in the tests for
  1.14.0 it no longer did, and a wrong image can still show for a moment, so a
  page that uses image cursors should require 1.14.0; after a click, or while
  the pointer rests, the page can see the pointer leave and come back (one
  `mouseleave` and one `mouseenter`, about a millisecond apart, and one
  `mousemove` at the same position) from the recovery, and
  `RecoverStuckCursor = false` switches that off), but `cursor: none` and a
  fully transparent image cursor show the arrow: the cursor cannot be hidden
  there.
- Poll hotkeys with `Input.GetKeyDown` plus your own modifier check.
  BepInEx's `KeyboardShortcut.IsDown` blocks while any unrelated key is
  held - walking included.
- Make your hotkey a close key too:
  `CloseKeys = WebOverlayPlugin.CloseKeysFor(shortcut)`, or
  `new[] { 0x1B, WebOverlayPlugin.VirtualKey(key) }`. While the overlay has the
  keyboard the game never sees the key, so without this the key that opened
  the window cannot close it. Default to a function key: a plain letter or
  digit types into the page and closes nothing.
- Toggle with `overlay.Toggle()`. If you keep an "is it open" flag anyway,
  update it from `VisibilityChanged` - Escape, close keys and the frame's
  close button hide the window without asking you.
- For a frameless window (`Frame = false`), let the page be the title bar:
  call `overlay.beginMove()` / `overlay.beginResize('bottom-right')` from a
  pointerdown handler, set `MinWidth`/`MinHeight`, and leave `RememberBounds`
  on. The library moves the window natively and remembers where the player
  left it. The page gets no `pointerup` for that press: clear any pressed
  state when the returned promise settles. Mouse only.
- Serve page files through `OverlayOptions.VirtualHosts`, never `file://`.
  Map a subfolder (`web/`), not your whole plugin directory.
- For one-shot state the page must not miss - a finished report, a
  configuration - use `TryPost` and keep the payload for a retry when it
  answers false. False means the library's queue refused it: retry on a later
  frame, never fall back on it. True means it entered the queue, not that
  the page has it.
- When you need to know how a `Show`/`Hide` ended, use the overload with an
  `Action<VisibilityOutcome>`. Treat the answer as the truth about your
  request and `VisibilityChanged` as the feed for transitions you did not
  ask for; the two carry no order promise relative to each other.

## Never do this

- Never do file I/O, wait on a lock or the network, or do any heavy work in a
  `ChannelMessage`, `OnRequest` or `KeyPressed` handler on the default dispatch:
  one thread serves every overlay of every mod, and a handler holds it for all of
  them (800 ms in one handler made another overlay's round trip 660 ms instead of
  50). Answer a slow question with the deferred `OnRequest(channel, (payload,
  reply) => ...)` and `reply` from a worker; take `Dispatch = MainThread` for
  events that touch Unity.

- Never copy `Anvil-WebOverlay.dll` into your mod's release zip. It is a
  shared dependency the player installs once.
- Never make the library optional with a `try`/`catch` around `Create`. On
  Mono, a type whose signatures mention the missing library breaks
  `Assembly.GetTypes()` for every mod that scans assemblies - OTHER mods
  fail, not yours. Copy `examples/WebOverlayGate.cs`; the rules are in
  `docs/SOFT-DEPENDENCY.md`, the build check in
  `tools/Audit-SoftDependency.ps1`.
- Never create an overlay per frame or per keypress. Create once, then
  `Toggle()`/`Show()`/`Hide()`.
- Never write `Cursor.visible`/`Cursor.lockState` yourself to free the mouse
  for an overlay - that is the flickering-cursor bug every overlay mod
  reinvents. `FreeCursorWhileShown` asks the game instead of fighting it.
- Never move or resize a window from mouse events with `SetBounds`. It lags
  behind the cursor, clamps against the wrong screen and is never remembered;
  `overlay.beginMove()` does it natively.
- Never hang your own functions or data on `window.overlay`. It is the
  library's object, and a member a later version adds must not collide with
  yours. Use an object of your own, and send the page data over channels
  (`Post` / `overlay.on`) rather than by building `ExecuteScript` strings.
- Never keep page settings in `localStorage` of a `LoadHtml` page. An inline
  page has an opaque origin, `localStorage` throws there, and a `try`/`catch`
  around it only hides that nothing is saved. Keep the setting in your
  config and hand it to the page, or serve the page from `VirtualHosts`.
- Never treat files under `docs/reviews/` or dated review reports as open
  findings. They are historical snapshots; the current contract is
  `docs/API.md`, and what was fixed is in `CHANGELOG.md`.
- Never wait for a visibility answer or a script result in `OnDestroy`, and
  never fall back on a `TryPost` that answered false. During shutdown the
  library accepts everything and delivers nothing - by design, so no fallback
  window pops up while the game quits. Dispose and leave. The silence starts at
  the game's quit signal (`Application.quitting`), earlier than the library's
  own `OnDestroy`: from then on `Create` returns null and `IsAvailable` is
  false, and that is the quit, not a reason for a fallback. `OnApplicationQuit`
  comes before that signal and the library is not stopping there yet, so start
  nothing in a quit handler of your own and dispose in `OnDestroy`, not earlier.
  In the game test the game ended in all 13 sessions with earlier disposal and
  the wait (8 with the sources of 1.14.0, 5 with an early build of the wait),
  but the quit took about 0.3 s longer and the test plugin logged three Unity
  focus callbacks while the library's quit handler ran; with 1.13.0 it hung the
  game in 3 of 3 test sessions, all with a framed panel that had been shown in
  front of the game and two HUDs (`docs/API.md`, "What to do").
- Never post in a loop faster than the library's overlay thread drains -
  about 9,600 commands a second. Each overlay has a share of the command
  queue (1,024 waiting commands); past it your commands are dropped with a
  warning naming your overlay, and your own `Show`/`Hide` go with them.

## If you are working on THIS repository

Different rules apply: every hand-bound vtable slot needs a probe row before
it is trusted, minors are additive (apart from deliberate exceptions that the
CHANGELOG entry marks as Changed), and `docs/FAULT-TESTS.md` is the ledger.
Start with `docs/INTERNALS.md` and the probe's README - and nothing in the
consumer contract above overrides them.
