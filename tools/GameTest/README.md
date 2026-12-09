# WebOverlay in-game test tools

Two instruments for an in-game test of the library on a machine with a GPU and
the game installed. They measure and log; they do not decide anything.
Nothing in this folder is part of a release and nothing here is deployed by a
build.

- `Consumer/` - a BepInEx plugin (a consumer of the library) that shows three
  overlays on command and logs the order of the game's quit events.
- `Driver/` - the second tool, a desktop program that observes the pointer
  over the cursor HUD. See the Driver section below.

## Consumer

Plugin `com.anvil.weboverlay.gametest`, assembly `Anvil-WebOverlayGameTest`.
It is compiled against the oldest library it has to run with (1.13.0) and
reaches everything newer by reflection, so one DLL loads against 1.13.0 and
against newer builds. Place the DLL in `BepInEx/plugins/` by hand.

### Config entries (section `Test`)

All are read at once when changed (`SettingChanged`), so they can be set at
runtime. The three show switches, `Report` and `Dispose and quit` are set to
false at start, and `Stall overlay thread ms` to 0.

| Entry | Default | Effect |
| --- | --- | --- |
| `Panel` | false | true creates (first use) and shows the framed window "GameTest panel", 640x420, `FreeCursorWhileShown`; false hides it. |
| `Hud` | false | true shows the click-through transparent HUD "GameTest hud"; false hides it. |
| `Cursor hud` | false | true shows the interactive transparent HUD "GameTest cursor" (1200x400 px) with the cursor page; false hides it. |
| `Recover stuck cursor` | true | `OverlayOptions.RecoverStuckCursor` for the cursor HUD, applied when it is created (reflection). Changing it while the cursor HUD exists disposes that HUD and creates it again with the new value, in the same game process. |
| `Dispose at` | OnDestroy | The quit event at which the overlays are disposed: `OnDestroy`, `OnApplicationQuit`, `Quitting` (`Application.quitting`), `Never`. |
| `Report` | false | true logs one report and sets itself back to false. |
| `Stall overlay thread ms` | 0 | A value above 0 makes the library's own thread sleep that long from now (posted through the library's internal queue by reflection) and sets itself back to 0. It stands in for an overlay thread that is busy when the game quits. |
| `Dispose and quit` | false | true disposes every overlay and calls `Application.Quit()` in the same frame, the way an exit button of a page would, and sets itself back to false. |

A window closed with Escape or its frame leaves its entry at true; set it to
false and true again to show it again.

### Cursor page

A port of the real-pointer page of the library's cursor-churn probe: two boxes
with different image cursors (different picture and hotspot), a plain box with
the default arrow, and `:active` rules that swap the two images while a box is
pressed. The page sends its boxes and `devicePixelRatio` over the channel
`regions` and counts `mouseleave`/`mouseenter` on its root element and
`mousedown`/`mouseup`/`click` per box.

### Log lines (Info, no manual name prefix)

At start: `WebOverlay game test ready; library <version> ...`, then
`library file: <name>, <bytes> bytes, sha256 <hash>, written <UTC time>` and the same for
`test plugin file:`. The library's version number is the same for every build between two
releases, so the hash is what says which build a session ran.

Quit instrumentation, one line per event, each followed by
`; frame=<n>; t=<ms since Awake>; thread=<id>; library stopping=<True|False|unknown>`:

- `quit order: Application.wantsToQuit`
- `quit order: OnApplicationQuit`
- `quit order: Application.quitting`
- `quit order: OnDisable`
- `quit order: OnDestroy`
- `quit order: Application.unloading` (not seen in the runs so far)
- `quit order: dispose and quit (the test's own trigger)` and
  `dispose and quit: calling Application.Quit() now` for the trigger above.
- `quit order (witness object): OnApplicationQuit` / `OnDisable` / `OnDestroy` -
  the same from a second object that is not on the BepInEx manager object.
- `disposing <n> overlays at <event>` and `disposed '<title>' in <ms> ms` at
  the configured `Dispose at` event.

