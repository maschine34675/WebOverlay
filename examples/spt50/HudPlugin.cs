// A transparent, click-through HUD. The page paints,
// the game stays fully playable underneath. Copy, rename, replace the HTML.
//
// This is the SPT 5.0 (BepInEx 6) version; the SPT 4.1 one is one folder up.
// tools/Check-Quickstart.ps1 -Spt50 compiles it against the built library.

using System;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using UnityEngine;
using WebOverlay;

[BepInPlugin("com.you.yourhud", "You-YourHud", "1.0.0")]
[BepInDependency("com.anvil.weboverlay", ">=1.15.0")]
public class HudPlugin : BasePlugin
{
    private IWebOverlay hud;

    // The plugin class is a plain object here: Unity sends it no messages, so
    // a component of its own (at the end of this file) hands them on.
    public override void Load()
    {
        HudDriver.Owner = this;
        AddComponent<HudDriver>();
    }

    internal void DriverUpdate()
    {
        if (Input.GetKeyDown(KeyCode.F11))
            Toggle();

        // A HUD floats over EVERYTHING the game shows - the inventory, the
        // map, the death sequence, and the hideout, which on SPT 4.1 looks
        // exactly like a raid to every obvious test (a GameWorld exists, the game says
        // Started, a player is IsYourPlayer). A HUD that should only exist in
        // combat has to decide that itself, roughly:
        //
        //   bool inBattle = EftScreenManager.Instance.CheckCurrentScreen(
        //           EEftScreenType.BattleUI)
        //       && gameWorld.TryCast<HideoutGameWorld>() == null;
        //   if (!inBattle) hud.Hide();
        //
        // checked on a timer or a screen event - not every frame. TryCast asks
        // the game's runtime for the type of the object itself, so it does not
        // depend on which wrapper type the interop handed out. This sketch
        // was not run on SPT 5.0.
    }

    private void Toggle()
    {
        if (hud != null)
        {
            hud.Toggle();
            return;
        }

        hud = WebOverlays.Create("My HUD", new OverlayOptions
        {
            // Transparent: unpainted pixels show the game, the window never
            // takes focus or mouse, and it covers the whole game picture -
            // the PAGE decides where on it something appears. Without
            // Interactive it needs none of the cursor options a panel needs.
            Transparent = true,

            // Handlers may touch Unity objects - see PanelPlugin.cs.
            DispatchOnMainThread = true,
        });
        if (hud == null)
        {
            Log.LogWarning("overlays are unavailable (is the WebView2 runtime installed?)");
            return;
        }

        var created = hud;
        created.Failed += () =>
        {
            // CompositionUnavailable here means this machine cannot do the
            // glass HUD; a solid panel would still work.
            Log.LogWarning("HUD failed (" + created.Failure + "): " + created.FailureMessage);
            created.Dispose();
            if (ReferenceEquals(hud, created))
                hud = null;
        };

        created.LoadHtml("<!doctype html><html><body style='margin:0;background:transparent'>"
            + "<div style='position:absolute;top:24px;right:24px;padding:8px 14px;"
            + "background:rgba(16,17,13,.74);color:#d0cdbd;font:14px sans-serif;"
            + "border:1px solid rgba(194,173,109,.35);border-radius:8px'>my HUD</div>"
            + "</body></html>");
    }

    internal void DriverDestroy()
    {
        hud?.Dispose();
    }
}

// Rename it together with the plugin. The constructor taking an IntPtr is how
// the game's side builds the component, so nothing else can be passed in; the
// plugin is held in a static.
internal sealed class HudDriver : MonoBehaviour
{
    internal static HudPlugin Owner;

    public HudDriver(IntPtr pointer) : base(pointer)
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
