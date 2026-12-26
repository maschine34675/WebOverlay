# WebOverlay

Show web pages in windows over Escape From Tushonka, so a mod can build its user
interface in HTML instead of an immediate-mode toolkit.

A page can be a URL, or just a string of markup - **no web server needed** -
and it can talk to the game in both directions.

On SPT 5.0 a mod can also have the game itself draw its page, without a window:
`InGameOverlays.Create` renders it with the browser the game ships and shows it
as a panel or a transparent HUD, or hands the mod a texture for an object of
its own. It arrived in 1.16.0 and differs from a window overlay in several
ways, certificates among them: read "In-game overlays on SPT 5.0" in
[`docs/API.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/API.md#in-game-overlays-on-spt-50)
before choosing it. The library ships no part of that browser, and whether a mod
may use it this way is a matter of that component's licence terms, which the
mod author has to judge. Where this file speaks of windows, it means the window
overlays.

![The demo plugin: an HTML panel, a transparent HUD and a WebGL cube over the game](https://raw.githubusercontent.com/maschine34675/WebOverlay/main/assets/demo.gif)

## At a glance

| | |
|---|---|
| Current version | see [Releases](https://github.com/maschine34675/WebOverlay/releases) - the changelog names what each one changed |
| Tested with | SPT 4.1.x (BepInEx 5), in game. SPT 5.0.0 (BepInEx 6, IL2CPP): in game with the library's own demo, test plugin and in-game template only - [`docs/INTERNALS.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/INTERNALS.md) says what was run |
| Game coupling | window overlays: none at compile time - they use only BepInEx and Unity, and their one game integration (asking the game for the cursor) is reflective and falls back harmlessly. The in-game overlays of the SPT 5.0 build use the game's input system and browser, and run SPT's one-time shop setup by reflection |
| Needs | Windows. Window overlays need the WebView2 runtime (in-box on current Windows 10/11 - and any machine that has run the SPT 4.1 launcher has it, the launcher's own UI is WebView2); in-game overlays do not use it |
| Window modes | borderless windowed or windowed; exclusive fullscreen is refused with a log line. An in-game overlay has no window; it was seen working in exclusive fullscreen on one machine with Direct3D 11 |
| Not for | untrusted or arbitrary remote content - the security defaults assume pages the mod itself provides |

Links in this file point at the repository rather than at neighbouring files,
because this README also ships inside the release zip, where nothing else does.

## Installation

The
[latest release](https://github.com/maschine34675/WebOverlay/releases/latest)
has one library zip per SPT line, and a demo zip for each. Take the one for
yours:

| Your SPT | Library | Demo |
|---|---|---|
| 4.1.x | `Anvil-WebOverlay-v<version>-SPT4.1.zip` | `Anvil-WebOverlayDemo-v<version>-SPT4.1.zip` |
| 5.0.0 (tested) | `Anvil-WebOverlay-v<version>-SPT5.0.zip` | `Anvil-WebOverlayDemo-v<version>-SPT5.0.zip` |

The two are different builds (BepInEx 5 and BepInEx 6), and the wrong one is
not made to load. Extract it over the SPT folder; it places
`BepInEx/plugins/Anvil-WebOverlay/` with the library, `WebView2Loader.dll` and
the license texts. One installation serves every mod that uses the library.
Players only need it when a mod lists it as a dependency. The demo plugin is a
separate zip and purely optional.

## Quickstart

The window overlay API is the same on both SPT lines; the project file and the
plugin class are not. In-game overlays (`InGameOverlays`) exist in the SPT 5.0
build only. This one is for SPT 4.1, [SPT 5.0](#quickstart-for-spt-50) follows.

A complete plugin - reference block, hotkey, failure handling, shutdown. It
compiles and runs as pasted (a build check in this repository holds it to
that).

In your `.csproj`, next to your usual BepInEx and Unity references
(`$(SptRoot)` is your SPT folder):

<!-- quickstart-csproj:begin -->
```xml
<ItemGroup>
  <Reference Include="BepInEx">
    <HintPath>$(SptRoot)\BepInEx\core\BepInEx.dll</HintPath>
    <Private>false</Private>
  </Reference>
  <Reference Include="UnityEngine">
    <HintPath>$(SptRoot)\EscapeFromTarkov_Data\Managed\UnityEngine.dll</HintPath>
    <Private>false</Private>
  </Reference>
  <Reference Include="UnityEngine.CoreModule">
    <HintPath>$(SptRoot)\EscapeFromTarkov_Data\Managed\UnityEngine.CoreModule.dll</HintPath>
    <Private>false</Private>
  </Reference>
  <Reference Include="UnityEngine.InputLegacyModule">
    <HintPath>$(SptRoot)\EscapeFromTarkov_Data\Managed\UnityEngine.InputLegacyModule.dll</HintPath>
    <Private>false</Private>
  </Reference>
  <Reference Include="Anvil-WebOverlay">
    <HintPath>$(SptRoot)\BepInEx\plugins\Anvil-WebOverlay\Anvil-WebOverlay.dll</HintPath>
    <Private>false</Private>
  </Reference>
</ItemGroup>
```
<!-- quickstart-csproj:end -->

`<Private>false</Private>` on the library matters: do **not** copy
`Anvil-WebOverlay.dll` into your own release zip - it is a shared dependency
the user installs once.

The plugin - press F10 in game and the panel appears:

<!-- quickstart-plugin:begin -->
```csharp
using BepInEx;
using UnityEngine;
using WebOverlay;

[BepInPlugin("com.you.yourmod", "You-YourMod", "1.0.0")]
// With a version: your code fails at JIT time if a member is missing, long
// after BepInEx would have called a bare GUID dependency satisfied.
[BepInDependency("com.anvil.weboverlay", "1.14.0")]
public class YourPlugin : BaseUnityPlugin
{
    private IWebOverlay overlay;

    private void Update()
    {
        // Hardcoded for brevity. For a configurable hotkey, poll the key
        // yourself as the demo plugin does - BepInEx's KeyboardShortcut.IsDown
        // blocks while any unrelated key is held, walking included.
        if (Input.GetKeyDown(KeyCode.F10))
            Toggle();
    }

    private void Toggle()
    {
        if (overlay != null)
        {
            overlay.Toggle();
            return;
        }

        // Asynchronous and non-blocking: null means overlays are already known
        // to be unusable, anything later arrives through Failed.
        overlay = WebOverlays.Create("My panel", new OverlayOptions
        {
            // A size of your own, always: the default is 80% of the picture,
            // centred - exactly where the game reads the mouse while the
            // player turns.
            Width = 720,
            Height = 460,
            // A framed window takes the foreground while the game keeps the
            // mouse captured; these two hand the cursor back and forth so
            // both sides stay usable.
            FreeCursorWhileShown = true,
            ClickThroughWhenUnfocused = true,
            // Events arrive on the game's main thread, so a handler may touch
            // Unity objects. Leave this off and they arrive on the library's
            // own thread instead - where touching Unity is a crash.
            DispatchOnMainThread = true,
            // While the window has the keyboard the game never sees F10, so
            // the key that opened it must be a close key too. Escape stays.
            // A plain letter or digit would type into the page instead.
            CloseKeys = new[] { 0x1B, WebOverlayPlugin.VirtualKey(KeyCode.F10) },
        });
        if (overlay == null)
        {
            Logger.LogWarning("overlays are unavailable (is the WebView2 runtime installed?)");
            return;
        }

        var created = overlay;
        created.Failed += () =>
        {
            Logger.LogWarning("overlay failed (" + created.Failure + "): " + created.FailureMessage);
            created.Dispose();
            if (ReferenceEquals(overlay, created))
                overlay = null;
        };
        created.MessageReceived += text => Logger.LogInfo("the page says: " + text);

        created.LoadHtml("<!doctype html><h1>Hello</h1>"
            + "<button onclick=\"window.chrome.webview.postMessage('clicked')\">Click me</button>");
        created.Post("hello page");
    }

    private void OnDestroy()
    {
        overlay?.Dispose();
    }
}
```
<!-- quickstart-plugin:end -->

### Quickstart for SPT 5.0

On SPT 5.0 there are two ways to put a page on screen. Both hand you an
`IWebOverlay`; pick by what your mod needs.

| Your mod needs | Start with |
|---|---|
| A window the player moves and resizes, or a see-through HUD that takes clicks | A window overlay |
| DevTools, downloads, `VirtualHosts`, `AcceptCertificates`, a checked remote `https` page, a navigation stopped before it happens, or a browser profile apart from the game's | A window overlay |
| One code base for SPT 4.1 and 5.0 | A window overlay; keep in-game code in files only your 5.0 project compiles |
| A panel that is part of the game's picture, also in exclusive fullscreen (seen on one machine) | An in-game overlay |
| A HUD in the game's picture that takes no input | An in-game overlay with `Transparent = true` |
| A page on an object in the world or inside your own interface | An in-game overlay with `InGameSurface.Detached` |

What each one cannot do:

- A **window overlay** cannot be shown in exclusive fullscreen, is not part of
  the game's picture, and cannot go on an object in the world or inside your
  own interface.
- An **in-game overlay** does not exist on SPT 4.1. It has no window to move or
  resize, no see-through panel and no HUD that takes clicks, offers no DevTools
  and no downloads, fails with `VirtualHosts` or `AcceptCertificates`, does not
  check certificates, cannot stop a navigation before it happens, shares the
  browser profile of the game's shop and never raises `KeyPressed`.

The demo plugin's keys: window overlays on **F10** (panel), **F11**
(click-through HUD), **F8** (glass panel) and **F7** (WebGL cube); in-game
overlays on **F6** (panel), **F5** (HUD) and **F3** (page on an object in the
world; it needs a camera, so not in the main menu).

#### The window overlay

The same plugin for BepInEx 6. It compiles as pasted (the same check, run with
`-Spt50`); this example itself was not run in the game.

The project targets `net10.0`. The two packages bring BepInEx and the game's
reference assemblies; they come from the `SP-Tushonka` feed, so copy
[`nuget.config`](https://github.com/maschine34675/WebOverlay/blob/main/nuget.config)
next to your project. The library itself is referenced from your SPT folder
(`$(SptRoot)`):

<!-- quickstart50-csproj:begin -->
```xml
<ItemGroup>
  <PackageReference Include="BepInEx.Unity.IL2CPP" Version="6.0.0-be.94" IncludeAssets="compile" PrivateAssets="all" />
  <PackageReference Include="EscapeFromTushonka.GameLibs" Version="1.3.5.1-48982.8" PrivateAssets="all" />
  <Reference Include="Anvil-WebOverlay">
    <HintPath>$(SptRoot)\BepInEx\plugins\Anvil-WebOverlay\Anvil-WebOverlay.dll</HintPath>
    <Private>false</Private>
  </Reference>
</ItemGroup>
```
<!-- quickstart50-csproj:end -->

The compiler warns CA1416 on calls into the library, because the 5.0 build is
marked Windows-only and `net10.0` is not. `<NoWarn>$(NoWarn);CA1416</NoWarn>`
in your project silences it.

The plugin - F10 again:

<!-- quickstart50-plugin:begin -->
```csharp
using System;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using UnityEngine;
using WebOverlay;

[BepInPlugin("com.you.yourmod", "You-YourMod", "1.0.0")]
// ">=" is needed: BepInEx 6 reads a bare version as exactly that one.
[BepInDependency("com.anvil.weboverlay", ">=1.15.0")]
public class YourPlugin : BasePlugin
{
    private IWebOverlay overlay;

    // The plugin class is a plain object here: Unity sends it no messages, so
    // a component of its own (below) hands them on.
    public override void Load()
    {
        YourDriver.Owner = this;
        AddComponent<YourDriver>();
    }

    internal void DriverUpdate()
    {
        // Hardcoded for brevity. For a configurable hotkey, poll the key
        // yourself as the demo plugin does.
        if (Input.GetKeyDown(KeyCode.F10))
            Toggle();
    }

    private void Toggle()
    {
        if (overlay != null)
        {
            overlay.Toggle();
            return;
        }

        // Asynchronous and non-blocking: null means overlays are already known
        // to be unusable, anything later arrives through Failed.
        overlay = WebOverlays.Create("My panel", new OverlayOptions
        {
            // A size of your own, always: the default is 80% of the picture,
            // centred - exactly where the game reads the mouse while the
            // player turns.
            Width = 720,
            Height = 460,
            // A framed window takes the foreground while the game keeps the
            // mouse captured; these two hand the cursor back and forth so
            // both sides stay usable.
            FreeCursorWhileShown = true,
            ClickThroughWhenUnfocused = true,
            // Events arrive on the game's main thread, so a handler may touch
            // game and Unity objects. Leave this off and they arrive on the
            // library's own thread, where a handler must not.
            DispatchOnMainThread = true,
            // While the window has the keyboard the game never sees F10, so
            // the key that opened it must be a close key too. Escape stays.
            // A plain letter or digit would type into the page instead.
            CloseKeys = new[] { 0x1B, WebOverlayPlugin.VirtualKey(KeyCode.F10) },
        });
        if (overlay == null)
        {
            Log.LogWarning("overlays are unavailable (is the WebView2 runtime installed?)");
            return;
        }

        var created = overlay;
        created.Failed += () =>
        {
            Log.LogWarning("overlay failed (" + created.Failure + "): " + created.FailureMessage);
            created.Dispose();
            if (ReferenceEquals(overlay, created))
                overlay = null;
        };
        created.MessageReceived += text => Log.LogInfo("the page says: " + text);

        created.LoadHtml("<!doctype html><h1>Hello</h1>"
            + "<button onclick=\"window.chrome.webview.postMessage('clicked')\">Click me</button>");
        created.Post("hello page");
    }

    internal void DriverDestroy()
    {
        overlay?.Dispose();
    }
}

internal sealed class YourDriver : MonoBehaviour
{
    internal static YourPlugin Owner;

    public YourDriver(IntPtr pointer) : base(pointer)
    {
    }

    private void Update()
    {
        Owner?.DriverUpdate();
    }

    private void OnDestroy()
    {
        Owner?.DriverDestroy();
    }
}
```
<!-- quickstart50-plugin:end -->

#### The in-game overlay

SPT 5.0 only, since 1.16.0: the game draws the page with the browser it ships,
without a window. Require
`[BepInDependency("com.anvil.weboverlay", ">=1.16.0")]` instead of the line
above. This class is a panel on a key: call `Toggle` where the plugin above
calls its own, and `Close` from `DriverDestroy`. It compiles beside that plugin
(the same check); it was not run in the game.

<!-- quickstart50-ingame:begin -->
```csharp
using System;
using UnityEngine;
using WebOverlay;

internal static class YourInGamePanel
{
    private static IInGameOverlay panel;

    public static void Toggle(Action<string> logWarning)
    {
        if (panel != null)
        {
            panel.Toggle();
            return;
        }
        if (!InGameOverlays.IsAvailable)
        {
            logWarning("no in-game panel; use a window overlay or your own interface");
            return;
        }

        var created = InGameOverlays.Create("My panel", new OverlayOptions
        {
            Width = 720,
            Height = 460,
            CloseKeys = new[] { 0x1B, WebOverlayPlugin.VirtualKey(KeyCode.F10) },
        });
        if (created == null)
            return;
        created.Failed += () =>
        {
            logWarning("panel failed (" + created.Failure + "): " + created.FailureMessage);
            created.Dispose();
            if (ReferenceEquals(panel, created))
                panel = null;
        };
        created.LoadHtml("<!doctype html><body style='background:#10110d;color:#d0cdbd'>"
            + "<h1>Hello</h1></body>");
        panel = created;
    }

    public static void Close()
    {
        panel?.Dispose();
        panel = null;
    }
}
```
<!-- quickstart50-ingame:end -->

A whole plugin with a window as the fallback is
[`examples/spt50/InGamePlugin.cs`](https://github.com/maschine34675/WebOverlay/blob/main/examples/spt50/InGamePlugin.cs).
To change a mod you already have, read
[Moving a window overlay in-game](https://github.com/maschine34675/WebOverlay/blob/main/docs/API.md#moving-a-window-overlay-in-game).

## Talking to the page, and what to know next

From the page, the other direction:

```js
window.chrome.webview.postMessage('button pressed');
window.chrome.webview.addEventListener('message', e => console.log(e.data));
```

On SPT 5.0 the rule for handlers is not a matter of style: the library's thread
is not attached to the game's runtime. A handler on that thread must not touch
game or Unity objects; to touch them, use `DispatchOnMainThread` (or
`Dispatch = EventDispatch.MainThread`), or `EventDispatch.Manual` with
`PumpEvents()` from your own `Update`. After `Dispose`, pending answers of a
`Manual` handle arrive on the library's thread. See
[`docs/API.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/API.md).

Four things to know before going further:

- **Window overlays:** events arrive on the overlay's own thread by default
  (an in-game overlay's arrive on the game's main thread). Queue what a handler
  learns, or set `DispatchOnMainThread = true` and touch Unity directly - the
  threading rules are at the top of
  [`docs/API.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/API.md).
- The examples above make the library a **hard** dependency, which is the
  simple and usually right choice. If your mod should also work when the
  library is *not* installed, that takes more than a `try`/`catch` -
  and getting it slightly wrong breaks other people's mods rather than yours.
  The rules, the shipping gates that follow them, and the build-time check for
  both are in
  [`docs/SOFT-DEPENDENCY.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/SOFT-DEPENDENCY.md).
- Instead of `LoadHtml`, a page can be real files served from your plugin
  folder - with storage, fonts and no size limit; see
  [`docs/RECIPES.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/RECIPES.md).
- A transparent HUD can be clickable glass, cut down to its content with
  `SetShape`. It can be built hidden (`StartHidden`), let the mouse through
  while the player looks around (`SetClickThrough`,
  `ClickThroughWhileGameHoldsMouse`), show the page's own mouse cursors, image
  cursors included, and a click into it leaves the keyboard with the game. A
  page served over HTTPS by a server with a self-signed certificate - the SPT
  server's - loads through `AcceptCertificates` without a proxy, and
  `UserScripts` run before the page's own. The recipes include a modal interactive HUD, and the API
  reference says what a hidden or parked page does, what pages share and what
  the shared overlay thread allows a handler to cost.

## The demo

Install the demo zip to see the window overlays working: **F10** toggles the HTML panel
above, **F11** a click-through transparent HUD, **F8** an interactive glass
panel, and **F7** a Three.js WebGL cube that follows the player camera. The
glass panel also shows what an interactive HUD can do: an image
cursor on its buttons, the mouse passing through it while the game holds the
mouse (`ClickThroughWhileGameHoldsMouse`), and **F9**, which forces that
click-through with `SetClickThrough` and releases it again. Its
source, [`WebOverlay.Demo/DemoPlugin.cs`](https://github.com/maschine34675/WebOverlay/blob/main/WebOverlay.Demo/DemoPlugin.cs),
is the reference consumer - every pattern in it is there because something
needed it. The SPT 5.0 demo is built from the same source, plus
[`WebOverlay.Demo50/DemoDriver.cs`](https://github.com/maschine34675/WebOverlay/blob/main/WebOverlay.Demo50/DemoDriver.cs)
and `DemoInGame.cs`; on 5.0 one session showed three of its four window overlays
in the main menu and all four in a raid; the image cursor and the mouse passing
through were not checked there.

On SPT 5.0 the demo also shows three in-game overlays, drawn by the game itself:
**F6** a panel that takes keyboard and mouse while it is shown (F6 or Escape
closes it), **F5** a transparent HUD that never takes input, and **F3** a page on
an object in the world, placed in front of the camera and left there until F3 is
pressed again. F3 needs a camera, so it does not work in the main menu. Read
[`WebOverlay.Demo50/DemoInGame.cs`](https://github.com/maschine34675/WebOverlay/blob/main/WebOverlay.Demo50/DemoInGame.cs)
beside the in-game template below. The panel and the HUD were run in the main
menu and over the game's shop, the object page in the hideout, and all three in
one raid; none of the three was run in exclusive fullscreen.

## Templates

[`examples/`](https://github.com/maschine34675/WebOverlay/tree/main/examples)
holds three files sized like a real first plugin, compiled verbatim by the
same check that holds the quickstart:
[`PanelPlugin.cs`](https://github.com/maschine34675/WebOverlay/blob/main/examples/PanelPlugin.cs)
(a hotkey window with raid-suitable options),
[`HudPlugin.cs`](https://github.com/maschine34675/WebOverlay/blob/main/examples/HudPlugin.cs)
(a transparent click-through HUD, with the hideout decision as a comment), and
[`WebOverlayGate.cs`](https://github.com/maschine34675/WebOverlay/blob/main/examples/WebOverlayGate.cs)
(the complete soft-dependency gate - copy it rather than inventing the
pattern).

[`examples/spt50/`](https://github.com/maschine34675/WebOverlay/tree/main/examples/spt50)
holds the same templates for SPT 5.0 and, for that line only,
[`InGamePlugin.cs`](https://github.com/maschine34675/WebOverlay/blob/main/examples/spt50/InGamePlugin.cs)
(a panel the game draws itself, with a window as the fallback), all compiled by
`tools/Check-Quickstart.ps1 -Spt50`, which also compiles the in-game samples of
`docs/API.md` and the gate additions of `docs/SOFT-DEPENDENCY.md`. That
template is where to start for an in-game overlay of your own. Its panel was run in the game once, before the
file got its `ChannelsFailed` fallback and material restore; those, its window
fallback and its two outlines were only compiled.

## Used by

Shipping mods built on this library, each a worked answer to "how do I":

- [CraftQueue](https://github.com/maschine34675/CraftQueue) - a hideout craft
  queue whose web panel is an optional dependency with a browser fallback.
- [ModProfiler](https://github.com/maschine34675/ModProfiler) - a per-mod CPU
  profiler; web window when the library is there, IMGUI overlay when not.
- [QuestMarker](https://github.com/maschine34675/QuestMarkers) - world-anchored
  quest markers in a transparent HUD; a hard dependency.
- [RaidReviewOverlay](https://github.com/maschine34675/RaidReviewOverlay) -
  Raid Review's web interface in a window over the game.
- ScopeRangefinder's Web Style Studio uses it next (in development).

## Documentation

| | |
|---|---|
| [`docs/API.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/API.md) | every member, the options, events, failure causes, channels and request/reply, threading and the shared overlay thread, ordering, hiding and parking, what pages share |
| [`docs/RECIPES.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/RECIPES.md) | HUDs and transparency, shaping, a modal interactive HUD, what 1.13.0 replaces, real files and web fonts, working without stalling the shared thread, previewing without the game, performance, security defaults |
| [`docs/TROUBLESHOOTING.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/TROUBLESHOOTING.md) | by symptom: dead mouse, flickering cursor, wrong fonts, missing window - and what a useful bug report contains |
| [`docs/SOFT-DEPENDENCY.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/SOFT-DEPENDENCY.md) | using the library as an optional dependency without breaking anyone, plus the version table |
| [`docs/STYLE.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/STYLE.md) | the shared design tokens `InjectTheme` provides |
| [`docs/INTERNALS.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/INTERNALS.md) | how it works and why it looks like this; the review history |
| [`docs/FAULT-TESTS.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/FAULT-TESTS.md) | the measured evidence - one row per proven behaviour |
| [`CHANGELOG.md`](https://github.com/maschine34675/WebOverlay/blob/main/CHANGELOG.md) | what changed between versions; this file describes the library as it is now |

## Requirements

- Windows. Window overlays need the Microsoft WebView2 runtime. Without it,
  the first `WebOverlays.Create` still returns a handle whose `Failed` event
  fires shortly after; later calls return null. In-game overlays do not use it.
- Borderless windowed or windowed mode - in exclusive fullscreen a window over
  the game would minimise it, so `Show()` refuses and logs.
- The library runs a browser of its own, with its own user data folder, so it
  neither disturbs nor is disturbed by any other application's WebView2 - the
  SPT 4.1 launcher included. In-game overlays use the game's browser instead,
  and share its profile with the game's shop.
- Driver-level frame generation (AMD Fluid Motion Frames, Lossless Scaling,
  NVIDIA Smooth Motion) can stutter while any overlay window is up, at an
  unchanged frame rate: a window over the game changes how Windows presents
  the game's frames, and no separate window can avoid that. The mechanism and
  the player-side fix are in the troubleshooting guide below.

The sharp edges of a window over a game's cursor and keyboard are in
[`docs/TROUBLESHOOTING.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/TROUBLESHOOTING.md);
what a HUD has to decide for itself - menus, the hideout, showing and hiding -
is in
[`docs/RECIPES.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/RECIPES.md#translucency-and-huds).

## Reporting a problem

Say the library version (the `Anvil-WebOverlay <version> ready.` line in
`BepInEx/LogOutput.log`), the SPT version and window mode, and attach that log
from a session where it happened. For mouse or focus problems, switch on
**Diagnostics / Log cursor state** first (F12 menu, behind Advanced, or in
`BepInEx/config/com.anvil.weboverlay.cfg`); for a
page that looks wrong, **Diagnostics / Log page problems**. The full checklist
is at the end of
[`docs/TROUBLESHOOTING.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/TROUBLESHOOTING.md#reporting-a-problem).
Reports go to
[GitHub issues](https://github.com/maschine34675/WebOverlay/issues); for
anything security-sensitive, use GitHub's private *Report a vulnerability*
on the repository's Security tab instead of a public issue.

## Building

The sources are shared; each SPT line has its own projects.

For SPT 4.1 these are classic net472 projects referencing BepInEx and Unity
assemblies from an SPT installation:

```bash
dotnet build WebOverlay/WebOverlay.csproj -c Release -p:SptRoot=<your SPT folder>
```

`SptRoot` defaults to three folders above the project, so a working copy at
`<SPT>/Development/WebOverlay` needs no argument. **A successful build deploys
the DLL into that SPT installation** - only into a folder that really is one,
and `-p:DeployToSpt=false` makes a build that touches nothing.

For SPT 5.0 three net10.0 projects compile the same sources with the symbol
`SPT50`: the library, the demo and the test plugin. They need no game folder:
BepInEx and the game's reference assemblies come from NuGet packages, through
the feed in `nuget.config`.

```bash
dotnet build WebOverlay50/WebOverlay50.csproj -c Release
dotnet build WebOverlay.Demo50/WebOverlay.Demo50.csproj -c Release
dotnet build tools/GameTest/Consumer50/WebOverlay.GameTest50.csproj -c Release
```

The test plugin compiles against the library built by the first line. These
builds deploy nothing unless asked: for the library and the demo,
`-p:Deploy50=true` copies the plugin into the SPT 5.0 folder named by
`-p:SPT50Path=<your SPT 5.0 folder>`; the test plugin has no deploy step.

[`scripts/New-ReleasePackage.ps1`](https://github.com/maschine34675/WebOverlay/blob/main/scripts/New-ReleasePackage.ps1)
produces the release zips, for both SPT lines, including the license files,
verified against a manifest allowlist; it also compiles the README's
quickstarts exactly as a reader would paste them, and refuses to package if one
does not build.
[`tools/Probe`](https://github.com/maschine34675/WebOverlay/blob/main/tools/Probe)
is the test host behind
[`docs/FAULT-TESTS.md`](https://github.com/maschine34675/WebOverlay/blob/main/docs/FAULT-TESTS.md);
it ships in no release, and its `preview` mode shows your own page in a real
overlay without starting the game.
[`tools/GameTest`](https://github.com/maschine34675/WebOverlay/blob/main/tools/GameTest)
holds the two instruments for measurements in the running game (a test plugin
and a guarded pointer driver); it ships in no release either.

## If you are an AI coding agent

Read [`AGENTS.md`](https://github.com/maschine34675/WebOverlay/blob/main/AGENTS.md),
then stop reading documentation and copy a file from
[`examples/`](https://github.com/maschine34675/WebOverlay/tree/main/examples).
The quickstart above is already raid-suitable; the classic generated-code
mistakes are listed there as imperatives.

## Third-party components

`WebView2Loader.dll` belongs to the Microsoft WebView2 SDK and is redistributed
under BSD 3-Clause; see `WebView2-LICENSE.txt` and `WebView2-NOTICE.txt`. The
WebView2 runtime itself is not redistributed.

The demo plugin embeds Three.js (r149, MIT) for its WebGL cube; see
`WebOverlay.Demo/web/three-LICENSE.txt`, which also ships in the demo zip.

## License

MIT.
