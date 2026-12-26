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
`page-facts`, `shutdown-owner-blocked`, `cursor-churn`, `cursor-churn-real`,
`channel-names`, `retarget`, `answer-channel`, `failed-settle`,
`dispose-quiet`, `shutdown-queued`, `log-addresses`, `log-format`,
`redirect-answer`, `log-options`, `retarget-cold`, `retarget-order`,
`quick-targets`.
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

The next eight modes (rows 421-471 of the fault table, `Round23.cs`) are
for the window engine; the formatter that `log-format` calls is used by both
engines. The inputs of `log-format` are in `LogFormatCases.cs`, which the two
builds of the in-game test plugin compile too (their entry "Format check", see
`tools/GameTest/README.md`). All exit non-zero on a failure and send no input of any
kind.

- `retarget` (rows 421-433 and 464): messages, retained values, scripts and requests
  around a change of target - `LoadHtml` to another and to the same markup, a
  `Navigate` to the same URL, `A` to `B` to `C` with no wait, `B` twice, and a
  `Navigate` the filter refuses.
- `answer-channel` (rows 434-437): an answer of the page that names another
  channel than the one asked does not complete the request.
- `failed-settle` (rows 438-441): scripts and requests on an overlay whose
  creation fails are answered null without `Dispose`, as is a request made
  after `Failed`.
- `dispose-quiet` (rows 442-444): no request handler of the mod starts after
  `Dispose`, in `Manual` and `MainThread` dispatch and for a question that
  arrives before the close. It reads private parts of the library by
  reflection.
- `shutdown-queued` (rows 445-449): nothing that waits in a queue is delivered
  once the host is shutting down, by `PumpEvents` or by `Dispose`, and a
  disposed handle calls nothing back then. It calls the host's `Shutdown()` by
  reflection.
- `channel-names` (rows 450-458): the channel names `constructor`, `toString`,
  `__proto__`, `hasOwnProperty` and `valueOf` behave as any other name, for
  `on`, `off`, `Post`, `Request` and `onRequest`.
- `log-addresses` (rows 459-463): the lines for a failed and a blocked
  navigation carry the path and neither the user name, the query nor the
  fragment, and a `data:` address is not printed.
- `log-format` (rows 465-471): the library's formatter for addresses in log
  lines, called directly by reflection on the table of addresses in
  `LogFormatCases.cs`, with no overlay and no browser. `LF1` to `LF5` compare
  the whole text for each input; `LF6` checks that nothing throws, comes back
  longer than 203 characters or shows the marker `MARK`.

The five modes after those (rows 472-547 of the fault table) are for the
changes to the window engine that a later review led to. They send no input,
and their pages are served on the machine itself.

- `redirect-answer` (`Round24.cs`): a page's request from a document that is
  not the mod's target, such as one on another allowed origin that a redirect
  led to, is answered to the document that asked.
- `log-options` (`Round24.cs`): the warnings about rejected option entries
  and about malformed shape, move and resize requests of a page do not print
  the rejected text.
- `retarget-cold` (`Round25.cs`): what was sent for a page that the mod
  replaced before that page could load goes with that page, whether the
  browser was up at the time or not.
- `retarget-order` (`Round25.cs`): the order in which retained values and
  `LatestOnly` sends reach a new page that was named while the old one was
  still showing.
- `quick-targets` (`Round26.cs`): several `Navigate` or `LoadHtml` calls in a
  row, calls the filter refuses, `Navigate` to a fragment of the page shown,
  and navigations the page starts itself. It reads and sets private parts of
  the library by reflection. One run took about eleven minutes on the
  development machine.

