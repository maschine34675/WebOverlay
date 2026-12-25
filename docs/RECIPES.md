# Recipes

How to build the things the library is for, one task per section. The member
tables and the threading rules live in [API.md](API.md); everything here
assumes them.

**On SPT 5.0** the library calls in these recipes are the same. What changes is
the plugin around them: `BasePlugin` with `Load()` instead of
`BaseUnityPlugin` with `Awake()`, `Log` instead of `Logger`, `Update` and
`OnDestroy` on a `MonoBehaviour` of your own, `">=1.15.0"` in
`BepInDependency`, and no handler on the default dispatch may touch game or
Unity objects - see [On SPT 5.0](API.md#on-spt-50). The measurements quoted in
the recipes are of the 4.1 build; the recipes themselves were not run on 5.0.

The recipes are about window overlays. In-game overlays (SPT 5.0) have their
own chapter, with samples for a panel, a HUD and a `Detached` overlay with
forwarded input:
[In-game overlays on SPT 5.0](API.md#in-game-overlays-on-spt-50).

## Translucency and HUDs

Two options in `OverlayOptions` control how much of the game shows through:

- **`Opacity`** (0.15 to 1.0) fades the whole window - content included -
  evenly. The overlay stays a normal interactive window; this suits panels that
  should not completely cover the game.
- **`Transparent`** turns the overlay into a HUD. Pixels the page leaves
  unpainted show the game; painted content floats over it. Without
  `Interactive` the window ignores the mouse and never takes focus, so the
  game stays fully playable. Unless a size is set the HUD covers the game's
  whole picture, and the page decides where on it something appears (a sized
  HUD sits at the picture's top-left corner).
- **`Interactive`** (on a `Transparent` overlay) forwards mouse input to the
  page: HTML buttons, hover states and wheel scrolling work while the game
  keeps the keyboard - a click into the HUD never takes the keyboard or the
  foreground from the game (from 1.13.0; before it, a click in a raid did).
  The page still gets its clicks, `focus` events and `document.hasFocus()`,
  but every key goes to the game, so a text field in a HUD shows focus and
  cannot be typed into: typing belongs in a panel. The window swallows mouse
  input over its whole rectangle, so either size an interactive overlay to
  its content or cut it down with `SetShape` (see the next section).
  `CloseKeys` do not apply (no keyboard); hide it from the mod's own hotkey.
  The browser's own popups out of such a HUD - a `<select>` list, colour and
  date pickers, tooltips, the context menu, DevTools - leave the game the
  front and the keyboard too. One thing does not: a click on
  `<input type="file">` opens the system file dialog, which takes both until
  it is closed. A HUD page should not offer one (use a panel, or ask the mod
  through a request); see
  [Popups, file inputs and DevTools](API.md#popups-file-inputs-and-devtools-in-an-interactive-hud)
  for what was measured and how to intercept the click.
  Wheel scrolling over the unfocused overlay relies on Windows' "scroll
  inactive windows" setting (default on in Windows 10/11).

On Windows 8+ with a 2021+ WebView2 runtime, HUDs are **composition hosted**:
transparency is true per-pixel alpha, so `rgba()` glass, soft shadows and
clean antialiasing all blend with the game (`Opacity` is ignored there - fade
in the page's CSS instead). On older systems a display-only HUD falls back to
a **chroma key** with these rules; an interactive one fails instead:

- Per-pixel transparency is binary: semi-transparent page pixels blend towards
  near-black rather than the game - solid dark panels are the safe look.
- `rgb(3,1,3)` is the reserved transparency key; avoid painting it.

The page can read which of the two it got - `IWebOverlay.Transparency` on the
mod side, `overlay.env.transparency` and a `wo-composed` / `wo-chroma` /
`wo-opaque` class on the root element in the page - so one stylesheet can
serve both.

### What a HUD has to decide for itself

An overlay is an operating-system window sitting above the game. That is what
makes it work at all, and it is also the source of every surprise below. None
of these are library behaviour the mod can turn off; they are decisions the
mod has to make. Each is one line once known, and invisible until a player
reports it.

- **It floats over the game's own screens too** - the inventory, the map, the
  menus, the death sequence. A HUD that should only exist during play has to
  say so: in EFT that is
  `EftScreenManager.Instance.CheckCurrentScreen(EEftScreenType.BattleUI)` plus
  the player's `HealthController.IsAlive`, checked on a timer or a screen
  event, with `Hide()` when it no longer holds.
- **The hideout looks exactly like a raid** to every obvious test: it registers
  a `GameWorld`, the game reaches `GameStatus.Started`, and there is a player
  flagged `IsYourPlayer`. Exclude it by world type (`HideoutGameWorld`; on SPT
  5.0 the template tests with `TryCast<HideoutGameWorld>()`, which asks the
  game's runtime for the type of the object itself; that test was not run
  there) or your
  HUD will greet the player over their workbench.
- **Pick one mechanism for showing and hiding the page.** A page that toggles a
  CSS class *and* writes `style.opacity` will find the inline value wins every
  time - this is ordinary CSS precedence, not the overlay, and it has cost more
  than one review round.

Two traps that used to belong here have been closed by the library: page-side
configuration no longer has to be re-sent on every `PageLoaded` - send it with
`PostOptions.Retain` and the library replays it after its own reload (1.8.0) -
and `Show()` refuses exclusive fullscreen by itself, logging once, rather than
leaving each caller to guard it (1.7.0 on paper, 1.11.0 in the game: until
then the plugin's probe read the display mode off the main thread and the
refusal never fired - a guard on your side was load-bearing after all, which
is why nobody noticed).

## Shaping a HUD, and moving a window

An `Interactive` HUD takes the mouse over its whole rectangle, which is fine
for a small panel and useless for one that covers the screen. `SetShape` cuts
the overlay down to the rectangles it actually uses:

```csharp
overlay.SetShape(new[] { new OverlayRegion(20, 20, 260, 120) });
overlay.SetShape(null);                                  // whole window again
```

```js
overlay.setShape([document.querySelector('#panel')]);    // elements or {x,y,w,h}
```

Inside those rectangles the overlay draws and takes the mouse; outside them
the game gets the click and nothing is painted. Rectangles are measured from
the top-left of the page, so a framed window keeps its title bar, and a shape
the library cannot read is ignored rather than applied as "no shape" - losing
a shape would hand a full-screen HUD back the whole mouse. **Both halves are the same
mechanism and cannot be separated** - what is cut away is cut away for both -
so pad the rectangles a little if your content has soft shadows, and call it
again when the layout changes. Windows offers no way to keep the picture and
give up only the mouse: answering the hit test with "not me" passes clicks
only to windows of the same thread, which the game never is (measured: the
click reaches nothing at all), and the mechanism that does route clicks across
processes is the one used here, which clips.

`SetBounds(x, y, width, height)` moves or resizes a window at runtime, in
screen coordinates; any argument left null keeps its current value. It is not written to the
remembered-bounds store - that belongs to the player - but it does win over a
remembered spot for the rest of the session. Since 1.12.0 that holds in full:
a call made right after `Create`, before the window exists, is applied when it
first appears (it used to be dropped, because commands run before creations),
and the spot survives every `Show` even with `RememberBounds` off (which used
to re-centre the window on each one). An early spot that is on no screen
falls back to the default, as a remembered one does, and a call that names
nothing changes nothing. HUDs follow the game picture, so this is for panels -
and it is for a mod deciding where its window goes, not for a player dragging
it, which is the next section.

### A frameless window the player moves

Without a frame the page is the title bar. Since 1.12.0 it can say so: call
`overlay.beginMove()` or `overlay.beginResize(edge)` from a pointerdown
handler, and the library moves or sizes the window natively until the button
is released.

```csharp
overlay = WebOverlays.Create("My tablet", new OverlayOptions
{
    Width = 1200,
    Height = 800,
    MinWidth = 1000,     // held while the player resizes, and against
    MinHeight = 650,     // SetBounds and a remembered size
    Frame = false,
    // RememberBounds stays on: where the player leaves it is where it reopens.
    FreeCursorWhileShown = true,
    ClickThroughWhenUnfocused = true,
    DispatchOnMainThread = true,
    CloseKeys = new[] { 0x1B, WebOverlayPlugin.VirtualKey(KeyCode.F9) },
});
```

```js
grip.addEventListener('pointerdown', e => {
  if (e.button !== 0 || !overlay.beginMove) return;
  grip.classList.add('dragging');
  overlay.beginMove().then(outcome => grip.classList.remove('dragging'));
});
corner.addEventListener('pointerdown', e => {
  if (e.button === 0 && overlay.beginResize) overlay.beginResize('bottom-right');
});
```

Edges are `left`, `right`, `top`, `bottom`, `top-left`, `top-right`,
`bottom-left` and `bottom-right`. The library takes the mouse from the
browser for the rest of the gesture and places the window from the cursor's
screen position - not from Unity's `Screen` size, which is the game's picture
rather than the monitor - with no round trip through your mod per mouse
movement. The dragged edge stops at `MinWidth`/`MinHeight` instead of pushing
the other along, and the end of a gesture that moved the window is remembered
exactly like the end of a frame drag; a press that never moves is a click and
saves nothing.

**The promise is the end of the gesture.** Once the library holds the mouse,
the page sees no `pointerup`, `pointercancel` or `lostpointercapture` for that
press (measured), so a pressed style or a "dragging" flag set on pointerdown
would never be cleared by them. Both calls return a promise that settles
exactly once, when the gesture ends: `'moved'`, `'unchanged'` for a press that
never moved, or `'refused'`.

A request is refused when the button is already up by the time it arrives -
starting then would take the mouse from the page for a gesture nobody is
making - when another gesture is running, for an unknown edge (with one
warning per overlay), and on a HUD, which follows the game window. It is mouse
only: a touch or pen press does not set the mouse button the library checks,
so it is refused too.

Rows 93-99 and 108-111 cover this with real mouse input on one monitor:
moving, resizing, the minimum, the remembered spot, the click that saves
nothing, every promise outcome, and the refusals. A second monitor, mixed DPI
and touch are not measured.

What it replaces: a page sending a delta per `pointermove` to the mod, and the
mod calling `SetBounds`. That lags at least a frame behind the cursor, has to
clamp against the screen by hand (Unity's `Screen.width` is the game's
picture, not the monitor, and wrong for a windowed game), is never remembered,
and writes a config entry per mouse movement if the mod persists the spot
itself.

## A modal interactive HUD

A dialog the player clicks - a loadout picker, a confirmation, a map - that
sits over the raid and is not a window. It is a HUD with `Interactive = true`:
a panel would take the foreground and the keyboard from the game, a HUD does
neither. What the library does for it, and what stays the mod's job, written
in the library's own terms:

```csharp
overlay = WebOverlays.Create("Picker", new OverlayOptions
{
    Transparent = true,
    Interactive = true,          // clickable glass; the keyboard stays with the game
    StartHidden = true,          // built and loaded at start-up, shown on demand
    Dispatch = EventDispatch.MainThread,   // so Failed and Closed may touch Unity
    Width = 640, Height = 420,   // or SetShape: the HUD takes the mouse over its whole rectangle
});
overlay.Failed += Release;
overlay.Closed += Release;       // Hide() from anywhere: the cursor must not be left asked for
```

**Free the cursor.** `FreeCursorWhileShown` does nothing for a HUD: it hands the
cursor back while the overlay is the window in front, and a HUD never is (the
option's own documentation says "pointless for a HUD"). The library has no other
member for it, by design: it carries no reference to the game, and the request
is a game call. A mod that references the game makes it itself, the way the
library does for a panel (`GameCursorBridge.cs` is the reference): raise the
game's `ToggleShowInGameCursorEvent` with `true` through
`GlobalEventsController.Instance.CreateCommonEvent<ToggleShowInGameCursorEvent>()`
and the one-argument `Invoke(bool)` (the parameterless `Invoke` raises the event
without setting the flag, and the cursor stays locked; these type and member
names are also in the 5.0 game assemblies), and with `false` to give
it back. The request is one shared flag, not a count: when the library frees the
cursor for a `FreeCursorWhileShown` panel, and that panel goes away, it sends
`false` and clears the mod's request too. Do not run such a panel next to the
dialog, or raise the request again from `Closed` / `VisibilityChanged` of the
other overlays. It is a state, not a nudge: call it when the answer changes, and
never write `Cursor.visible` or `Cursor.lockState` for it - that is the
flickering-cursor bug, because the game writes them back every frame.

**Make the HUD take clicks while the cursor is free.** Either:

- `ClickThroughWhileGameHoldsMouse = true` (1.13.0): click-through while the game
  holds the mouse (cursor locked or hidden), clickable once the cursor is free.
  The library reads that state each frame and settles over several frames, so the
  HUD follows a few frames after the cursor does; or
- `SetClickThrough(false)` when the mod opens it and `SetClickThrough(true)`
  when it closes, if the mod wants to decide itself (`true` forces it through
  whatever the cursor does; `false` only withdraws that force).

Without either, an interactive HUD takes the mouse over its whole rectangle all
the time, which is what stops the player turning if it covers the middle of the
screen.

**Blocking the game's input is the mod's job.** While the dialog is open the
player's mouse and keys should not also drive the character. How the game is
told to ignore them is a game call, and for a window overlay the library will
not make it: that part stays free of game references, so no member of a window
overlay blocks input. The mod
raises its block when it shows the HUD and drops it when the HUD goes.

**Keys.** The HUD never has the keyboard: every key goes to the game, the page
gets none, a text field in it shows focus and cannot be typed into. So the
mod reads the keys for the dialog - Escape to cancel, Enter to confirm - with
`Input.GetKeyDown`, and hides it; anything the player has to type belongs in a
panel.

**Open and release, symmetric.** Opening does the three calls and the show;
releasing undoes them. Four ways out, one release function:

```csharp
void Open()
{
    if (held) return;
    held = true;
    SetGameCursor(true);         // the game's event, with true
    SetGameInputBlock(true);     // the mod's own block
    overlay.SetClickThrough(false);   // withdraw the force Release put on
    overlay.Show();
}

void Release()
{
    if (!held) return;
    held = false;
    SetGameCursor(false);        // the game's event, with false
    SetGameInputBlock(false);    // the mod's own block
    overlay?.SetClickThrough(true);
}
```

- `Failed`: the overlay is dead; log `Failure` and `FailureMessage`, `Dispose()`,
  and release - a dialog that never shows must not leave the cursor asked for.
- `Closed` (or `VisibilityChanged(false)`): for a HUD it comes from the mod's own
  `Hide()`, or from whatever close the mod built into the page; Escape and
  `CloseKeys` do not apply to an interactive HUD (the keys go to the game), so
  the mod's own key handler calls `Hide()`. `Dispose()` raises them only with
  the default `OverlayThread` dispatch: `Dispose` marks the handle disposed
  at once, and with `MainThread` or `Manual` dispatch an event raised after
  that is dropped (row 15), so the mod calls `Release()` itself next to every
  `Dispose()`, as the `OnDestroy` bullet does.
- **The end of the raid.** The library knows nothing of raids or levels. The
  mod's own signal for leaving - the game world going away, the player
  dying - calls `Hide()`, and `Closed` releases. Without it the cursor request
  outlives the raid.
- `OnDestroy`: `Dispose()` and release. The library is silent from the game's
  quit signal (`Application.quitting`) on. That signal comes after
  `OnApplicationQuit`, where the library is not stopping yet: start no work or
  fallback from a quit handler, and do not dispose there either. With 1.13.0
  that hung the game in 3 of 3 test sessions, all with a framed panel that had
  been shown in front of the game and two HUDs. With the wait the game ended
  in all 13 test sessions (8 with the sources of 1.14.0, 5 with an early build
  of the wait), but the quit took about 0.3 s longer (see "What to do" in
  [API.md](API.md#the-types)).

Keep the dialog from showing over the hideout or the menus the same way as any
HUD (see [What a HUD has to decide for itself](#what-a-hud-has-to-decide-for-itself)),
and prefer parking to `Hide` only where the page must keep rendering - see
[Hide, parking and cost](API.md#hide-parking-and-cost): `Hide` stops the page's
drawing and throttles its timers, a parked HUD does neither.

## What 1.13.0 gives a mod instead of a workaround

Each of these used to need code of the mod's own - often a look inside the
library's window, or a proxy. All of them require 1.13.0, and none changes
anything for a mod that does not use it.

- **Look around through an interactive HUD.** `ClickThroughWhileGameHoldsMouse =
  true`, or `SetClickThrough(true)` while the player looks and `(false)` when the
  cursor is free. Not the window style, not `EnumWindows`: the library writes the
  style, on its own thread, and only the two bits it owns.
- **An overlay that starts hidden.** `StartHidden = true` instead of `Create`
  followed by `Hide()`: the window is never visible before the first `Show`, and
  the page loads meanwhile.
- **A shape from the first frame.** `SetShape(new[] { new OverlayRegion(0, 0, 0, 0) })`
  right after `Create` keeps a window from covering the picture until its page is
  ready; it used to be lost.
- **Your script before the page's.** `UserScripts = new[] { new UserScript(source) }`
  instead of rewriting the page's HTML in a proxy - `TopFrameOnly` and `Origins`
  narrow it. The script sees `window.overlay`, runs in the first document too, and
  in iframes unless `TopFrameOnly` says otherwise - without `Origins` that
  includes third-party frames the page embeds, where `window.overlay` exists too,
  and the source is readable by the page: never put a secret in it (see User
  scripts in [API.md](API.md)).
- **A server with a self-signed certificate.** `AcceptCertificates = new[] { new
  AcceptedCertificate("127.0.0.1:6969", pin) }`, with the origin in
  `AllowedOrigins`, instead of a loopback proxy. Read the memory caveat in
  [API.md](API.md#what-the-browser-remembers---a-security-property) before
  relying on the pin.
- **Image cursors in an interactive HUD.** `cursor: url(...) x y` works there
  now. `cursor: none` is not honoured and shows the arrow (row 140, `CIR4`: the
  browser never reports the way back from it), and neither is a fully
  transparent image cursor: the browser reports it like `none` and the arrow
  shows (`CIR6`). The cursor cannot be hidden over an interactive HUD; image
  cursors with visible pixels work (`CIR1`, `CIR2`). Measured limits: the
  browser announces a change after about 350 ms with posted mouse moves, and it
  can go on naming an image it has already freed for a while (the HUD then keeps
  the image that is on screen, or shows its own copy of it; the arrow shows only
  when it has no copy of that image). Since 1.14.0 the library also ends that
  state by moving the browser's pointer out of the page and back, so your page
  can see the pointer leave and come back without the player causing it (in the
  measurements after a click; it can also come while the pointer rests): one
  `mouseleave` and one `mouseenter` (on the root element and on the element
  under the pointer), about a millisecond apart, and one `mousemove` at the same
  position, roughly 100 to 200 ms after a button release. Do not close a menu or
  tooltip on a `mouseleave` alone: wait a few tens of milliseconds and do
  nothing if a `mouseenter` has come in meanwhile, or set
  `RecoverStuckCursor = false`. See [API.md](API.md#the-mouse-cursor).
- **Objects over the bridge.** `overlay.send('state', { hp: 80 })` arrives at the
  mod as `{"hp":80}`, and arrays as JSON; before, `[object Object]`, and
  `1,2,3`. The mod parses it; the page's `overlay.request` payload and a
  responder's answer follow the same rule.

## Pages with real files

Not for in-game overlays: `VirtualHosts` makes one fail. What to do there is
under "A page with files of its own" in
[Differences to a window overlay](API.md#differences-to-a-window-overlay).

`LoadHtml` takes one self-contained string, which is enough for a panel but
awkward once a UI has scripts, fonts or images - and the document itself is
capped at 2 MB by the browser. `VirtualHosts` serves a folder of yours under a
host name instead:

```csharp
// The folder travels with the mod: next to the DLL, wherever that is.
string assetFolder = Path.Combine(
    Path.GetDirectoryName(typeof(YourPlugin).Assembly.Location), "web");

var overlay = WebOverlays.Create("Studio", new OverlayOptions
{
    VirtualHosts = new[] { new VirtualHost("yourmod.assets", assetFolder) },
});
overlay.Navigate("https://yourmod.assets/index.html");
```

The other two thirds of this recipe are outside the code. In the `.csproj`,
copy the page files to the build output so a local run has them:

```xml
<ItemGroup>
  <Content Include="web\**" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

And in the release zip, ship the folder inside the plugin directory, exactly
where the code above will look for it:

```
BepInEx/plugins/YourMod/YourMod.dll
BepInEx/plugins/YourMod/web/index.html
BepInEx/plugins/YourMod/web/style.css
```

Map `web/`, not the plugin folder itself: everything under the mapped folder
is reachable from the page, and your DLL and the player's config files are
nobody's sub-resources.

Navigating there, rather than pushing markup in with `LoadHtml`, is what makes
the difference - the page then has a **real origin**, and with it:

- assets load from disk as ordinary relative URLs, fonts included;
- `localStorage` and `sessionStorage` work, isolated per host name, so your UI
  can remember its own state;
- no 2 MB document limit;
- real file paths in the developer tools instead of one giant inline document.

An **inline page has none of that**: `LoadHtml` documents run in an opaque
origin, where `localStorage`, `sessionStorage` and `document.cookie` each throw
`SecurityError` on first touch (measured). A page that reads `localStorage`
without a `try`/`catch` therefore aborts the surrounding script and leaves a
half-built UI with no visible error - and one that wraps it in a `try`/`catch`
saves its settings nowhere, just as silently: they are gone at the next game
start. If your page wants storage, give it a virtual host, or keep the setting
in your mod's config and hand it to the page when it loads.

The mapped folder is served read-only, and the mapping exists only inside your
overlay's own browser view - nothing outside it can reach the files. Inside it,
`fetch` and XHR from another origin are denied; a different origin you allow in
the same overlay can still load files as a script, image or iframe, so map a
folder that holds only what your interface serves. (That is
`DENY_CORS` rather than the stricter `DENY`, deliberately: an inline `LoadHtml`
page has an opaque origin, and under `DENY` even your own markup could not
reach its assets - measured, rows 66 and 67 of [FAULT-TESTS.md](FAULT-TESTS.md).)

**Web fonts are the trap.** They are fetched in CORS mode by specification, so
the default refuses every face: the page renders in a fallback and nothing
reports it. Two shapes meet this, and the second is easy to miss:

- A page on one host of yours loading a face from another host of yours. The
  face is cross-origin, so it is refused.
- **An inline `LoadHtml` page loading a face from your only host.** A
  `LoadHtml` document has an opaque origin, so it is cross-origin to *every*
  mapped host - including the single one you gave it. Having one host is not
  protection here.

Either way, say what the folder holding the fonts may serve:

```csharp
VirtualHosts = new[]
{
    new VirtualHost("yourmod.ui", pageFolder),
    new VirtualHost("yourmod.fonts", fontFolder) { Access = HostAccess.Allow },
},
```

`Access` is a property of the host being **read**, not of a pair - it belongs on
the host the fonts come from, never on the page's own. And it is not free:
`Allow` is the equivalent of that folder answering
`Access-Control-Allow-Origin: *` to every origin in the overlay, including any
remote origin you put in `AllowedOrigins`. So point it at a folder holding only
what the page may read - which is the reason to split the hosts rather than map
your whole plugin directory.

The mapped origin is trusted for navigation and messages exactly like a
`Navigate` target; pick a host name unique to your mod, since it is also the key
its storage belongs to.

Mapping is all-or-nothing on purpose. If a folder is missing, a host name is
malformed, or the runtime is too old to map folders at all, the overlay fails
with `VirtualHostFailed` instead of starting, and navigation to that host stays
refused. Otherwise a host name that happens to resolve would quietly fetch a
real site from the internet under an origin your page - and this library's
message bridge - treat as your own folder.

## Work for the page without stalling the shared thread

One thread serves every overlay of every mod (see
[API.md](API.md#one-thread-for-every-overlay)), and a handler on the default
dispatch holds it: an `OnRequest` handler that blocked for 800 ms made another
overlay's round trip take about 700 ms instead of 50. The pattern is events on the main
thread, requests answered from a worker:

```csharp
overlay = WebOverlays.Create("Stash", new OverlayOptions
{
    // Events and OnRequest handlers run from the library's Update - short, and
    // Unity-safe. The overlay thread is never the one that waits.
    Dispatch = EventDispatch.MainThread,
});

overlay.ChannelMessage += (channel, payload) =>
{
    if (channel == "select")
        Select(payload);                       // cheap, touches Unity
};

// Deferred form: the handler returns at once, reply comes from a worker.
overlay.OnRequest("load-preset", (payload, reply) =>
{
    string path = PathFor(payload);            // main thread: resolve what needs Unity
    Task.Run(() =>
    {
        string text = null;
        try { text = File.ReadAllText(path); } catch { }
        reply(text);                           // any thread; null if it failed
    });
});
```

```js
// A deadline of its own, longer than the default five seconds, when the answer
// can take a while:
const preset = await overlay.request('load-preset', name, 15000);
```

Three details. Always call `reply`, also on failure - a handler that never
answers leaves the page waiting for its deadline, 5000 ms unless it passed one.
Call it once; a second call is ignored. And do not rely on a late reply: past the
page's deadline it is dropped, so a slow answer needs a longer deadline in the
page, not a patient handler. The time limits and what was measured are in
[API.md](API.md#one-thread-for-every-overlay).

If the work is the mod's and the page needs nothing back, the same applies
to `ChannelMessage`: hand the work to a worker instead of doing it in the
handler, because under the default dispatch that handler runs on the shared
thread and under `MainThread` on the game's frame.

## Previewing a page without starting the game

Building a HUD by launching a raid to look at it gets old fast. The repository
carries the host this library was tested with, and one of its modes shows your
page in a real overlay - same window, same transparency, same message bridge.
It runs the 4.1 build, so it needs an SPT 4.1 installation also when your mod
is for 5.0 (the page and the sources behind the bridge are shared):

```bash
dotnet build WebOverlay/WebOverlay.csproj -c Release -p:SptRoot=<your SPT folder> -p:DeployToSpt=false
dotnet run --project tools/Probe -c Release -- preview path/to/page.html --transparent
```

(`SptRoot` names the SPT installation whose BepInEx and Unity assemblies the
build borrows; a working copy inside one needs neither argument, and without
`DeployToSpt=false` a successful build also deploys into it - see the
README's Building section.)

It serves the file from its own folder, so relative assets and storage behave
as they will in the mod; `--post <channel> <text>` feeds the page messages,
whatever the page sends back is printed, and `--screenshot` saves what it
looks like. [`tools/Probe/sample-page.html`](../tools/Probe/sample-page.html) is a worked example to start from,
and [`tools/Probe/README.md`](../tools/Probe/README.md) has the rest.

## Performance

Numbers from the library's empirical probe host (WebView2 runtime 151) on a
machine that only has Windows' software rasterizer - one measured data
point, not a guarantee for other hardware. The method: a page that echoes
every message straight back, timed from `Post` to the answering
`MessageReceived`.

- **Round trip** (game → page → game): median 0.48 ms, 95th percentile
  0.71 ms over 200 round trips.
- **Throughput**: a burst of 1000 round trips finished in 104 ms - about
  9,600 messages per second. One `Post` per rendered frame, as the demo's
  cube HUD does, uses a fraction of that even at high refresh rates.
- **Visible latency**: a message that changes what the page shows becomes
  visible within one to two display frames.
- The browser renders in its own process tree, so the page's layout,
  painting and JavaScript never run on the game's thread; a `Post` costs the
  game only assembling and queueing the string. The browser processes still
  share the machine's CPU and GPU, though - budget a heavy page like any
  program running alongside the game.

### 3D content: WebGL

Pages get Chromium's regular **WebGL2** (ANGLE over Direct3D 11), so
libraries like Three.js just work - the demo's F7 cube is one, fed by
per-frame `Post` messages. Even the probe machine's software rasterizer held
~30 fps at 340×340; with a GPU present Chromium hardware-accelerates the
same path. WebGPU is not exposed by the tested runtime (`navigator.gpu` is
absent) - target WebGL.

## Security defaults

The overlay is meant for pages the mod itself provides, and the defaults
enforce that:

- Navigation is allowed only to origins the mod itself asked for (each
  `Navigate` URL's origin, plus `OverlayOptions.AllowedOrigins`); redirects
  and followed links to anywhere else are cancelled.
- Messages are dropped unless they come from an allowed origin, so a foreign
  page never reaches the message bridge. Outgoing sends are bound to the
  mod's target at origin granularity: a redirect to a different path on the
  same origin still counts as the target, as in the classic origin model.
- Downloads are blocked, with a warning naming the URL -
  `OverlayOptions.AllowDownloads` opts back in for a mod that really wants
  files. (On a runtime from before 2021 there is no download control;
  downloads then stay browser-managed and the log says so.)
- Popups are suppressed, permission prompts (camera, location, ...) are
  denied, `alert()`-style script dialogs are off, and the browser's password
  saving and form autofill are disabled on runtimes that support those
  settings (2021 or newer; older ones keep their defaults) - the browser
  profile is shared by every mod using the library (one per Windows user
  under `%LOCALAPPDATA%\WebOverlay`), so nothing sensitive should be stored
  in it.
- Browser accelerator keys (print, find, refresh) are off unless the overlay
  was created with `DevTools = true` - same runtime caveat.
- One script of the library's own runs in every document, before the page's
  scripts: it provides `window.overlay` for named channels. It only wraps the
  message bridge the page already had, so it grants no new reach; the name
  `overlay` and the `__wo` prefix are reserved for it.
