# Troubleshooting

By symptom. Almost everything here has the same shape: nothing reports an
error, because nothing is in error - an overlay is an operating-system window
over a game that was not expecting one, and the surprises live in the seams.

The entries hold for SPT 4.1 and SPT 5.0 unless they name one. Measurements
quoted here are of the 4.1 build unless they say SPT 5.0, where only the
library's own test plugin, demo and in-game template were run.

The entries whose heading starts with "In-game overlay" are about pages that the
game draws itself (`InGameOverlays`, SPT 5.0, since 1.16.0); what differs there
from a window is listed in [API.md](API.md#differences-to-a-window-overlay).
The log lines they quote start with "overlay 'title' (owner): " where they are
about one overlay.

## On SPT 5.0: the library or a mod does not load

- **The zip of the other SPT line.** Release zips carry the line in their name,
  `Anvil-WebOverlay-v<version>-SPT4.1.zip` and
  `Anvil-WebOverlay-v<version>-SPT5.0.zip`. Both place files of the same names
  under `BepInEx/plugins/`, and the build of one line is not made to load in
  the other. What the log shows then was not measured, so look for what is
  missing: the line `Anvil-WebOverlay <version> ready.` in
  `BepInEx/LogOutput.log` in the SPT folder, and whatever BepInEx says about
  `Anvil-WebOverlay` higher up. Then check the name of the zip you installed
  and extract the right one over the SPT folder. The same applies to the mod
  that uses the library.
- **A mod written for a minimum version without `>=`.** On SPT 5.0 (BepInEx 6)
  `[BepInDependency("com.anvil.weboverlay", "1.15.0")]` means exactly 1.15.0,
  so the mod is not loaded next to a newer library. A mod author writes
  `">=1.15.0"`. On SPT 4.1 the plain version is already a minimum.

## On SPT 5.0: a mod's handler touches game objects

A handler on the default dispatch runs on the library's thread, which on SPT
5.0 is not attached to the game's IL2CPP runtime. A handler there must not
touch game or Unity objects, also not if it seems to work: calls from that
thread returned in the test, which does not show that they are safe. The mod
takes `Dispatch = EventDispatch.MainThread` or `Manual`, or queues and acts in
its own `Update`. The same goes for an answer a `Manual` handle still owes when
it is disposed, which arrives on that thread: see
[API.md](API.md#the-librarys-thread-on-spt-50).

## The two diagnostic switches

**Diagnostics / Log cursor state** is the mouse-and-focus instrument - the
whole cursor chapter below was measured with it. It reports which
window the system has in front, what the cursor is doing, and whether Unity
sees the mouse move at all. Off by default, and of no use except while
writing a bug report.

Its neighbour, **Diagnostics / Log page problems**, answers the other kind of
report: a script error, a rejected promise, a console error or a font that
would not load, from inside the page itself. Nothing in there reaches the log
otherwise - a refused font renders as a silent fallback, and the report says
"it looks wrong" and nothing more. Also off by default. The hooks are part
of the script injected when a window is created, so switching it on reaches
windows opened afterwards - not one already on screen, and not merely the
next page in it.

Both sit in the F12 configuration menu under **Diagnostics**, behind its
Advanced toggle, so players never meet them. Without such a menu, set them in
the `[Diagnostics]` section of `BepInEx/config/com.anvil.weboverlay.cfg` while
the game is closed. Everything below assumes you can
switch them on when a symptom has no other trace.

## The window never appears

Needs borderless windowed or windowed mode. In exclusive fullscreen a window
over the game would minimise it, so `Show()` refuses and logs there - from
1.11.0 on; before that the plugin's probe read the display mode off the main
thread and the refusal never fired in the game. On SPT 4.1 Escape From Tushonka
appears to stay borderless even when set to fullscreen, so this is insurance
rather than a case you are likely to meet;
`WebOverlayPlugin.IsDisplayModeSupported` is still public for a mod that
wants to explain the situation in its own interface, and a mod that asks
`Show(cb)` hears `RefusedFullscreen`. On SPT 5.0 the game did switch to
exclusive fullscreen in the test; in one run there the window test plugin
declined with its own message and no window HUD appeared. The in-game engine
(`InGameOverlays`) was seen working in exclusive fullscreen on one machine with
Direct3D 11.

And the failure that arrives late rather than never:

Needs the Microsoft WebView2 runtime, which current Windows 10 and 11
installations already include - and which any machine that has started the
SPT 4.1 launcher demonstrably has, since the launcher's own interface is a web UI
hosted in WebView2. Without it the failure surfaces asynchronously: the first
`WebOverlays.Create` still returns a handle whose `Failed` event fires
shortly after; later calls return null.

## The mouse stops turning the player

**A window over the middle of the screen takes the mouse away from the
game.** While the game has focus it locks the cursor to the centre of its own
window, and Windows delivers mouse movement to whatever window sits under the
pointer - so a panel covering that point receives the movement instead, and
the player cannot turn. Nothing reports an error: the cursor state is
correct, the game has the foreground, and the input simply never arrives.
Holding a mouse button restores it, because that gives the game window a
capture.

It is worth knowing while choosing a size and a position, and the default is
the trap: a window that sets no `Width` and `Height` gets 80% by 85% of the
game's picture, centred on it, which cannot avoid that point. A smaller one
placed to the side never meets the problem at all, and setting a size of your
own is the cheapest way past this whole section.

`ClickThroughWhenUnfocused` is the answer for a panel that cannot avoid it:
while the game is in front, the mouse passes straight through the overlay to
the game. The panel stays visible and keeps updating; what it loses is being
clickable, so bring it back with its hotkey rather than by clicking it. Off
by default, because a panel that does not cover the centre wants no such
thing. It engages only while the game actually holds the mouse, so in menus the
panel behaves like any other window.

It is a rule about the foreground, so it does nothing for a HUD, which never
holds it. An interactive HUD that covers the centre has two ways of its own
since 1.13.0: `ClickThroughWhileGameHoldsMouse` lets the mouse through while
the game holds it and takes clicks while the cursor is free, and
`SetClickThrough(bool)` lets the mod decide (see
[API.md](API.md#click-through-at-run-time)).

**A tool finds a window of class `Chrome_WidgetWin_1` titled `about:blank`
at the place of a HUD.** That is the browser's own top-level window, not the
library's (the library's windows have the class `WebOverlayWindow`). The
browser creates it for an interactive HUD, at the HUD's rectangle, below every
application window and just above the desktop. A click through a click-through
HUD goes to the game window when a game window lies under it; it finds the
browser's window only where nothing else does. Measured on runtime
158.0.4370.61 only; see [API.md](API.md#click-through-at-run-time).

## The cursor flickers, or a framed window cannot be pointed at

A framed overlay takes the foreground, and a game that captures the mouse
keeps capturing it - which leaves the window unreachable mid-raid. Set
`FreeCursorWhileShown` and the library hands the cursor back while such an
overlay is the window in front.

It does that by asking the game to want the cursor, not by overruling it.
The game decides once per frame what the cursor state should be and writes
it only when the live state disagrees - so a mod that simply sets
`Cursor.visible` creates that disagreement every frame, and the two
alternate at frame rate. That is the flickering cursor every overlay mod
runs into, and it is worse than it looks: the game's write also swaps the
cursor bitmap for a transparent one, which a mod forcing the property never
restores. Setting the game's own "show the cursor" flag instead means there
is nothing to disagree about, and the single write the game then performs
restores visibility, lock mode and bitmap together.

The flag is reached by reflection, so this library still references nothing
but BepInEx and Unity. A game that does not have it falls back to setting the
properties directly, which flickers - better than an unreachable window. Note
that the flag is global and has no counter: a second mod releasing it takes
the cursor from the first. A mod doing this itself, rather than through this
library, should raise `EFT.GlobalEvents.ToggleShowInGameCursorEvent` the way
the game does - or register an input node whose `ShouldLockCursor()` returns
`ECursorResult.ShowCursor`, which composes properly because the input tree
takes the maximum across nodes.

One flicker is not yours: the game's own F12 configuration menu writes the
cursor from three places per frame while it is open, the game writes it back,
and the two alternate. That happens in a vanilla installation with no overlay
anywhere - close the menu and it stops.

## The pointer over a HUD shows the arrow instead of the page's image cursor, or is gone for a moment

No cursor walk was run on SPT 5.0, so none of the figures below is confirmed
there.

This is about an interactive HUD, where the library sets the cursor for the
browser (see [API.md](API.md#the-mouse-cursor)); a window's cursor is the
browser's own. In the game test a driver program moved the real pointer over one
HUD and pressed the left button; one such run is called a walk here. With 1.13.0
the arrow replaced a CSS image cursor (`cursor: url(...)`) for up to 2.5 s at a
time in two walks of 150 s with short clicks and for up to 3.8 s in a short walk
with the button held. These figures are about settled samples, 120 ms after the
last change of region, press or release. In the same two walks the driver read
the system's cursor handle as none, with the cursor's showing flag clear, 89 and
105 times, each reading at most 2.6 ms; whether a frame was drawn without a
pointer was not observed. In the 16 walks of 150 s at 60 frames per second with
1.14.0 and two earlier builds (1.14.0 in 5 of them; the test ran the sources of
1.14.0 in a build made before the version number was raised, and that build is
what "1.14.0" means in the accounts of the game test) there was no settled
sample with the arrow for an image and no empty reading; right after the
pointer entered an image region, unsettled readings still showed the arrow for
at most 36 ms. Which single change removed the two was not isolated. Update
before looking further. Hiding and showing the HUD again while the cursor is
stuck was not tested in the game.

What can be left is the browser's. The library ends the worst of it itself,
and does not prevent it:

- **The page's cursor arrives late.** The browser announces a change about
  350 ms after the pointer reaches the element (measured with posted moves).
  Over a resting pointer the HUD now follows the page
  the moment the browser says so.
- **A stale image for a moment, or after a click.** Sometimes, after a mouse
  button release that coincides with the pointer crossing to another cursor
  region, the browser names an image it has already freed and then announces
  nothing. The library notices when that has lasted 100 ms and sends the browser
  a mouse move outside the page and one back (the recovery, option
  `RecoverStuckCursor`, on by default). What you see: the previous image for
  about 100 to 160 ms in the measurements with the probe at the desk (the
  longest in five runs was 160 ms), then the page's cursor. In the game, with
  the option on, no wrong cursor lasted 500 ms or longer in 7 walks of 150 s at
  60 frames per second; two of them had stretches of 150 to 499 ms (three in
  all), the longest 291 ms. In one walk of 90 s with the game throttled to 5
  frames per second (the option on by the notes of the run), two wrong cursors
  lasted 500 ms or longer, up to 681 ms. With the option off the previous image
  stayed until the pointer moved to another area (up to the test driver's limit
  of 12 s) in 6 of 9 walks. 1.13.0 showed the arrow instead of an image for up
  to 2.5 s in the walks of 150 s, and with the button held for up to 3.8 s (see
  above). A cursor that is wrong for much longer than these figures with the
  option on is worth a report.
- **`cursor: none` and a fully transparent image show the arrow.** The cursor
  cannot be hidden over an interactive HUD, see the API chapter for why.
- **The cursor is the game's, not the page's, while click-through is on, the
  window is hidden, or the pointer has left it.** That is deliberate. When
  click-through is switched off with the pointer resting over the HUD, the
  cursor stays what the window underneath had set until the pointer moves.

**My page sees `mouseleave` although the pointer did not leave**, or a menu or
tooltip closes right after a click on the HUD, or a hover animation restarts a
moment after a click. That is the recovery: it moves the browser's pointer out
of the page and back, and the page sees one `mouseleave` and one `mouseenter` on
the root element and on the element under the pointer, about a millisecond apart
(measured: 0.4 to 1.2 ms in ten pairs), also `mouseout` and `mouseover` on the
document, `pointerleave` and `pointerenter` on the root element, and one
`mousemove` at the same position (none for the point outside the page), roughly
100 to 200 ms after a button release (all of this measured with the probe at the
desk; the library acts on the state itself, so the pair can also come while the
pointer rests). It was not measured whether a `:hover` style is visibly lost
between the leave and the enter, nor what elements deeper in the hover chain
see. It only happens in an interactive HUD, and only when the browser names a
cursor without a system cursor id (a page that uses only the standard system
cursors is not expected to be affected: those come with an id, and the recovery
acts only on a name without one; it was measured with CSS image cursors, not
with the keyword cursors the browser draws from its own bitmaps). It is rare: 19
times in 4,525 presses of a probe at the desk that clicks far more often than a
player. In the game the recovery was sent 0 to 8 times per run of 150 s (0, 0,
0, 5, 6 and 8 in the six runs with a log), with a test page that has two image
cursors; no page that reacts to `mouseleave` was tried there. Confirm it with
**Diagnostics / Log cursor state** on: every recovery writes one line,

> overlay 'title': the browser has named a freed cursor for 112 ms; sending a mouse move outside the page and back (attempt 1 of 3). The page sees a mouseleave and a mouseenter.

with the title of your overlay and the milliseconds the name lasted. A
`mouseleave` at the same moment as such a line is the recovery. Then either
make the page tolerate the pair (on `mouseleave` do not act at once: wait a
few tens of milliseconds with a timer and do nothing if a `mouseenter` has come
in the meantime, since the enter of a recovery follows about a millisecond
after the leave; keep the state in the script, not in `:hover`), or set
`RecoverStuckCursor = false` in the
overlay's options, at the price that the cursor can stay on the previous image
until the page's cursor changes again.

To see what else the library does, switch **Diagnostics / Log cursor state**
on (not *Log page problems*): the first time the
library shows its own copy of an image cursor because the browser still names
one it has already freed, it writes one line, "the browser named a cursor it
had already freed; showing the library's own copy of it", for that handle. One
such line now and then is the library working as designed; a stream of them
is worth a report (with the line, what the page was doing, and for how long
the wrong cursor stayed). A mod author
can read three private counters of the window object by reflection (the
number of answers that found a freed handle named, those that showed the
copy, and the recoveries sent: `cursorFreedNames`, `cursorCopiesShown`,
`cursorNudges`), the way the probe does.

## Fonts look wrong

A page rendering in a fallback face means a `@font-face` was refused, and web
fonts are refused by default across origins - including a `LoadHtml` page's
own only host, because an inline page has an opaque origin. The fix is
`VirtualHost.Access` on the host serving the fonts; the whole mechanism is in
[RECIPES.md](RECIPES.md#pages-with-real-files). **Diagnostics / Log page
problems** turns this exact silence into a log line naming the family.

## A HUD suddenly shows a dark background

WebView2 transparency has regressed before in runtime updates (opaque instead
of transparent, runtime 145.x, fixed since). If it happens right after a
Windows update, suspect the runtime before suspecting the mod.

## The game stutters while a window is up, at unchanged frame rate

Driver-level frame generation - AMD Fluid Motion Frames, Lossless Scaling,
NVIDIA Smooth Motion - interpolates frames on their way to the screen, and it
depends on Windows handing the game's frames to the screen directly. Any
window over the game takes that away: as far as this can be told from
outside, the moment something overlaps the game picture Windows composes the
picture itself instead of flipping the game's frames straight through, and
the frame generator's pacing goes with it. The result is stutter and jitter
at an unchanged frame rate - the fingerprint of a pacing problem, not of
load. An overlay from this library is such a window, as is a browser or a
chat popout over the game; the overlays that get away with it draw inside
the game's own frames, which a separate window cannot.

A hidden window does not count, so a panel costs nothing while it is closed;
a HUD is up for the whole raid. There is nothing the library can do about
it. The fix is on the player's side: turn driver-level frame generation off
for this game - upscaling without frame generation is unaffected. First
reported by a QuestMarkers player on AMD Fluid Motion Frames 2.1, and it went
away with that driver setting.

## Keys go to the window, or to the game, unexpectedly

While the overlay holds the keyboard the game does not see key presses, and
the other way round. That is why the window has a title bar with a close
button by default, and why `OverlayOptions.CloseKeys` exists. The title bar
is recolored to a dark game-appropriate grey (Windows 11 exact, Windows 10
dark mode, older keeps the stock look); `OverlayOptions.Frame = false`
removes it entirely - then the close keys are the only way out, so make sure
they are set.

`WebOverlayPlugin.VirtualKey(KeyCode)` and `CloseKeysFor(KeyboardShortcut)`
turn a configurable hotkey into the virtual-key codes `CloseKeys` wants.

**The hotkey that opened the window does not close it.** The game polls the
key, and the game does not see it while the window has the keyboard. Put the
key into `CloseKeys` as well. That works for keys that type no character -
function keys, Escape, arrows, Insert, Home and the like - and for any key
with Ctrl or Alt held. A plain letter or digit is typing to the page and never
arrives as a key the library can act on (measured, rows 103-107 and 114-115), so a
letter hotkey closes on Escape only; prefer a function key.

**After Escape, the next hotkey press does nothing.** The mod keeps its own
"is it open" flag and calls `Show`/`Hide` from it, and Escape - or the frame's
close button - hid the window without telling it. The next press then hides
an already hidden window. Call `Toggle()`, which follows the window's own
state, or update the flag from `VisibilityChanged`.

**A click into an interactive HUD stops the player from moving.** Before
1.13.0 it did: the click took the keyboard from the game, which then saw no
key until the player clicked back into it. In the game a HUD is owned by the
game window, and Windows gives the two windows one shared keyboard focus;
from 1.13.0 the library refuses the HUD that focus, and the page still gets
its clicks. **Diagnostics / Log cursor state** logs the refusals. A mod that
relies on this gates on 1.13.0 (see `SOFT-DEPENDENCY.md`). For the same
reason a text field in a HUD cannot be typed into - put it in a panel. Code
that brings a HUD to the front on purpose, with `SetForegroundWindow` from
the game's thread, still can; the library never does.

**The player cannot move while a file dialog from a HUD is open.** A click on
`<input type="file">` in an interactive HUD opens the system file dialog, which
is modal and takes the front and the keyboard until it is closed; then the
game has them again. Nothing here is a fault of the guard. Keep file inputs
out of HUD pages, or stop the click in a capture listener - see
[Popups, file inputs and DevTools](API.md#popups-file-inputs-and-devtools-in-an-interactive-hud).

**A hotkey the player can rebind, or a close the page animates first.**
`CloseKeys` is read once, at creation. Leave such a key out of it and handle
it in `KeyPressed`, which reports every non-closing key of the same classes,
against the key's current value.

## A page's settings are gone after a restart

The page is loaded with `LoadHtml` and keeps its settings in `localStorage`.
An inline page runs in an opaque origin, where `localStorage` throws on first
touch; wrapped in a `try`/`catch` that is silent, and nothing is stored. Keep
the setting in the mod's config and hand it to the page when it loads, or
serve the page from a virtual host, where storage works - see
[RECIPES.md](RECIPES.md#pages-with-real-files).

## `IsPageLoaded` stayed false after a `Navigate` to an anchor

Up to and including 1.15.0, a window overlay that was asked for the address it
was showing with another `#` part reported "not loaded" until its next real
navigation. The browser starts no navigation for such a move, and the library
waited for one. Since 1.16.0 an `http` or `https` address that has a `#` part
and up to it equals the one showing moves inside the page, with no new document.
While the overlay reports the page loaded, nothing else changes: **no
`PageLoaded`**, the page keeps its state and sends go on. A mod that waits for
the event after such a call has to stop doing so. While the page you named last
is still loading, nothing changes either: `PageLoaded` follows when it has
loaded.

Otherwise the call names a new page. What you sent and retained before the call
is dropped, and `PageLoaded` is raised when the document is complete: from
inside the call if it already is, or, in the last case of this list, when the
start of the page named before arrives. That is so when:

- the page you named last did not load and an earlier document is still showing
  (for example a redirect of it that the filter refused);
- the document showing is not your target, and the call makes it the target;
- a start the browser owed for an earlier call is more than 5 s overdue;
- a navigation the page started itself ended without a new document and the
  overlay did not report the page loaded again (see
  [the page is on screen](#ispageloaded-is-false-although-the-page-is-on-screen);
  read from the code, not run);
- you named another page and then, before the browser had started on it, an
  anchor of the document still showing. That document then stays.

While another navigation that has started could still replace the document,
yours or one of the page's own, the address goes to the browser like any other.
In the test runs the browser then ended that navigation and, where the address
was not the one already showing, moved inside the document within 15 ms.
`PageLoaded` is raised once, and where the address is not the one you named
last, what you sent before the call is dropped. A document
the library does not know (one whose load failed after it was shown, the
browser's error page, the page of a renderer that ended) is handled by waiting
for a navigation to start, as for any address.

An in-game overlay has its own rule, under
[Navigation](INTERNALS.md#navigation-there-is-no-veto).

## The log says the browser reported no start of a navigation within 5 s

A window overlay writes one of these three:

> overlay 'title': the browser reported no start of a navigation within 5 s; the page the mod named since was handed over without it.

> overlay 'title': the browser reported no start of a navigation within 5 s; the mod has named the document that is showing since.

> overlay 'title': the browser reported no start of a navigation within 5 s; the document that is showing has the address the mod named.

With the first two, `Navigate` or `LoadHtml` was called again before the browser
had started on the page named before. The library holds the newer page back
until that start, and it did not come. After 5 s the newer page is handed to the
browser all the same (the first line), or, where it is an anchor of the document
showing, the address is handed over and that document is the page again (the
second).

With the third, nothing newer was waiting: you named an address with a `#` part,
the browser reported no start for it, and the document showing has exactly that
address. The library stops waiting and takes that document as the page. The
browser can move inside a document without starting anything; in the test runs
its reports of such a move came within 15 ms, and the library then writes only a
diagnostic line, "the browser moved inside the document that is showing for the
page the mod named; ..." (with **Diagnostics / Log cursor state** on).

If the page loads, there is nothing to do. If `IsPageLoaded` stays false, call
`Navigate` or `LoadHtml` again. If the line repeats, report it with the log and
the calls your mod makes. With the current code, a missing start was only
constructed in the library's test tool; the third line in particular was
produced only there, from a state the test set up itself.

## The log says "the page did not load" twice for one address

In a window overlay one failed load can be logged twice: the line says "web
error status 0", and about a second later the same line follows with status 9,
because the browser starts its error page for that address once more. There is
nothing to do about the second line; look into why the address did not load.
The address in the line is the one your mod named, also when the navigation that
failed was one your page started itself; then look at where the page was going.

A navigation your loaded page starts itself and that ends without a new document
(an answer without content, a download the overlay does not take, a navigation
the page stops) writes no such line since 1.16.0.

## `IsPageLoaded` is false although the page is on screen

Up to 1.15.0, by its code, a window overlay came to this when its page started a
navigation that ended without a new document, a link to a file for one: it wrote
"the page did not load" with your page's address and stayed not loaded, and what
you sent did not arrive, until the next navigation. Since 1.16.0 the page is
reported loaded again when such a navigation, started from a loaded page, has
ended: a link to a file leaves the overlay loaded, and the download is blocked,
with its warning, unless `AllowDownloads` is set (measured with `location.href`
in the probe mode `quick-targets`, two runs; with `AllowDownloads` set not run).
Cases that remain in a window overlay:

- a `Navigate` of yours ended without a document (an answer without content, for
  one). That is a page that did not load: the line names your address, and the
  earlier page stays visible;
- the filter refused a `Navigate` of yours while another of yours had started
  and not yet shown its document. The browser ended that one as well, and only
  the "blocked navigation to ..." line is written;
- your page started a navigation while it was itself still loading, or before an
  earlier one of its own had ended, and it ended without a document; or such a
  navigation ended with another web error status than the one seen in the runs
  (9). Read from the code, not run;
- the document showing is on another origin than your target, after a redirect
  or a link. It is [not your target](API.md#when-the-page-navigates-by-itself).

In the first three, call `Navigate` or `LoadHtml` again.

## The log says "dropped N buffered send(s); the page ended up somewhere else than the mod's target."

The document showing is not your target: a redirect or a link took it to
another origin, or it stayed there after a refused call. What was
still waiting to be sent to it is dropped, and waiting script callbacks and
requests of yours are answered null. An in-game overlay writes the line with its
"overlay 'title' (owner): " in front, at most once a minute.

If the page is meant to be there, name it with `Navigate`, so that it is your
target; listing its origin in `AllowedOrigins` lets the page go there and does
not make it the target. If it is not meant to be there, look for the redirect or
the link. Such a document can still send your mod messages and requests, and it
gets the answers: a document on any origin you allowed can call your request
handlers and read what they return.

## A warning names an option entry by position and does not show it

An entry that cannot be parsed is not printed, because a whole address with a
password or a token in it is the usual mistake; a host or authority that passed
that check is still printed. Count from 1, in the order your mod lists
the entries, empty (`null`) ones included.

> user script N: the origin at position P is not scheme://host[:port] with http or https (or "null") and is ignored.

The script is the N-th of `UserScripts`, the entry the P-th of its `Origins`.
Write it as `scheme://host[:port]`. When no entry of a script is valid, a second
line says that the script is skipped.

> VirtualHosts entry P: a virtual host name must be a bare host like "yourmod.assets".

> virtual host `<host>` (VirtualHosts entry P): the folder is empty or does not exist.

The P-th of `VirtualHosts`. Give `Host` without a scheme or a path, and check
that `Folder` exists on the player's machine; the path is not printed, so log it
from your mod if you need to see it. A refused `AcceptCertificates` entry is
named the same way, "AcceptCertificates entry N".

In a window overlay a malformed shape or move request from a page is shown as
`a text of N characters`, or quoted when it is a short word of lower-case letters
and `-`.

## One mod's overlay stutters when another mod's works

One thread serves every overlay of every mod, and a handler on the default
dispatch holds it while it runs - a file read in an `OnRequest` or a
`ChannelMessage` handler is felt by every other overlay in the game. The
log shows nothing, because the library does not time handlers. Move the work to
a worker with the deferred `OnRequest`, or take `Dispatch = MainThread` for the
events: [API.md](API.md#one-thread-for-every-overlay) has the measurements and
[RECIPES.md](RECIPES.md#work-for-the-page-without-stalling-the-shared-thread) the
pattern.

## `confirm`, `prompt` or a download does nothing

By design. `alert` returns at once, `confirm` returns `false` and `prompt`
returns `null`, in a panel and in a HUD, and nothing is logged; a
`beforeunload` handler does not hold a navigation back. Downloads are refused
unless `AllowDownloads` is set, one warning per blocked download naming the
URL. In a window overlay a navigation of your page's own that turns into a
blocked download leaves the page loaded. A page needs to ask in its own markup: see
[Script dialogs](API.md#script-dialogs) and [Downloads](API.md#downloads).

## A page shows old files after the mod was updated

Nothing in the library clears the browser's cache, and the profile lives on
between sessions. Files under a `VirtualHost` were read again after a change
within one session (measured), but a stale copy after a restart, or of a file
from a real server, is not ruled out: put the version in the asset URL
(`app.js?v=1.4.0`). See [API.md](API.md#what-pages-share).

## The game process stays in the task manager after quitting

The window closes, the game is gone from the screen, and the process keeps
running until it is ended by hand.

The history and figures in this entry are SPT 4.1. On SPT 5.0 the game ended
by itself in all nine sessions that were run; the overlay thread ended 4 to
23 ms after the quit was announced where nothing was disposed early (22 ms in
an earlier run with a build that still called `Thread.Join` in the wait), and
after 283 ms in the one run with early disposal of the current build (details in
[API.md](API.md#the-types)). The diagnostics advice and the lines below apply
there too; the steps of a stuck quit were not exercised on 5.0.

In versions before the fix named in the changelog this happened in testing
when an overlay window (a framed panel) had been shown in front of the game
and other overlays existed. The mechanism that fits is this: the library's
own thread waited inside a window call (`DestroyWindow`) for an answer the
game's thread no longer gave, and the runtime waits for that thread without
a bound. That was measured at the desk with a stand-in window. It was not
observed in the game: no stack of a hung process was taken.

What the game showed, on a second machine with the library's own test plugin
as the only mod that made overlays: the released 1.13.0 hung in 5 sessions of
5 in layouts with a panel that had been shown in front of the game and two
HUDs. It ended by itself in 3 of 3 with the panel created last and the mod
disposing in `OnDestroy`, and in 3 of 3 with two HUDs and no panel. This
version ended by itself in all 14 test sessions: 9 in the main menu in
layouts and quit forms that had hung the released version or an earlier
build, 1 in a raid with the same early disposal, and 4 others (two HUDs
without a panel, which the released version also ended in; a thread put to
sleep on purpose; a raid without overlays). So the 14 are not a test of the
hang as one player reported it. A thread blocked in native code, for example
inside a browser call, was not tested.

If it still happens, switch on **Diagnostics / Log cursor state** before you
quit, and quit again. The main lines the library writes at a quit, in the
order they appear (the list is not complete: one more line is written when
the wait is interrupted):

- `the game announced the quit (Application.quitting); stopped already=...;
  fg=... active=... focus=... capture=... game=... mine=...` names the
  windows that had the foreground, the activation, the keyboard focus and the
  mouse capture at that moment.
- `overlay '<title>': window left for the thread exit to destroy.` once for
  each window that was still open.
- `the overlay thread's teardown took N ms (stopping=True).`
- `the overlay thread ended N ms after the quit was announced.` is the
  normal line: the thread was gone within 250 ms. It read 5 to 18 ms in 7
  test sessions (4 with 1.14.0, 3 with an early build of the wait).
- `the overlay thread ended N ms after the quit was announced, in the stage
  that lets the messages sent to the game's thread through (K wake-ups for a
  message).` means the thread was still running after 250 ms and ended in
  the stage that lets those messages through. In the test that was the case when
  a consumer had disposed its overlays before the quit was announced: 281 to
  289 ms in 6 main-menu sessions, 335 ms in one raid session. The order in
  the log is consistent with those messages being what freed the thread; the
  log does not show which messages were delivered.
- `the plugin is being destroyed (OnDestroy); ...`, about half a second
  later.

The Warning `the overlay thread was still running N ms after the quit was
announced; the game may not close by itself.` is different: it is written
always, also without the diagnostics setting. It means the two seconds the
library waits at most ran out. The wait ends no hang by itself, and the rest
of the quit follows about two seconds later. What the thread is stuck in then
was not measured, except for a thread put to sleep on purpose, which a thread
abort ended.

The released 1.13.0 writes none of these lines. Apart from the Warning they
need the diagnostics setting. The log of a hung game otherwise ends like that
of a normal quit, so a missing last line proves nothing. A dump of the game
process should show which call the overlay thread sits in, and that is what
to put in the report. Other mods' overlays on the same library count: the
library is shared.

The full account of the test in the game, with its limits, is in
[INTERNALS.md](INTERNALS.md#what-was-measured-in-the-running-game).

## In-game overlay: `Create` returns null, or `IsAvailable` is false

`InGameOverlays` is in the SPT 5.0 build only, since 1.16.0. `IsAvailable` is
false, and `Create` returns null:

- before the library has started, and from the moment the game announces its
  quit;
- when the library's per-frame component could not be added (the log has "the
  per-frame component could not be added");
- when the game's browser assembly cannot be loaded. No line says so; the
  library looks again after a few seconds.

`IsAvailable` is also false after the library has given up on the game's
browser for the session. The log then has one warning:

> no further in-game overlay can be created until the game is restarted, so use window overlays until then. The reason: ... Check for an update of the library and verify the game files.

`Create` still returns a handle in that case, which raises `Failed`; see the
next entry. A null with `IsAvailable` true comes with the warning "an in-game
overlay could not be created (...). Use a window overlay instead, and report
this with the log if it happens again."

A true `IsAvailable` does not show that the browser will start: listen for
`Failed` all the same, and fall back to `WebOverlays.Create`.

## In-game overlay: `Failed` with `EnvironmentFailed`

`FailureMessage` says which case it is, and the log has the same sentence.

**SPT's shop setup.** Before the first in-game overlay the library runs SPT's
one-time setup for the game's shop, see
[API.md](API.md#differences-to-a-window-overlay). It does so only while no
browser process of the game runs and SPT has not marked the setup as done. The
message says what went wrong. None of the refusals below was provoked in the
game; they were run outside it with a stand-in for SPT's setup.

*The setup is not what the library knows.* The brackets say what was found. The
library did not run it, or ran it and the setup did not report itself as done:

> This SPT version's shop setup is not what the library knows (...), so no in-game overlay is created before the game's shop was opened once in this session. Open the shop once, then create the overlay again.

*The setup threw when the library ran it.* The library puts SPT's mark back, so
that SPT runs the setup itself when the shop is first opened, and it does not
run it a second time. This and every later in-game overlay is refused until the
game's browser runs, that is, until the shop was opened:

> SPT's one-time shop setup failed when the library ran it early (...), so no in-game overlay is created before the game's shop was opened once in this session. Open the shop once, then create the overlay again. If the shop does not open or stays empty, restart the game and report this line.

*The setup threw and the mark could not be put back.* No in-game overlay is
created for the rest of the session:

> SPT's one-time shop setup failed when the library ran it early (...) and could not be reset, so the in-game shop may not work in this session and no in-game overlay is created. Restart the game and report this line.

*The setup started the game's browser.* That one overlay is refused:

> SPT's one-time shop setup started the game's browser, which the library does not expect of it, so this in-game overlay was not created. Create it again, and report this line.

Opening the shop is a way through one session, not a repair. Look for a newer
version of the library and report the line. Use a window overlay meanwhile.

Two related warnings do not refuse anything. One is written when no SPT shop
assembly is loaded at all, which is not expected on SPT 5.0.0 and was not seen
in the game:

> SPT's shop setup was not found (no assembly named SPTushonka.Custom is loaded), so it was not run before the first in-game overlay started the game's browser. If the in-game shop does not open in this session, look for a newer version of this library.

The other is written once per game session
when a browser process was already running and SPT's setup had not run:

> The game's browser was already running when an in-game overlay was created, although SPT's one-time shop setup had not run. This library did not start it. If the in-game shop does not open in this session, look for a mod that shows a web page before the shop is first opened.

**A restart is needed.**

> No in-game overlay is created until the game is restarted, because the game's browser could not be used earlier in this session (...). Use a window overlay until then.

The reason in brackets is from the first failure. A part of the game's browser
is missing or does not fit this version of the library; a new overlay in the
same session does not help. Update the library and verify the game files.

**The first failure itself** reads "the overlay has no browser view, because
..." or "the game's browser could not be started, because of ...". Dispose the
overlay and use a window overlay.

Other causes of `Failed` have other values: `VirtualHosts` and
`AcceptCertificates` make an in-game overlay fail by design, and `ViewFailed`
is this one overlay's browser view or screen item.

## In-game overlay: the page is loaded again by itself, or stays blank

This browser cannot stop a navigation. When the page goes to an address that is
not allowed, the library ignores that document and loads the mod's page again:

> overlay 'title' (owner): the page went to https://..., which is not allowed; loading the mod's page again. Add the origin to AllowedOrigins if the page is meant to go there.

The other page is visible for a moment (about 50 ms in the test, 0.3 s for a
second navigation to the same address). If the page is meant to go there, add
the origin to `OverlayOptions.AllowedOrigins`; if not, look for the link,
form, redirect or script that sends it. When the page is left three times
within ten seconds, the third time ends in a blank page:

> the mod's page was left 3 times within 10 seconds (last: ...); showing a blank page until the mod calls Navigate or LoadHtml.

`Failed` is not raised, so a mod does not learn of it from that event. Call
`Navigate` or `LoadHtml` again once the cause is gone. A page that went to a
document that did not load is handled the same way ("the page went to a
document that did not load (...)").

Related lines:

- "the browser reported the address ... without a navigation, and it was
  ignored" - a page can make this browser report an address it never went to.
  Nothing is reloaded. If the overlay does not show your page any more, load it
  again.
- "the page loaded another document by itself and the page script did not
  report in from it, so nothing is sent to that document and PageLoaded is not
  raised for it."
- "the page did not load (...)" - call `Navigate` or `LoadHtml` again when the
  page can be loaded. When the load never began, the line reads: "the page did
  not load (<address>): the browser reported no start of it within 10 seconds.
  An address that answers with a download ends like this, because downloads are
  refused. If it is a page and this repeats, dispose the overlay, create it
  again and report it with the log. Call Navigate or LoadHtml again when it can
  be loaded."
- "the page's process ended (Crashed); no page is loaded again, because the mod
  has set none. Call Navigate or LoadHtml to load one." (or "... because the
  mod's page had been given up before. ...") - the page's process ended and the
  overlay had no page of the mod to load. With one, the line is "loading the
  page again (attempt N), because ...".

The "loading the mod's page again" line and the first two of these are written
at most once a minute per overlay, so a later case can pass without a line.

## In-game overlay: `Navigate` to an https address is refused

> Navigate to https://host was refused: with SPT the game's browser does not check certificates, so a remote https page cannot be told from a forged one. List the origin in OverlayOptions.AllowedOrigins to load it all the same.

This applies to every `https` address that is not on this machine
(`127.0.0.1`, `localhost`, `[::1]`). As the first address of an overlay it is
`Failed` with `ViewFailed`; later the page stays as it is. Listing the origin
loads it, without any certificate check, so it is worth no more than plain
`http`; the library warns about such an entry ("With SPT the game's browser
does not check certificates, so such an origin is worth no more than plain
http"). A page whose certificate has to be checked belongs in a window overlay.
`AcceptCertificates` is not a way here: it makes an in-game overlay fail.

The refusal covers the page's own address only. What a page loads by itself from
a remote `https` address (scripts, styles, images, requests, frames,
redirects) is neither filtered nor checked, listed or not. A page at an `https`
address on this machine loads.

## In-game overlay: `ExecuteScript` answers null

> the page's content security policy forbids eval, so ExecuteScript runs the script but answers null. Allow 'unsafe-eval' in the page to get results.

The script ran, once; only its result is lost. Allow `'unsafe-eval'` in the
page's Content-Security-Policy, or have the page send what you need with a
channel or answer a `Request`. The line is written once per overlay.

A script that threw answers the text `"null"`, as in a window overlay, not
null. Null without that line means: the script did not answer within 10 seconds,
the document was replaced, the page is not your target, the call failed or was
not accepted, or the overlay failed or was disposed.

## In-game overlay: a user script does not find `window.overlay`

> the origin <origin> was first named after the overlay had started, so in pages there the UserScripts run before window.overlay exists. List every origin whose user scripts need window.overlay in OverlayOptions.AllowedOrigins when the overlay is created.

This concerns an `http` or `https` origin that `Navigate` named after the page
scripts were registered and that was not in `AllowedOrigins`. A script that runs
later in such a page finds `window.overlay`. Pages from `LoadHtml` and a
`Navigate` made right after `Create` are not affected. The line is written once
per overlay, when a registered user script can run on that origin.

## In-game overlay: the panel is not where `SetBounds` put it

For a panel, `SetBounds` x and y are pixels of the game's picture, counted from
its top left, not desktop coordinates. A panel that fits the picture is kept
wholly on it, so a place beyond an edge ends at that edge. One that is larger
than the picture in one direction covers the picture in that direction, and the
rest is cut off. When the picture grows again, a panel that had to move returns
to the place the mod asked for.

A place the mod never gave stays centred. A width or height the mod never gave
is 80 % of the picture's width and 85 % of its height and follows the picture; a
given size is in pixels and is not scaled with it.

## In-game overlay: the panel takes no input

Clicks go through the panel to the game, or typing does nothing.

- **The overlay is a HUD** (`Transparent` on the screen). A HUD never takes
  input; `Interactive` does not change that. Use a panel.
- **Nothing asked for it.** With `TakeInputWhenShown = false`, and for a
  detached overlay, the mod calls `SetInput(true)`.
- **A close key took it back**, the overlay is hidden or not `Ready` yet, or a
  shape without area parks it. `HasInput` and `InputChanged` say what holds.
- **The game's controls could not be held back.** The panel is shown, its close
  keys still hide it, and the log has:

  > overlay 'title' (owner): the game's controls could not be held back, so this overlay takes no keyboard and mouse. A game update may have changed them; look for a newer version of the library.

  An earlier line, written once, starts "the game's controls could not be held
  back" too and names what was missing. This was not provoked in the game.

A detached overlay that has input but gets no clicks is not being fed: the
library does not know where your object is, so the mod calls `PointerMove`,
`PointerDown` and `PointerUp`.

## In-game overlay: a close key does not close the panel

- **The key types a character** (a letter, digit, space or punctuation). It
  counts only with Ctrl or Alt held, so that typing into the page does not
  close it, and not while AltGr is held. When no close key could count on its
  own, the library adds Escape and says so:

  > every one of the CloseKeys types a character and closes only with Ctrl or Alt held, so Escape closes the overlay as well. Add a key such as a function key to CloseKeys.

  With codes the game cannot read at all the line is "none of the CloseKeys can
  be read in the game, so Escape closes the overlay instead." Use a function
  key.
- **`CloseKeys` is empty or null.** A window overlay honours an empty list; an
  in-game overlay with input gets Escape, and the log says:

  > CloseKeys is empty. An in-game overlay with input holds the game's controls, so Escape is added as the way out.

- **Escape was not listed.** `CloseKeys` replaces the default; list `0x1B` with
  your own keys if Escape should close as well.
- **The panel has no input**, or is not the top one of several. Close keys act
  only on the overlay that holds input at the top. The exception is a panel for
  which the game's controls could not be held back, see the entry above.
- **A detached overlay** is not hidden by a close key; the key only gives the
  input back.

## In-game overlay: a hotkey fires while the player types in a panel

The library holds back the game's controls, not Unity's `Input`, so a plugin
that polls keys still sees what is typed. Give the hotkey a key that types
nothing, or check `HasInput` before you act on it. The same is true for other
plugins' hotkeys, which the library cannot reach.

## In-game overlay: the page looks paused while hidden

A hidden in-game overlay's page reports `document.visibilityState` as `hidden`
and runs no animation frames, and the library stops rendering it. In one run a
hidden HUD page went on getting every message in a plain
`overlay.on(channel, fn)` handler, a handler registered with `{ latest: true }`
got none, and a timer of 100 ms ran about once a second. A `latest` handler
waits for an animation frame, so keep what must stay current in a plain handler.
An animation or a counter driven by `requestAnimationFrame` stands still until
`Show()`. A detached overlay that is hidden leaves your object where it is with
a picture that is no longer updated; hide the object yourself.

## In-game overlay: a download does nothing

An in-game overlay is meant to write no file: the library switches the browser's
downloads off, orders it to refuse them, and repeats that order every two
seconds while the overlay lives (every 250 ms for 3 seconds after the engine
disposed one of its browser views). A refused download logs nothing. `Navigate` to an address
that answers with a download ends after 10 seconds with "the page did not load"
and "no start of it", see
[the page is loaded again by itself, or stays blank](#in-game-overlay-the-page-is-loaded-again-by-itself-or-stays-blank).

What was seen: in one run with the switch alone, a link with a `download`
attribute and a `data:` address wrote a file into the Windows user's Downloads
folder. With the order added, five tries in one later run wrote no file, among
them the same link and one with a `blob:` address. Downloads started by a
server's answer, from a link and from `Navigate`, left no file; the Downloads
folder's modification time changed all the same. The game's shop opened and
its category lists worked in one run while the orders were in force; a purchase
or a download there was not tried.

`AllowDownloads` has no effect here and gets one warning:

> overlay 'title' (owner): AllowDownloads has no effect with the in-game engine, which asks the game's browser to refuse every download.

To offer a download, use a window overlay with `AllowDownloads = true`.

If the browser does not take the order, the log says so, and a download may
then be written:

> overlay 'title' (owner): the game's browser took no order to refuse downloads, so a download that a page of this overlay starts may be written to the user's Downloads folder, and this overlay does not refuse the permission requests of its pages.

Where the browser takes no such message at all, the line is the one about page
scripts instead, and it ends the same way:

> overlay 'title' (owner): the game's browser took no page scripts, so window.overlay and the user scripts are missing in every page of this overlay, and neither a download that a page starts nor a permission request is refused by this overlay. Dispose the overlay and create it again; if it repeats, report it with the log.

Neither line was seen in the game.

## In-game overlay: a page asks for microphone, camera or location

The in-game engine has a page's permission requests refused, as a window
overlay does; no prompt was seen in the test. It tells the browser to deny location, notifications,
camera, microphone, reading the clipboard, MIDI, display capture, motion and
light sensors, idle detection, local fonts and window management, and repeats
that together with the order to refuse downloads. Writing to the clipboard is
left alone. The setting is browser-wide, so it also applies to the game's own
shop pages while an in-game overlay exists. The browser answers none of these
orders, so the library cannot tell whether it knows a name.

In one run a page from `http://127.0.0.1` read `denied` for each of them except
the ambient light sensor, which this browser could not be asked about, and
requests for notifications, location, microphone and reading the clipboard were
refused. A camera request ended with `NotFoundError`, on a machine without a
camera. Writing to the clipboard from a click succeeded; from a script without
a click, in a page without focus, the browser rejected it.

## In-game overlay: my own interface cannot be clicked

While a detached overlay has input, an invisible layer over the whole picture
keeps clicks from the game's interface, on a canvas with sorting order 29000.
It covers a mod's own canvas below that order too. Give the canvas that has to
stay clickable a higher `sortingOrder`, or give the input back with
`SetInput(false)` first. The same layer is under a panel that has input, so
while one is up, clicks beside it do not reach what is below the layer.

## Reporting a problem

A report that can be acted on has:

- the library version (the log line `Anvil-WebOverlay <version> ready.` in
  `BepInEx/LogOutput.log` in the SPT folder, on both SPT lines), the mod's
  version, and the SPT version;
- the window mode (borderless windowed, windowed, fullscreen);
- whether it was a window overlay or an in-game overlay (for the latter *Log
  cursor state* also writes when each overlay is ready, shown and hidden);
- `BepInEx/LogOutput.log` from a session where the problem happened -
  ideally with the matching **Diagnostics** switch on: *Log cursor state* for
  anything mouse- or focus-shaped, *Log page problems* for anything that
  looks wrong inside the page;
- for a page problem, whether the same page misbehaves in the
  [preview tool](RECIPES.md#previewing-a-page-without-starting-the-game),
  which takes the game out of the picture.
