# The probe

A plain .NET host that drives the built `Anvil-WebOverlay.dll` outside the
game. It exists for two reasons:

- **Proof.** Every hand-bound vtable slot in this library was verified here
  before it was trusted. A slot number read off a header is a guess until
  something observable changes because of it - a pixel, a click, a message.
  Every row of [`docs/FAULT-TESTS.md`](../../docs/FAULT-TESTS.md) is one mode
  of this program.
- **Preview.** The `preview` mode shows *your* page in a real overlay, with
  the same window, the same transparency and the same message bridge as in a
  raid - so a layout can be worked on without starting the game.

It is not part of any release. It targets net9.0 rather than the net472 the
plugin needs, because nothing here runs inside Unity.

## Building

Build the library first: the probe references the built DLL rather than the
project, so that it tests exactly the binary that ships.

```bash
dotnet build WebOverlay/WebOverlay.csproj -c Release
dotnet build tools/Probe/Probe.csproj -c Release
```

`--no-build` on a later `dotnet run` reuses the DLL copied into the probe's
output folder, so after changing the library, build both again.

## Previewing a page

```bash
dotnet run --project tools/Probe -c Release -- preview path/to/page.html --transparent
```

| Option | |
|---|---|
| `--transparent` | no frame, alpha against a coloured backdrop |
| `--interactive` | transparent and clickable - a HUD that takes input |
| `--size WxH` | default 900x600 |
| `--host <name>` | serve the folder under this host name instead of `preview.local`; match your mod's own `VirtualHost` when the page uses absolute URLs or `localStorage` |
| `--theme` | inject the `--wo-*` colour tokens |
| `--post <ch> <text>` | send on a channel once the page has loaded (repeatable) |
| `--send <text>` | the same without a channel (repeatable) |
| `--screenshot <file>` | save a PNG of the window, then keep showing it |
| `--seconds <n>` | how long to leave it open (default 10) |
| `--devtools` | open the browser developer tools |

A local file is served from its own folder, so relative assets and storage
work as they do in a mod. Anything the page sends back is printed, and
`overlay.request('preview', ...)` is answered, so a page can be tried out
before the mod behind it exists.

A page the mod assembles at run time - one with placeholders spliced in before
`LoadHtml` - cannot be shown as it sits on disk. Preview the file the mod
would produce, or keep the parts separate and let the page fetch them.

[`sample-page.html`](sample-page.html) is a small worked example of the three
things every overlay page does: read the environment, take messages, answer
questions.

```bash
dotnet run --project tools/Probe -c Release -- preview tools/Probe/sample-page.html \
  --transparent --theme --post status "raid: Customs"
```

## Running the matrix

Each mode is one row of the fault table; it prints `PASS`/`FAIL` lines and
exits non-zero on a failure.

```bash
dotnet run --project tools/Probe -c Release -- channels
```

Modes: `fault-loader`, `fault-bightml`, `fault-dispose-race`,
`fault-redirect`, `script-roundtrip`, `bounds-save`, `bounds-verify`,
`latency`, `glass`, `glass-click`, `cube`, `storage`, `vhost`, `dispatch`,
`failure-kind`, `vhost-fail`, `nav-reject`, `script-result`, `visibility`,
`close-race`, `shutdown-quiet`, `channels`, `shape`, `bounds-api`,
`shape-guards`, `api17`, `mixed`, `mixed-reverse`, `dcomp-first`, `footprint`,
`spare-browser`, `spare-folder`, `retained`, `latest-only`, `manual-pump`,
`failed-nav`, `generation`, `ready-load`, `click-through`, `vhost-cors`,
`ordering`, `page-diag`, `bounds-locked`, `nav-race`, `channels-dead`,
`downloads`, `flood`, `trypost`, `share`, `visibility-result`, `drag`,
`bounds-early`, `keys`, `hud-focus`, `cursor-image`, `cursor-image-real`,
`shape-early`, `start-hidden`, `hud-clickthrough`, `hud-clickthrough-real`,
`channels-shim`, `user-scripts`, `cert-accept`, `cert-iframe`, `frame-blank`,
`page-refused`, `page-replaced`, `hud-handback`, `script-dialogs`,
`page-facts`, `shutdown-owner-blocked`, `cursor-churn`, `cursor-churn-real`.
Running the program with no mode, or with `normal`, takes the normal path:
create, load, render, message back. A name that is not a mode prints `FAIL
unknown mode` and exits 2, so a typo cannot end green. `cube` finds the
repository by walking up from the executable; a path as second argument
overrides it.