Focus signals: `focus signal: OnApplicationFocus(<bool>)`, `OnApplicationPause(<bool>)` and
`Application.focusChanged(<bool>)` with the same tail. Once a quit signal was seen they are
logged as `quit order: <name> [focus signal during the quit]`, followed by
`quit order: stack of <name>: ...` with the managed call stack, so a focus signal that
arrives nested inside a quit event (because something on the main thread let sent window
messages through there) shows the quit handler below it.

Stall: `stall: posted to the overlay thread (<ms> ms)`, `stall: the overlay thread sleeps now, ...`,
then either `stall: the sleep ran out after <ms> ms` or
`stall: the sleep was ended by the runtime's thread abort after <ms> ms`.

Every quit line is followed by a flush of the BepInEx log listeners, and from
the first quit event on a background thread flushes every 15 ms until the
process ends.

Cursor HUD:

- `cursor hud regions: --scale <devicePixelRatio> --regions "<name>:<kind>:<x>,<y>,<w>,<h>;..."` -
  CSS pixels relative to the client area; kinds `imageA`, `imageB`, `arrow`.
  Logged after load and again when the size or the ratio changes. This is the
  string the driver takes on its command line.
- `cursor hud page: client area <w>x<h> CSS px, devicePixelRatio <r> (...)`
- `cursor hud: OverlayOptions.RecoverStuckCursor exists in the loaded library: ...` -
  at creation, whether the option exists and which value was applied.
- `cursor hud counters: ...` and `cursor hud library counters: ...` after
  `Report`: the page's counters, and the library's own cursor counters read by
  reflection (absent members are left out; 1.13.0 has none).

For each overlay: `'<title>' VisibilityChanged: ...`, `PageLoaded`, `Closed`;
on failure a Warning with `Failure` and `FailureMessage`.

### Build

The build has no deploy step. Always pass `-p:DeployToSpt=false` and
`-p:SptRoot` when building anything in this repository by hand.

```
dotnet build tools/GameTest/Consumer/WebOverlay.GameTest.csproj -c Release -p:DeployToSpt=false "-p:SptRoot=<game folder>" "-p:WebOverlayDll=<path>/Anvil-WebOverlay.dll" -v q -nologo
```

`WebOverlayDll` defaults to `WebOverlay/bin/Release/Anvil-WebOverlay.dll` of
this working copy. For a plugin that must also run against 1.13.0, point it at
the 1.13.0 DLL. To check that it also compiles against a newer build, build
again with that DLL and `-p:OutputPath=bin/ReleaseNew/`.

## Running a test: what went wrong before

- A test harness that throttles an idle game spoils a cursor measurement: at 5 frames per
  second, button input to an overlay window arrives in steps of one game frame (200 ms),
  while plain moves stay fast. A window of another process is not affected (the driver's
  `clicklag` mode shows that: the same press lag at 60 and at 5 frames per second), which
  points at the windows the game's window owns, whose thread shares its input state with the
  game's thread. A window of the game's process that the game's window does not own was not
  measured. Check the frame rate before and after every harvest.
- A game that hangs at the quit no longer answers a harness that talks to its main thread.
  Read its state from outside first (the overlay windows that still exist, whether the
  process responds, CPU time twice), then end it by its process id, never by name.
- The quit can be asked for in two ways and both were measured: `Application.Quit()` and a
  `WM_CLOSE` posted to the game's window (the message that a window's close button and
  Alt+F4 lead to in Windows; the key itself was not pressed). The order of the quit signals
  was the same.
- The game's log folder keeps a limited number of session logs (40 on the test machine) and
  a day of testing exceeds it; copy a session's log right after the session.
- `Hud`, `Cursor hud` and `Panel` only show and hide an overlay once it exists. An option that
  is read at creation is applied by creating the overlay again: `Recover stuck cursor` does
  that for the cursor HUD by itself, which allows both values to be measured in turn in one
  game process (the browser process and its cursor cache stay the same).

## Driver

see Driver/README.md
