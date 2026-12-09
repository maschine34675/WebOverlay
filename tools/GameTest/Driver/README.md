# GameTestDriver

An external cursor driver for the in-game test of the overlay library. It runs as its own
process next to the game, in the interactive desktop session. It watches the mouse cursor
the system really shows (`GetCursorInfo`) while it drives the real pointer over one overlay
window that lives in the game process, and reports whether the cursor on screen was the one
the page asked for. It is the outside-the-process counterpart of the probe's real-pointer
mode (`cursor-churn-real` in `tools/Probe/Round22.cs`).

**It must only be pointed at an overlay window of this library (class `WebOverlayWindow` or
`WebOverlayHudWindow`) on a machine whose desktop nobody is using.** It moves the real
pointer for minutes and, with `--clicks`, presses the real left button.

## Build

    dotnet build tools/GameTest/Driver/GameTestDriver.csproj -c Release -v q -nologo

Output: `tools/GameTest/Driver/bin/Release/net472/` (`GameTestDriver.exe` and its `.config`).
Copy the folder as it is; the test machine needs only .NET Framework 4.8. The project has no
deploy step and no package other than the pinned reference assemblies (build time only).

## Modes

    GameTestDriver.exe selftest
    GameTestDriver.exe windows --process <name>
    GameTestDriver.exe observe --seconds <n> [--out <dir>]
    GameTestDriver.exe harvest --process <name> --title <window title> --scale <number> --regions "<spec>" --seconds <n>
                               [--clicks] [--one-in 12] [--hold-min 3] [--hold-max 24] [--seed 1] [--calibrate-seconds 1.5]
                               [--no-freeze] [--spin] [--out <dir>] --yes-real-input
    GameTestDriver.exe clicklag --seconds <n> [--at <x>,<y>] [--out <dir>] --yes-real-input

Unknown or missing arguments print the usage text and exit with 2. All numbers use the
invariant culture.

- `selftest`: no windows, no input. Hand-written sample sequences go through the same judging
  code as `harvest`, the `--regions` syntax is parsed (good and bad), and the guard's pure
  decision functions get fake values. One `PASS` or `FAIL` line per case, exit 0 only if all pass.
- `windows`: read only. Lists the top-level overlay windows of the named process (handle, class,
  title, visible, window rectangle, client origin and size, extended style bits TRANSPARENT,
  NOACTIVATE, LAYERED, TOPMOST), the foreground window (handle, class, title, process) and the
  cursor (position, handle, kind). Exit 4 when the process has no overlay window.
- `observe`: read only. Samples the cursor for n seconds and prints every change (time,
  position, handle, kind, showing flag) plus a summary of kinds. With `--out` it also writes
  `observe.txt`.
- `harvest`: the measurement. Refuses to run without `--yes-real-input` (it prints what it
  would do and exits 2). `--no-freeze` is an addition to the contract, see below. `--spin`
  makes the sampler spin to a 1 ms period instead of sleeping; it is only needed where the
  timer resolution cannot be had (see the notes).
- `clicklag`: a control that needs no overlay. The program shows a small window of its own
  (220x120, topmost, never activated, by default at 1640,900), moves the pointer into it and
  presses and releases the real left button only while the window under the pointer is that
  window. That check is its only one: it does not use the guard of `harvest` and has no
  watchdog, and it ends after `--seconds`. It writes `summary.txt` (`move-lag-ms`,
  `press-lag-ms`, `release-lag-ms`, each with n, median, mean, p95 and max: the time from the
  input call to the message in the window) and `clicks.csv`. It tells whether a slow press is
  a property of the machine or of the overlay window: at 60 and at 5 frames per second of the
  game the press lag of this window was the same (median 16.7 ms in both runs), while presses
  on an overlay window the game owns followed the game's frames.

### Regions