`hud-focus` sets a game window and `hud-handback` reuses its stand-in. It runs a stand-in game
window on a thread of its own and an interactive HUD owned by it, because
that is how a HUD sits in a raid, and the keyboard contract of an interactive
HUD only means something there: Windows shares focus and activation between
the threads of an owner and an owned window. It runs a matrix of variants
(rows 116-129 and 237), each with a role the header of `Round7.cs` explains: the
library as it ships, with and without the probe's own hooks, with a panel
beside the HUD, and with the browser's own popups - lists, pickers, a
tooltip, the context menu, a file dialog, DevTools - opened out of the HUD
(`Round8.cs`); baselines that were right before; the workaround a consumer
ships, applied from outside, whose hook then shadows the library's guard; two
counterproofs that each take one half of the fix away again, whose row passes
when the HUD then holds the front or the key; and measurements that judge
nothing - on 1.13.0 they run on top of the library's own answer and guard, so
only a build before it shows what one answer does alone. Name variants after
the mode to run only those, e.g. `hud-focus library`; `--repeat N` runs the
matrix N times, every second pass in reverse order, and `--frame-pump` makes
the stand-in game answer once per 16 ms frame, as Unity does.

One variant row of `hud-focus` hands the front back: after the game's own thread
brought the HUD to the front (`SetForegroundWindow` on it, the one thing the
guard cannot see), `Hide` has to leave the game the front and the keyboard, and
a key typed afterwards reaches it (`HF25`, row 237). It types a key, so it is
for a person at a desktop like the rest of the mode; `hud-handback` does the
same without input.

