// A window the player opens on a hotkey. Copy this
// file, rename the GUID and the class, replace the HTML, and you have a
// working panel with raid-suitable options.
//
// This is the SPT 5.0 (BepInEx 6) version; the SPT 4.1 one is one folder up.
// tools/Check-Quickstart.ps1 -Spt50 compiles it against the built library.

using System;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using UnityEngine;
using WebOverlay;

[BepInPlugin("com.you.yourpanel", "You-YourPanel", "1.0.0")]
// A hard minimum version, not a bare GUID: a member your code uses fails at
// JIT time long after BepInEx would have called a bare dependency satisfied.
[BepInDependency("com.anvil.weboverlay", ">=1.15.0")]
public class PanelPlugin : BasePlugin
{
    private IWebOverlay overlay;

    // The plugin class is a plain object here: Unity sends it no messages, so
    // a component of its own (at the end of this file) hands them on.
    public override void Load()
    {
        PanelDriver.Owner = this;
        AddComponent<PanelDriver>();
    }

    internal void DriverUpdate()
    {
        // Poll the key yourself. For a configurable hotkey do as the demo
        // plugin does (its isPressed helper) rather than ask
        // KeyboardShortcut.IsDown, which a key held for walking can block.
        if (Input.GetKeyDown(KeyCode.F9))
            Toggle();
    }

    private void Toggle()
    {
        if (overlay != null)
        {
            // The overlay's own Toggle, not a bool of yours: Escape, the
            // close key and the title bar's close button all hide the panel
            // without asking this plugin, and a flag of your own would then
            // turn the next F9 into a press that does nothing. If you must
            // keep one, update it from VisibilityChanged.
            overlay.Toggle();
            return;
        }

        overlay = WebOverlays.Create("My panel - F9 or Escape closes", new OverlayOptions
        {
            // A size of your own, always. The default is 80% of the picture,
            // centred - which sits exactly on the point the game reads mouse
            // movement from while the player turns.
            Width = 720,
            Height = 460,

            // A framed window takes the foreground while the game keeps the
            // mouse captured; without this the player cannot point at it.
            FreeCursorWhileShown = true,

            // And the mirror image: while the GAME is in front, the mouse
            // must reach it even where the panel overlaps. Only matters for a
            // window that can sit over the middle of the screen in a raid.
            ClickThroughWhenUnfocused = true,

            // Events arrive on the game's main thread, so handlers may touch
            // game and Unity objects. Without this they arrive on the
            // library's own thread, which is not attached to the game's
            // runtime: a handler there must not touch such objects.
            DispatchOnMainThread = true,

            // A focused panel holds the keyboard, so Update above never sees
            // F9 while the panel is open - the key that opened it has to be a
            // close key as well, or the player is left with Escape. Prefer a
            // key that types no character: a plain letter or digit goes to
            // the page as typing and closes nothing. For a hotkey from your
            // config, WebOverlayPlugin.CloseKeysFor(shortcut) builds this.
            CloseKeys = new[] { 0x1B, WebOverlayPlugin.VirtualKey(KeyCode.F9) },
        });
        if (overlay == null)
        {
            Log.LogWarning("overlays are unavailable (is the WebView2 runtime installed?)");
            return;
        }

        // Capture the handle: Failed can outlive a field reassignment.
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
    }

    internal void DriverDestroy()
    {
        overlay?.Dispose();
    }
}

// Rename it together with the plugin. The constructor taking an IntPtr is how
// the game's side builds the component, so nothing else can be passed in; the
// plugin is held in a static.
internal sealed class PanelDriver : MonoBehaviour
{
    internal static PanelPlugin Owner;

    public PanelDriver(IntPtr pointer) : base(pointer)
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
