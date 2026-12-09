# Troubleshooting

By symptom. Almost everything here has the same shape: nothing reports an
error, because nothing is in error - an overlay is an operating-system window
over a game that was not expecting one, and the surprises live in the seams.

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
Advanced toggle, so players never meet them. Everything below assumes you can
switch them on when a symptom has no other trace.

## The window never appears

Needs borderless windowed or windowed mode. In exclusive fullscreen a window
over the game would minimise it, so `Show()` refuses and logs there - from
1.11.0 on; before that the plugin's probe read the display mode off the main
thread and the refusal never fired in the game. Current Escape From Tushonka
appears to stay borderless even when set to fullscreen, so this is insurance
rather than a case you are likely to meet;
`WebOverlayPlugin.IsDisplayModeSupported` is still public for a mod that
wants to explain the situation in its own interface, and a mod that asks
`Show(cb)` hears `RefusedFullscreen`.

And the failure that arrives late rather than never:

Needs the Microsoft WebView2 runtime, which current Windows 10 and 11
installations already include - and which any machine that has started the
SPT launcher demonstrably has, since the launcher's own interface is a web UI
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

This is about an interactive HUD, where the library sets the cursor for the
browser (see [API.md](API.md#the-mouse-cursor)); a window's cursor is the
browser's own. In 1.13.0 a CSS image cursor (`cursor: url(...)`) could turn
into the arrow for seconds, stuck, also across hiding and showing the HUD
again, and the pointer could be missing for single frames. Both were the
library's, and both are fixed in 1.14.0: update before looking further.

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
  `RecoverStuckCursor`, on by default). What you see: the previous image for about
  100 to 160 ms, up to about 430 ms once in the measurements, when the state
  comes back within half a second of a recovery, then the page's cursor. Seconds only
  happen with the option off, and 1.13.0 had them. A cursor that is wrong for
  much longer than that with the option on is worth a report.
- **`cursor: none` and a fully transparent image show the arrow.** The cursor
  cannot be hidden over an interactive HUD, see the API chapter for why.
- **The cursor is the game's, not the page's, while click-through is on, the
  window is hidden, or the pointer has left it.** That is deliberate. When
  click-through is switched off with the pointer resting over the HUD, the
  cursor stays what the window underneath had set until the pointer moves.

**My page sees `mouseleave` although the pointer did not leave**, or a menu
or tooltip closes right after a click on the HUD, or a hover animation
restarts a moment after a click. That is the recovery: it moves the browser's
pointer out of the page and back, and the page sees one `mouseleave` and one
`mouseenter` on the root element and on the element under the pointer, about a
millisecond apart (measured: 0.4 to 1.2 ms in ten pairs), also `mouseout` and
`mouseover` on the document, `pointerleave` and `pointerenter` on the root
element, and one `mousemove` at the same position (none for the point outside
the page), roughly 100 to 200 ms after a button release. It was not measured
whether a `:hover` style is visibly lost between the leave and the enter, nor
what elements deeper in the hover chain see. It only
happens in an interactive HUD, and only when the browser names a cursor without
a system cursor id (a page that uses only the standard system cursors is not
affected; it was measured with CSS image cursors, not with the keyword cursors
the browser draws from its own bitmaps). It is rare: 19
times in 4,525 presses of a probe that clicks far more often than a player.
Confirm it with **Diagnostics / Log cursor state** on: every recovery writes
one line,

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
URL. A page needs to ask in its own markup: see
[Script dialogs](API.md#script-dialogs) and [Downloads](API.md#downloads).

## A page shows old files after the mod was updated

Nothing in the library clears the browser's cache, and the profile lives on
between sessions. Files under a `VirtualHost` were read again after a change
within one session (measured), but a stale copy after a restart, or of a file
from a real server, is not ruled out: put the version in the asset URL
(`app.js?v=1.4.0`). See [API.md](API.md#what-pages-share).

## The game process stays in the task manager after quitting

The window closes, the game is gone from the screen, and the process keeps
running until it is ended by hand. In versions before the fix named in the
changelog this happened when an overlay window (a shown panel, or a HUD the
game itself brought to the front) was the active window of the game and a
second overlay existed: the library's own thread waited inside `DestroyWindow`
for an answer the game's thread no longer gave, and the runtime waits for that
thread without a bound. If it still happens, switch on **Diagnostics / Log
cursor state** before you quit, and quit again: the log should name the quit
signals in the order they came (`the game announced the quit
(Application.quitting)`, `the plugin is being destroyed (OnDestroy)`) and end
with `the overlay thread's teardown took N ms`. A missing last line is a hint,
not proof (the log may not be written out when the process ends); a dump of the
game process shows which call the overlay thread sits in, and that is what to
put in the report. Other mods' overlays on the same library count: the library
is shared.

## Reporting a problem

A report that can be acted on has:

- the library version (the log line `Anvil-WebOverlay <version> ready.` in
  `BepInEx/LogOutput.log`), the mod's version, and the SPT version;
- the window mode (borderless windowed, windowed, fullscreen);
- `BepInEx/LogOutput.log` from a session where the problem happened -
  ideally with the matching **Diagnostics** switch on: *Log cursor state* for
  anything mouse- or focus-shaped, *Log page problems* for anything that
  looks wrong inside the page;
- for a page problem, whether the same page misbehaves in the
  [preview tool](RECIPES.md#previewing-a-page-without-starting-the-game),
  which takes the game out of the picture.