`hud-handback` is the foreground a window gives back when it is hidden or
closed (rows 227-236, 238, 263 and 264; the last two ask the library's own decision, by reflection, for a window the panel owns and a window the game owns): a HUD or a panel holds the front, is hidden or disposed,
and the game has to have it afterwards; and when another application's window
(a second stand-in) has the front, nothing may pull the game over it - not a
second `Hide` on a panel, not a panel that was never shown. The stand-in game
is the one of `hud-focus`; the "other application" is a window of a second
class on a thread of its own. Everything that moves the front is a
`SetForegroundWindow` call of the probe's own, so no input of any kind is sent;
the keyboard is read as the focus window of the game's thread. A row whose
other window could not be brought to the front is `INCONCLUSIVE` (exit 4), as
on a desktop that does not let the process change the foreground. On a build
from before the hand-back the rows about a panel hidden twice, hidden with the
player elsewhere or never shown fail, which is the defect they were written for.

`cursor-image` is the cursor of an interactive HUD (rows 130-139, 268-272): a page
with a CSS image cursor, a system cursor, `cursor: none` (answered with the
arrow) and a fully transparent image cursor, driven by
`WM_MOUSEMOVE` posted to the overlay window, and what `WM_SETCURSOR` then
sets read on the overlay thread - no real input. `cursor-image-real` is the
same page under the real mouse (`SetCursorPos`, rows 140 and 273-274) and is
for a person at a desktop; do not start it from a script. On a VM whose desktop is not
composited the image-cursor rows (`CI4`-`CI7`, `CI11`, `CI12`) failed at random,
on the unchanged build as well. The explanation that fits what followed: the
system, whose real pointer is elsewhere, posts `WM_MOUSELEAVE` to the window
after every posted move, and a browser that saw the pointer leave announces
nothing for the next move. The mode now swallows those leaves in a
window-procedure subclass (and lets through its own, marked `lParam` 0x22), and
after that the rows passed five runs in a row on both builds. `CI11` is primed
with the hand and requires the browser to name the image before it judges, so
it no longer passes on an arrow that was never replaced. On the second machine
(real desktop, runtime 158.0.4370.61, build 03c4b2f, before these changes) every
check of `cursor-image` passed, and all of `cursor-image-real`
(`CIR1`-`CIR7`).

`channels-shim` is the page shim, `window.overlay` (rows 169-179): delivery to
handlers that remove themselves, errors thrown by handlers and responders
reaching `window.onerror` and the page diagnostics, and objects and arrays sent
as JSON, with the cyclic and BigInt fallbacks. It switches page diagnostics on
for its run and off again, and sends no input of any kind.

`user-scripts` is `OverlayOptions.UserScripts` (rows 180-203, 265-266, 275-276; 275-276 are the runtime-independent IPv6 spelling): scripts that run
before the page's own, in order, top-only against all frames, origin
restrictions, a `LoadHtml` page's opaque origin, the copy at `Create`, a
refused registration (the answer is faked through a seam; the browser cannot be
told to refuse) and the limits. Every page reports what the scripts left in
`window.__us` over the message bridge; no input of any kind. Rows 265 and 266
add an IPv6 origin, compared with the `window.origin` of a page served from
`[::1]` by a socket of the probe's own (loopback only), and the empty `Origins`
array (no origin, not any).

`cert-accept` is `OverlayOptions.AcceptCertificates` (rows 204-226 and 267, the
last being the bounded log of errors for authorities the option does not cover) against a
TLS server the probe runs itself: a `TcpListener` on `127.0.0.1` (ephemeral
port) with an `SslStream` and a self-signed certificate made with
`CertificateRequest`, one certificate per scenario, kept in memory (exported to
PFX bytes and loaded again for SChannel - no store, no trust change; SChannel
needs a key it can open, so the key sits in a temporary key container file of
the user's profile until the certificate object is disposed, which the end of
the mode and a process-exit hook do).
It serves a page, a script, an image, a `fetch` resource and an `EventSource`
stream, and counts requests and handshakes, so "refused" means that nothing
reached the server. The memory rows (220-226) are order-dependent on purpose:
each earlier scenario has a certificate of its own, so the browser has nothing
cached when its row runs, and the second-browser rows come last because that
browser then exists. The servers are stopped at the end. No input of any kind.

`cert-iframe` (rows 277-287, `Round17.cs`) is the case of a mod that shows the
self-signed server's own web page as a cross-origin iframe inside a page of its
own: the `cert-accept` TLS server (one certificate per scenario, in memory, a
page, a script, an image, a `fetch` resource and an `EventSource` stream, and
the request heads) with a frame page added. Parents: a `LoadHtml` page (opaque
origin), a page of a virtual host (`https://probe.assets`) and a transparent HUD
with `Interactive = false`, run last because a HUD makes the next windowed
overlay start a second browser. It checks that the frame loads when the
authority is accepted and does not when it is only in `AllowedOrigins` (the
second server has its own certificate, so the browser has nothing cached for
it), the frame's script, image, `fetch` and `EventSource`, `UserScripts`
(`Origins`, `TopFrameOnly`, `"null"`) in the frame and the opaque parent, and
`postMessage` both ways with exact target origins and `e.origin`/`e.source`
checks. Printed as measurements, because they are the browser's behaviour and
not a promise of the library: whether the page shim exists in the frame and what
`overlay.send` from it does, what `localStorage`, `sessionStorage` and a cookie
do in the frame (after the parent reloads it and in a new overlay), and what
the library logs. Every check that needs a certificate accepted also requires
the library's own "accepted the certificate" line for that server, so a
certificate the browser remembered cannot make it pass. A line starting
`INCONCLUSIVE` says why a part could not be judged (for example no composed HUD)
and is not a PASS. The mode exits non-zero on `FAIL`. No input of any kind.

`frame-blank` (rows 288-299, `Round18.cs`) is the frames that load nothing,
each scenario in an overlay of its own so every warning belongs to one of
them: on a page of a virtual host (`https://probe.assets`) an iframe whose
`src` is set by script (same origin, another one - a second virtual host,
`https://other.assets` - and 800 ms later) or named in the markup, a frame
without a source filled with the DOM (at once, later) or `document.write`,
one built with `createElement` and filled on `load`, `src="about:blank"`,
`srcdoc`, and a frame that showed a page and is emptied with
`src = 'about:blank'`; as counterproofs, a frame to an origin nobody allowed
and to a `data:` URI, and the top level going to `about:blank`,
`about:srcdoc` and a foreign origin (with a heartbeat and an `ExecuteScript`
before and after). Six of the frame scenarios run again under a `LoadHtml`
page as the reference. `frame-blank <prefix>` runs only the scenarios whose
id starts with the prefix (`L:<prefix>` under a `LoadHtml` page) and judges
nothing. No input, no pixels, no certificate.

`page-refused` (rows 300-320, `Round19.cs`) is a top-level navigation that
the page starts itself and the filter refuses, each scenario in an overlay of
its own with a `Retain` value posted before the first page: on a page of a
virtual host (to a foreign origin and to `about:blank`), on a `LoadHtml` page
(to a foreign origin) and, for redirects, on a page of an HTTP server the
probe runs on `127.0.0.1:47331` (the page's own navigation to a URL that
redirects to a foreign origin, at once or after holding the redirect for a
second, and the mod's own `Navigate` to it). While the slow redirect is
pending the mod asks `IsPageLoaded`, runs a script, posts a ping and answers
a question the page asked just before it navigated. After the
refusal it asks `IsPageLoaded`, runs a script, posts a ping and counts the
page's heartbeats; then the page reloads itself, and the mod names a second
page that reports whether the `Retain` value reached it. A control without
any navigation attempt runs for each kind of page. The counterproofs are the
mod's own first page refused (a `file:` URI), named before the browser exists
and after `Ready`, which must still be forgotten. `page-refused <prefix>`
runs only the scenarios whose id starts with the prefix (`V:`, `L:`, `H:`,
`F:`) and judges nothing. No input, no pixels, no certificate.

`page-replaced` (rows 321-326, `Round20.cs`) is the page sending itself to a
top-level `about:srcdoc`, which the filter refuses and the browser answers
with its own error page anyway: `location.href` on a page of a virtual host,
a `LoadHtml` page and a page of the HTTP server of `page-refused`, and on
the virtual host also `location.replace` and `about:srcdoc#x`. Each scenario
runs in an overlay of its own with a `Retain` value posted before the first
page. Once the error page shows, the mod asks `IsPageLoaded`, runs a script
and posts a ping, then shows its page again (the same URL, or the same
markup) and checks that it loads, gets the `Retain` value and receives what
waited; in `V:next` it names a different page instead, which must hear
nothing of it. `page-replaced <prefix>` runs only the scenarios whose id
starts with the prefix and judges nothing. No input, no pixels, no
certificate.

`shutdown-owner-blocked` (rows 327-339, `Round21.cs`) is the game quitting while
its window's thread no longer dispatches messages - the state the game's main
thread is in from `PlayerMainWndProc` on, where the runtime waits for the
overlay thread without a bound. A stand-in game window on a thread of its own
owns the overlays; that thread calls the host's `Shutdown()` from inside its
window procedure and then, still inside it and dispatching nothing, waits for
the overlay thread to end (3 s, then it dispatches, which a real game does
not). The result is PASS only when the overlay thread ended while the stand-in
was not dispatching. Run without arguments it is the whole suite: it starts
itself once per scenario (the host's stopping state is one way), reads each
child's `SOBRESULT` line, prints one line per row (`SOB1`... with PASS or FAIL
and the measured times, `MEASURE` for the two rows that judge nothing) and
exits with the number of failed rows; `--verbose` also prints every child's
own log, `scenario=SOB3` runs one scenario and prints its measurements. Every
scenario asserts its precondition before the shutdown - which window is the
active window of the shared input state (`GetGUIThreadInfo`, from both
threads), that the overlay windows are the expected number, owned by the
stand-in and on one thread that is not the game's - and a scenario whose
precondition does not hold is `INVALID`, which the suite counts as a failure.
The layouts: a shown panel (active) with a HUD in both creation orders, an
interactive HUD that the stand-in made active with `SetForegroundWindow`, two
HUDs with nothing active, a panel in the middle of three, a panel alone; then
the windows left after the thread ended and the activation messages that
reached the stand-in (a pending sent message is watched for while it is
blocked and counts against the row only while the overlay thread still lives,
`InSendMessage` counts what it receives afterwards, and a `WH_CALLWNDPROC`
hook names what other programs sent it - on a real desktop the new foreground
window is asked for its text and its accessibility object, which is reported
and not judged), a healthy
teardown with a dispatching stand-in, `Dispose()` of the active panel while
not stopping, and `SetBounds`, `SetShape` and `SetClickThrough` on the active
panel against a blocked owner. The mode reaches the host by reflection and
tolerates members an older build does not have, so the same probe runs against
a build from before the change with only the DLL swapped. The VM it was
written on has no foreground window; the rows judge the active window of the
input state the two threads share, which is what the hang depends on. On a
second machine with a real desktop the active overlay window also was the
foreground window, and the verdicts were the same (11 rows and 0 failed with
the change in four runs, 5 failed before it in two). No
input of any kind is sent, and every child ends itself (60 s watchdog) even
when the overlay thread hangs. It does not and cannot run the plugin's
`Application.quitting` handler (no Unity in the probe) or the
`ThreadAbortException` path (CoreCLR has no `Thread.Abort`).

`cursor-churn` (rows 340-362 and 370, `Round22.cs`) is the cursor of an
interactive HUD while the page changes its CSS image cursor faster than the
browser keeps the handles it names alive: the browser frees the handle it
announced when it announces the next one, and can go on naming a freed one for a
while. A page with two image-cursor elements (A and B, told apart by their
hotspots), a pointer, a `none` and a fully transparent image element is driven
by `WM_MOUSEMOVE` posted to the overlay window; what `WM_SETCURSOR` then sets is
read on the overlay thread (`SendMessage` from there runs the window procedure
directly), and what the thread has without anyone asking is read passively. No
input of any kind is sent. A wrapper of the window procedure, installed by the
probe, swallows the system's own `WM_MOUSELEAVE` (the real pointer is
elsewhere, so the system would post one after every posted move) and, for the
provocation row, runs the sequence 1.13.0 ran itself before the library answers.
Run without a sub-mode it runs every row that needs no real input, prints one
line per row with a stable id and `PASS`, `FAIL`, `INCONCLUSIVE` or
`MEASUREMENT` plus the numbers, and exits with the number of rows that failed
or could not be judged (a provocation that provoked nothing is not a pass); a
watchdog ends the process after 15 minutes. The rows:

- `CC1`-`CC5`: the Win32 facts the library's liveness test rests on, measured
  with cursors the probe creates itself (what `SetCursor` returns for a live and
  for a destroyed handle that is, or is not, the thread's cursor; `CopyIcon`;
  the USER object count). `CC6` is the set-up.
- `CC7`, `CC8`: a churn with no answer left without a cursor, and no leak.
- `CC9`: the page changes the cursor under a pointer that does not move (the
  plain page entered from an image is reported, not judged, with whether the
  browser announced it). `CC10`: the pointer is not over the window (leave,
  click-through, hidden, a button released outside after the leave, a move that
  reaches the hidden window), the library's own `CursorChanged` handler is run
  with the hand on the thread, and the hand must stay; two controls (the pointer
  over the window, and a window shown again under a resting pointer that the
  system has asked for its cursor) must show the announced image.
- `CC11`: a 60 s random walk judged for stuck episodes; `CCW` the same walk as a
  measurement, which also counts how many freed names were the image announced
  last.
- `CC12` (measurement): the probe cannot destroy the browser's own handle
  (`DestroyCursor` fails with error 1435), so `CC13`-`CC16` stage the freed
  handle with a stand-in for the composition controller that names a cursor the
  probe made, announce it through the library's own `CursorChanged` callback, and
  destroy it: `CC13` freed and still on screen (left alone), `CC14` freed and
  gone (the library's copy, checked by hotspot, size and first pixel), `CC15` with
  a system id (the system cursor), `CC16` the two counters and the one
  diagnostic line per handle.
- `CC17`-`CC21`: what must not have changed (pointer, `none`, a transparent
  image, the plain page, a hit-test other than the client area).
- `CC22`, `CC23`: the natural provocation, the old 1.13.0 sequence in a wrapper
  in a random walk with the pointer frozen while a freed name is met, and the
  counters over it. How often the browser provokes it is up to the browser:
  fewer than five freed names make `CC22` `INCONCLUSIVE`, so `CC13` and `CC14`
  are the proof of the freed handle and `CC22` a second, rarer one.
- `CC24` (row 370): closing the overlay while the library's copy is the thread's
  cursor destroys the copy and leaves no destroyed cursor selected on the shared
  overlay thread.

Sub-modes: `win32` (`CC1`-`CC5` alone), `freed` (`CC12`-`CC16`) and
`walk [--seconds 180] [--seed 31] [--no-freeze]` (the random walk for as long as
you like, one line of numbers). The mode reaches the library by reflection only
and tolerates members an older build does not have (the counters, the copy), so
the same probe runs against a build from before the change with only the DLL
swapped; the rows that ask for the change then fail, which is the
counterproof. **On this VM** (no real pointer, no real foreground) the mode has
been run against both builds; the rows that can only be judged with a real
display are in `cursor-churn-real`.

`cursor-churn-real` (rows 363-369) is the same page under the real pointer
(`SetCursorPos`, `GetCursorInfo` sampled every millisecond from a second
thread) and is for a person at a desktop that nobody else is using; do not
start it from a script. It refuses to run without `--yes-real-input`
(exit 3), and before every move of the pointer it checks that the window under
the target belongs to the probe, and stops (exit 4) if not. `--harvest N` is a random walk of N seconds (default 150): the
sampler counts the samples in which the system shows no cursor at all (`CCR1`),
the walk judges stuck episodes (`CCR2`) and the share of reads in which the
thread's cursor is the page's (`CCR3`), and the window procedure is spied on
the way a consumer's diagnostic does it (`CCR4`). `--lifecycle N` runs N cycles
of what a HUD goes through in a game: hidden and shown again, the pointer
leaving to another window of the same input queue and coming back,
click-through on and off. A backdrop window of the probe on the overlay thread
lies under and beside the HUD, so the pointer only ever moves over windows of the
probe (`CCR5`-`CCR7`).

`shape-early` is `SetShape` before the window exists (rows 141-146), the way
`bounds-early` is `SetBounds`: the overlay thread is held so the call really
arrives before the window, and the window's region is read inside
`VisibilityChanged(true)` - on the overlay thread, straight after the show - so
"in place at the first frame" is what is measured. `start-hidden` is
`OverlayOptions.StartHidden` (rows 147-155): a thread polls the window's
visibility from before `Create` without a pause, and the page reports its
`visibilityState` and animation frames while hidden. Both send no input at all
- only queries of the window (`GetWindowRgn`, `IsWindowVisible`,
`WindowFromPoint`) - and are safe to run unattended.

`hud-clickthrough` is run-time click-through (rows 156-167):
`IWebOverlay.SetClickThrough` and `OverlayOptions.ClickThroughWhileGameHoldsMouse`
on an interactive HUD, with a display-only HUD and a panel as controls. A
backdrop window sits just below the HUD and "click-through" means that
`WindowFromPoint` inside the HUD finds the backdrop; the ex-style bits are read
with `GetWindowLongPtr`, the page's hover and pressed state through messages
posted to the HUD, and the option is driven through the same per-frame pass the
`click-through` mode uses (`SetCursorCaptured`, `SettleClickThrough`). It sends
no input of any kind, only queries and posted window messages, and takes the
foreground only in the panel part, as `click-through` does. The picture rows
sample screen pixels, so on a desktop that is not being composited they are
reported `INCONCLUSIVE` and the mode exits `4` with nothing failed.
`hud-clickthrough-real` is the same switch under the real mouse (row 168) and is
for a person at a desktop; do not start it from a script.

`script-dialogs` is what a page gets from `alert`, `confirm`, `prompt` and a
`beforeunload` handler (rows 239-242), in a panel and in an interactive HUD.
`page-facts` is what the documentation states about a page's world (rows
243-262): `Hide` and parking against timers and animation frames (it holds one
overlay hidden for about twelve seconds, so it runs for minutes), what the
shim does with a message nobody listens for, with Retain and with a frame,
what pages of one origin and of the second browser share, a file changed on
disk, a blocked download logged on a HUD, and a handler that sleeps on the
shared overlay thread with the deadlines of a request. Both serve their pages
from a host name made for the run and a temporary folder that is removed
afterwards, so storage and cache of an earlier run cannot answer; both send
no input of any kind, only posted channel messages and window queries, and
are safe to run unattended. They open windows, some of them over the desktop
for a while.

A row that cannot show what it claims is reported `INCONCLUSIVE` rather than
passed: a variant whose threads turn out not to share their input state, a
stimulus that never happened - a `focus()` the page did not confirm, work the
overlay thread did not run - or a counterproof that left the keyboard with
neither the HUD nor the game. With nothing failed, the mode then exits `4`.
Input Windows does not take - the lock screen or a secure screen has it -
counts as a busy desktop, and a release that did not go out stops the run
where it happened, before the step is judged. A desktop that gets busy after
a row has already failed still exits `1` rather than `3`, after the table of
what was measured.

What the measurements found on 1.12.0, before the fix, so nobody has to find
it again:

- Refusing a HUD the activation its own click causes makes Windows drop the
  click - the page sees no `mousedown`. That is why the guard lets a click's
  activation through and the HUD's `WM_MOUSEACTIVATE` answer declines it.
- Together with that answer, refusing either request is enough on its own:
  `activation-veto` kept the game in front with no focus veto, and in `both`
  the focus veto came first every time, so the activation veto never fired.
  The library does both.
- The browser asks for focus only for a press forwarded to it: with the left
  button swallowed before it reached the library, no request came.
- `AttachThreadInput(..., FALSE)` separates the two threads only until the
  next window with the game as owner is created - not a fix.

Two things to know before reading a failure:

- **`glass`, `glass-click`, `cube`, `shape` and `shape-guards` need a desktop
  that is actually being composited.** They sample real screen pixels and send real mouse input, so
  they need more than a logged-in session: they need one whose desktop is
  being drawn. Over RDP that fails in two ways, and both look identical -
  every sample comes back `rgb(0,0,0)` and every click lands nowhere:

  - the session is disconnected (`query session` shows `Disc` rather than
    `Active`), or
  - the session is `Active` but the remote desktop **window is minimised**,
    which suspends composition just as thoroughly. This one is the trap:
    the session state looks perfectly healthy.

  Both were measured; restoring the window turns all five modes green again
  with no change to the library. Even with the desktop drawing, the compositor
  occasionally drops a frame during a capture, so re-run before believing a
  single pixel failure. `hud-focus` samples no pixels, but its clicks and key
  presses need that desktop too.
- **Do not use the machine while `glass`, `glass-click`, `cube`, `shape`,
  `shape-guards`, `click-through`, `hud-focus`, `drag`, `keys`,
  `cursor-image-real` or `hud-clickthrough-real` are running.** (`hud-handback`
  sends no input but takes the foreground away from whatever you are working
  in again and again with `SetForegroundWindow`, so leave it alone too.) They sample
  real screen pixels or send real mouse input at real desktop coordinates;
  `hud-focus` samples none and presses a real key as well. A window of yours
  over the test area takes those clicks - which happened: a batch run clicked
  inside a running application and hit a button in it, then the application
  came to the front and the six modes failed together while each passed on
  its own afterwards. The failures were the interference, not a regression.

  Since then a click is refused outright unless that point belongs to a
  window the probe owns; the mode then prints `SKIP` and exits `3`, so "come
  back when the desktop is free" is distinguishable from "this broke". The
  guard asks about the *top-level* window rather than the one under the
  pointer, because the page lives in a child window owned by the WebView2
  browser process - checking the child refuses every real click instead.

  It cannot make these modes safe to run alongside your own work. It only
  stops them doing damage.
- **`fault-loader` and `failure-kind` move `WebView2Loader.dll` aside** for
  the length of the run, because they test what an incomplete plugin folder
  does. They put it back afterwards, including after an earlier run that was
  killed mid-block. If a build ran in between, the fresh copy wins.

`bounds-save` and `bounds-verify` are one row in two halves: run `bounds-save`,
then `bounds-verify` in a second process, which is the point - the store has to
survive the process, not just the window.
