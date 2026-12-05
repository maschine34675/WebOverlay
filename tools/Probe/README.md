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
`bounds-early`, `keys`, `hud-focus`.
Running the program with no mode takes the normal path: create, load, render,
message back.

`hud-focus` is the only mode that sets a game window. It runs a stand-in game
window on a thread of its own and an interactive HUD owned by it, because
that is how a HUD sits in a raid, and the keyboard contract of an interactive
HUD only means something there: Windows shares focus and activation between
the threads of an owner and an owned window. It runs a matrix of variants
(rows 116-129), each with a role the header of `Round7.cs` explains: the
library as it ships, with and without the probe's own hooks, with a panel
beside the HUD, and with the browser's own popups - lists, pickers, a
tooltip, the context menu, a file dialog, DevTools - opened out of the HUD
(`Round8.cs`); baselines that were right before; the workaround a consumer
ships, applied from outside, whose hook then shadows the library's guard; two
counterproofs that each take one half of the fix away again, whose row passes
when the HUD then holds the front or the key; and measurements that judge
nothing - on 1.12.1 they run on top of the library's own answer and guard, so
only a build before it shows what one answer does alone. Name variants after
the mode to run only those, e.g. `hud-focus library`; `--repeat N` runs the
matrix N times, every second pass in reverse order, and `--frame-pump` makes
the stand-in game answer once per 16 ms frame, as Unity does.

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
  `shape-guards`, `click-through` or `hud-focus` are running.** They sample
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
