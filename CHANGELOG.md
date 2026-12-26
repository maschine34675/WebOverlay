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

## [1.16.0]

### Forge version notes

- Window overlays behave differently from 1.15.0 in a few places, on SPT 4.1
  and 5.0 alike: what a mod sends right after naming a new page now reaches that
  page; open requests and scripts are answered when an overlay fails; channel
  names such as `toString` work; log lines shorten some addresses. The
  SPT 4.1 build is therefore an update in its own right.
- For mod authors, also on both: of several `Navigate` or `LoadHtml` calls made
  right after one another, a window overlay now loads the last one; a `Navigate`
  that only changes the `#` part of the page shown no longer leaves it reporting
  "not loaded", and neither does a navigation the page starts itself that brings
  no new page, such as one to a file the overlay does not download; and a page
  on another origin that the mod allowed now gets the answers of the mod's
  request handlers.
- On SPT 5.0 a mod can now choose to have the game itself draw its page - as a
  panel, a transparent HUD or a surface of the mod's own - instead of showing
  it in a window over the game. That is meant for exclusive fullscreen and for
  recordings of the game; it was run in exclusive fullscreen on one machine,
  recordings were not tested.
- There is one zip per SPT line, as before: take the one ending in `-SPT4.1`
  or `-SPT5.0` that matches your SPT.
- The SPT 5.0 demo now also shows three in-game overlays.
- The new part was run on one machine with SPT 5.0.0, in borderless and in
  exclusive fullscreen, mostly at 1920x1080, with display scaling at 100 % and
  one monitor, in the main menu, a raid and the hideout, with the library's own
  test plugins, its in-game template and its demo. Other
  mods were loaded in some sessions; none of their overlays or interfaces was
  opened or used. In one raid another mod's minimap was on screen beside the
  library's overlays; it was not operated.
  Not tested: recordings, other display scaling, more than one monitor, other
  mods that draw their own interface and multiplayer setups of any kind.

### Added

- In the SPT 5.0 build only, a second way to show a page, the in-game engine:
  the page is rendered by the browser the game ships, arrives as a texture and
  is drawn by the game, with no window. It is an addition: it does not change
  how a window overlay works (what did change for those is under Fixed below),
  and until a mod calls `InGameOverlays.Create` the library starts no browser of
  the game and draws nothing with it. The library ships no part of that browser,
  and whether a mod may use it this way is a matter of that component's licence
  terms, which the mod author has to judge.
- `InGameOverlays` (arrived in 1.16.0):
  - `IsAvailable` - whether an in-game overlay can be created now; asking does
    not start the browser.
  - `Create(title, options, inGame)` - returns an `IInGameOverlay`, or null
    when `IsAvailable` is false; callable from any thread, and the browser
    starts over the next frames. After the library has given up on the game's
    browser until a restart, the handle is returned and raises `Failed` with
    `EnvironmentFailed`.
  - `PanelCovers(screenPoint)` - whether an in-game panel that takes the pointer
    at the moment, of this or of any other mod, covers that point, in the pixels
    `Input.mousePosition` gives (origin bottom left). For a mod that feeds the
    pointer of a `Detached` overlay itself: a press or the wheel at a covered
    point also reaches the panel. HUDs, hidden and parked panels, panels
    without the pointer and a panel that was just shown and has not appeared yet
    do not count. Main thread only; false on any other thread and while the
    engine has not started.
- `InGameOptions` (arrived in 1.16.0):
  - `Surface` - where the picture goes, `Screen` by default.
  - `TakeInputWhenShown` - whether a panel takes keyboard and mouse when it is
    shown; on by default.
  - `Order` - which of the screen overlays is drawn over which.
- `InGameSurface` (arrived in 1.16.0):
  - `Screen` - the library draws the page over the game's picture, as a panel,
    or with `OverlayOptions.Transparent` as a HUD that covers the whole picture
    and never takes input.
  - `Detached` - the library draws nothing; the mod puts the page on an object
    of its own and tells the page where the pointer is.
- `IInGameOverlay`, which is an `IWebOverlay` (arrived in 1.16.0, as are its
  members):
  - `Texture` - the page's picture, null until `Ready`; main thread only.
  - `CreateMaterial()` - a new material that shows the page the right way up,
    owned by the caller; main thread only.
  - `TextureChanged` - the texture object was replaced.
  - `HasInput` - whether the overlay takes keyboard and mouse.
  - `SetInput(on)` - takes keyboard and mouse or gives them back.
  - `InputChanged` - `HasInput` changed.
  - `PointerMove(x, y)` - moves the page's pointer; coordinates run from 0 to 1
    from the top left. The pointer members and `SendKey` are for `Detached`
    overlays.
  - `PointerDown(x, y, button)` - presses a mouse button: 0 left, 1 right,
    2 middle.
  - `PointerUp(x, y, button)` - releases it.
  - `Scroll(x, y, deltaX, deltaY)` - turns the wheel, in page pixels.
  - `SendKey(key)` - one key press: a character or a `KeyboardEvent.key` name.
