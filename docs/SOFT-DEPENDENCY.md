# Depending on this library without requiring it

Most mods that use Anvil-WebOverlay should still work when it is not
installed - with an IMGUI window, an external browser, or simply without the
extra view. That is a **soft dependency**, and on Mono it takes more than a
`try`/`catch`: a mod that gets it slightly wrong either dies at startup on a
machine without the library, or, worse, quietly breaks *other people's* mods.

Every rule below comes from something that actually went wrong. Do not build
the gate from prose: copy
[`examples/WebOverlayGate.cs`](../examples/WebOverlayGate.cs), which follows
every rule and is compiled verbatim on every release. Two shipping mods carry
the same gate in the wild - [CraftQueue](https://github.com/maschine34675/CraftQueue)
falls back to the external browser,
[ModProfiler](https://github.com/maschine34675/ModProfiler) to its own IMGUI
overlay.

**Which SPT line.** The text up to [SPT 5.0](#spt-50-bepinex-6-il2cpp-net-10) is
written for SPT 4.1 (Mono, BepInEx 5). The rules hold on SPT 5.0 as well; that
part says what differs there: how to ask for the library, the dependency
attribute, what a missing assembly does, and the template to copy
([`examples/spt50/WebOverlayGate.cs`](../examples/spt50/WebOverlayGate.cs)).

## Put every reference in one class

One `internal static class WebOverlayGate` is the only file in your plugin
allowed to name a `WebOverlay.*` type. Everything else calls the gate and gets
back plain values. This is not tidiness: the rules below are checkable only if
there is one place to check.

## 1. Every gate member is `NoInlining`, and is called only behind the check

```csharp
[MethodImpl(MethodImplOptions.NoInlining)]
public static bool Toggle(string html, Action<string> logWarning)
{
    var handle = overlay as WebOverlay.IWebOverlay;
    ...
}
```

Mono resolves a method body the first time that method runs, not when its type
loads. So a body full of `WebOverlay` types is harmless on a machine without
the library - as long as it never runs. That is the whole trick, and inlining
breaks it: an inlined body is compiled as part of *its caller*, which is not
behind the check. `MethodImplOptions.NoInlining` keeps each body where the
guard can protect it.

The guard itself must not touch a library type. `BepInEx.Bootstrap.Chainloader.PluginInfos`
is BepInEx, so it is always safe:

```csharp
public const string LibraryGuid = "com.anvil.weboverlay";

private static bool? loaded;

public static bool IsLoaded
{
    get
    {
        if (loaded == null)
            loaded = BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(LibraryGuid);
        return loaded.Value;
    }
}
```

## 2. Handles captured by a lambda must be typed `object`

This is the rule that costs other mods, and it is invisible in review unless
you know it.

```csharp
handle.Failed += () =>
{
    ((WebOverlay.IWebOverlay)created).Dispose();   // cast in the BODY
};
```

with `created` declared as:

```csharp
object created = handle;                           // NOT IWebOverlay
```

A lambda that captures a local turns that local into a **field** of a
compiler-generated closure class in your assembly. Fields are resolved when the
type loads, not lazily like method bodies - so a field of type
`WebOverlay.IWebOverlay` makes that closure class unloadable when the library
is absent. Your plugin still starts, because nothing constructs the closure.
The damage lands on everyone else: any mod that calls `Assembly.GetTypes()`
over the loaded assemblies now gets a `ReflectionTypeLoadException` from
*your* plugin.

That is not hypothetical. WTT-ClientCommonLib enumerates types across loaded
assemblies; one closure field of a library type aborted its custom item-parent
registration, and every affected item's stack size silently fell back to 1.
The mod that caused it worked fine.

The same applies to fields, base types, interfaces, generic arguments and
method **signatures** - parameters and return types. Only method bodies are
lazy. So a gate method may use library types inside it, but must not take or
return one.

## 3. Gate on a minimum version, not on presence

Releases of this library are additive: 1.4 through 1.8 added members and
changed nothing a consumer depended on. Later minors keep to that apart from
deliberate exceptions that the CHANGELOG entry lists under "Changed" (1.13.0
has some: what a page's `overlay.send` delivers, how handler errors surface
and the cursor over an interactive HUD; 1.14.0 has two: the shutdown silence
now starts when Unity announces the quit, and the recovery of a stuck cursor,
on by default, which a page can see as a `mouseleave` and a `mouseenter` about a millisecond apart; see the Changed list). Two things are not covered by "additive": a mod that implements
`IWebOverlay` itself - a test double - stops compiling on every minor that adds
a member to the interface (1.11.0 and 1.13.0 did), and a mod built against an
older library cannot gate on a change it never knew mattered, so read the
"Changed" list before raising the upper end of a dependency. Additive is
convenient, and it means presence is the wrong question. A gate body that calls a 1.6 member fails at
JIT time on a 1.3 install for exactly the same reason a missing assembly does -
the member cannot be resolved - and it fails at the moment the player presses
the key, not at startup.

```csharp
/// Named channels with request/reply arrived in 1.6.0, main-thread dispatch
/// and classified failures in 1.4.0; this gate uses all of them, so an older
/// library gets the IMGUI overlay instead.
public static readonly Version MinimumVersion = new Version(1, 6, 0);

private static Version foundVersion;

public static bool IsLoaded
{
    get
    {
        if (loaded == null)
        {
            loaded = BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(LibraryGuid, out BepInEx.PluginInfo info);
            if (loaded.Value)
                foundVersion = info.Metadata.Version;
        }
        return loaded.Value;
    }
}

/// Present and new enough - the only state in which the gate bodies may run.
public static bool IsUsable => IsLoaded && foundVersion != null && foundVersion >= MinimumVersion;
```

Log the mismatch once, at info level, and say what the player can do:
"Anvil-WebOverlay 1.3.0 is installed; this needs 1.6.0 or newer - using the
built-in window instead." Silence here reads as a bug in your mod.

Set `MinimumVersion` from the newest member you actually use:

| At least | For |
|---|---|
| 1.4.0 | `OverlayOptions.VirtualHosts`, `Failure`/`FailureMessage`, `PageLoaded`/`IsPageLoaded`, main-thread dispatch |
| 1.5.0 | `ExecuteScript(script, result)`, `VisibilityChanged` |
| 1.6.0 | `Post(channel, payload)`, `Request`/`OnRequest`, `SetShape`, `SetBounds` |
| 1.7.0 | `OnRequest` with a deferred `reply`, `IWebOverlay.Transparency`, `InjectTheme`, `FreeCursorWhileShown`, `WebOverlayPlugin.VirtualKey` / `CloseKeysFor` |
| 1.8.0 | `PostOptions.Retain` / `LatestOnly`, `OverlayOptions.Dispatch`, `PumpEvents()` |
| 1.8.5 | `FreeCursorWhileShown` on a panel shown and focused in one call - it existed from 1.7.0 but did not fire for that case, which is how a panel normally opens |
| 1.8.8 | `OverlayOptions.ClickThroughWhenUnfocused` - the member exists from 1.8.6, but 1.8.6 engaged it whenever the panel was not in front, leaving it unclickable in menus too |
| 1.9.0 | `VirtualHost.Access` / `HostAccess` |
| 1.10.0 | `ChannelsFailed`, `ChannelsAvailable`, `OverlayOptions.AllowDownloads` |
| 1.11.0 | `TryPost`, `Show(Action<VisibilityOutcome>)` / `Hide(Action<VisibilityOutcome>)`, `VisibilityOutcome` |
| 1.12.0 | `OverlayOptions.MinWidth` / `MinHeight`, the page's `overlay.beginMove()` / `beginResize(edge)`, and `SetBounds` applied when called before the window exists and kept across `Show` with `RememberBounds` off - present since 1.6.0, but before 1.12.0 such a call was dropped or undone |
| 1.13.0 | `OverlayOptions.Interactive` leaving the keyboard with the game when the HUD is clicked - the option exists from 1.2.0, but before 1.13.0 a click into an interactive HUD took the keyboard and the foreground from the game, so the player stopped moving; no new member, so a mod that relies on it gates on 1.13.0 by version (the repository was built as 1.12.1 for a while and a copy may have been handed out privately; it has this keyboard guard and none of the other 1.13.0 members and was never published, so nothing should depend on it and the gate is 1.13.0); `OverlayOptions.Interactive` showing the cursor the page asks for, CSS image cursors included - the option exists from 1.2.0, but before 1.13.0 an interactive HUD showed the arrow for them. `cursor: none` is not honoured and still shows the arrow (measured with a real mouse: the browser does not report the way back, so a hide would stay), and a fully transparent image cursor is reported by the browser like `none` and shows the arrow as well: an interactive HUD cannot hide the cursor, see `docs/API.md`; do not promise a page that it can. No new member; gate on 1.13.0 only if a page depends on it; IPv6 origins in `UserScript.Origins`, `AcceptedCertificate.Authority` and the navigation filter compared in the URL Standard's spelling on every runtime (no new member); `OverlayOptions.StartHidden` (new member: build the window and load the page, show nothing until `Show`); and `SetShape` applied when called before the window exists - present since 1.6.0, but before 1.13.0 such a call was dropped, as `SetBounds` was before 1.12.0; `IWebOverlay.SetClickThrough(bool)` (new member: let the mouse through an overlay or take it back at run time, for an interactive HUD above all) and `OverlayOptions.ClickThroughWhileGameHoldsMouse` (new member: an interactive HUD that lets the mouse through while the game holds it); before 1.13.0 neither a HUD nor a mod could do this through the library; `OverlayOptions.UserScripts` with the `UserScript` type (new members: scripts of the mod that run in every document before the page's own, optionally top frame only or limited to origins; `OverlayOptions.MaxUserScripts` and `MaxUserScriptLength` are the limits); before 1.13.0 there was no way to run code ahead of the page's scripts; `OverlayOptions.AcceptCertificates` with the `AcceptedCertificate` type and `OverlayFailure.AcceptCertificatesInvalid` (new members: let one overlay load a server whose self-signed certificate the browser refuses, by `host:port` and a SHA-256 pin; an entry that cannot be applied fails the overlay at `Create`; the browser's memory of an accepted certificate is shared by every overlay of its session, see `docs/API.md`); before 1.13.0 a mod needed a proxy for this, and needs the runtime too (`ICoreWebView2_14`), so a page that cannot work without it checks that the overlay loaded rather than only the library version; a window that is hidden or disposed handing the front to the game only if it held it - no new member; before 1.13.0 a panel pulled the game to the front on every `Hide`, held or not, and a HUD gave nothing back; gate on 1.13.0 only if a mod relied on either; the page's `window.overlay` sending plain objects and arrays as JSON text (`send`, the payload of `request` and what a responder returns), rethrowing an error a handler or responder threw so DevTools and `window.onerror` see it, and delivering to every handler of a channel even when one removes itself - no new member; before 1.13.0 an object arrived as `[object Object]`, an array comma-joined and a handler error vanished, so a page that sends JSON needs 1.13.0 (see `docs/API.md`). **Changed, not only added:** an array now arrives as JSON instead of comma-joined, a plain object with its own `toString` or `toJSON` arrives as JSON instead of the result of that `toString`, and a handler's error now reaches `window.onerror`; a page that depended on the old forms has to change |
| 1.14.0 | `OverlayOptions.RecoverStuckCursor` (new member, on by default: when the browser keeps naming a cursor image it has freed, an interactive HUD with image cursors gets the browser's pointer moved out of the page and back, so that the page's cursor shows again; a mod that wants to set it, to `false` for instance, does so from a straddle body nothing calls below 1.14.0, since the property does not exist earlier); the cursor changes of an interactive HUD - in the tests the arrow no longer stayed in place of an image cursor (with 1.13.0 it did, for seconds), the short readings without a pointer that 1.13.0 gave did not occur, and outside the game the cursor followed the page under a resting pointer; a wrong image can still show for a moment, or for seconds with the recovery switched off (see the CHANGELOG) - no new member, so a page that depends on them gates on 1.14.0. **Changed, not only added:** a mod built against an older library that only swaps the DLL gets the recovery as well, because it is on by default, and a page of its interactive HUD with image cursors can then see the pointer leave and come back: one `mouseleave` and one `mouseenter` (on the root element and on the element under the pointer), about a millisecond apart, and one `mousemove` at the same position, roughly 100 to 200 ms after a button release (where it was measured; it can also come while the pointer rests); a page that closes a menu on `mouseleave` has to tolerate that (wait a few tens of milliseconds and do nothing if a `mouseenter` came in the meantime) or the mod sets `RecoverStuckCursor = false` (see `docs/API.md`; a soft-dependent mod does that from a body that is only entered at 1.14.0 or later, as above) |
| 1.15.0 | the first version with a build for SPT 5.0; no new members |
| 1.16.0 | `InGameOverlays`, `InGameOptions`, `InGameSurface`, `IInGameOverlay` - in the build for SPT 5.0 only; the build for SPT 4.1 has no new members |

1.12.1 was never released: the repository was built under that number for a
while, with only the keyboard guard for interactive HUDs, and a copy may have
been handed out privately. That guard ships in **1.13.0**, the
table above names it there, and a mod that needs it gates on 1.13.0, not on a
1.12.1 that a player may or may not have been handed.

1.8.4 through 1.8.7 were never released; the first build a player can install
that has any of the 1.8.4-1.8.7 work is **1.8.8**. Gate on that rather than on
the version a member first appeared in - which is the second half of the rule,
and the more easily missed one:

> **A version gate answers whether a member behaves, not whether it exists.**

`ClickThroughWhenUnfocused` is the worked example. Asking only "is the property
there" would have said yes on 1.8.6 and handed the player a panel that could
not be clicked. That is also why an "apply this option if the library knows the
name" helper would not replace the comparison: the name existed two releases
before the behaviour did.

### The straddle body

When an option is newer than your floor, do not raise the floor - put that one
assignment in a body of its own that nothing calls below the version it needs:

```csharp
private static readonly Version ClickThroughSince = new Version(1, 8, 8);

// In the gate's own creation path, which is already behind IsUsable:
var options = new WebOverlay.OverlayOptions { /* things your floor has */ };
if (FoundVersion >= ClickThroughSince)
    letTheMouseThrough(options);

/// <summary>Set from a body nothing calls below 1.8.8.</summary>
[MethodImpl(MethodImplOptions.NoInlining)]
private static void letTheMouseThrough(object options)
{
    // object, NOT OverlayOptions: a parameter type is part of the SIGNATURE
    // and is resolved when something reflects over this type's methods, not
    // when the method is called. A library type there defeats the whole point
    // of the separate body. The cast lives in the body, resolved lazily.
    ((WebOverlay.OverlayOptions)options).ClickThroughWhenUnfocused = true;
}
```

Three consumers arrived at exactly these ten lines independently, and one of
them arrived at the typed-parameter version first and had it rejected by the
build check below. Two things about the shape are worth stating plainly:

- **It costs one body per version tier, not one per option.** Five options
  arriving in the same release share one body.
- **What it buys is that an older library loses one feature rather than the
  window.** Raise the floor instead when your fallback is cheap - a built-in
  overlay, say. Use the straddle body when your fallback is expensive, such as
  sending the player to an external browser.

The page-side shim comes from the installed library, not from your files, so
`overlay.on(..., { latest: true })` and `overlay.setShape` follow the same
table.

## 4. Declare the soft dependency to BepInEx

```csharp
[BepInDependency(WebOverlayGate.LibraryGuid, BepInDependency.DependencyFlags.SoftDependency)]
public class Plugin : BaseUnityPlugin
```

Without it your plugin may load first, and the library's own `Update` - which
is what pumps main-thread event dispatch - would run after yours in the frame.
With it, load order is settled and the flag keeps the dependency optional.

## 5. Check it at build time

The rules above are mechanical, so let the build enforce them rather than a
reviewer. `tools/Audit-SoftDependency.ps1` in this repository is that check: a
Mono.Cecil pass over your compiled plugin that fails the build on **any field,
base type, interface, generic argument, return type or parameter that names a
type from `Anvil-WebOverlay`** - method bodies may, and only inside the gate
class - and on any gate body that touches the library without being
`NoInlining`, since an inlined body carries its references into a caller that
is not the gate.

```xml
<Target Name="AuditSoftDependency" AfterTargets="Build">
  <Exec Command="pwsh -NoProfile -ExecutionPolicy Bypass -File &quot;$(WebOverlayRepo)/tools/Audit-SoftDependency.ps1&quot; -AssemblyPath &quot;$(TargetPath)&quot; -GateType YourMod.UI.WebOverlayGate" />
</Target>
```

The command uses `pwsh` (PowerShell 7). Without `-CecilPath` the script looks
for `BepInEx/core/Mono.Cecil.dll` in the folders above itself. A repository
outside an SPT folder, and a 5.0 project built from packages alone, pass it:
add `-CecilPath &quot;$(NuGetPackageRoot)mono.cecil/0.11.6/lib/netstandard2.0/Mono.Cecil.dll&quot;`
inside the `Command` attribute (0.11.6 is the version a restore of this
repository's 5.0 projects brings in).

Every violation it finds is a real one; there are no acceptable exceptions,
which is what makes it worth automating. It caught the typed parameter in the
straddle body above, in this library's own consumer, after review had passed
it.

## While you are here: two related traps

- `Ready` and `Failed` are **latched**. Subscribing after the fact still fires
  them - possibly during the `+=` itself, on the overlay thread. Set your state
  before subscribing, and never let a handler read a field you assign further
  down the method. The opposite trap comes with the other dispatch modes: with
  `EventDispatch.MainThread` a late latched fire waits for the library's next
  frame, and with `EventDispatch.Manual` for your own next `PumpEvents()`. So a
  gate must not decide "the overlay failed, use the fallback" on the frame it
  subscribed - it has not been told yet.
- A failed overlay must not swallow the hotkey for the rest of the session.
  Latch `Failed` into a flag your gate checks first, and fall back from then on.

## SPT 5.0 (BepInEx 6, IL2CPP, .NET 10)

Copy [`examples/spt50/WebOverlayGate.cs`](../examples/spt50/WebOverlayGate.cs)
instead of the 4.1 template. One gate class, `NoInlining` bodies behind the
check, no library type in a field, base type, interface or signature, a minimum
version, the straddle body and the build check all apply as above. What follows
is only what differs. The gate as a whole has not been run in the game on
SPT 5.0; the template was compiled against the 5.0 build of the library.

Call the gate's `Shutdown` from the `OnDestroy` of your driver component.
Nothing in BepInEx 6.0.0-be.94 was found to call `BasePlugin.Unload` (read from
the package, not tried in the game), so an override of it is not the place.

### Asking whether the library is loaded

The chainloader is `IL2CPPChainloader` in `BepInEx.Unity.IL2CPP`, and the
version is a `SemanticVersioning.Version`, not a `System.Version`:

```csharp
if (IL2CPPChainloader.Instance.Plugins.TryGetValue(LibraryGuid, out BepInEx.PluginInfo info))
{
    var v = info.Metadata.Version;
    foundVersion = new Version(v.Major, v.Minor, v.Patch);
}
```

In the chainloader of BepInEx 6.0.0-be.94 (read from the package, not tried in
the game) a plugin is entered in `Plugins` just before its `Load` runs, and is
taken out again if that `Load` throws. So ask only after the library has had its
turn: declare the soft dependency, or a cached "not loaded" may only mean "not
loaded yet".

### The dependency attribute

`BepInDependency` has two constructors, `(guid, flags)` and `(guid, version)`:

```csharp
// Optional. What a gated mod declares.
[BepInDependency(WebOverlayGate.LibraryGuid, BepInDependency.DependencyFlags.SoftDependency)]

// Required, this version or newer. For a mod that does not work without it.
[BepInDependency("com.anvil.weboverlay", ">=1.15.0")]

// Exactly 1.15.0, nothing newer. Rarely what you mean.
[BepInDependency("com.anvil.weboverlay", "1.15.0")]
```

The version is a range. A plain version means exactly that version, where
BepInEx 5 read it as a minimum; write `">=1.15.0"` for a minimum. A dependency
with a version is always a hard one: there is no constructor that takes both a
version and the soft flag. An optional dependency therefore declares no version,
and the gate compares it (rule 3). 1.15.0 is the first version of the library
with a build for SPT 5.0.

### What a missing assembly does on .NET 10

Do not carry the Mono explanation over. This was measured at a desk, with a
console program on .NET 10.0.14 and a second assembly deleted from its output
folder, not in the game. It gave the same results with tiered compilation on and
off.

| The reference | What was seen |
|---|---|
| used in the method that has the `try`/`catch` | `FileNotFoundException` in the **caller**; the body was not entered, so its `catch` did not see it |
| used in the same method behind an `if` that is false | the same: the `if` never ran |
| used in a separate method | `FileNotFoundException`, caught by a `try`/`catch` in the method that called it |
| field of a class or interface type | constructing the class and `Assembly.GetTypes()` worked; reading the field's type by reflection threw |
| field of an enum or struct type | the class that declares it could not be constructed or loaded; `GetTypes()` threw `ReflectionTypeLoadException` |
| base type or implemented interface | the same as an enum or struct field |
| parameter in a signature | calling another method of the class worked; reading that method's parameters by reflection threw |

What follows for a gate:

- A `try`/`catch` around the library call in the same method does nothing, and
  neither does a check in the same method. The check goes in one method and the
  library types in another.
- In this test the exception also arrived in the caller of the separate method
  when that method had no attribute or `AggressiveInlining`. That is one
  runtime's behaviour, not a promise: keep `NoInlining`, which the build check
  asks for.
- A field of a library enum (`OverlayFailure`, `EventDispatch`,
  `VisibilityOutcome` and the like) or of `OverlayRegion` is worse than a field
  holding a handle: it stops your own class from loading. Store an `int`, a
  `string` or an `object`.
- A method that is called without the check, such as your shutdown, must not
  name a library type in its body. Test a field and call a second method, as
  `Shutdown` in the template does.

A library that is installed but older behaved the same way in the same test: a
method that referred to a method, property or type the older assembly did not
have threw `MissingMethodException` (method, property) or `TypeLoadException`
(type) in its caller, without its body being entered, even with the reference
behind a false `if`. The straddle body is what avoids that; an `if` around the
assignment in the same method is not.

### In-game overlays behind the gate

`InGameOverlays`, `InGameOptions`, `InGameSurface` and `IInGameOverlay` arrived
in 1.16.0, in the 5.0 build only. An older library has none of them, so what is
said above about a missing type holds for all four at once:

- Every line that names one of them goes into a body of its own, marked
  `NoInlining`, that the caller reaches only after
  `FoundVersion >= new Version(1, 16, 0)`. An `if` inside the same body is not
  enough.
- That body hands the overlay back as `object`, like the gate's other bodies;
  an `IInGameOverlay` is an `IWebOverlay`, so the rest of the gate works with
  it as it is.
- No field, parameter or return type of yours is one of the four types.
- With an older library, fall back to a window overlay or do without.

With a hard dependency none of this is needed:
`[BepInDependency("com.anvil.weboverlay", ">=1.16.0")]`. The gate with in-game
overlays was not run in the game; the rules follow from the test above.

To add an in-game panel to the gate of
[`examples/spt50/WebOverlayGate.cs`](../examples/spt50/WebOverlayGate.cs), keep
its minimum version of 1.15.0 for the window path. Add this to the class:

<!-- migration50-gate-members:begin -->
```csharp
// Set when an in-game panel failed: windows from then on.
private static bool windowOnly;

[System.Runtime.CompilerServices.MethodImpl(
    System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
private static object TryInGame()
{
    if (!WebOverlay.InGameOverlays.IsAvailable)
        return null;
    return WebOverlay.InGameOverlays.Create("Your panel", new WebOverlay.OverlayOptions
    {
        Width = 720,
        Height = 460,
        CloseKeys = new[] { 0x1B, WebOverlay.WebOverlayPlugin.VirtualKey(UnityEngine.KeyCode.F9) },
    });
}
```
<!-- migration50-gate-members:end -->

and in `toggleCore`, after the branch that reuses the handle, put this in place
of the statement that creates the window:

<!-- migration50-gate-create:begin -->
```csharp
if (!windowOnly && FoundVersion >= new Version(1, 16, 0))
{
    handle = TryInGame() as WebOverlay.IWebOverlay;
    if (handle != null)
        handle.Failed += () => windowOnly = true;
}
if (handle == null)
{
    if (!WebOverlay.WebOverlayPlugin.IsDisplayModeSupported)
    {
        logWarning("a window cannot be shown in exclusive fullscreen; using the fallback.");
        return false;
    }
    handle = WebOverlay.WebOverlays.Create("Your panel", new WebOverlay.OverlayOptions
    {
        Width = 720,
        Height = 460,
        FreeCursorWhileShown = true,
        ClickThroughWhenUnfocused = true,
        DispatchOnMainThread = true,
        CloseKeys = new[] { 0x1B, WebOverlay.WebOverlayPlugin.VirtualKey(UnityEngine.KeyCode.F9) },
    });
}
```
<!-- migration50-gate-create:end -->

The rest of the method stays. After a failed in-game panel the next press opens
a window. A page that exchanges messages also needs `ChannelsFailed`. Keep the
new types out of fields, signatures and captured locals.

### Also different on 5.0

- Keep `DispatchOnMainThread = true` (or `Dispatch = EventDispatch.MainThread`
  or `Manual`). With the default, events arrive on the library's thread, which
  is not attached to the game's runtime: a handler there must not touch game or
  Unity objects (see [API.md](API.md)). That is about window overlays; an
  in-game overlay's events arrive on the game's main thread unless it asks for
  `Manual`.
- A window overlay has a browser profile apart from the game's; an in-game
  overlay shares the game's, with the shop (see
  [API.md](API.md#differences-to-a-window-overlay)).
- `Log.LogWarning` replaces `Logger.LogWarning`; hand the gate
  `line => Log.LogWarning(line)`.
- Reference `Anvil-WebOverlay.dll` with `<Private>false</Private>`, so that your
  build output, and your zip, carry no copy of the library.
- The library is marked as Windows only, so a `net10.0` project gets CA1416
  warnings for the gate. `[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]`
  in your plugin is one way to answer them.