`shutdown-owner-blocked` (rows 327-339, 371-374, 406-410 and 413-420,
`Round21.cs`) is the game quitting while its window's thread no longer
dispatches messages - the state the game's main thread is in from
`PlayerMainWndProc` on, where the runtime waits for the overlay thread without a
bound. A stand-in game window on a thread of its own owns the overlays; that
thread calls the host's `Shutdown()` from inside its window procedure and then,
still inside it and dispatching nothing, waits for the overlay thread to end (3
s, then it dispatches, which a real game does not). The result is PASS only when
the overlay thread ended while the stand-in was not dispatching. Run without
arguments it is the whole suite: it starts itself once per scenario (the host's
stopping state is one way), reads each child's `SOBRESULT` line, prints one line
per row (`SOB1`... with PASS, FAIL or INCONCLUSIVE and the measured times,
`MEASURE` for the three rows that judge nothing) and a count line,
"shutdown-owner-blocked: N rows, F failed", with ", M inconclusive" added when M
is above 0. The suite prints 28 judged rows and the three that judge nothing. It
exits with the number of rows that failed or were not judged; `--verbose` also
prints every child's own log, `scenario=SOB3` runs one scenario and prints its
measurements. Every scenario asserts its precondition before the shutdown -
which window is the active window of the shared input state (`GetGUIThreadInfo`,
from both threads), that the overlay windows are the expected number, owned by
the stand-in and on one thread that is not the game's - and a scenario whose
precondition does not hold is `INVALID`, which the suite counts as a failure.
The layouts: a shown panel (active) with a HUD in both creation orders, an
interactive HUD that the stand-in made active with `SetForegroundWindow`, two
HUDs with nothing active, a panel in the middle of three, a panel alone; then
the windows left after the thread ended and the activation messages that reached
the stand-in (a pending sent message is watched for while it is blocked and
counts against the row only while the overlay thread still lives,
`InSendMessage` counts what it receives afterwards, and a `WH_CALLWNDPROC` hook
lists the messages other threads sent the stand-in, each with whether its sender
waits, and apart from them what the stand-in's own thread sent itself while it
handled them; on a desktop where an accessibility client runs, the new
foreground window is asked for its element and its text, which `SOB6` reports
and does not judge). The hook's `wParam` was measured on the VM and on the
second machine: it is nonzero for a message another thread sent and zero for one
the window's own thread sent, the reverse of what the documentation of the hook
says; that is what is measured on these two systems, not a statement about
Windows in general. The hook cannot say which thread or process sent a message,
only "another thread" or "this thread". Until the change that added the rows
406-410 the hook read the wrong half, so what `SOB6` printed as what other
programs sent was the stand-in's own sends; no verdict used it. A healthy
teardown with a dispatching stand-in, `Dispose()` of the active panel while not
stopping, and `SetBounds`, `SetShape` and `SetClickThrough` on the active panel
against a blocked owner (`SOB13`). While the stand-in is still blocked the probe
also posts an empty call onto the overlay thread and measures whether it runs.
`SOB13` FAILS when a change did not reach the window, when the three together
took longer than 500 ms, when the overlay thread is gone or did not run the
posted call within 500 ms, or when one of the eight activation messages was sent
to the stand-in. It is INCONCLUSIVE, which counts in the exit code, when a sent
message waited for the stand-in and either a message not on a fixed list of what
other programs ask a window (`WM_NULL`, `WM_GETTEXT`, `WM_GETTEXTLENGTH`,
`WM_GETOBJECT`, `WM_GETICON`, `CB_GETCOMBOBOXINFO` and the registered message
`UiaServerConnection_HookMessage`) came from another thread, or nothing was
delivered that says what waited. Otherwise it PASSES. Five counterproofs run the
scenario of `SOB13` with one disturbance each and PASS when `SOB13` reads that
run in the expected way and for the named reason (rows 406-410): `SOB18`,
another process asks the stand-in for its title length and waits (expected
PASS); `SOB19`, the overlay thread itself sends the stand-in a message and waits
(expected FAIL); `SOB20`, another thread of the probe sends an application
message and waits, and the stand-in sends itself one while it answers (expected
INCONCLUSIVE); `SOB21`, another process's send ran into its own time limit and
nothing is delivered (expected INCONCLUSIVE; when messages from other threads
are delivered in that run the counterproof itself is INCONCLUSIVE); `SOB22`, a
UI Automation client in another process asks for the stand-in's element, name,
class name and control type (expected PASS). A scenario may start a second
process of the probe for this, with the internal arguments `send=` and `uia=`;
they are not modes to run by hand. Four rows are for the cursor code of the same
release (rows 371-374): `SOB14` times `GetCursor`, `SetCursor`, `CopyIcon` and
`DestroyIcon` on the overlay thread while the owner is blocked (each must return
within 100 ms; a `WM_NULL` sent to the stand-in with a limit is the control that
times out), `SOB14b` records `TrackMouseEvent`, `GetCapture`, `SetCapture` and
`ReleaseCapture` the same way and judges nothing, `SOB15` shuts down while the
library's own cursor copy is the thread's cursor and checks that the thread ends
and the copy is destroyed (it stages the copy with the helper of
`cursor-churn`), `SOB16` shuts down while the HUD holds the capture (a posted
press) and checks that the overlay thread ends (the capture window the stand-in
sees afterwards is reported, not judged), and `SOB17` calls
`OverlayHost.DescribeInputState()` on the stand-in's thread, idle and while the
overlay thread sleeps for 1.5 s, and requires it to return within 200 ms (the
call is the one the quit diagnostics end with; `GetWindowText` on the HUD's
window from the same thread is the control that waits). `SOB1` to `SOB22` call
`Shutdown()` only and never the quit's wait, so they keep guarding the thread's
own teardown against an owner that never dispatches; `SOB10` and `SOB11` say "no
handshake called". `SOB23` to `SOB30` (rows 413-420) are about
`OverlayHost.WaitForEnd`, the bounded wait the plugin makes after `Shutdown()`,
which the stand-in calls from inside its window procedure through
`WaitForEndAtQuit`: `SOB23` is `SOB11` with the wait (the consumer disposes the
active panel, the stand-in blocks 300 ms, `Shutdown()`, the wait) and PASSES
when the thread is dead at the return and the stand-in's window procedure was
entered only by sent messages, the posted marker message stayed queued, no
window was left, and a call made from inside the first delivered message
returned `Repeated` at once; `SOB24` is its counterproof (the same function with
a quiet stage as long as its bound, so nothing is delivered, must still give
up); `SOB25` (nothing stuck: the wait ends in its quiet stage and the stand-in's
procedure is not entered; a call made on the overlay thread itself must answer
`OnOverlayThread`), `SOB26` (a message another thread sent is pending: the quiet
stage delivers nothing), `SOB27` (the overlay thread asleep in a managed call:
the bound is kept and `GaveUp` reported), `SOB28` (no overlay thread: returns at
once), and two rows read off those scenarios, `SOB29` (a second and third call
return at once, with the result names judged, and against the sleeping thread
together cost at most the bound plus 150 ms) and `SOB30` (the posted marker is
never removed or dispatched during the wait). Every row first reads the
library's own constants and FAILS when the bound lies outside 1000 to 3000 ms or
the quiet stage outside 150 to 500 ms. The stand-in's thread is MTA and the rows
assert it, because on an STA thread the runtime's `Thread.Join` delivers sent
messages by itself and would free the thread for the wrong reason. A call that
threw would read as an outcome that does not exist (the probe resets
`LastEndWait` to such a value before each call), so it cannot pass as the
previous call's result. Against a build without the function these rows are
INCONCLUSIVE, never PASS and never a crash (measured with the released 1.13.0
DLL and with the build of 7e9ec98, only the DLL swapped). The mode reaches the
host by reflection and tolerates members an older build does not have, so the
same probe runs against a build from before the change with only the DLL
swapped. The VM it was written on has no foreground window; the rows judge the
active window of the input state the two threads share, which is what the hang
depends on. On a second machine with a real desktop the active overlay window
also was the foreground window, and the verdicts were the same (11 rows and 0
failed with the change in four runs, 5 failed before it in two). No input of any
kind is sent, and every child ends itself (60 s watchdog) even when the overlay
thread hangs. The suite starts these child processes of itself, one of them a UI
Automation client that only asks the probe's own stand-in window, so it is still
safe to run unattended. It does not and cannot run the plugin's
`Application.quitting` handler (no Unity in the probe) or the
`ThreadAbortException` path (CoreCLR has no `Thread.Abort`); the plugin's call
of the wait from that event, and what the game's own window procedure does with
the messages stage 2 delivers (the stand-in uses `DefWindowProc`), are not
proven by these rows. The game results for both are in the section "What was
measured in the running game" of `docs/INTERNALS.md`.