- What a mod author should know before choosing it. The details are in
  [`docs/API.md`](docs/API.md).
  - **Certificates.** SPT switches certificate checking off for the game's
    browser when the in-game shop is first opened, for the whole browser and
    the rest of the session. An in-game overlay therefore cannot tell a genuine
    remote https page from a forged one. The library runs that step of SPT
    early, before its first browser view, so that the shop keeps working, and
    says so in the log. If it does not find the step in the shape it knows, or
    the step fails when run early, the in-game overlay raises `Failed` with
    `EnvironmentFailed` and the message says what to do, such as opening the
    shop once and creating the overlay again. These error paths were run only
    outside the game, with a stand-in for SPT's step.
  - **A remote https page is refused.** `Navigate` to an https address that is
    not on this machine is refused unless its origin is in
    `OverlayOptions.AllowedOrigins`; refused as the first target, the overlay
    raises `Failed` with `ViewFailed`. This is about the page's own address
    only: scripts, styles, images, requests, frames and redirects that a page
    pulls from a remote https address are neither filtered nor checked, and
    frames are not held to the allow-list.
  - All in-game overlays and the game's shop share one browser profile:
    cookies, local storage and cache.
  - A navigation cannot be stopped in this browser. When a page goes to an
    address that is not allowed, the library takes nothing from that document
    and sends it nothing of the mod's once it has noticed, logs a warning and
    loads the mod's page again; the other document is on screen in between.
    Three such returns within ten seconds end in a blank page until the mod
    calls `Navigate` or `LoadHtml`, without `Failed`.
  - `VirtualHosts` and `AcceptCertificates` make the overlay fail. The options
    that describe a window are accepted and ignored.
  - There are no DevTools and no popups. Script dialogs show nothing: `alert`
    returns at once, `confirm` returns false and `prompt` null. A file input
    gets its `cancel` event and no dialog. `OpenDevTools` and `SetClickThrough`
    do nothing, and `KeyPressed` is never raised.
  - The engine asks the game's browser to refuse every download: the library
    switches the browser's download setting off, sends the browser an order to
    deny downloads and repeats that order every two seconds, and every 250 ms
    for 3 seconds after the engine has disposed one of its browser views. The
    repeats go on after an order that could not be sent; the first repeat of a
    view that fails logs a warning. The setting belongs to the browser, not to one overlay. `AllowDownloads` has no
    effect.
  - The library tells the game's browser to refuse the permission requests of
    pages: location, notifications, camera, microphone, reading the clipboard,
    MIDI, display capture, motion and light sensors, idle detection, local
    fonts and window management. Writing to the
    clipboard is left alone. The orders are sent and repeated together with the
    download order, also when that one could not be sent. The setting is browser-wide, so it also applies to the
    game's own browser pages (the shop) while an in-game overlay exists. The
    browser answers none of these orders, so the library cannot tell whether it
    knows a permission name. A view that the game itself closes is not noticed,
    there the two second repeat applies.
  - The library sets nothing for password saving or autofill here (a window
    overlay switches both off).
  - Screen overlays with the same `Order`: HUDs lie under panels, otherwise a
    later one is drawn over an earlier one, and a panel that takes input or is
    clicked moves in front of the other panels.
  - `SetShape` cuts nothing out: only a shape without any area takes the
    overlay off the screen. The page's `beginMove` and `beginResize` are
    refused; a panel is placed with `SetBounds`.
  - For a panel, `SetBounds` x and y are pixels of the game's picture, counted
    from its top left, not desktop coordinates. A panel that fits the picture is
    kept wholly on it; one that is larger than the picture in one direction
    covers the picture in that direction, and the rest is cut off. When the
    picture grows again, a panel that had to move returns to the place the mod
    asked for. A place the mod never gave stays centred. A width or height the
    mod never gave is 80 % of the picture's width and 85 % of its height and
    follows the picture; a given size is in pixels and is not scaled.
  - A user script runs before `window.overlay` exists in pages of an http or
    https origin that `Navigate` first names after the page scripts were
    registered and that is not in `AllowedOrigins`. The library warns once per
    overlay when a registered user script can run on that origin. Origins listed
    at `Create`, pages from `LoadHtml` and a `Navigate` made right after
    `Create` are not affected. If the page script cannot be registered for such
    an origin, the library warns, and a later `Navigate` to that origin tries
    again.
  - When the browser takes no page scripts, or the page script does not report
    in, `ChannelsFailed` is raised: pages of that overlay have neither
    `window.overlay` nor the raw bridge, only `ExecuteScript` and the picture
    work. A user script that the browser does not take is logged as a warning of
    its own and leaves the channels as they are.
  - `LoadHtml` takes at most 1,400,000 characters.
  - `ExecuteScript` with a result runs the script inside an `eval` where the
    page allows it, so its top-level `let`, `const` and `class` do not become
    globals of the page (`var` and function declarations do). Where the page's
    content security policy forbids `eval`, the script runs unwrapped and the
    answer is null.
  - A script with a result waits for the mod's page like any send, without a
    time limit while it waits. The answer is null when there is none to give:
    the script was dropped before it reached a page (the mod named another page,
    the document on screen is not the mod's, or the buffer is full), the
    document it ran in was replaced, it was not answered within 10 seconds of
    being handed to the page, or the overlay failed or was disposed.
  - `Navigate` or `LoadHtml` to another page drops, at the call, what was sent
    and retained before it; what is sent after the call is for the new page.
    What was sent before any page was named stays until a page of the mod has
    started to load. A
    request that the page had received and not answered gets null when its
    document is replaced. One not yet handed to a page waits for the mod's page,
    so a request made right after a reload goes to the new document. A waiting
    one that is dropped, because the mod named another page or the page ended up
    somewhere else, is answered null at once. One that never enters the buffer,
    because the document on screen is not the mod's or the buffer is full, is
    answered at its deadline. An answer completes a request only on the channel
    that was asked.
  - When the page's process ends, the library loads the mod's page again, at
    most twice in the life of an overlay; the next end raises `Failed` with
    `RendererCrashed`. A further report while the reload has not started counts
    as the same end. A reload that does not start within 10 seconds fails the
    overlay the same way, and so does an end before the overlay is ready. With
    no page set, or after the mod's page had been given up, nothing is loaded
    and a warning says so.
  - With `EventDispatch.Manual`, one `PumpEvents` call delivers the answers that
    were waiting when it began; an answer that a callback causes during that call
    comes with a later one.
  - While any in-game overlay has input, the game's controls are held back,
    the cursor is free and clicks beside a panel do not reach the game's
    interface, from the moment a panel takes input, also before it has appeared.
    A close key hides a panel, or makes a `Detached` overlay give
    the input back; one that types a character needs Ctrl or Alt. With
    `CloseKeys` empty or null, Escape is added and the log says so (a window
    overlay honours an empty list).
  - A hidden overlay's page reports `visibilityState` "hidden" and gets no
    animation frames. A plain `overlay.on` handler keeps getting messages; one
    registered with `{ latest: true }` gets none until the overlay is shown.
    `Dispose` raises no event.
- A template for a mod, `examples/spt50/InGamePlugin.cs`: a panel the game
  draws itself, opened on a hotkey, with a window as the fallback when the panel
  fails or has no page channels, and outlines
  for a HUD and a `Detached` overlay. A mod that uses in-game overlays declares
  `[BepInDependency("com.anvil.weboverlay", ">=1.16.0")]`; one with a soft
  dependency checks for 1.16.0 before it touches the new types, see
  [docs/SOFT-DEPENDENCY.md](docs/SOFT-DEPENDENCY.md).
- The SPT 5.0 demo shows three in-game overlays beside its window overlays, in
  `WebOverlay.Demo50/DemoInGame.cs`: F6 a panel of 720 x 460 that takes keyboard
  and mouse while shown (the same key or Escape closes it) and talks to the game
  over a channel and a request; F5 a transparent HUD over the whole picture,
  which never takes input; F3 a display-only page on an object of the demo's
  own, 0.8 m wide, placed 1.2 m along the camera's view at the key press and
  left there, removed by the same key. F3 needs a main camera, so it does not
  work in the main menu. The keys are in the config section `Demo`. The SPT 4.1
  demo behaves as before.
- The test plugin of the 5.0 build holds a second plugin that runs the in-game
  engine on command and writes what it sees to the log. It is in no release.

### Fixed

Changes to the window overlays against 1.15.0, in both builds. Where an entry
also says what an in-game overlay does, or what changed during the work on
1.16.0, it says so. "The probe" is the repository's test program, which runs the
built library outside the game; the names and row labels below are its modes and
rows.

- Sends, scripts and requests issued right after `Navigate` or `LoadHtml` of
  another page. 1.15.0 dropped everything still waiting when the new page's
  navigation started, what the mod had sent after the call included. The drop now
  takes only what was sent or retained before the call, and the rest goes to the
  page the call named. A request of the mod's that is dropped is answered null at
  once instead of at its deadline. After `Navigate` to the same new page twice in
  a row, 1.15.0 handed a retained value of the old page to the new one; it is
  dropped now. Run with the probe mode `retarget`, T2 to T5, T8 to T10 with two
  retargets in a row, and T11 for the repeated `Navigate`.
- A request across a reload of the same page. 1.15.0 bound a request that had
  not yet been handed to a page to the document it was made in, so one made
  right after `LoadHtml` with the same markup, or `Navigate` to the same URL,
  ran to its deadline. It now goes to the new document (`retarget` T6 and T7).
- After a navigation that the filter refuses once the browser has accepted it,
  what waited since the call now goes to the page that stays, retained values set
  since then included; 1.15.0 left it waiting (`retarget` T12 and T13). A
  top-level `about:srcdoc` is the exception, since the browser replaces the page
  there.
- A refused call while the page on screen finishes loading (window overlays).
  A load that completes while such a call is pending is not taken at that
  moment, and no other completion comes for it; by its code, 1.15.0 then went on
  reporting that page as not loaded. The refusal now reports it: `PageLoaded`
  once, and retained values and what waits are delivered. This applies only to
  the document whose completion was seen during that call. After a page of the
  mod that did not load, a refused call does not report the earlier document
  that is still showing as loaded. With two refused calls in a row during that
  load, the second queued behind the first, the page is reported loaded as well
  (`quick-targets`, the two calls in Q373 to Q378). A `Navigate` that the filter
  refuses while a navigation the page itself started is under way makes the
  browser end that navigation, and the page stays loaded (Q351 to Q360).
- A navigation that the page starts itself from a loaded page and that ends
  without a new document (window overlays; this changes for existing mods): an
  answer without content, a navigation that becomes a download the overlay does
  not take, a navigation the page stops. Up to 1.15.0, by its code, and in one
  run with the library built from `bdce308`, the overlay wrote "the page did not
  load" with the mod's address and stayed not loaded with its page on screen,
  and what was sent did not arrive, until the next navigation. Now
  `IsPageLoaded` is true again when that navigation has ended, no `PageLoaded`
  is raised, no such line is written, and what was sent and retained while it
  was pending is delivered. A question the page asked before that navigation is
  answered, also when the mod's `Navigate` to a fragment of the page is what
  ended it. After a refused call of the mod, a value retained between the start
  of the page's navigation and that call is posted to the page that stays as
  well (`quick-targets` Q357a).
  Values retained while a navigation of the page's own was pending, whose
  redirect the filter then refused, are now posted to the page as well (read
  from the code, as is that 1.14.0 only remembered them). Run with
  `quick-targets` Q304 to Q378.
- An answer completes a request only when it names the channel that was asked;
  otherwise the request stays open for the right answer or its deadline. 1.15.0
  took any answer with the request's number (`answer-channel` A2 and A3).
- A failed overlay answers what is open: waiting scripts and requests get null
  before `Failed`, and a later request gets null at once. In 1.15.0 a script that
  was still buffered stayed open until `Dispose`, and a request waited for its
  deadline. A mod that asks again from that null answer now gets the
  next one at once, so it must not retry in a tight loop (`failed-settle` F2 to
  F4; only a failed creation was run, not a renderer crash or a failure with a
  reload pending).
- A request handler that has not started when the handle is disposed is no longer
  called; the reply is null and reaches the page only while the window is still
  open (`dispose-quiet` D1 to D3; D3 calls the window's delegate directly, and
  that the page receives the null was not observed). Once the game is shutting
  down, nothing that was queued is delivered (`shutdown-queued` Q2 to Q5).
- Channel names that are also names of object members, such as `constructor`,
  `toString` and `__proto__`. In 1.15.0 `overlay.on` and `overlay.off` threw for
  them and a request without a responder did not get a clean null; they now work
  like any other name (`channel-names` N1 to N8).
- Addresses in log lines. 1.15.0 printed them as they were, some cut at 200
  characters. A line now shows a web address (`http`, `https`, `ws`, `wss`,
  `ftp`), and any other with `//` after its scheme, as scheme, host, port and
  path, without user name, password or fragment, with a query as `?...`. A file,
  written as a `file:` address, a drive path or a share path, is shown as `file:`
  and the last part of its path, without the folders or a computer name, or as
  `file:` alone; the other spellings of a share and encoded separators are read
  the same way. A `data:` address is `a data: address`; an `about:` address is
  printed as it is; an address without `//` is named by its scheme
  (`a javascript: address`) only for a fixed list of schemes, such as
  `javascript` and `mailto`. What cannot be read with confidence is
  `an unreadable address`, and that includes some correct but unusual addresses,
  such as `localhost:8080/page.html` without a scheme, or an address with user
  information and an `@` in its path. Tabs and line breaks are dropped, and a
  printed address is cut at 200 characters. What is known to be printed all the
  same is listed in `docs/API.md`. Only
  log text changes (`log-addresses` L1 and L3 to L5, and `frame-blank` FB9; the
  lines for a dropped message, a replaced page, a blocked download and a
  certificate that is not covered have no row of their own). The forms listed
  here were also run in `log-format` LF1 to LF5, which calls the formatter
  directly, without a navigation. The in-game engine prints addresses the same
  way; its log lines were not run.
- A `blob:` address is printed as `blob:` and its inner address in the forms
  above, and as `a blob: address` when the inner one starts with `blob:` again
  (`log-format` LF4, which calls the formatter directly).
- The null answer to a page's question on a reserved `__wo.` channel and the
  answer to a page's drag request (`beginMove`, `beginResize`) now go only to
  the document that asked, like the mod's own reply. In 1.15.0, by its code,
  both went to whatever document was showing. Not run.
- A page's request from a document that is not the mod's target, such as one on
  another origin from `AllowedOrigins` that a redirect or a link led to. The
  handler ran and 1.15.0 dropped the answer, so the page got null at its own
  deadline for an action that had been carried out (by its code). The answer now goes to the
  document that asked, in both engines (`redirect-answer` RA2 to RA5, RA11 and
  RA13 to RA18), and so does the refusal of a move or resize (read from the
  code, not run). That document still gets no
  `Post`, no retained value, no `ExecuteScript` and no `PageLoaded`. For a mod
  author this means that a document on any origin the mod allowed can call the
  mod's request handlers and read what they return. What waits in the outbox
  when a load ends on such a document, or when such a document stays after a
  refused call or a refused redirect, is dropped with the warning
  `dropped N buffered send(s); the page ended up somewhere else than the mod's
  target.`, and waiting script callers and requests of the mod are answered
  null. A request the mod makes while such a document is already showing ends at
  its deadline with null (not a probe row).
- What was sent for a page that the mod replaced before that page could load.
  This changes for existing mods: read from its code, 1.15.0 dropped nothing
  while the page named first had not been handed to the browser, so
  `LoadHtml(A)`, a send for `A`, `LoadHtml(B)` gave `B` what was meant for `A`.
  It is now forgotten with that page, whether the browser was up at the time or
  not, and a dropped script or request is answered null. What the mod sends
  before it has named any page still goes to the first page that starts to load,
  as before. Naming the page that is already the target again is not a
  replacement. The in-game overlay does the same; it changed during the work on
  1.16.0 (probe mode `retarget-cold` for the window, the in-game test plugin's
  `retarget-cold` step for in-game).
- The order of what is set for a new page while the old one is still showing
  (window overlays; a change during the work on 1.16.0). With the drop tied to
  the call, a `Retain` value or a `LatestOnly` send for the new page took the
  place of the old page's entry on the same channel, so the new page received
  its values in the old page's order. What was sent before the call now goes
  with the old page, and what is sent after it reaches the new page in the order
  it was sent, retained values first as before. After a refused call one send
  per `LatestOnly` channel is left waiting, the newest (`retarget-order`).
- Several `Navigate` or `LoadHtml` calls made before the browser has reported
  the start of the first (window overlays; this changes for existing mods).
  1.15.0 handed each to the browser at once. Read from its code, with two
  `LoadHtml` calls, or `LoadHtml` and then `Navigate`, the second page was
  refused by the filter and the overlay could end with no page loaded; this was
  not run against 1.15.0. Now only the page named last becomes a document: the
  library hands it to the browser from inside the start event of the first and
  cancels that start, and `PageLoaded` is raised once, for the last page. When
  the last call names the page of the navigation already under way, that
  navigation goes on. When the browser reports no start within 5 s, the page
  named last is handed over without it, with one warning. If the filter refuses
  the page named last, the earlier navigation is started again (`quick-targets`).
- `Navigate` to the page shown with another `#` part (window overlays; this
  changes for existing mods). By its code, 1.15.0 and before left the overlay
  reporting "not loaded" after such a call until its next real navigation. Now
  an `http` or `https` address that only adds or changes the fragment of the
  document showing moves inside that document, without a new document and
  without waiting for the start of a navigation. While the overlay reports the
  page loaded, nothing else changes. While the page named before is still
  loading, `PageLoaded` follows when it has finished. The call names a new page
  when the overlay is not reporting the page loaded and the document is not
  simply the page named before still loading: after a page that did not load,
  on another origin than the page named before, or when a start is overdue.
  What was sent and retained before the call is then dropped, and `PageLoaded`
  is raised once the document has finished loading, from inside the call when
  it already has. A navigation of the page's own that ended without a document
  is no such reason, since the page is reported loaded again after it (see the
  entry about a navigation that the page starts itself). While another
  navigation that has started can still
  replace the document, the address goes to the browser like any other and the
  overlay goes by the browser's reports; an address other than the one named
  before counts as a new page there as well. The full rule is in
  [`docs/API.md`](docs/API.md).
  A different case: the mod names another page and then, before the browser has
  reported the start of that navigation, an address inside the document still
  showing. That document stays and is the target again, what was sent before the
  last call is dropped, what was sent since is delivered, and `PageLoaded` is
  raised once, because the first call had set `IsPageLoaded` to false; a
  document that was still loading raises it when it has finished. The in-game
  engine's code for moves to a fragment was not changed with this
  (`quick-targets`).
- Log lines about rejected option entries (this changes for existing mods).
  By its code, 1.15.0 printed the rejected text, which can be a whole address
  with a password or a token. A warning now names a user script origin as
  `user script N: the origin at position P`, a virtual host entry as
  `VirtualHosts entry P`, without its folder, and a certificate entry that does
  not parse by the rule's label and the reason, also in `FailureMessage`. An
  authority that passed validation is still printed. A malformed shape, move or
  resize request from a page is quoted when it is at most 20 characters of `a`
  to `z` and `-`, and otherwise reported by its length (`log-options`). The
  in-game engine names a rejected user script origin the same way
  (`variant badorigin` of the in-game test plugin).

### Measured

Unless a group says otherwise, on one machine with SPT 5.0.0 and
Direct3D 11, at 1920x1080, in the main menu, in a Factory raid and, in one group, in the
hideout, with one run each unless
said otherwise. The groups below say which build of this version each figure
belongs to.

Seen with several of the builds:

- The library's test pages reported 59 to 61 animation frames per second, with
  the game at about 120 frames per second in the menu and about 200 in a raid.
- The game's shop opened and showed its content in sessions where in-game
  overlays had been created first.

With earlier builds of this version:

- The test plugin's self test passed 23 of 23 checks on a panel, on a HUD and
  on a `Detached` overlay.
- The first in-game overlay of a process was ready after about 0.35 s, later
  ones after about 0.1 s.
- In the raid, over 5 s windows: 5.5 ms per frame with no overlay visible,
  5.5 ms with a full-screen HUD that was not fed, 5.78 ms with the same HUD fed
  one message per frame.
- After a page went to an address that is not allowed, the mod's page was back
  after about 50 ms; a second navigation to the same address took 0.3 s.
- One wheel notch over a panel scrolled 104 page pixels.
- A panel that held input stayed usable on the raid end screen, and the game's
  button beside it did not take a click until the panel had closed.
- With a panel, a second panel, a HUD and a `Detached` overlay alive, the game
  was gone within 5 s of the quit.

With a build whose only download measure was the browser's own download switch:

- `alert`, `confirm`, `prompt`, a file input, `beginMove` and `beginResize`
  behaved as described above.
- A link with a `download` attribute did write a file into the Windows user's
  Downloads folder, with only the browser's download setting switched off.
- A hidden HUD: the plain handler went on at the game's frame rate, the
  `{ latest: true }` handler got nothing, a 100 ms timer ran once a second.
- `Opacity` 0.5 drew a panel half transparent; `VirtualHosts` and
  `AcceptCertificates` made the overlay fail.
- `SendKey` on a `Detached` overlay typed `a` and a capital `B` (the key event
  read `b`), and `Backspace` removed a character.
- A window panel and a window HUD were on screen together with in-game
  overlays.

With a build that also sends the order to deny downloads:

- The self test passed 23 of 23 checks on a panel.
- Five tries to download wrote no file into the Downloads folder.
- A page at a local https address loaded and was shown.
- In a raid, a `Detached` overlay with the material from `CreateMaterial()` on
  a quad of the test plugin showed the page upright and readable, and the
  pointer members reached the page where aimed. The game's own image effects
  lay over the quad.
- In the raid, with a fed HUD, that quad and a hidden panel alive: 4.9 ms per
  frame over five seconds, one reading without a baseline.
- Quit inside the raid with three in-game overlays alive: the game was gone
  within 5 s.

With a build without the panel place rule described above and without the
permission orders:

- Exclusive fullscreen, switched on in the game's settings while a HUD existed:
  the HUD stayed visible and was fed at 60 page frames per second, its corner
  markers at the four corners of the picture.
- There, a panel in the main menu passed 23 of 23 checks of the self test; a
  real click, typed text and two wheel notches (deltaY 104 each, 208 pixels
  scrolled) reached the page, Escape closed the panel, and a frame read back
  from the game contained panel and HUD.
- Alt+Tab away and back in exclusive fullscreen: both overlays survived, the
  HUD was fed while the game was minimised and the panel still had input. The
  page saw keydown for Control and Alt and no keyup.
- A change to 2560x1440 through the game's settings: the HUD followed without
  `TextureChanged`, and a click and the wheel reached the page where aimed.
  `TextureChanged` was not raised in that whole session.
- With the window engine in exclusive fullscreen, the window test plugin
  declined with its own message and no window HUD appeared.
- In a Factory raid in exclusive fullscreen at 2560x1440, the HUD, a `Detached`
  overlay on a quad (softened in places by the game's post-processing) and a
  panel were visible; clicks on the quad and on the panel arrived, Space pressed
  the focused button and Escape closed the panel. One reading of 5 s each: with
  a fed HUD, the quad and a hidden panel 102.7 frames per second (mean 9.7 ms,
  95th percentile 9.9 ms), with no overlay 106.6 (9.38 ms, 9.75 ms).
- A forced end of the page's process on a panel: the page was loaded again,
  `PageLoaded` came 58 ms later and the self test passed 23 of 23.
- A download started by a server's answer, from a link and from `Navigate`: no
  file remained. The page with the link kept `window.overlay`; `Navigate`
  reported the load as failed after 10 seconds and the next load worked. The
  Downloads folder's modification time changed both times.
- With `EventDispatch.Manual`, no event arrived for 11 seconds although the
  overlay already said the page was loaded; one `PumpEvents` call delivered
  `VisibilityChanged`, `Ready`, `PageLoaded` and the queued channel messages in
  that order.

With two later builds:

- A panel with no size and no place was 1536x918 at 192,81 on a 1920x1080
  picture and, after a change to 1280x720, 1024x612 at 128,54.
- A 900x600 panel after `SetBounds(2000, 100, 900, 600)` on a 1280x720 picture
  was drawn at 380,100, and at 1020,100 after the picture was 1920x1080 again.
- A page from `http://127.0.0.1` read `denied` for every permission in the list
  above except ambient light sensor, which this browser could not be asked
  about. Notification and location requests were answered with a refusal after
  11 ms, a microphone request after 56 ms, and reading the clipboard was
  rejected; a camera request ended with `NotFoundError` (the machine has none).
- After the permission settings were reset by hand, the page read `prompt` or
  `granted`, and about 0.6 s later `denied` again. While a second panel was
  disposed, a page reading the states every 50 ms for 5 s saw only `denied`.
- Writing to the clipboard from a real click in such a page succeeded.
- A user script found `window.overlay` on a `LoadHtml` page and on an origin
  listed at `Create`; on an origin first named by a later `Navigate` it did not,
  and the warning was logged.
- With `CloseKeys` empty, the warning was logged and Escape closed the overlay.
- `Navigate` to an address that answers with a download: the load was reported
  as failed after 10.2 s and no file was in the Downloads folder afterwards.
- A forced end of the page's process: a panel with a page loaded it again; on an
  overlay never given a page the warning said that none is loaded, and a later
  `Navigate` loaded its page.
- Before the first click in a panel `document.hasFocus()` was false, after it
  true. When the game's window then lost focus, the page got no blur event and
  stayed focused and visible by its own account.
- The self test passed 23 of 23 checks on a panel and on a HUD. In exclusive
  fullscreen it passed 23 of 23 on a panel at 1920x1080; at 1280x720 the
  900x600 panel was centred at 190,60 and the HUD's corner markers were at the
  four corners.
- In a Factory raid in exclusive fullscreen, the HUD and the quad were visible,
  a click arrived in the panel and Escape closed it. One reading of 10 s each:
  with a fed HUD, the quad and a hidden panel 177.4 frames per second (mean
  5.6 ms, 95th percentile 5.8 ms, slowest 8.8 ms), with no overlay 181.2
  (5.52 ms, 6.27 ms, slowest 19.8 ms).

With a build after those two:

- The self test passed 23 of 23 checks on a panel, and on a HUD in exclusive
  fullscreen.
- With a HUD and a hidden panel alive, the game's shop opened and showed its
  content, and a click on another category showed that category; the HUD was
  drawn over the shop. With the shop open the game was switched to exclusive
  fullscreen: the shop's page stayed and a click on a third category showed it.
- The library logged no warning and no error in that session.

With the build after that, in borderless fullscreen, in two game starts with
fourteen other plugins loaded, of which only the one that drives the tests was
used:

- A HUD created inside a plugin's `Load` was ready at the thirteenth frame.
  The library ran SPT's shop setup when the frames began, the game's shop
  opened and showed its content with the HUD drawn over it, and the self test
  passed 23 of 23 checks on that HUD.
- The template `examples/spt50/InGamePlugin.cs`, built as it was then (its
  `ChannelsFailed` fallback and material restore came later): F7 opened the
  panel, a click on its button brought the mod's answer into the page, F7
  closed the panel and the next F7 showed it with the page as it was, Escape
  closed it, and a quit with the panel shown ended the game. The template's
  window fallback, its failure handler and its outlines for a HUD and a
  `Detached` overlay were not run.
- The library logged no warning and no error in these two starts.

With the build before the last changes to the library and the demo, in the main
menu and the hideout, in two game starts
with 22 plugins loaded, of which fourteen are not the library's or SPT's and
only the one that drives the tests was used among those (the screen mode,
borderless fullscreen as the test plugin logged it at both starts, was not
changed):

- The self test passed 38 of 38 checks on a panel, 33 of 33 on a HUD and 33 of
  33 on a `Detached` overlay.
- In the run on the panel, a request made right after a reload was answered
  after 15 ms. A request the replaced document had received got null 16 ms after
  the reload. A request buffered for a page that was skipped got null after 0
  ms. Requests on `toString`, `constructor` and `__proto__` without a responder
  got null after 16 ms.
- `PanelCovers` for a panel of 600 x 400 at 100,100 was true at the centre and
  3 px inside each edge, false 3 px outside each edge, and false at the centre
  after `Hide`.
- With `EventDispatch.Manual`, after 1,024 posts in one frame a callback that
  asks again on null ran 0 times before `PumpEvents` and once after one call.
- An overlay disposed in the frame of its `Show` answered the callback
  `Disposed` once after 2 frames and had created no browser; other overlays had
  been created in that process before.
- Three forced ends of a panel's page process: the page was loaded again twice,
  with `PageLoaded` 50 ms later each time, and the third end raised `Failed`
  with `RendererCrashed`. One warning was logged per end.
- The demo: F6 showed the panel in the main menu, its buttons reached the mod
  and the answer reached the page; F5 showed the HUD with the menu usable under
  it; F3 in the main menu logged that there is no camera. The game's shop opened
  with the demo HUD drawn over it, and F6 showed the panel over the shop.
- In the second start, in the hideout, F3 put the page on its object, seen from
  the overview; in first person F3 removed it and the next F3 placed a new one.
  The window demo panel (F10) was shown in front of it.

With the code as it was before the regression review of `bdce308` (the
changes it led to are in the last three groups of this section), except for the
address formatter, in the main menu,
in one game start in borderless fullscreen with the same plugins loaded, each
once:

- The self test passed 38 of 38 checks on a panel, 33 of 33 on a HUD and 33 of
  33 on a `Detached` overlay.
- The demo's in-game panel (F6) showed the value the mod posts, a click on its
  button brought the mod's answer into the page, and F6 closed it.
- The demo's window panel (F10) appeared, a click on its button reached the
  mod, and F10 closed it.
- The library, its test plugins and its demo logged no warning and no error.

With the code as it was before that review, on 2026-12-25, in one game start in
the SPT 5.0 game, main menu, borderless fullscreen:

- The self test passed 38 of 38 checks on a panel, 33 of 33 on a HUD and 33 of
  33 on a `Detached` overlay.
- The demo's in-game panel was opened with its key, both its buttons were clicked
  and its key closed it; the window panel was opened, its button clicked, and
  closed.
- The test plugin's `Format check`, which calls the formatter of the loaded
  library, ran once on .NET 10. No text differed from what was expected and no
  output held a marker (the inputs carry `MARK` where nothing should be
  printed): `format check: SUMMARY rows=5 addresses=119 differ=0 marker=0 threw=0 odd=31 bad=0 runtime=10.0.16`.
- No line of level Warning, Error or Fatal that names the library, and no line of
  level Error or Fatal from any source.

With the code of commit `dd06935`, built from that commit, on 2026-12-25, in
one more game start in the SPT 5.0 game, in a Factory raid with the AI amount set
to none, borderless fullscreen:

- The self test, run in the raid, passed 38 of 38 checks on a panel, 33 of 33 on
  a HUD and 33 of 33 on a `Detached` overlay.
- The demo's in-game panel in the raid: its key opened it, `Ask the game`
  brought the mod's answer into the page, `Send to game` reached the mod, and
  the key closed it.
- The demo's HUD was shown in the raid with its key.
- The demo's page on an object in the world was placed twice in the raid with
  its key. The first, placed while the camera faced a piece of furniture at
  close range, was not in the screenshot taken after it; whether the furniture
  hid it was not checked. The second was seen and stood in its place after the
  view turned.
- With the HUD and that page shown, the panel was opened again and Escape
  closed it; the game's own menu did not open.
- Another installed mod drew its minimap in a corner of the picture during that
  raid. It was not operated, and no step set out to test the two together.
- No line of level Warning, Error or Fatal that names the library. The game
  logged one Error line of its own, about a quest, while the raid was left.
- A quit in the main menu after the raid ended the game.

The SPT 4.1 build in the SPT 4.1 game, one short session on 2026-12-25, main
menu only, no raid:

- The `Format check` ran once on the game's Mono, again with no text that
  differed and no marker:
  `format check: SUMMARY rows=5 addresses=119 differ=0 marker=0 threw=0 odd=31 bad=0 runtime=Mono 4.0.30319.42000`.
- The test plugin's panel and HUD were shown and reported their pages loaded.
  The demo's window panel was opened, its button clicked, and closed; its HUD
  was shown and hidden; its glass panel was shown and its two buttons worked.
- Another installed mod that uses the library opened its own window panel, not
  as a planned step, and the panel drew its content.
- No line of level Warning, Error or Fatal that names the library. A quit with
  the glass panel and that other panel shown ended the game.

With the probe, which runs the built library outside the game, on the
development machine with WebView2 runtime 159.0.4402.78, one mode at a time:

- Five full passes on 2026-12-25, none with a FAIL or a SKIP. In the fifth, with
  the code as it was before the regression review: 44 modes, each with exit
  code 0, 453 PASS lines, no FAIL and no SKIP. Eight of the modes, with 50 rows, are new: `retarget`,
  `answer-channel`, `failed-settle`, `dispose-quiet`, `shutdown-queued`,
  `channel-names`, `log-addresses` and `log-format`.
- The first seven new modes against the library built from the code before these
  changes, whose window engine is that of 1.15.0 apart from the version number:
  36 of the 43 rows failed there; the other 7 are setup, precondition and guard
  rows. `log-format` was not run against that library, which has no formatter.
- `log-format` (7 rows, LF0 to LF6) calls the formatter of the 4.1 library
  directly. It ran with the final formatter, once alone and once in the fifth
  full pass, and passed both times.
- A script called the formatter of the 5.0 library of that time directly, on
  .NET 10.0.15, with 105 inputs, once. Four outputs held a marker, each a user name
  or a password of digits in a place the browser reads as a host or a path (see
  `docs/API.md`); no other output held one.

With the probe after the regression review of `bdce308`, on 2026-12-25, on the
same machine with WebView2 runtime 159.0.4402.78:

- Five new modes, for what the review led to: `redirect-answer`, `log-options`,
  `retarget-cold`, `retarget-order` and `quick-targets`. In five runs of
  `quick-targets`, with 500 PASS lines each, and three of each of the others
  (`redirect-answer` 21, `log-options` 16, `retarget-cold` 136,
  `retarget-order` 22) none had a FAIL or a SKIP. The other 47 modes, the 44 of
  the earlier passes and three more, ran once each, also without a FAIL or a
  SKIP.
- Four of the new modes against the library built from `bdce308`, at the rows
  they had at first: `redirect-answer` passed 5 of 12 rows, `log-options` 5 of
  16, `retarget-cold` 86 of 136 and `retarget-order` 11 of 22. `quick-targets`
  was not run against that library at the rows it had then; its rows Q304 to
  Q378 were, once (below).

What the probe saw the browser do, with the same runtime:

- A `Navigate` that only added or changed the `#` part of the page shown raised
  no start of a navigation (`quick-targets`, five runs).
- With a navigation to another page started and its response held back (the
  mod's own on the same origin or on a second one, or one the page started), a
  `Navigate` to a fragment of the document showing made the browser end that
  navigation 1 to 6 ms after the call, as not successful with web error status
  9. It raised no start and moved inside the document 4 to 15 ms after the call.
  For the very address already showing it ended the navigation and reported
  nothing else (five runs).
- With such a navigation under way, a `Navigate` that the filter refuses made
  the browser end it, with status 9, before it reported the refused start.
  Three seconds later the overlay, as its code then was, reported the page on
  screen as not loaded, and the only warning was the one for the blocked
  navigation (the mod's own navigation and one of the page, five runs each).
  With a navigation of the page's own the current code reports the page loaded
  again (below).
- A failed load can be logged twice: "the page did not load" with web error
  status 0, and about a second later with status 9, because the browser tries
  its error page for that address once more. The library built from `bdce308`
  wrote both lines too (`failed-nav`, one run).
- A navigation handed to the browser from inside the start event of one that was
  then cancelled was accepted: with `LoadHtml(A)` and `LoadHtml(B)` in a row,
  `B` alone became a document (five runs).
- With an earlier build of this change, which handed the address of the
  navigation under way to the browser again from inside its own start event
  (`Navigate` to `A`, `B`, `A`), no page loaded, in the five runs of that build.
  The code now lets the first navigation go on.

With the probe after the changes for a navigation of the page's own that ends
without a document, on 2026-12-25, same machine and runtime:

- `quick-targets` with the rows Q304 to Q378, two complete runs, no FAIL. The
  library of these runs did not yet have the last two changes to this part (the
  test for web error status 9, and which navigation is gone by after a fragment
  call has settled).
- For a navigation the page starts from the loaded page with `location.href`,
  an answer 204, an answer that is an attachment (a download the overlay
  blocks, with its warning "blocked a download") and a held address the page
  then stops with `window.stop()` each gave a start, no document and a failed
  completion with web error status 9. The page stayed the same document and
  alive, and the overlay reported it loaded again, without `PageLoaded` and
  without a "the page did not load" warning. A closed port gave the browser's
  error page,
  and the overlay stayed not loaded.
- One run of the same rows against the library built from `bdce308`: there rows
  of these cases fail, with the page reported not loaded and the sends not
  arriving.
- Two further complete runs, with the rows Q304 to Q392 and the library that
  has those two changes, had no FAIL. In both, a page that started a second
  navigation 300 ms after a held first one got the failed completion of the
  first before the start of the second (Q379 to Q383); the other new rows are
  for a navigation of the page's own after a page of the mod that did not load
  and a `Navigate` to a fragment of the page showing (Q384 to Q392). The new
  rows were not run against a library without the changes.
- The last full pass, in the night from 2026-12-25 to 2026-12-26 with the final
  code: all 52 modes once each, every one with exit code 0, 1275 PASS lines, no
  FAIL and no SKIP, 606 of the lines in `quick-targets`, which then ran once
  more alone with the same result. One of its rows is new, Q357a: a value
  retained after the page's navigation started and before a refused call of the
  mod reached the page that stays once, in both runs. In the four runs before
  it, with the libraries that did not have the last change, it arrived 0 times.

In the game, one start of SPT 5.0.0 on 2026-12-25, main menu, borderless
fullscreen at 1920x1080, one run of each step of the in-game test plugin:

- `retarget-cold` 8 rows, `retarget-order` 3, `quick-targets` 20,
  `redirect-answer` 10 and the rejected user script origin 3, none with a FAIL;
  the self test passed 38 of 38 checks on a panel, 33 of 33 on a HUD and 33 of
  33 on a `Detached` overlay.
- The library's warnings in that log were those the steps expect, and the marker
  texts of the rejected origin occur nowhere in it.
- The library file of this session is older than the last change to the window
  engine.

Three later starts of SPT 5.0.0 on 2026-12-25, one run of each step. The changes
that followed the regression review were made in six batches, called rounds
here; the numbers only give their order. With the library after the fourth round,
in the main menu: the window test plugin's HUD and panel, `selftest panel` 38
of 38 and `quick-targets` 20, 58 CHECK lines with PASS and none with FAIL, no
warning or error line of the library. With the library after the fifth round,
in the main menu and in a Factory raid without bots: in the raid the self test
passed 38 of 38 on a panel, 33 of 33 on a HUD and 33 of 33 on a `Detached`
overlay, with `quick-targets` 20, `retarget-cold` 8, `retarget-order` 3,
`redirect-answer` 10 and the rejected origin 3; 181 CHECK lines with PASS in the
log, none with FAIL, and three warnings of the library, all expected by the
steps. With the library after the first part of the sixth round, main menu
only: the self test 38 of 38 on a panel and `quick-targets` 20, 58 CHECK lines
with PASS and none with FAIL, no warning or error line of the library.

With the final code of this version, two more starts on 2026-12-25, one run of
each step. SPT 5.0.0, main menu and a Factory raid without bots: the steps of the
raid session above with the same counts, 181 CHECK lines with PASS in the log
and none with FAIL, three warnings of the library, all expected by the steps;
the window test plugin's HUD and panel reported their pages loaded in the main
menu and in the raid; a quit in the main menu with four overlays alive ended
the game. SPT 4.1.7 with the build for SPT 4.1, main menu only, about one
minute: the window test plugin's HUD and panel reported their pages loaded,
were hidden and shown again and reported the same; the `Format check` gave the
summary line it gave before; no line of level Warning, Error or Fatal named the
library; a quit with both shown ended the game.

### Not tested

Recordings and streams of the game picture, display scaling other than 100 %,
more than one monitor, HDR, a picture larger than 2560x1440, other mods that
draw their own interface, another mod that starts the game's browser before the
library does, multiplayer setups, a game process without graphics (a headless
client), `InGameOverlays.Create` during a raid load, the error paths of the
shop setup in the game, AltGr with close keys, an input lock that cannot be
taken, whether a browser process stays behind after the game quits,
`TextureChanged` being raised, a panel larger than the picture and `SetBounds`
with negative values, a default-size panel when the picture grows, a `Detached`
overlay across a change of resolution beyond the one above, a camera request on
a machine with a camera, the ambient light sensor, a purchase, a download or
any page of the game's shop beyond its category lists and offers while an
in-game overlay lives, opening the shop while already in exclusive fullscreen,
at which moment the browser drops the permission settings when a view closes,
and whether it drops the download setting then. Exclusive fullscreen was run on
one machine, with Direct3D 11, in three sessions.

Not run in the game with the code as it was before the regression review of
`bdce308`: a raid in the SPT 4.1 game; in
the SPT 5.0 game the hideout, exclusive fullscreen and, of what the earlier
groups list, anything beyond the self test in the main menu and in one raid,
the two demo panels in the main menu, the demo's in-game overlays in that raid
and the format check; in the SPT 4.1 game
anything beyond the short main menu session above, so among others the demo's
cube, the forced click-through key, the cursor HUD, the test plugin's disposal
and stall entries, exclusive fullscreen and the fault cases. The changes to the
window engine made before that review were otherwise run by the probe outside the
game, and in the SPT 5.0 game by the 5.0 build; those made after it were run by
the probe, and in the game as far as the sessions above say. Not run in the game with any build:
the demo's in-game overlays in exclusive fullscreen. Not run in the game at all: a real
click or wheel over a panel that covers a `Detached` overlay's object,
`PanelCovers` with a picture size that differs from the window's, a reload after
a renderer end that does not start, a failed subscription to the browser-process
event, the browser refusing the page scripts, a user script or the page script
for a new origin, refused download or permission orders, the drag refusal to a
document that is not the mod's, a fragment-only `Navigate` onto a document of
another origin, the template's material restore and its `ChannelsFailed`
fallback (compiled only), a `Dispose` while a panel is being revealed, the log
form of addresses in in-game warnings, whether an overlay disposed at once on a
fresh process starts no setup, the demo's `ChannelsFailed` and `Failed`
handlers, and the demo's object across a scene change.

Not run anywhere: an answer to a drag request or on a reserved channel that is
held back on the direct path because the document that asked is no longer
showing. On the game's Mono the address formatter was run on the inputs of the
format check only.

Limits of what the regression review changed:

- With three calls in a row whose newest the filter refuses, the page of the
  navigation under way is the target again and also receives what was sent for
  the page named in between, which was not loaded.
- A channel that was set before any page was named and set again after one was
  named counts as that page's: naming another page before the first has started
  drops it, and the earlier value does not come back.
- A request the mod makes while a document that is not its target is showing
  ends at its deadline.
- A refused call made while a navigation of the mod's has started and not yet
  shown its document: the browser ends that navigation, the page named before
  the refused call is then reported not loaded, and only the line for the
  blocked navigation is written. The mod names the page again. One run with the
  library built from `bdce308` showed the same (`quick-targets` Q361 to Q363).
- A navigation of the page's own that ends without a document is still reported
  as a page that did not load when the page started it while it was itself still
  loading, when the browser reported its start before the end of an earlier one
  of the page's that was pending (not seen), or when it ends with another web
  error status than 9 (none was seen). A question the page asked before such a
  navigation gets no answer, only null at its deadline, and a `Navigate` to a
  fragment of the page then names a new page (read from the code, not run).
- A page that starts a second navigation while its first is pending: in the four
  runs made of this, the browser reported the end of the first before the start
  of the second, and a plain send made meanwhile went to the page still showing
  and not to the one the second brought, which got the retained value
  (`quick-targets` Q379 to Q383, a held first address and a second one set
  300 ms later by the page's script).
- With a start of a navigation that the browser never reports, which only the
  library's test tool constructs, and a refused later call, a page kept after a
  navigation of its own also gets a value the mod retained for the page whose
  start never came (read from the code).
- A renderer that ends during a navigation of the page's own was not measured.
- A document whose load failed after it was shown, the browser's error page and
  the page of a renderer that ended are not known to the overlay as documents to
  move inside. A `Navigate` to a fragment there goes to the browser as a
  navigation and the overlay waits for its start.
- A send made just before a `Navigate` to another fragment, while another
  navigation is under way, is dropped. The same call on a loaded page with nothing under
  way drops nothing.
- A browser that lets a started navigation go on and show its document although
  the mod has since named a fragment of the old one was not seen in any run, and
  is not handled: by its code the overlay would go on waiting for a start. A
  response that is already arriving at the moment of the call was not measured.
- A navigation that the page starts itself in the same moment as the mod's call
  can be taken for the mod's own.
- A start that is more than 5 s overdue no longer holds a newer page back, so two
  navigations can then be in the browser at once, as up to 1.15.0.
- A start that the browser does not report was only constructed in the probe, by
  reflection on the window's own fields and methods. With the current code it was
  not seen from the browser itself. That includes the timer that ends the wait
  after a `Navigate` to a fragment: in every run where the browser was asked, its
  reports came first.
- A document that the browser restores from its back and forward cache:
  `history.back()` produced a new document in the runs.

## [1.15.0]

### Forge version notes

- The first version with a build for SPT 5.0. There is one zip per SPT line:
  take the one ending in `-SPT4.1` or `-SPT5.0` that matches your SPT. The two
  are different builds, and the wrong one is not made to load. The demo is split the
  same way.
- A mod that uses the library has to be built for SPT 5.0 itself.
- The SPT 5.0 build was run with the library's own demo and test plugin only,
  on one machine, in borderless fullscreen at 1920x1080. No other mod was run.
  Exclusive fullscreen, display scaling other than 100 %, more than one
  monitor, image cursors, the mouse passing through an overlay in a raid and
  multiplayer setups of any kind were not tested there.
- On SPT 4.1 the code is the same as in 1.14.0; only the version number and the
  name of the zip changed.

### Added

- A build of the library for SPT 5.0 (BepInEx 6, IL2CPP, .NET 10), compiled
  from the same sources as the 4.1 build, and a demo built for it. Assembly
  name, namespace, plugin GUID and the public API are the same. The differences
  a mod author meets:
  - `WebOverlayPlugin.CloseKeysFor` takes
    `BepInEx.Unity.IL2CPP.Configuration.KeyboardShortcut`, and
    `WebOverlayPlugin` derives from `BasePlugin`.
  - The consuming plugin itself is a BepInEx 6 plugin, and a minimum version is
    written `[BepInDependency("com.anvil.weboverlay", ">=1.15.0")]`; without
    `>=` it means exactly that version.
  - **A handler on the library's thread must not touch game or Unity objects.**
    That is the rule `EventDispatch.OverlayThread`, the default, has always
    had. On 5.0 the thread is not attached to the game's runtime, so queue what
    a handler learns and act in your own `Update`, or use
    `EventDispatch.MainThread` or `EventDispatch.Manual`. After `Dispose`,
    pending answers of a `Manual` handle still reach the library's thread.

  See [`docs/API.md`](docs/API.md#on-spt-50) and, for an optional dependency,
  [`docs/SOFT-DEPENDENCY.md`](docs/SOFT-DEPENDENCY.md#spt-50-bepinex-6-il2cpp-net-10).
  Templates for 5.0 are in [`examples/spt50/`](examples/spt50).
- Release zips carry the SPT line in their name, for 4.1 as well.

### Internals

- **The quit wait on SPT 5.0.** The 5.0 build does not call `Thread.Join` while
  it waits for its thread at the quit; it looks at `Thread.IsAlive` and sleeps
  one millisecond. On .NET 10 a `Join` from a thread in a single-threaded
  apartment, which the game's main thread is there, lets Windows deliver the
  messages sent to that thread, and the quiet stage of the wait is meant to
  deliver none. In one run in which the test plugin disposed its overlays in
  `OnApplicationQuit`, with a build that used `Thread.Join`, the thread had
  ended 28 ms after the quit was announced, in the quiet stage, and a focus
  signal had been raised from inside the `Join`. In one run of the same case
  with the change, the thread ended after 283 ms, in the stage that lets sent
  messages through, after 12 wake-ups for a message; the focus signal came from
  inside that stage, and the game ended by itself.
- In the 5.0 quits where the consumer disposed nothing early, the thread ended
  12, 4 and 4 ms after the quit was announced (one more ran without
  diagnostics and has no figure); an earlier one, with a build that still called
  `Thread.Join`, took 22 ms. No focus signal was logged during the wait in these
  runs. The game ended by itself in all seven sessions of the 5.0 test. Two more
  sessions ran the build with the version number 1.15.0, the second with the
  demo alone, which showed three of its four overlays in the main menu and all
  four in a raid: the thread ended 15 and 23 ms after the quit was announced,
  and the game ended by itself in both.
- The 4.1 build is the code of 1.14.0 with a new version number. It keeps
  `Thread.Join` in the wait.
- Not measured on SPT 5.0: exclusive fullscreen or any display mode other than
  `FullScreenWindow`, display scaling other than 100 %, more than one monitor,
  image cursors, the mouse passing through an interactive overlay while the
  game holds it, the fault tests of
  [`docs/FAULT-TESTS.md`](docs/FAULT-TESTS.md), any multiplayer setup,
  and any consumer other than the library's own demo and test plugin. The
  account of what was run is in [`docs/INTERNALS.md`](docs/INTERNALS.md).

## [1.14.0]

### Forge version notes

- Overlay pages that build frames no longer write "blocked navigation to
  about:blank." to the log, and frames a page fills from its own markup
  (`srcdoc`) show their content.
- An overlay whose page tried to open a link it is not allowed to open now
  keeps working with its mod instead of going quiet.
- Addresses the game staying in the task manager after quitting. In testing the
  previous version stayed in some layouts where an overlay window had been shown
  in front of the game while other overlays existed, including when a mod
  disposed its overlays itself while the game was quitting (in its
  `OnApplicationQuit`, or `Dispose()` and `Application.Quit()` in one frame);
  with this version the game ended by itself in those test cases. The quit now
  waits for the library's own thread for at most two seconds. Only the library's
  own test overlays were run, so this does not promise that no quit can hang.
- Custom mouse cursors on a clickable HUD. In testing the arrow no longer stayed
  in place of an image cursor, a wrong image no longer stayed for seconds with
  the default settings, and the short readings without a pointer that the
  previous version gave did not occur. Outside the game the cursor also followed
  the page while the mouse rested. A wrong image can still show for a moment. To
  end a stuck cursor the library may move the browser's pointer out of the page
  and back after a click, so a page with image cursors sees the pointer leave
  and come back: one `mouseleave` and one `mouseenter` (on the root element and
  on the element under the pointer), about a millisecond apart, and one
  `mousemove` at the same position; `OverlayOptions.RecoverStuckCursor = false`
  switches that off.

### Added

- `OverlayOptions.RecoverStuckCursor` (default `true`; arrived in 1.14.0).
  For an `Interactive` HUD whose page uses CSS image cursors. After a mouse
  button release the browser sometimes names a cursor image it has already
  freed and then announces nothing, so the pointer keeps the wrong image (see
  the first "Fixed" entry on the cursor). When it has named the same freed
  handle for 100 ms with nothing newer announced, the library sends it one
  mouse move to a point just outside the page and one back to where the
  pointer is, and the browser announces the cursor of the position again.
  Once the page has been told that the pointer left, the move back goes to
  where the system says the pointer is, not to the last position the page was
  sent, and nothing is sent if that is not over the window.
  **What the page sees:** the pointer leaves the page and comes back. Per
  recovery the probe counted (`CC35b`, row 405): on the root element one
  `mouseleave`, one `mouseenter`, one `pointerleave` and one `pointerenter`;
  on the element under the pointer one `mouseleave` and one `mouseenter`; on
  the document one `mouseout` and one `mouseover`; and one `mousemove`, at the
  pointer's position, none for the point outside the page. The element under
  the pointer matched `:hover` before and after. The `mouseenter` follows the
  `mouseleave` about a millisecond later (0.4 to 1.2 ms in ten pairs, on a VM
  and on a second machine). Rows 386 and 388 counted the root element on a
  staged state and with real clicks. Not measured: elements deeper in the
  hover chain, whether a `:hover` style is visibly lost between the leave and
  the enter, and in the game a page that reacts to the pair. In the game the
  recovery was on in 7 walks at 60 frames per second (see the first "Fixed"
  entry on the cursor). It comes roughly 100 to 200 ms after a button release;
  that is where the state was measured, and the library acts on the state
  itself, with or without a click before it. It is not sent while a mouse button
  is down, within 50 ms after one went up, more than three times for one stuck
  state, within 500 ms of the window's last one (so at most two a second per
  window), when the pointer is not over the visible window, while the window is
  hidden or closed or the game is quitting, and not with the option off.
  `RecoverStuckCursor = false` switches it off; the wrong image can then stay
  until the page's cursor changes again. With **Diagnostics / Log cursor state**
  on, each recovery writes one line. Rows 378-405; what a mod author can rely on
  is in [`docs/API.md`](docs/API.md#the-mouse-cursor).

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
  thread without a bound, never finished exiting. That is the mechanism as
  the desk probe measured it with a stand-in game window; in the game only
  the outward state was seen (process alive, not responding, overlay windows
  still there) and its cause was not observed. At the desk, two HUDs with
  nothing active did not hang, and neither did a single panel; in the game
  two HUDs without a panel ended in 3 sessions of 3 with 1.13.0, and a single
  panel was not run. While the game is stopping the
  library now leaves the overlay windows alone - the browser views are closed
  and released as before, and Windows destroys the windows itself when the
  overlay thread ends, which sends the game nothing - and no longer hides,
  shows, activates or hands the foreground over, takes a mouse capture or
  creates a window on the way out. A `Dispose()` during normal play destroys
  its window at once, exactly as before. The plugin also listens to
  `Application.quitting`, so the library is stopping already when a mod
  disposes its overlays in its own `OnDestroy` (in the game on a second
  machine, with this stopping rule and without the wait, the layout with a
  framed panel created first and shown in front and disposal in `OnDestroy`
  ended in 3 sessions of 3 where 1.13.0 had hung in 2 of 2; the game still
  hung in 5 sessions of 5 when the mod disposed before the quit was
  announced, which the next entry covers), and the thread abort at process
  exit is meant to mark the host as stopping as well. With **Diagnostics / Log
  cursor state** on, the log names the two Unity signals (`Application.quitting`
  and the plugin's `OnDestroy`) and how long the overlay thread's teardown took;
  the catch for the thread abort writes no line.
  Measured with the new probe mode `shutdown-owner-blocked`, a stand-in game
  window that calls `Shutdown()` and then waits for the overlay thread without
  dispatching: the overlay thread now ends in 9-45 ms in the layouts that held
  it for the whole 3 s wait before, and the layouts that never hung still end
  in time. With the same probe on a second machine with a real desktop, where
  the active overlay window also is the foreground window, the same layouts
  end in 5-15 ms with the change and are held for the whole wait without it.
  Not proven by the probe, which has no Unity and runs on CoreCLR: the
  `Application.quitting` handler and the thread-abort line; the game test
  could not show that line either, because the catch for the abort writes no
  line. The order of the quit signals was logged in the game on a second
  machine, in 49 session logs (45 in the main menu, 4 in a raid): in every
  session `Application.wantsToQuit`, `OnApplicationQuit`,
  `Application.quitting`, `OnDisable` and `OnDestroy`, in this order, on the
  main thread in one frame. In the main menu `OnApplicationQuit` came 3 to
  17 ms after `Application.wantsToQuit`, and in the 26 sessions of builds
  without a wait the test plugin's `Application.quitting` line 18 to 43 ms
  after `OnApplicationQuit`; over all main-menu sessions `OnDestroy` followed
  that line by 416 to 562 ms. A call
  that has passed its check when the quit arrives cannot be stopped by this
  rule alone; the next entry covers it. Rows 327-339.

- The game process could still stay running when a mod disposed its overlays
  after the quit had begun but before `Application.quitting`: in its
  `OnApplicationQuit` (in the main menu of the game test the library's log line
  for `Application.quitting` came 17 to 41 ms later), or with `Dispose()` and
  `Application.Quit()` in one frame, as the exit button of a page does. The
  library was not stopping yet, so the overlay thread destroyed the active
  window at once and, as the desk probe shows, sat in `DestroyWindow` waiting
  for the game's thread, which no longer dispatched. In the game on a second
  machine, this hung 1.13.0 as well, so it is not new: it hung in 3 of 3
  sessions with early disposal, 2 with disposal in `OnApplicationQuit` and 1
  with `Dispose()` and `Application.Quit()` in one frame, all with a framed
  panel that had been shown in front of the game. With the stopping rule and
  without the wait the game still hung in 5 sessions of 5 with early disposal,
  in which those windows were closed while the library was not yet stopping.
  After telling the overlay thread to stop, the plugin now waits for it to end,
  for at most two seconds in all: the first 250 ms it only waits, because a
  healthy teardown is over by then (in the 7 test sessions where the mod
  disposed in `OnDestroy` or not at all, and the thread was not blocked on
  purpose, it ended 5 to 18 ms after the quit was announced, and the log shows
  no focus signal during the quit in any of them); after that it lets Windows
  deliver the messages that other threads sent to the game's thread (and no
  posted message), which is what freed the stuck thread of the desk probe's
  stand-in. There is at most one such wait per process, and nothing is aborted
  or interrupted. With **Diagnostics / Log cursor state** on, the log says how
  the wait ended; the wait itself writes a Warning only when the two seconds ran
  out. The bound is checked between steps of at most 5 ms, so a wait that runs
  out can read a few milliseconds more than two seconds: the desk probe read
  2005 ms (below). In the game test the Warning's own text read 2000 ms, and the
  line came 2002 ms after the quit line because the wait starts 0 to 3 ms after
  it. The bound limits the library's own waiting only: how long the game's
  window procedure takes for a delivered message is not in the library's hands
  (concluded from the code).
  Measured at the desk (probe mode `shutdown-owner-blocked`, a stand-in game
  window on an MTA thread): a stuck thread is freed in the second stage in
  about 267 ms with eight sent activation messages and no posted one, a
  healthy thread ends in the first stage in 21 to 28 ms with no message
  delivered, a thread asleep in a managed call is waited for the bound
  (2005 ms) and reported, a second call returns at once, and a posted marker
  message stays queued.
  Measured in the game on a second machine with the final sources (the full
  account is in `docs/INTERNALS.md`, section "What was measured in the running
  game"): the game ended by itself in 14 of 14 test sessions. Early disposal, in
  layouts and quit forms that hung 1.13.0 or the build without the wait: 7
  sessions in the main menu, one of them started by a posted `WM_CLOSE`, one
  with the left button held on an interactive HUD, one with `Dispose()` and
  `Application.Quit()` in one frame and one with default logging; in the 6 of
  them where the library's line was on, the overlay thread ended 281 to 289 ms
  after the quit was announced. The same from inside a raid: 1 session, 335 ms.
  A framed panel in front with disposal in `OnDestroy`: 2 sessions, 15 and 18
  ms. Two HUDs without a panel: 2 sessions, 5 and 8 ms, one of them never
  disposed by the mod. A raid quit without overlays: 1 session. One quit with
  the overlay thread put to sleep, below. An earlier build of the same wait
  behaved alike in 9 test sessions, all of which ended.
  "14 of 14" is not a cure of the reported hang, which was not reproduced.
  Of the 14, 9 are main-menu sessions in layouts and quit forms that hung
  1.13.0 or the build without the wait (the 7 with early disposal and 2 with
  disposal in `OnDestroy`), 1 is the raid with early disposal (no hung
  control), 2 are the two HUDs without a panel, which 1.13.0 also ended in
  (3 sessions of 3), so they show nothing about the change, 1 is the sleep
  session and 1 the raid without overlays.
  In the 7 sessions with early disposal in which the library's result line was
  on (6 in the main menu, 1 in a raid), that line names the second stage, so the
  thread was still alive after the 250 ms. The test plugin logged three focus
  callbacks from inside the library's handler for `Application.quitting`
  (`OnApplicationPause(false)`, `Application.focusChanged(true)`,
  `OnApplicationFocus(true)`), 259 to 277 ms after the announcement in the main
  menu and 280 to 317 ms in the raid; that is consistent with the game's own
  window procedure running there. The two remaining HUD windows were handled 5
  to 15 ms after the last signal and the thread ended 3 to 7 ms after that. That
  the delivered messages are what freed the thread is an inference from this
  order and from the hangs of the same layouts without the wait (5 sessions of 5
  with the stopping rule and no wait); the log shows no message and no window
  procedure, and the order of the log is consistent with it. The same three
  callbacks were logged in an eighth session with early disposal, the one with
  the diagnostics setting at its default (the library wrote no line, as
  designed), and not in the sleep session, where the second stage ran to the
  bound. So they do not come with every second stage. The test plugin logged
  them; other mods' scripts get the same Unity callbacks and were not observed.
  The 11 main-menu sessions other than the sleep session hold no line of level
  Error, Warning or Fatal after the quit began.
  The wait postpones the rest of the quit by its own length plus 1 to 4 ms
  in the 14 sessions (final and early build) where the second stage ran or
  the wait ran out.
  A thread asleep in a managed sleep of 15 s (1 session) made the quit cost
  the two seconds: the Warning appeared 2002 ms after the announcement and
  the quit went on about two seconds later. The game ended because a thread
  abort ended the sleep, about 3.1 s after the announcement. The same sleep
  ended by a thread abort without the wait too (about 1.1 s with the
  stopping rule and no wait, 1 session; 1.2 s after
  `Application.wantsToQuit` with 1.13.0, 1 session), so this case says
  nothing in favour of the wait: it shows what the give-up looks like. The
  library aborts no thread, and its
  catch for the abort writes no line, so the game test did not show whether
  that catch was reached. A raid quit with overlays (1 session) and without
  (1 session) both ended; the errors of the raid's own teardown (4 and 10
  `NullReferenceException` lines, none with a frame of the library or of the
  test plugin) appear with and without overlays.
  Not proven at the desk: the plugin's call from `Application.quitting` and
  what the game's window procedure does with the delivered messages.
  Not measured: a healthy teardown slower than 250 ms without early
  disposal, a thread blocked in native code (for example in a browser call),
  the plugin destroyed without a quit (the game's thread then waits up to two
  seconds once, concluded from the code), the game's own exit button, Alt+F4,
  a panel alone, a second raid map. No other author's overlay mod was run
  (about 40 other plugins were loaded and created no overlay), and each case
  ran a few times only: early disposal in the main menu 7 times, a panel in
  front with disposal in `OnDestroy` twice, two HUDs without a panel twice,
  every other case once.
  Still open: a thread stuck longer than the bound in something that does
  not depend on the game's thread. Rows 413-420.

- Two smaller holes in the shutdown, both concluded from the code and not
  seen in a test. A stop that arrived while the overlay thread was starting
  could be lost: the thread set its own running flag when it began, and that
  write could land after the stop had cleared the flag without the thread
  seeing the stop, and the stop could miss the thread's message window while
  it was being created, so that no wake-up was posted. The flag now starts
  set and is only ever cleared, and a memory barrier on each side pairs the
  stop with the creation of the message window. And the plugin's shutdown now
  runs in a `finally`: when giving the cursor back to the game throws, the
  overlay thread is stopped and waited for anyway, and a Warning says
  `giving the cursor back at the quit failed (...)`.

- An image cursor of an interactive HUD turned into the arrow, or stayed on a
  wrong image, for seconds. Two causes lay on top of each other (found with
  the probe at the desk; the game test did not isolate which change removed
  the arrow).
  The library's part, in 1.13.0: it answered a handle the browser had freed
  with the arrow, and its `SetCursor(NULL)` clear before a handle that was
  already current made the browser name freed handles far more often. Probe,
  real clicks, 150 s, second machine: 1.13.0 had 11 stuck episodes in each
  of two runs (251 and 324 presses) and showed the arrow for an image in
  5,494 and 7,347 of 9,375 reads; the build without the clear and without
  the recovery
  had 4 and 1 episodes (192 and 241 presses) and showed it in 133 and 164
  reads.
  The browser's part, which remains on every build: after a mouse button
  release that coincides with the pointer crossing to another cursor region,
  the browser sometimes announces (`CursorChanged`) an image handle that it
  frees within a millisecond, and then announces nothing, although
  `get_Cursor` goes on returning the freed handle. The state ends with the
  next change of cursor region: 5.9 s, 6.6 s and 12.2 s in three episodes
  timed in a player's report. Why the browser does this is not known. With
  real clicks it came about once in 100 to 180 presses of the probe's page
  of image cursors, far more often than a player clicks.
  What the library does now. First a copy as the fallback: it tells a live
  handle from a freed one without changing anything on screen (`SetCursor` on
  the handle that is already the thread's cursor returns that handle while it
  lives and NULL once it is freed), and keeps its own copy of the browser's
  image (`CopyIcon`, destroyed when the browser announces the next cursor and
  when the overlay closes) to show when the handle is freed and no longer on
  screen. A freed handle that is still on screen is left alone, a freed name
  that comes with a system cursor id gets that system cursor, and only a freed
  name without a copy of that very handle (never seen alive, or the copy failed)
  ends at the arrow. `cursor: none` and a fully transparent image still show the
  arrow, as documented. And the recovery (`OverlayOptions.RecoverStuckCursor`,
  see "Added"), which ends the state itself: it does not prevent it, so the
  wrong cursor (the previous image, or the arrow when there is no copy) still
  shows for about 100 to 160 ms per onset (the longest wrong stretch in the five
  probe runs of the final build with the recovery on was 160.3 ms; with the
  option off 12 s, the probe's limit; 1.13.0 12.3 s; the game walks below had up
  to 291 ms with the recovery on at 60 frames per second and 681 ms in the one
  walk at 5). The move back of the recovery goes to where the system says the
  pointer is once the page was told that the pointer left.
  Measured on a second machine with a real pointer and button, the probe's
  page of image cursors, clicks that press far more often than a player:
  the final build with the recovery on, 5 runs, 4,525 presses, 0 stuck
  episodes (a stuck episode is the same freed handle named for 500 ms or
  more), 19 recoveries, the longest freed run 112.2 to 112.6 ms in three
  runs, 431.3 ms in a fourth and 0.0 ms in the fifth, which sent no recovery
  (the 431 ms: a state that came back within 500 ms of a recovery waited for
  the rest of the 500 ms); with the option off, 3 runs, 2,318 presses, 18 stuck
  episodes, the longest 12.0 s (the probe's walk waits at most 12 s, so that
  is the probe's limit); 1.13.0, 1 run of fast clicks, 2,779 presses, 24 stuck
  episodes, the longest 12.5 s. The runs differ in length and in how fast
  they click.
  Measured in the game on a second machine (the full account is in
  `docs/INTERNALS.md`, section "What was measured in the running game"):
  a driver program moved the real pointer over one interactive HUD in the
  main menu, on a test page with two image cursors and the arrow, at 60
  frames per second. With 1.13.0 the arrow was shown instead of an image
  cursor, settled, for up to 2.5 s in two walks of 150 s with short clicks
  (24 and 27 stretches of 150 ms or more) and for up to 3.8 s in one short
  walk with the left button held. In the 16 walks of 150 s with the three
  newer builds (the cursor fixes without the wait, an early build of the
  wait and the final build, which ran 5 of them) there was no settled sample
  with the arrow for an image; unsettled readings showed it for at most 36 ms
  (about two frames) right after the pointer entered an image region. In 3
  short walks with the button held (one with the HUD disposed early, one
  never disposed, one disposed in `OnDestroy`) the newer builds matched in
  every settled sample, where 1.13.0 matched in 5.05 % and 16.22 % (2 short
  walks). With the newer cursor code and the recovery off, the wrong image
  stayed in 6 of 9 walks, 16 times in all, 15 of them until the driver's own
  limit of 12 s. With the recovery on, the default, no wrong cursor lasted
  500 ms or longer in 7 walks of 150 s (for one of them the setting rests on
  notes); two of them had stretches of 150 to 499 ms (three in all), the longest
  291 ms. In one walk of 90 s at 5 frames per second, with the recovery on by
  the notes, two lasted 500 ms or longer, up to 681 ms.
  These walks are not a repeat of the session with the 5.9 s to 12.2 s
  above. Limits: one fixed interactive HUD, a driver instead of a hand, the
  left button only, no other author's overlay mod, a few runs per case; why
  the browser frees a handle it still names is not known, and how often the
  state begins in real use is not known.
  The library counts the cases privately (freed names, copies shown,
  recoveries) and logs one diagnostic line the first time a copy is shown for
  a handle. Rows 340-344, 352-361, 370, 378-405.

- The pointer vanished for single frames over a HUD with image cursors: the
  library cleared the thread's cursor (`SetCursor(NULL)`) before setting the
  browser's handle again. It never sets NULL now; an answer to `WM_SETCURSOR`
  either sets a cursor or leaves the current one. A display shows this only
  with a real pointer, so the probe checks that no answer leaves the thread
  without a cursor, and the real-pointer mode reads the cursor 1 ms apart.
  Measured with the real pointer on a second machine, 150 s of random
  movement: the final build had 0 samples without a cursor (of 687 changes of
  the shown cursor), 1.13.0 had 170 (281 to 289 in earlier runs); in the 15
  life cycles of the HUD the final build had 0, 1.13.0 had 40. In every run of
  the final build, with clicks as well, there were none. In the game, on a
  second machine, the driver read the cursor handle as 0 with the cursor's
  showing flag clear 89 and 105 times in two walks of 150 s with 1.13.0,
  each reading at most 2.6 ms, shorter than a frame, and not once in the 16
  walks with the newer builds; that is a reading, and whether a frame was
  drawn without a pointer was not observed (the full account is in
  `docs/INTERNALS.md`). Rows 346, 350, 363-369.

- The cursor did not follow the page under a resting pointer: the library set
  the browser's cursor only when Windows asked (`WM_SETCURSOR`, which needs a
  mouse move), so a page whose cursor changed under a still pointer (a hover
  effect, an element that appeared) kept the old one until the next move. The
  library now also applies the browser's announcement at once while the
  pointer is over the HUD (or the HUD holds the mouse capture), and does
  nothing when the pointer is elsewhere, the window is hidden or click-through
  is on. With the real pointer: after the HUD was hidden over one image box
  and shown with the pointer resting where the other is, the cursor followed
  in 15 of 15 cycles on the final build and in 0 of 15 on 1.13.0 (`CCR5`,
  step 13). Rows 348-349, 367.

### Changed

- The shutdown silence (the library accepts every call and delivers nothing,
  and raises no `Failed`, `VisibilityChanged` or `Closed`) starts when Unity
  announces the quit (`Application.quitting`) instead of when the plugin's own
  `OnDestroy` runs. That signal came after `OnApplicationQuit` and before
  `OnDisable` and `OnDestroy` in all 49 logged sessions of the game test. Code
  of a mod that runs after it finds `Show`, `Hide` and `Post` silent,
  `WebOverlays.IsAvailable` false and `Create` returning null, and `IsVisible`
  keeps the value it had; in `OnApplicationQuit` the library is not stopping
  yet. Dispose in `OnDestroy` as before, and do not take a null from `Create`
  after the signal as a reason to open a fallback.

- An interactive HUD whose page uses image cursors can now see the pointer
  leave and come back without the player doing it. The recovery of
  `OverlayOptions.RecoverStuckCursor` (see "Added") is on by default, so a mod
  built against 1.13.0 that only swaps the DLL gets it too. Each recovery is
  one `mouseleave` and one `mouseenter` on the page's root element and on the
  element under the pointer, about a millisecond apart (and `mouseout` and
  `mouseover` on the document, `pointerleave` and `pointerenter` on the root
  element), followed by one `mousemove` at the same position (probe row 405). It
  comes roughly 100 to 200 ms after a button release on the HUD (that is where
  the state was measured; the library acts on the state itself, so it can also
  come while the pointer rests), so a page that opens something on click and
  closes it on `mouseleave`, or restarts a hover animation on `mouseenter`, can
  notice it. Not measured: a visible `:hover` flicker, elements deeper in the
  hover chain, and in the game a page that reacts to `mouseleave` and
  `mouseenter`. In the game on a second machine the recovery was on in 7 walks
  of 150 s at 60 frames per second, no wrong cursor lasted 500 ms or longer (the
  longest 291 ms), and one walk of 640 presses logged 5 recoveries. A page that
  uses only the standard system cursors (`pointer`, `text` and the like) is
  not expected to be affected: those come with a system id, and the recovery
  acts only on a name without one (not measured for every keyword). It was
  measured with CSS image cursors (`cursor: url(...)`) only, not with the
  keyword cursors that the browser draws from its own bitmaps. How often: 19
  recoveries in 4,525 presses of the probe's real-pointer walks of the final
  build, which click far more often than a player; how often it happens in
  real use is not known. `RecoverStuckCursor = false` switches it off, and the
  wrong cursor can then stay for seconds. A page can also tolerate the pair:
  on `mouseleave` do not act at once, wait a few tens of milliseconds and do
  nothing if a `mouseenter` has come in the meantime; see
  [`docs/TROUBLESHOOTING.md`](docs/TROUBLESHOOTING.md).

- The description of the setting **Diagnostics / Log cursor state** is longer.
  It now names the lines that are new in 1.14.0 (the game's quit signals with
  the windows in front and active at that moment, how long the library's own
  shutdown took, and the line for an interactive HUD that shows its own copy
  of a cursor image), and it lists the other lines the setting writes: overlay
  show and hide, window bounds and move requests, certificate decisions,
  dropped or refused navigations, the cursor-capture state and a few start-up
  notes.

### Documentation and probe

- A new probe mode `cert-iframe` (rows 277-287) measures a cross-origin
  iframe of an accepted self-signed server inside a `LoadHtml` page, a
  virtual-host page and a transparent HUD; `docs/API.md` states what was
  measured (the frame loads, the user scripts reach it, `localStorage` throws
  under a `LoadHtml` parent and works under a virtual-host parent,
  `overlay.send` from inside the frame does not reach the mod).

- New probe mode `cursor-churn` (rows 340-362, 370, 375, 377, 378-386 and
  392-405):
  the Win32 facts the cursor code relies on, and the cursor of an interactive
  HUD under churn, at once, on a staged freed handle, in a random walk and on
  close, with posted window messages only. A row that could not be judged
  counts in the exit code. Its sub-mode `cursor-churn recovery` (row 391)
  judges the recovery: a provoked walk with the option on and off, the rules
  of when a recovery is sent (no button down, 50 ms after a release, 500 ms
  apart, the persistence time) on staged states, and what the page counts
  (one `mouseleave` and one `mouseenter` per recovery, in detail in row 405).
  It was run on the
  final library, on the 1.13.0 DLL as the counterproof, and against wrong
  builds of the library (see the next entry). A row that depends on a
  chance onset can come out INCONCLUSIVE when the walk provokes nothing; the
  staged rows do not depend on chance.

- Fourteen rows added to `cursor-churn` and to its sub-mode `recovery`
  (rows 392-405, `CC36` to `CC48` and `CC35b`). Each of `CC36` to `CC48`
  catches a wrong build that the rows before let through: at most three
  recoveries for one stuck state (`CC36`), none with the pointer away
  (`CC37`), a newer announcement
  restarts the state (`CC38`), the library's own chain from the browser's
  answer to the recovery without a chance onset (`CC39`), a system cursor is a
  live answer (`CC40`), the cursor timer reads the browser only with the
  pointer over the window (`CC41`) and is one-shot (`CC46`), switching
  click-through on (`CC42`) and `Hide` (`CC43`) clear the state, the move back
  lands where the pointer is (`CC44`) and, once the page was told that the
  pointer left, where the system says it is (`CC48`), the rest check of 50 ms
  for a resting pointer (`CC45`), and `RecoverStuckCursor = false` reaching the
  window (`CC47`). `CC35b` is a measurement that judges nothing: what one
  recovery is to the page, counted event by event. The sub-mode now prints 22
  rows (21 judged and 1 measurement) and the full mode 52 (46 judged and 6
  measurements); both counts were confirmed by the runs below. Final library
  (2026-12-09): on the VM the sub-mode had no failure (`CC28` and `CC27`
  PASS, `CC30` INCONCLUSIVE, exit 1) and the full mode was ALL PASS (46 PASS
  and 6 measurements, exit 0); on the second machine the sub-mode had no
  failure (`CC27` INCONCLUSIVE, exit 1) and the full mode none either (43
  PASS and 6 measurements; `CC29`, `CC28` and `CC27` INCONCLUSIVE, exit 3).
  In all four runs `CC31` to `CC48` PASS and `CC35b` measures.
  The wrong builds against the final rows: 26 wrong builds of the library's
  behaviour, each the final library with one change, were run once on the VM
  with 30 s legs. Every one fails at least one row, and 25 of them fail a
  staged row (`CC31` to `CC48`), which does not depend on chance. The
  exception is the build that ignores `RecoverStuckCursor`: only `CC28`, the
  control walk with the option off, fails it (the walk made the library nudge
  twice); no staged row shows that the recovery stays silent with the option
  off (`CC47` only shows that the option reaches the window). The table is in
  `docs/FAULT-TESTS.md`, and rows 391-405 give the result per row. The rows
  fix the order of magnitude of the constants, not the exact values. Changed
  one at a time on the VM: a persistence time of 90 ms or less fails `CC32`,
  and one between 91 and 100 ms is not caught (95 ms measured); a spacing of
  100 ms fails `CC34`, and one of 300 ms fails no row but leaves `CC45` and
  `CC39` not judged, which counts in the exit code; a quiet time between 1
  and 80 ms is not caught (30 ms measured), and one above 80 ms leaves `CC31`
  not judged (120 ms measured). So no row FAILS for a persistence time
  between 91 and 100 ms, a spacing between about 111 and 530 ms or a quiet
  time between 1 and 80 ms.

- New probe mode `cursor-churn-real` (rows 363-369, 376 and 387-390): the same
  page under the real pointer, now also with real clicks (`--clicks`, the
  order that provokes the browser's stuck cursor), with a captured drag of
  the real left button (`--capture`, row 376) and with the recovery off
  (`--no-recovery`). It needs real input and refuses to run without
  `--yes-real-input`; it moves the pointer only after checking that the window
  under the target belongs to the probe. The rows have been run on a second
  machine, with the final build and with 1.13.0 as the counterproof.

- Eight rows added to the probe mode `shutdown-owner-blocked` (413-420,
  `SOB23` to `SOB30`) for the quit's bounded wait (see "Fixed"): the situation
  of `SOB11` with the wait, its counterproof (a quiet stage as long as the
  bound frees nothing), a healthy thread, a pending message of another thread,
  a thread asleep in a managed call, no thread at all, a second and a third
  call, and the posted marker message. The stand-in's thread is MTA and the
  rows assert it; every row reads the library's constants and fails when they
  leave their range; a call that throws cannot pass as the previous call's
  result. The suite now prints 28 judged rows (before: 20) and the three that
  judge nothing. Three runs on the VM, 28 rows, 0 failed, exit 0 each. The
  released 1.13.0 DLL: "28 rows, 6 failed, 10 inconclusive" (the old failures,
  and the new rows not judged, "this build has no OverlayHost.WaitForEnd");
  the build before this change: "28 rows, 0 failed, 8 inconclusive". Mutations
  (stage 2 as a plain join, no quiet stage, stage 2 that removes and dispatches
  messages, no refusal on the overlay thread, no check for a missing thread,
  the once-only flag set after the wait, a sleeping poll in stage 2, a bound of
  5000 ms) each fail the rows named in docs/FAULT-TESTS.md. The probe does not
  prove the plugin's call from `Application.quitting`, the game's own window
  procedure, or the library's log lines.

- Four rows added to the probe mode `shutdown-owner-blocked` (371-374,
  `SOB14` to `SOB17`): cursor and capture calls of the overlay thread against
  an owner that does not dispatch return within 100 ms, the library's cursor
  copy and a capture held by the HUD do not keep the thread from ending at
  `Shutdown`, and `OverlayHost.DescribeInputState` (the quit diagnostics) on
  the game's thread returns within 200 ms while the overlay thread is busy.
  With **Diagnostics / Log cursor state** on, the two quit lines now also name
  the foreground, active, focus and capture window of the game's thread; the
  call only reads and sends no window message.

- Changed probe mode `cursor-image`: it filters the system's own
  `WM_MOUSELEAVE` after posted moves, which made it fail rows at random, its
  `CI11` checks what it set out to check.

- Changed probe mode `shutdown-owner-blocked` (rows 334, 337 and 406-410).
  The library did not change; the probe did.
  The `WH_CALLWNDPROC` hook on the stand-in's thread read the wrong half of
  what it is told. A separate small program measured it on the VM and on the
  second machine, with the same result on both: for a message another thread
  or another process sent the hook's `wParam` is nonzero (and
  `InSendMessageEx` inside the hook says whether the sender waits: 0x1, or
  0x2 for `SendNotifyMessage`), and for a message the window's own thread
  sent itself it is zero. That is the reverse of the documentation of
  the hook, which says nonzero means sent by the current thread. This is what
  was measured on these two systems, not a general statement about Windows;
  the hook cannot tell which thread or process sent a message, only "another
  thread" from "this thread". The probe kept the messages the stand-in's own
  thread sent itself and dropped the others, so the list that row 334
  (`SOB6`) of docs/FAULT-TESTS.md gave as "what other programs sent"
  (`WM_GETOBJECT` 11 to 14 times, `WM_GETTEXTLENGTH` and `WM_GETTEXT` once
  each) was in fact what the stand-in sent itself while it answered. The
  hook now lists what other threads sent, each with "(the sender waits)" or
  "(nobody waits)", and apart from that what the stand-in's thread sent
  itself while handling them. The verdict of `SOB6` never used the list (it
  is reported, not judged), so no verdict changed. What `SOB6` reports on the
  second machine, over twelve suite runs of 2026-12-09 (48 scenarios):
  pending from 7 to 31 ms after the overlay thread ended; from other threads
  `WM_GETOBJECT` 4 to 7 times (the sender waits), `WM_GETTEXT` 3 or 4 times
  in 44 scenarios and not at all in 4 (the sender waits), the registered
  message `UiaServerConnection_HookMessage` 12 to 14 times with nobody
  waiting and 2 or 3 times with a waiting sender, `CB_GETCOMBOBOXINFO` once
  (the sender waits); handling them the stand-in sent itself `WM_GETOBJECT` 6
  to 14 times and `WM_GETTEXTLENGTH` and `WM_GETTEXT` once each. They match
  what an accessibility client (UI Automation) sends (`SOB22`), and such a
  client runs on the
  second machine and asks a window when it becomes the foreground window;
  the hook cannot say who sent them. On the VM no such client runs and
  `SOB6` reports no foreign message.
  `SOB13` (not stopping, the stand-in blocked, `SetBounds`, `SetShape` and
  `SetClickThrough(true)` with a HUD) used to fail whenever any sent message
  waited for the stand-in. It now reads the overlay thread directly: while
  the stand-in still does not dispatch, the probe posts an empty call to the
  overlay thread and measures whether it runs within 500 ms (it ran after 0
  to 1 ms), and it judges the time the three changes take to show on the
  window (500 ms; 7 to 17 ms measured). It FAILS when a change did not reach
  the window, when the thread is gone or did not run the call, or when one of
  the eight activation messages was sent to the stand-in. When a sent message
  waited, it names when it was first seen and what arrived from other
  threads. It PASSES when only what other programs ask a window arrived
  (`WM_NULL`, `WM_GETTEXT`, `WM_GETTEXTLENGTH`, `WM_GETOBJECT`, `WM_GETICON`,
  `CB_GETCOMBOBOXINFO` and the registered message
  `UiaServerConnection_HookMessage`), and the overlay thread was not held. It
  is INCONCLUSIVE, which counts in the exit code, when a message waited and
  either another message came from another thread or nothing was delivered
  that says what waited. It cannot show who sent a message, nor a wait of the
  overlay thread shorter than 500 ms whose message is on the list or was
  never delivered in a run in which another program's questions were.
  Why: in the batch that confirmed the final library, the old `SOB13` failed
  once on the second machine ("a sent message waited for the owner"). That
  was 1 run of the scenario in 68 that day, and it did not come back; in the
  other 67 no sent message waited. Shown: an accessibility client's questions
  wait for a blocked window exactly like that (`SOB22`), such a client runs
  on that machine, and the row now reads the library's own thread. Not shown:
  that this client's message is what waited in the one failed run. The
  failure was a defect of the test, not of the library.
  Five counterproofs of that reading, each the scenario with one disturbance
  and judged on the message it staged, by name (`SOB18` to `SOB22`):
  another process asks the stand-in for its title length and waits (expected
  PASS); the overlay thread itself sends the stand-in a message and waits
  (expected FAIL); another thread sends an application message and waits
  while the stand-in sends itself one (expected INCONCLUSIVE); another
  process's send ran into its own 60 ms limit and nothing is delivered
  (expected INCONCLUSIVE, and INCONCLUSIVE itself if other threads' messages
  arrive in that run, which has not happened); an accessibility client in
  another process asks for the stand-in's element, name, class name and
  control type (expected PASS; the situation of the second machine, made on
  purpose, and it runs on the VM too). All five PASS on the final probe, and
  also against the released 1.13.0 library, because they test the row. Wrong
  builds of the library that wait for the owner inside the click-through
  change (the final library with one added line: a message sent to the game
  window with a time limit on the overlay thread), each run once on the VM:
  a wait of 1000 ms before the style is written FAILS, a wait of 1000 ms
  after it FAILS, a wait of 3000 ms before it FAILS (click-through not
  applied within the 2 s the row waits), and a wait of 300 ms before it is
  INCONCLUSIVE (under the limit of 500 ms, so not a failure; not judged and
  counted in the exit code). The exit code is now the number of rows that
  failed or were not judged (before: failed rows only), and the count line
  reads "shutdown-owner-blocked: N rows, F failed", with ", M inconclusive"
  appended when M is above 0. The suite then printed 20 judged rows (before 15;
  with rows 413-420 it prints 28) and three lines that judge nothing (`SOB14b`,
  `SOB10`, `SOB11`). A scenario may start a second process of the probe
  (internal child modes `send=` and `uia=`); `SOB18`, `SOB21` and `SOB22` do.

- Changed probe mode `hud-clickthrough` (rows 165, 411 and 412), and the
  helper windows of the probe.
  A row that finds a window that is neither the overlay nor the backdrop now
  names it: handle, class, title, process, rectangle, extended style, and the
  visible top-level windows at the point, front first. Before, it printed
  "other 0x...". The one failure of `CT40b` seen on the second
  machine in the batch that confirmed the final library could not name its
  window. Later runs under the same conditions, with the row able to name it,
  found a top-level window of class `Ghost`, which belongs to the
  desktop window manager and whose title is the first letter of the
  backdrop's title followed by the system's "not responding" suffix. Windows
  puts such a window in the place of a top-level window whose thread has
  stopped taking messages. The window it replaced was the probe's own
  backdrop, which lived on the probe's main thread, and that thread does not
  dispatch while a mode runs. When the ghost dissolves, the real backdrop can
  lie in front of the HUD, so `CT40c` then found the backdrop. This is a
  defect of the test setup: the library does not create the backdrop and its
  windows are on the overlay thread, which dispatches. Counts, whole runs on
  the second machine on 2026-12-09: with the backdrop on the probe's main
  thread 26 runs, the unknown window in 4 of them; of the 7 runs that
  directly followed a run of `shutdown-owner-blocked`, 3 met it (one is the
  original failure, where the window was not named); of the other 19, one met
  it, and that one directly followed a run that had met it. 15 runs in a row
  without the quit suite before them: none, and none in 200 passes of only
  the first part of the mode. With the backdrop on a thread of its own, 18
  runs, 8 of them directly after `shutdown-owner-blocked`: none. Not
  measured: why the ghost showed mostly after the quit suite had run, and
  what the unnamed window of the original failure was (the ghost is the
  likely answer, not a shown one).
  Every window the probe itself creates as a backdrop or as a stand-in game
  window for `glass`, `glass-click`, `cube`, `shape`, `shape-guards`,
  `click-through`, `hud-clickthrough`, `hud-clickthrough-real` and the
  preview now lives on a thread of its own with a message loop, and is closed
  with a `WM_CLOSE` sent with a 3 s limit. Its window procedure is bound to
  the wide entry; with the narrow one Windows kept only the first letter of
  the title. The backdrop of `cursor-churn` is a different one and did not
  change.
  New section F, a HUD owned by a game window (the probe makes a stand-in
  game window and tells the library about it the way the plugin does).
  `CT70`, `CT71` and `CT72` (row 411): an interactive HUD takes the mouse;
  `SetClickThrough(true)` lets the click through to the game window (the
  windows at the point, front first: the overlay, the game window, the
  browser's own window, the desktop); `SetClickThrough(false)` takes it
  back. 1.13.0 already did this; the rows pin it down. `CT73` (row 412,
  MEASUREMENT, judges nothing): for an interactive HUD the browser process
  creates a top-level window of its own (class `Chrome_WidgetWin_1`, title
  `about:blank`, at the HUD's rectangle, `WS_EX_LAYERED`, `WS_EX_TOOLWINDOW`
  and `WS_EX_NOACTIVATE`, no owner, runtime 158.0.4370.61). It lies at the
  bottom of the window order, above only the desktop. The library does not
  create or move it. With no owner and no other window under the point, a
  click through a click-through HUD finds this window; with a game window
  under the HUD it finds the game. Not measured: other runtime versions, and
  whether the browser ever raises that window.
  Results of the final probe (the library unchanged), 2026-12-09. VM:
  `shutdown-owner-blocked` 20 rows, 0 failed, exit 0, twice;
  `hud-clickthrough` 38 PASS (before 35), 0 FAIL, picture rows not judged,
  exit 4, twice. Second machine: `shutdown-owner-blocked` 20 rows, 0 failed,
  three times, each followed by two runs of `hud-clickthrough` (40 PASS,
  before 37, and 1 MEASUREMENT): ALL PASS in all six; and once each, ALL PASS,
  `hud-clickthrough-real`, `glass`, `glass-click`, `shape`, `shape-guards`,
  `click-through`, `hud-handback`, `visibility` and `shutdown-quiet`. With
  the backdrop on its own thread, `glass`, `glass-click`, `shape`,
  `shape-guards`, `click-through` and `hud-clickthrough-real` were ALL PASS
  on the second machine before and after the change. The released 1.13.0
  DLL under the final probe, on the VM: `shutdown-owner-blocked` "20 rows, 6
  failed, 2 inconclusive", exit 8 (the same rows as already reported for
  1.13.0: `SOB1`, `SOB3`, `SOB12`, `SOB5`, `SOB6` and `SOB16` fail, `SOB15`
  and `SOB17` are not judged, the five counterproofs PASS); `hud-clickthrough`
  38 PASS, with `CT70` to `CT72` PASS.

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