`--regions "<name>:<kind>:<x>,<y>,<w>,<h>;..."`, in CSS pixels relative to the top-left of the
client area of the target. Kinds: `imageA` (image cursor A while hovered, image cursor B while
the left button is held on it, the page's `:active`), `imageB` (the mirror image), `arrow`
(the default arrow, pressed or not). `--scale` is the device pixel ratio. Every region must
lie fully inside the target's client rectangle or the run ends with exit 2.

### What harvest does

1. Finds exactly one visible top-level window of an overlay class with exactly the given title in
   a process of the given name (else exit 4) and prints the facts (handle, rectangles, extended
   style, foreground window, the regions in screen pixels).
2. Starts a sampler thread (`timeBeginPeriod(1)`, one `GetCursorInfo` about every millisecond,
   each sample stamped with the walker's state).
3. Calibrates without clicks: for each image region it moves there (coming from the arrow
   region, up to three attempts) and waits up to `--calibrate-seconds` x 2 for a custom cursor
   whose signature (hotspot, bitmap size) stays the same for 300 ms. That signature is what
   image A or B looks like on this machine at this scale. If the two image regions end up with the
   same signature or one cannot be calibrated, the summary says `calibration: calibration failed`
   and image regions are judged by "any custom cursor" (`judging-rule` says which rule was used).
4. Walks: ticks of 16 ms, a new region every 20-400 ms (never the same one twice in a row), the
   pointer moved with `SetCursorPos` to a point inside the region (centre plus the probe's small
   jitter, at least 12 physical pixels from the edge where the region is big enough). With
   `--clicks`: with probability 1 in `--one-in` per tick on an image region it presses the left
   button (`SendInput`), holds it for `--hold-min` to `--hold-max` ticks (capped at 700 ms),
   releases and takes the next region in the same tick. The PRNG is `System.Random(--seed)`.
5. Writes `summary.txt`, `changes.csv`, `stretches.csv` to `--out` (default
   `gametest-<UTC yyyyMMdd-HHmmss>` below the current directory) and prints the summary.

Where it mirrors the probe and where it cannot: the walk, the click logic and their defaults
are the probe's (`realHarvest`). The probe sees what the browser names inside the process and
whether that handle is freed (its "stuck episode"); this tool cannot, it sees only what is on
screen. The probe's freeze (the pointer stays put while the browser names a freed handle, up
to 12 s, so that a stuck name is not cured by the next move) is mirrored with the only trigger
available outside: while the latest settled sample shows a wrong cursor the pointer stays in
its region, up to 12 s. `--no-freeze` switches that off. The probe's grace of 8 ms after a
move is replaced by the "settled" rule below. A stuck cursor as the player sees it is a wrong
stretch of 500 ms or more.

### Exit codes

0 measured to the end (or a read-only mode succeeded); 2 usage, or a region outside the
client area, or no `--yes-real-input`; 3 guard stop (outputs are written first); 4 target not
found (also `windows` with no overlay window); 5 internal error (the exception text is in
`summary.txt`; also when `GetCursorInfo` fails because the session has no interactive desktop,
and when the hard time limit ends the program).

## The guard, and its limits

The guard is why this tool may send input at all. It is a pure function of values read
immediately before the action (`Guard.cs`, checked by `selftest`).

- Before every press: the target must still be visible with the same handle, class, title and
  process id; `GetCursorPos` must lie inside the region's screen rectangle; and
  `GetAncestor(WindowFromPoint(point), GA_ROOT)` must be the target window.
- Before every move: the same identity check, the target's client rectangle must be unchanged
  since the start (a window that moved or resized stops the run), and the destination must lie
  inside it.
- On any failure: the left button is released if this program holds it, the walk stops, the
  outputs are written with what was measured so far, the failed check is named with the values
  seen (`guard-stop-reason`), exit 3.
- Only the left button is ever pressed, never any key, never outside the regions. The code has
  no other input flag at all.
- The button is released on every way out: normal end, exception, Ctrl+C
  (`Console.CancelKeyPress`), console close (`SetConsoleCtrlHandler`), process exit, unhandled
  exception, and a `try/finally` around the run. A hard time limit ends the program whatever
  happens (exit 5): `--seconds` + 32 s plus the calibration budget, see "Watchdog" in the
  notes at the end.

Limits: a check and the press that follows are two calls, so a window that appears between
them in the microseconds in between is not caught (the next tick's check would stop the run).
`WindowFromPoint` skips windows that are click-through (`WS_EX_TRANSPARENT`): pointed at a
click-through overlay the guard fails by design and the run stops with exit 3 before any
press. The guard cannot tell that someone else is working at the desktop: a person who moves
the mouse or switches windows during a run will be fought by the pointer, and the foreground
changes are only reported afterwards. The process name and title are taken from the command
line; the tool trusts that they name a window of this library, and checks only the class.

A release can be lost: `SendInput` reports success and the system still holds the button. That
happened once: the game hung at its quit while the button was held, Windows put its window for
a program that does not respond over the game, the guard stopped the run and sent the release,
and the system kept the left button as down (`releases` equal to `presses`,
`release-failures: 0`). Why was not measured. A likely explanation is that the release was
dropped at that window: `SendInput` does not report an event that is blocked because the target
belongs to a process of higher integrity. The summary now says so in
`left-button-down-in-the-system-at-the-end`. `clicklag --seconds 3` on its own window lets the
button go again; check with `GetAsyncKeyState` afterwards.

## Output

`summary.txt` is plain text, one fact per line, each starting with a stable `key: value`.
Times in the summary and the CSVs are milliseconds or seconds since the program's clock
started (calibration included), so they line up across the files.

A sample is "settled" when at least 120 ms have passed since the last region change, press or
release (the cursor follows the pointer with a delay). Jitter inside a region does not count as a
move. Unsettled samples are reported separately and never counted as wrong in the "settled"
numbers. A wrong stretch, however, is measured over all samples: a maximal run of consecutive
samples in which what is shown differs from what is wanted, from its first sample to the first
right one.

The wanted cursor is the kind of the region the pointer is in, with the `:active` swap while this
program holds the button on an image region.

Keys (a stable prefix, some followed by an index):

- Run: `tool`, `started-utc`, `ended` (`normal`, `aborted`, `guard-stop`, `error`, `watchdog`),
  `exit-code`, `guard-stop-reason`, `error`, `command-line`, `target`, `target-window-rect`,
  `target-client-rect`, `target-ex-style`, `scale`, `region-<n>`, `seed`, `clicks`,
  `freeze-while-wrong`, `walk-start-s`, `walk-ticks`, `freeze-ticks` (ticks in which the pointer
  stayed because the cursor was wrong), `presses`, `releases` (sent),
  `left-button-down-in-the-system-at-the-end` (what `GetAsyncKeyState` says once the run holds
  nothing), `presses-skipped`,
  `guard-stops`, `sampler-read-failures`, `samples-total-including-calibration`.
- Calibration: `calibration` (`ok` or `calibration failed`), `calibration-imageA`,
  `calibration-imageB`, `calibration-note-<n>`, and `judging-rule` (`calibrated signatures` or
  `any custom cursor`).
- Samples: `samples`, `settled-samples`, `unsettled-samples`, `unsettled-wrong-samples`, `seconds`
  (of the walk).
- Right cursor: `match-settled`, `match-arrow`, `match-imageA`, `match-imageB`, each
  `<right> of <settled> (<share>)`; the last three split by the wanted kind.
- Arrow for an image: `arrow-for-image-settled-samples`, `arrow-for-image-stretches`,
  `arrow-for-image-longest-ms`.
- No cursor: `no-cursor-null-handle-samples-all` / `-settled` / `-longest-ms` / `-stretches`
  (hCursor is NULL), and the same four with `no-cursor-flag-clear-` (CURSOR_SHOWING clear).
- Wrong stretches: `wrong-stretches-total`, `wrong-stretches-500ms-or-more` ("stuck as the
  player sees it", the outside view of the probe's stuck episode), `wrong-stretches-150-499ms`,
  `wrong-stretches-longest-ms`, and `wrong-stretch-1` to `-10` (the ten longest, each with
  `start-s`, `ms`, `wanted`, `shown`).
- `signature-<n>`: every custom signature seen in the walk with its sample count.
- Foreground: `foreground-start`, `foreground-end`, `foreground-changes`,
  `foreground-change-<n>` (with `t-s`).

`changes.csv`: one row whenever handle, flags, kind, signature, region, wanted or button state
changes (columns `ms,x,y,flags,handle,kind,signature,region,wanted,held,settled,phase`; `phase`
is `calibration` or `walk`). `stretches.csv`: every wrong stretch of 50 ms or more.

Cursor kinds: `arrow` (the handle equals the system arrow), other system cursors by name
(`hand`, `ibeam`, `sizeall`, `wait`, `appstarting`, `no`, `cross`, the size cursors, `uparrow`,
`help`), `none(null)` (handle NULL), `none(hidden)` (handle set, CURSOR_SHOWING clear),
`custom` with a signature read through `GetIconInfo` (`hot=<x>,<y> size=<w>x<h>`), and
`custom(unreadable)`. Handle values are reused by the system, so a signature is read again
when a handle value returns after having been absent for 250 ms; judging is by signature, never
by handle equality.

## Starting it hidden from PowerShell

From a script on the test machine, in the interactive desktop session, with the output
redirected to files (the arguments come from the consumer's `cursor hud regions:` log line):

    $out = "C:\GameTest\run1"
    New-Item -ItemType Directory -Force $out | Out-Null
    Start-Process -FilePath "C:\GameTest\Driver\GameTestDriver.exe" `
        -ArgumentList @('harvest','--process','<game process name>','--title','<overlay title>',
                        '--scale','<scale>','--regions','"<regions>"','--seconds','150','--clicks',
                        '--out',$out,'--yes-real-input') `
        -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput "$out\stdout.txt" -RedirectStandardError "$out\stderr.txt"

The regions string contains semicolons and colons, so it is passed inside double quotes (as
above). Read `summary.txt` (or `stdout.txt`) when the process has ended; the exit code says how
it ended. Do not run it from a session without an interactive desktop: `GetCursorInfo` then
fails and the tool exits with 5.

## Notes added after review

- Timer resolution: on a current Windows a process without a visible window does not get the
  timer resolution it asks for, and the sampler then runs at about 14 ms instead of 1.5 ms.
  The driver therefore opts out of that power throttling for itself (`SetProcessInformation`,
  `ProcessPowerThrottling`) before it asks for 1 ms; `summary.txt` says
  `sampler: sleep; own timer resolution: asked for and granted` or names the refusal.
- `SetCursorPos` does not always take (a handful of times per run on the test machine). A
  press whose pointer is not inside the region is skipped and counted
  (`presses-not-made-pointer-outside-region`, `moves-not-taken`), it does not stop the run.
- When the target window disappears (the game quits during a run), the next move stops the
  run with exit 3 (`guard-stop-reason: move: target window ... no longer exists`); nothing is
  pressed on whatever lies below.
- Frame rate of the game: see the README one level up. A game at 5 frames per second gives
  wrong stretches of 150 to 700 ms on every press; that is not what this tool is for.

- Signatures: a custom cursor is identified by hotspot, bitmap size and a hash of its pixels (`px=`), read again at every change of the handle value and at least every 50 ms. Two image cursors of the same size and hotspot are therefore told apart.
- Watchdog: the hard limit is `--seconds` + 32 s plus the worst-case calibration budget (three attempts of 0.4 s + 2 x `--calibrate-seconds` per image region), counted from the start of the program. When it fires, the main thread is asked to stop and write its outputs first (`ended: watchdog`, exit 5); only after 8 s without that does the process end hard.
- Sampler health keys: `sample-interval-mean-ms`, `sample-interval-max-ms`, `sample-intervals-over-5ms`, `sample-intervals-over-20ms`. If the mean is well above 2 ms the sampler is too slow for single-frame effects (the timer request may be ignored); read the NULL-handle counts with that in mind. `arrow-for-image-stretches-150ms-or-more` is the meaningful stretch count; the plain count includes the normal answer time after each region change.
- Freeze: the driver pauses region switching (up to 12 s) only after a settled (120 ms) wrong sample, which differs from the probe (it freezes when the browser names a freed handle). A stuck state shorter than the settle time is cleared by the next move, so the 500 ms count can be lower than the probe's stuck count. `--no-freeze` turns it off.
- While the button is held, every move also checks that the window under the destination is the target; otherwise the button is released and the run stops with exit 3. After Ctrl+C or console close no further press is sent. If releasing fails, `release-failures` is non-zero and the button stays marked as held for the next attempt. If SendInput refuses the first five presses, the run ends with exit 5.
- WindowFromPoint skips windows with WS_EX_TRANSPARENT. Check the style bits with `windows` first; an interactive HUD that has this style stops the run with exit 3 before the first press.
- A wrong stretch still open at the end of the data is measured to the last sample (about one sample interval short).