`cursor-churn` (rows 340-362, 370, 375, 377-386 and 391-405, `Round22.cs`) is the cursor of an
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
watchdog ends the process after 30 minutes. The rows:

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
  (`DestroyCursor` fails with error 1435: it belongs to the browser process), so
  `CC13`-`CC16` stage the freed handle with a stand-in for the composition
  controller that names a cursor the probe made, announce it through the
  library's own `CursorChanged` callback, and destroy it: `CC13` freed and still
  on screen (left alone), `CC14` freed and gone (the library's copy, checked by
  hotspot, size and first pixel), `CC15` with a system id (the system cursor),
  `CC16` the two counters and the one diagnostic line per handle. `CC12b`
  (measurement, row 377) times the two getters on the overlay thread (4,000
  calls each): a fraction of a microsecond, because they answer from what the
  client library holds in this process.
- `CC17`-`CC21`: what must not have changed (pointer, `none`, a transparent
  image, the plain page, a hit-test other than the client area).
- `CC22`, `CC23`: the natural provocation, the old 1.13.0 sequence in a wrapper
  in a random walk with the pointer frozen while a freed name is met, and the
  counters over it. The row switches `RecoverStuckCursor` off for its own
  duration (the recovery would end the state it looks at) and on again after it.
  How often the browser provokes it is up to the browser: the row is judged
  only when the wrapper cleared the thread's cursor at least 1,000 times and at
  least 1,000 answers named an image, otherwise it is `INCONCLUSIVE`, so `CC13`
  and `CC14` are the proof of the freed handle and `CC22` a second, rarer one.
