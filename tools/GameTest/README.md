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

One set of sources, two builds: the one for SPT 4.1
(`Consumer/WebOverlay.GameTest.csproj`, net472) and the one for SPT 5.0
(`Consumer50/WebOverlay.GameTest50.csproj`, net10.0, the same files with the
symbol `SPT50`). What follows holds for both unless it says otherwise; see
[The 5.0 build](#the-50-build).

Plugin `com.anvil.weboverlay.gametest`, assembly `Anvil-WebOverlayGameTest`.
It is compiled against the oldest library it has to run with (1.13.0) and
reaches everything newer by reflection, so one DLL loads against 1.13.0 and
against newer builds. Place the DLL in `BepInEx/plugins/` by hand. (The 5.0
build is compiled against the 5.0 library of this working copy and depends on
`>=1.13.0`.)

### Config entries (section `Test`)

All are read at once when changed (`SettingChanged`), so they can be set at
runtime. The three show switches, `Report`, `Dispose and quit` and
`Format check` are set to false at start, and `Stall overlay thread ms` to 0.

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
| `Format check` | false | true runs the inputs of the probe mode `log-format` through the library's address formatter on the runtime the game runs on, logs what differs and sets itself back to false. See [Format check](#format-check). |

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

Stall (the thread abort outcome is a Mono outcome: .NET 10 has no thread abort,
and what a stalled thread does at the quit of the 5.0 game was not measured):
`stall: posted to the overlay thread (<ms> ms)`, `stall: the overlay thread sleeps now, ...`,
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

### Format check

Both builds of the test plugin have this entry. The inputs are the probe's
(`tools/Probe/LogFormatCases.cs`, compiled into the plugin). The plugin calls
`WebOverlay.LogAddress.Of(string)` of the loaded library by reflection; no
overlay is needed. With a library that has no such method it logs
`format check: this library has no WebOverlay.LogAddress.Of(string)` and
nothing else. Otherwise the lines are, all at Info:

- for each of the rows `LF1` to `LF5`:
  `format check: <row>: <n> addresses, <n> differ`;
- before that, for each input of the row whose text is not the expected one:
  `format check: <row> differs: '<input>' gave '<text>', the probe expects '<text>'`,
  with `AND SHOWS A MARKER` after `differs` when the text holds `MARK`;
- for `LF6`: `format check: LF6: <n> addresses, <n> bad`, and before it one
  `format check: LF6 bad: '<input>' gave '<text>'` for each input that threw,
  gave null, gave more than 203 characters or showed the marker;
- last: `format check: SUMMARY rows=<n> addresses=<n> differ=<n> marker=<n> threw=<n> odd=<n> bad=<n> runtime=<runtime>`.
  `addresses` counts the inputs of `LF1` to `LF5` and `odd` those of `LF6`;
  `runtime` starts with `Mono` on Mono.

In these lines an input has its tabs and line breaks written as `\t`, `\r` and
`\n` and is cut after 80 characters. A call that threw shows `threw <type>` as
its text.

A text that differs is not by itself a failure of the library: the formatter
asks the runtime whether a text is an address, and the runtime the game runs on
may answer differently from the one the probe runs on. A marker in an output is
a failure, and so is an exception.

Run once in each game on 2026-12-25, in the main menu:

- SPT 5.0 game:
  `format check: SUMMARY rows=5 addresses=119 differ=0 marker=0 threw=0 odd=31 bad=0 runtime=10.0.16`
- SPT 4.1 game:
  `format check: SUMMARY rows=5 addresses=119 differ=0 marker=0 threw=0 odd=31 bad=0 runtime=Mono 4.0.30319.42000`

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

## The 5.0 build

### Build and placement

```
dotnet build WebOverlay50/WebOverlay50.csproj -c Release -v q -nologo
dotnet build tools/GameTest/Consumer50/WebOverlay.GameTest50.csproj -c Release -v q -nologo
```

The 5.0 projects take BepInEx and the game's interop assemblies from NuGet
packages, so they need no game folder. The library comes first:
`WebOverlayDll` defaults to `WebOverlay50/bin/Release/Anvil-WebOverlay.dll`.
The result is `tools/GameTest/Consumer50/bin/Release/Anvil-WebOverlayGameTest.dll`.
There is no deploy step; place the DLL in `BepInEx/plugins/` of the SPT 5.0
folder by hand.

The plugin class is a `BasePlugin`, which Unity sends no messages, so
`Consumer50/GameTestMessages.cs` hands them on to it. A warning
`The message component could not be added: ...` means that none arrives.

### Subscribing to the game's events

The 5.0 build subscribes differently, because of what the game offers there:
`Application.quitting` and `Application.focusChanged` are subscribed with
`add_quitting` and `add_focusChanged`, but the game has no add or remove method
for `wantsToQuit` and `unloading`, so `+=` joins the delegate into the field
itself. Each converted delegate is kept: it has to stay rooted while the game
holds it, and removing only recognises the very same one. Every subscription is
attempted on its own; a failed one logs `Subscribing to <event> failed: ...`
and costs none of the others.

### Extra log lines

At start, after the two file lines:
`runtime: <framework>; unity <version>; graphics <type>; fullscreen mode <mode>; main thread <id>; apartment <state>`.

`Report` logs, after its `report:` line:
`library state: game window <hex>; cursor bridge available <True|False|unknown>; display mode supported <True|False>; fullscreen mode <mode>; cursor visible <True|False> lock <mode>`.

### Entries that exist only in the 5.0 build (section `Test`)

Both are false at start and set themselves back to false. Both post to the
library's own thread, which is not attached to IL2CPP, so the thread has to
exist: create an overlay first.

**`Probe unity from overlay thread`** calls into the game from the library's
thread. **This may end the game process**; the entry exists to measure exactly
that. Its lines, in order:

1. `overlay thread probe: main thread for comparison: managed id <id>; il2cpp thread <0x...|none>` (plus
   `; vm thread <bool>` when there is one), written on the main thread.
2. `overlay thread probe: posted to the overlay thread`, or
   `overlay thread probe: not posted (<reason>)`.
3. Then on the library's thread, each step as
   `overlay thread probe: step <name>: about to run` followed by
   `...: read <value>` or `...: threw <type>: <message>`. The first step,
   `il2cpp thread before the calls`, asks whether the game's runtime knows the
   thread.
4. `overlay thread probe: about to read Time.frameCount on thread <id>`, then
   `overlay thread probe: read <n>` or `overlay thread probe: threw <type>: <message>`.
5. The further steps, in the form of point 3: `Application.unityVersion`,
   `Screen.fullScreenMode`, `Cursor.visible`, `Camera.main`, `GameObject.Find`,
   `new GameObject` (created and destroyed), `20000 texts` (20000 reads of
   `Application.productName`; a thread the game's collector does not know may
   only fail when it collects) and `il2cpp thread after the calls`.
6. `overlay thread probe: all steps done`.

A process that ends inside a step leaves that step's "about to" line as the
last one; a managed catch does not see a native crash. A probe that returns
does not show that such a call is safe.

**`Probe log from overlay thread`** writes one log line from the library's
thread:

1. `overlay thread log probe: posted to the overlay thread`, or
   `overlay thread log probe: not posted (<reason>)`.
2. `overlay thread log probe: line written on thread <id>`, from the library's
   thread, followed by a flush of the log listeners.

The two lines come from two threads, so their order in the log is not fixed.

### The Driver on 5.0

The Driver is a separate net472 program. No cursor walk was run on SPT 5.0, so
`harvest` has not been run against the 5.0 build, and no other mode of the
Driver is part of the 5.0 measurements. The measurements are in
[docs/INTERNALS.md](../../docs/INTERNALS.md#spt-50).

## The in-game test plugin (5.0 only)

A second plugin in the same DLL as the 5.0 build of Consumer
(`Consumer50/InGameTest.cs`, pages in `Consumer50/InGameTestPage.cs`): a test
consumer of the in-game engine, plugin `com.anvil.weboverlay.gametest.ingame`,
depending on the library `>=1.16.0`. It uses the public interface of the
library only, except where it reads private parts by reflection (the `devtools`
and `earlydispose` commands and the panel's place in `selftest`), and it
reports to the BepInEx log alone.

### Config entries (section `InGame`)

At start `Panel`, `Hud`, `Detached` and `Detached input` are set to false,
`Hud feed` to true and `Command` is emptied; the other entries keep their saved
values.

| Entry | Default | Effect |
| --- | --- | --- |
| `Panel` | false | true creates a screen panel of 900 x 600 with the test page and shows it; false disposes it. |
| `Hud` | false | true creates a transparent full-screen HUD; false disposes it. |
| `Hud feed` | true | true posts the frame number to the HUD every frame. false stops that and the HUD page's own frame counter, to measure an idle HUD. |
| `Detached` | false | true creates a detached overlay of 1024 x 640 on a quad in front of the main camera; false disposes it. |
| `Detached input` | false | Calls `SetInput` on the detached overlay; while it has input the plugin feeds it the mouse (move, the three buttons, wheel). A new press and the wheel are left out where `InGameOverlays.PanelCovers` says that a panel covers the mouse; the release is always sent. |
| `Take input when shown` | true | `InGameOptions.TakeInputWhenShown`, read when an overlay is created. |
| `Create HUD in Load` | false | true creates the HUD inside the plugin's `Load`, before the first frame. The one entry that acts at start: set it in the `.cfg` before the game starts. |
| `Close keys include F7` | false | Adds F7 to the close keys (Escape), read when an overlay is created. |
| `Order` | 0 | `InGameOptions.Order`, read when an overlay is created. |
| `Command` | empty | One command, run when the value changes; the entry then empties itself. |

F7 toggles the panel while it exists.

### Commands

The overlays are named `panel`, `hud`, `detached`, `second`, `variant`,
`badscript`, `remote`, `flood` and `early`. `[overlay]` defaults to `panel` unless said otherwise.

| Command | Effect |
| --- | --- |
| `state` | Logs the plugin's and every overlay's state, and the detached quad's corners on the screen. |
| `selftest [overlay]` | The message, request, script and forged-message checks against a loaded test page (`panel`, `hud` or `detached`), then the checks of requests across a reload, of channel names such as `toString` and `__proto__`, and of a change of target (the overlay leaves the test page and returns to it). On `panel` also the [panel checks](#panel-checks-of-selftest). |
| `manualflood` | Creates a hidden `flood` overlay with `EventDispatch.Manual`, posts 1,024 times in one frame, asks with a callback that asks again on null (at most 100 times), and checks that one `PumpEvents` ran it once. Disposes the overlay. |
| `earlydispose` | `Create`, `Show(callback)` and `Dispose` of an `early` overlay in one frame; two frames later checks that the callback answered `Disposed` once and, by reflection into the library's private parts, that no browser was created. |
| `redirect-answer`, `retarget-cold`, `retarget-order`, `quick-targets` | Each uses an overlay and local servers of its own and runs its rows on the in-game engine: a request from a document that is not the mod's target; what was sent for a page that is replaced before it could load; the order of what is set for a new page; several `Navigate` or `LoadHtml` calls in a row. Each logs one `CHECK` line per row and a summary line. |
| `html-large`, `html-toolarge` | `LoadHtml` with 300,000 filler characters; with 1,500,000 characters in all, which is expected to be refused. |
| `csp` | Loads a page that forbids `eval` and checks `ExecuteScript` on it. |
| `page` | Loads the test page into the panel again. |
| `navigate <url>` | `Navigate` on the panel. |
| `navigate-on <overlay> <url>` | `Navigate` on a named overlay. |
| `nav-foreign <url>` | The panel's page sends itself to the address by script. |
| `forge-url <address>` | The panel's page forges the browser's report of a new address. |
| `reload [overlay]` | Loads the overlay's last target again. |
| `show`, `hide`, `toggle`, `input-on`, `input-off`, `dispose` `[overlay]` | The member of that name (`SetInput` for the two input commands). |
| `bounds <x> <y> <w> <h> [overlay]` | `SetBounds`; `-` keeps a value. |
| `park [overlay]`, `unpark [overlay]` | `SetShape` with a shape without area, and with null. |
| `second-panel`, `second-dispose` | A second panel of 500 x 350 at 40,40. |
| `badscript` | A panel with two user scripts of which the first does not parse; checks that the second ran. |
| `remote <https url>` | A panel navigated to the address; for one not on this machine the refusal is checked. |
| `script <javascript>` | `ExecuteScript` on the panel and logs the answer. |
| `script-on <overlay> <javascript>` | The same on a named overlay. |
| `sendkey <key> [overlay]` | `SendKey`, on `detached` unless an overlay is named. |
| `variant <kind>` | A further panel, replacing an earlier variant: 420 x 280 at 1440,60 with the test page unless the kind says otherwise. The kinds are listed [below](#variant-kinds). |
| `variant-dispose` | Disposes it. |
| `pump [on\|off]` | `PumpEvents` on the variant: once without an argument, every frame with `on`, until `off`. |
| `screen` | Logs the screen mode, picture size, display size, graphics device, focus and dpi. |
| `screenmode <w> <h> <exclusive\|borderless\|windowed>` | Calls Unity's `Screen.SetResolution`. It does not change the game's saved settings, so the game's settings screen then shows something else. |
| `serve`, `serve-stop` | Starts and stops the [test server](#test-server). |
| `devtools <overlay> <json>` | Sends one raw DevTools message to that overlay's browser view. It reaches into the library's private parts by reflection: a test tool only, which no mod may do. |

### Panel checks of `selftest`

`selftest panel` hides, shows and moves the panel: it checks that the object
`WebOverlayBlocker` is there when a panel that was hidden for more than 30
frames takes input and gone after `Hide`, and what
`InGameOverlays.PanelCovers` says at a rectangle of 600 x 400 at 100,100. No
other overlay may hold input or show a panel with the pointer meanwhile, and
the game's picture has to be at least 703 x 503. At the end the panel's
visibility and input are as before. Its place is read by reflection; where
that fails it is put back centred at 900 x 600.

### Variant kinds

| Kind | What it is for |
| --- | --- |
| `opacity` | `Opacity` 0.5. |
| `theme` | `InjectTheme`. |
| `vhost` | `VirtualHosts`, expected to fail. |
| `cert` | `AcceptCertificates`, expected to fail. |
| `manual` | `EventDispatch.Manual`, to be delivered with `pump`. |
| `default` | Neither a size nor a place: the library's default panel. |
| `nokeys` | Empty `CloseKeys`. |
| `empty` | No page is ever set. |
| `userscript` | One user script that notes whether `window.overlay` exists when it runs (in `window.igtAtStart`, with the page's origin). |
| `userscript-listed` | The same with the test server's origin in `AllowedOrigins`; needs `serve` first. |
| `badorigin` | A user script whose origins are a valid one and then an address with a made-up user name, password and token, which the library rejects. It uses an overlay of its own and checks that the page loads, that the warning is logged and that no log line written meanwhile holds the user name, the password or the token. |

### Test server

`serve` listens on the loopback address only, on a free port, on its own
thread, and logs `STATE serve port=<port> ...` with both addresses. It has two
answers: a path that starts with `/file` gets an attachment named
`wo-served-test.txt`, every other path a small page that links to `/file`.

Two checks need that page, so run `serve` first:

- Permission states: `navigate-on panel http://127.0.0.1:<port>/` and read them
  from that page. A page from `LoadHtml` is not a secure context and read
  "denied" for every permission queried, so it says nothing about what the
  library sets.
- User scripts and an origin first named after start-up: `variant userscript`,
  `navigate-on variant http://127.0.0.1:<port>/`, then
  `script-on variant window.igtAtStart` and
  `script-on variant typeof window.overlay`. Repeat with
  `variant userscript-listed` for the listed origin.

### Log lines (Info)

- `CMD <command> start frame=<n>` and, when it ends, `CMD <command> done`. An
  `... error <type>: <message>` or `CMD <verb> refused: <why>` line may come before the `done`.
- `EVENT <what> overlay=<name> frame=<n>[ thread=not-main][ after-dispose][ <detail>]` - what an
  overlay raised (`Ready`, `Failed`, `PageLoaded`, `VisibilityChanged`, `InputChanged`,
  `TextureChanged`, `ChannelMessage`, `MessageReceived`, ...) and what commands answered
  (`ShowOutcome`, `HideOutcome`, `ScriptResult result=...`, `DevTools sent=...`). `KeyPressed`
  would be a finding, since the engine does not raise it.
- `STATE ...` - what the plugin created, disposed and saw.
- `EVENT Served page <path>`, `EVENT Served attachment <path>` or `EVENT Served error <type>`,
  each with `frame=<n>`: what the test server did.
- `CHECK <name> PASS <detail>` or `CHECK <name> FAIL <detail>`; a selftest or `csp` ends with
  `CHECK <command> SUMMARY passed=<n> failed=<n> overlay=<name>`, as do `manualflood` and `earlydispose`.
- `PAGE overlay=<name> frame=<n> <text>` - what a page sent on its `log` channel.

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