- `CC24` (row 370): closing the overlay while the library's copy is the thread's
  cursor destroys the copy and leaves no destroyed cursor selected on the shared
  overlay thread.
- `CC25`, `CC26` (row 375, sub-mode `capture`): the window that holds the mouse
  capture shows the page's new cursor at once although the pointer is not over
  it (a posted press inside, a posted move outside, the hand put on the thread
  as "the game's", the library's own `CursorChanged` handler run with an
  announced live image; a control without the press must leave the hand), and a
  measurement of what the real browser names and announces while the capture is
  held and the pointer is outside.
- `CC27`-`CC48` and `CC35b` (rows 378-386 and 391-405, sub-mode `recovery`): the
  recovery from the browser's stuck state, see below. The sub-mode prints 22 rows,
  21 judged and 1 MEASUREMENT (before the rows 392-405 were added: 8), and the full
  mode `cursor-churn` 52 rows, 46 judged and 6 MEASUREMENT (before: 38, with 5).
  The order of the lines in the output: `CC28`, `CC27`, `CC30`, `CC31`
  to `CC35`, `CC36`, `CC37`, `CC38`, `CC42`, `CC43`, `CC44`, `CC48`, `CC35b`, `CC45`,
  `CC46`, `CC47`, `CC39`, `CC40`, `CC41`.

The recovery rows. `CC28` is the control: the provoked walk with the option off
must show at least one stuck episode, no nudge and no `mouseleave` on the page,
and without an episode `CC27` cannot be judged. `CC27` is the same walk with the
option on: no stuck episode, at least one nudge, exactly as many `mouseleave`
events on the page as nudges, none with a button down. `CC29` is the healthy walk
(no wrapper) in the full mode: no nudge and no `mouseleave` while freed names
occur for a moment. `CC30` is a pointer at rest: the probe provokes a stuck name,
then posts nothing and sends no `WM_SETCURSOR`, and the library's own timer has
to complete the recovery with exactly one nudge, one `mouseleave` and one
`mouseenter`. `CC31` calls the library's `nudgeStuckCursor` by reflection right
after a posted button release (nothing is sent) and 80 ms later (one is sent).
Which rows depend on chance: `CC22`, `CC27`, `CC28` and `CC30` need the browser
to get stuck within the walk, which it does on its own schedule, so each can come
out `INCONCLUSIVE` and the exit code counts that; no false `PASS` or `FAIL` has been seen. `CC32` to
`CC48` are staged rows (or wired with a stand-in) and do not depend on chance;
`CC48` is `INCONCLUSIVE` when the real pointer moves during it. A staged row holds the
overlay thread inside one action of the probe and calls the library's own methods
by reflection (`noteFreedName` with a made-up freed handle, `clearStuckRecord`,
`releaseMouseForClickThrough`, and the private fields `stuckLastNudge`,
`lastButtonUp`, `cursorChanges`, `pointerOver` and `haveMouse`), so no timer and no
announcement runs between its calls and the times are the probe's own. That
shows the library's rule exactly: `CC32` that a name that has lasted 90 ms is
not nudged and one at 130 ms is, `CC33` that nothing is sent with a button down,
`CC34` that two records are not nudged less than 500 ms apart, `CC35` that a
nudge is one `mouseleave` and one `mouseenter` on the page's root element.

The rows added by the review of the recovery (ledger rows 392-403 in this order),
each of which catches a wrong build that the rows before let through: `CC36` at
most three nudges for one record (the ask 510 ms after the third sends nothing); `CC37` no nudge
with the pointer not over the window; `CC38` a newer announcement restarts the
record; `CC39` and `CC40` the library's own wiring, with a stand-in for the
browser's controller object that names a freed handle (system id 0: the library's
own timer must nudge once; system id 32649, the hand, named alongside: no nudge),
the rows that see the chain from `showCursor` to the nudge without a chance
onset; `CC41` the cursor timer looks at the browser only with the pointer over
the window; `CC42` and `CC43` click-through and `Hide` end the record; `CC44` the
nudge's move back lands where the pointer is; `CC45` an announced image that is
freed at once under a resting pointer: the library's own look 50 ms after the
announcement must find it, the only row that tells the rest check from the
100 ms persistence timer; `CC46` the cursor timer is one-shot; `CC47`
`RecoverStuckCursor = false` given to `WebOverlays.Create` reaches the window's
own options. `CC48` (row 404) goes with the line that makes `WM_MOUSELEAVE` forget the position: after it the window has forgotten the last position
it sent to the page, so a recovery that falls due when the pointer is back does
not send the page to the place the pointer had left (with the real pointer over
the HUD it also checks that the page's last `mousemove` is where the real pointer
is). `CC35b` (row 405) is a MEASUREMENT and judges nothing: with listeners that the
probe adds for the row and removes after it, it counts what five nudges are to the
page (the events on the root element, on the element under the pointer and on the
document, the `mousemove`, `:hover` before and after, and the time from the
root's `mouseleave` to its `mouseenter`). The page of the probe reports its mouse
moves to the host only while a row asks for it (`window.__pm`, used by `CC44` and
`CC48`): a message for every move of every walk would be work on the overlay
thread that those walks did not have when their numbers were measured, and the
walks are not given extra work.

What the rows cannot see. A staged row shows the library's rule, not that the
timer, the message loop and the browser work together (`CC27`, `CC30`, `CC39` and
the real rows do that). Known gaps, no row catches them: a persistence time
between 91 and 100 ms (`CC32` looks at 90 and 130 ms), a spacing between about
111 and 530 ms, where no row FAILS (`CC34` looks 110 ms and 530 ms after the
first nudge; at 300 ms `CC45` and `CC39` come out INCONCLUSIVE, which counts in
the exit code), a quiet
time between 1 and 80 ms (`CC31` looks right after the button-up and 80 ms
later). The rows fix the order of magnitude, not the exact constants. The cap of
three nudges per record and the 50 ms rest check against the 100 ms timer are
caught (`CC36`, `CC45`). Not measured: elements deeper in the hover chain than the
root and the element under the pointer, a visible `:hover` flicker, CSS keyword
cursors, the game (results from the running game are in the section "What was
measured in the running game" of `docs/INTERNALS.md`). A build without the
recovery has none of those members: its staged rows fail with "this build has no
recovery", which is the counterproof. A
renamed counter (`cursorNudges`) makes the staged rows `INCONCLUSIVE`, not `FAIL`
(a row that cannot be judged counts in the exit code). The table of which wrong
build fails which row is in [FAULT-TESTS.md](../../docs/FAULT-TESTS.md) (a
table in the prose before the ledger, and the per-row results in rows 391-405).

Sub-modes: `win32` (`CC1`-`CC5` alone), `freed` (`CC12`, `CC12b`, `CC13`-`CC16`),
`away` (`CC10`), `close` (`CC24`), `capture` (`CC25`, `CC26`),
`walk [--seconds 180] [--seed 31] [--no-freeze] [--old-sequence] [--no-recovery] [--bg-image]`
(the random walk for as long as you like, one line of numbers, `CCW`) and
`recovery [--leg-seconds 240] [--rest-attempts 12]` (`CC28`, `CC27`, `CC30`,
`CC31`, `CC32`-`CC48` and `CC35b`, 22 rows, on a window of its own: `--leg-seconds` is the longest a
leg of the provoked walk may run, in rounds of 30 s, and `--rest-attempts` the
number of tries `CC30` makes to catch a stuck name). `--no-recovery` creates the
HUD with `RecoverStuckCursor` off, `--bg-image` gives the plain page area image
`A` as its cursor so that every cursor is an image, and `--watchdog S` sets the
watchdog (default 1,800 s for the whole mode, 1,200 s for a sub-mode). The mode
reaches the library by reflection only and tolerates members an older build does
not have (the counters, the copy, the option), so the same probe runs against a
build from before the change with only the DLL swapped; the rows that ask for
the change then fail, which is the counterproof. **On this VM** (no real pointer,
no real foreground) the mode has been run against both builds; the rows that can
only be judged with a real display are in `cursor-churn-real`.

`cursor-churn-real` (rows 363-369, 376 and 387-390) is the same page under the real pointer
(`SetCursorPos`, `GetCursorInfo` sampled every millisecond from a second
thread) and is for a person at a desktop that nobody else is using; do not
start it from a script, and not on a machine somebody is working on. It refuses to run without `--yes-real-input`
(exit 3), and before every move of the pointer and before every press of the
button it checks that the window under the target belongs to the probe, and
stops (exit 4) if not. A button the probe holds is let go on every way out, and
a press is also let go after 700 ms whatever the tick count says. `--harvest N` is a random walk of N seconds (default 150): the
sampler counts the samples in which the system shows no cursor at all (`CCR1`),
the walk judges stuck episodes (`CCR2`) and the share of reads in which the
thread's cursor is the page's (`CCR3`), and the window procedure is spied on
the way a consumer's diagnostic does it (`CCR4`). `--lifecycle N` runs N cycles
of what a HUD goes through in a game: hidden and shown again, the pointer
leaving to another window of the same input queue and coming back,
click-through on and off. A backdrop window of the probe on the overlay thread
lies under and beside the HUD, so the pointer only ever moves over windows of the
probe (`CCR5`-`CCR7`). `--capture N` runs N captured drags with the real left
button (`SendInput`): a press on `A`, the pointer moved to the backdrop beside the
HUD with the button held, the page's script changing the pressed element's
cursor, the release (`CCR8`, `CCR9`); given alone it is the only part that runs.

The click switches turn the harvest into the provocation that the stuck state
needs. `--clicks` presses the real left button on an image region with
probability 1 in `--one-in` (default 12) per 16 ms tick, holds it `--hold-min` to
`--hold-max` ticks (default 3 to 24), lets it go and takes the next region in the
tick of the release; the page swaps the two image cursors while an image box is
pressed. Slow clicks are the defaults; fast ones are `--one-in 3 --hold-min 1
--hold-max 4`. With clicks the harvest judges `CCR1` and `CCR10` (no stuck
episode; fewer than 60 presses is `INCONCLUSIVE`), `CCR11` (the page's `mouseleave`
events equal the library's nudges, none with a button down) and measures `CCR12`
(the share of reads with the page's cursor, no grace for the browser's delay of
about 22 ms after a press or a release) and `CCR13` (freed names, the arrow shown
for an image, the longest wrong stretch). `--bg-image` gives the plain area image
`A` as its cursor, so that no region has the arrow, and `--no-recovery` creates
the HUD with `RecoverStuckCursor` off: that is the counterproof, which must show
stuck episodes. Against 1.13.0, with the DLL swapped, the rows that need the
recovery print "n/a (this build has no recovery)". The watchdog is the walk, the
cycles and a margin; `--watchdog S` overrides it. What the real rows prove is
limited to one machine, one runtime and the probe's page of image cursors, and
the probe clicks far more often than a player.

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

`hud-clickthrough` is run-time click-through (rows 156-167, 411 and 412):
`IWebOverlay.SetClickThrough` and `OverlayOptions.ClickThroughWhileGameHoldsMouse`
on an interactive HUD, with a display-only HUD and a panel as controls. A
backdrop window sits just below the HUD and "click-through" means that
`WindowFromPoint` inside the HUD finds the backdrop; a row that finds some other
window names it (handle, class, title, process, rectangle, extended style) and
lists the visible top-level windows at the point, front first. The backdrop
lives on a thread of its own that runs a message loop, and is closed with a
`WM_CLOSE` sent with a 3 s limit. Before, it lived on the probe's main thread,
which does not dispatch while a mode runs. With that design a stranger window
was found under the HUD in 4 of 26 runs on the second machine, a window of
class `Ghost` in the three runs that could name it (row 165 of FAULT-TESTS has
the counts and what followed; why it showed mostly after a run of
`shutdown-owner-blocked` was not looked into). The same thread design now
serves every backdrop or stand-in game window that `glass`, `glass-click`,
`cube`, `shape`, `shape-guards`, `click-through`, `hud-clickthrough`,
`hud-clickthrough-real` and the preview create; the backdrop of `cursor-churn`
lives on the overlay thread and did not change. Section F (rows 411 and 412)
makes the HUD owned by a stand-in game window that the probe tells the library
about, as the plugin does: `CT70` an interactive HUD made then is owned by it
and takes the mouse, `CT71` `SetClickThrough(true)` lets the click find the
game window, `CT72` `SetClickThrough(false)` takes it back; `CT73` is a
MEASUREMENT that judges nothing: the same HUD with no owner and no application
window under the point, where the click finds the browser's own top-level
window (class `Chrome_WidgetWin_1`, title `about:blank`, at the HUD's rectangle),
which the library does not create. The mode prints 38 PASS and 1 MEASUREMENT on
the VM (before section F: 35) and 40 PASS and 1 MEASUREMENT on the second
machine (before: 37). The ex-style bits are read
with `GetWindowLongPtr`, the page's hover and pressed state through messages
posted to the HUD, and the option is driven through the same per-frame pass the
`click-through` mode uses (`SetCursorCaptured`, `SettleClickThrough`). It sends
no input of any kind, only queries and posted window messages, and takes the
foreground in the panel part, as `click-through` does, and in section F,
where it brings the stand-in game window to the front. The picture rows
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
