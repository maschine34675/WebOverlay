// A panel the game draws itself, opened on a hotkey, with a window as the
// fallback. Copy this file, rename the GUID and the classes, replace the HTML.
//
// In-game overlays are SPT 5.0 (BepInEx 6) only, so there is no 4.1 version
// of this one. tools/Check-Quickstart.ps1 -Spt50 compiles it against the
// built library.
//
// The page calls are the same as for a window, but not every window option or
// member does something here. docs/API.md, section "In-game overlays on
// SPT 5.0", has the differences; read it before you add to this file. Two
// that matter early: there is no frame or title bar, and VirtualHosts make an
// in-game overlay fail.

using System;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using UnityEngine;
using WebOverlay;

[BepInPlugin("com.you.youringame", "You-YourInGame", "1.0.0")]
// 1.16.0 is where InGameOverlays arrived. ">=" is needed: BepInEx 6 reads a
// bare version as exactly that one.
[BepInDependency("com.anvil.weboverlay", ">=1.16.0")]
public class InGamePlugin : BasePlugin
{
    private const KeyCode Hotkey = KeyCode.F7;

    // The page talks to the mod on channel "ask" and listens on "answer".
    private const string Page =
        "<!doctype html><html><body style='margin:0;padding:24px;"
        + "background:#10110d;color:#d0cdbd;font:16px sans-serif'>"
        + "<h2>My panel</h2><button id='ask'>Ask the mod</button><p id='out'></p>"
        + "<script>"
        + "document.getElementById('ask').onclick = function () { overlay.send('ask', 'time'); };"
        + "overlay.on('answer', function (text) { document.getElementById('out').textContent = text; });"
        + "</script></body></html>";

    // The in-game panel or the window: both are an IWebOverlay.
    private IWebOverlay overlay;

    // Set when the in-game panel failed: windows from then on.
    private bool windowOnly;

    // Set when the window failed for good as well: nothing is left to try.
    private bool noOverlay;

    // The plugin class is a plain object here: Unity sends it no messages, so
    // a component of its own (at the end of this file) hands them on.
    public override void Load()
    {
        InGameDriver.Owner = this;
        AddComponent<InGameDriver>();
    }

    internal void DriverUpdate()
    {
        // With an in-game panel the game keeps the keyboard focus, so this
        // sees the hotkey while the panel is open, too. For a configurable
        // hotkey see the note in PanelPlugin.cs.
        if (Input.GetKeyDown(Hotkey))
            Toggle();
    }

    private void Toggle()
    {
        if (overlay != null)
            overlay.Toggle();
        else if (noOverlay)
            ReportNoOverlay("neither the in-game panel nor the window works in this session");
        else if (windowOnly || !OpenInGame())
            OpenWindow();
    }

    // One set of options for both. An in-game overlay accepts the window-only
    // ones (the last two) and ignores them.
    private static OverlayOptions PanelOptions() => new OverlayOptions
    {
        // In pixels, centred on the game's picture.
        Width = 720,
        Height = 460,

        // The hotkey may be a close key although Update sees it as well: the
        // library closes the panel and ignores a Toggle made in that same
        // frame, so one press closes and the next opens. The window needs it
        // anyway: a focused window holds the keyboard and Update sees nothing.
        // Do not take a letter or digit as the hotkey: Update sees it while
        // the player types into the page and would close the panel, and as a
        // close key it works only with Ctrl or Alt held.
        CloseKeys = new[] { 0x1B, WebOverlayPlugin.VirtualKey(Hotkey) },

        // Handlers may touch Unity objects. In-game events arrive on the main
        // thread unless you ask for Manual; a window needs this line.
        DispatchOnMainThread = true,

        FreeCursorWhileShown = true,
        ClickThroughWhenUnfocused = true,
    };

    // False: there is no in-game panel to be had, use a window.
    private bool OpenInGame()
    {
        // False, for one, when the game's browser is not there. Asking does
        // not start the browser.
        if (!InGameOverlays.IsAvailable)
            return false;

        // No InGameOptions passed, which means these defaults:
        //   Surface = InGameSurface.Screen  the library draws the panel
        //   TakeInputWhenShown = true       see below
        //   Order = 0                       a higher number is drawn on top
        // TakeInputWhenShown: a panel that is shown takes keyboard and mouse
        // (the game's controls are held back, the cursor is free) and gives
        // them back when it is hidden. With false you call SetInput yourself.
        var panel = InGameOverlays.Create("My panel", PanelOptions());
        if (panel == null)
            return false;

        // What the player last wanted, so that a panel which fails after the
        // player closed it does not pop up a window. A close made before the
        // panel was ready raises no event, so in that one case the window
        // still opens. The hide that a failure itself causes comes with
        // FailureMessage already set.
        bool wanted = true;
        panel.VisibilityChanged += visible =>
        {
            if (panel.FailureMessage == null)
                wanted = visible;
        };

        // The handlers hold "panel", not the field, which may have moved on.
        // Both may call this; only the first finds the panel still in use.
        Action fallBack = () =>
        {
            panel.Dispose();
            windowOnly = true;
            if (!ReferenceEquals(overlay, panel))
                return;
            overlay = null;
            if (wanted)
                OpenWindow();
        };
        panel.Failed += () =>
        {
            Log.LogWarning("in-game panel failed (" + panel.Failure + "): " + panel.FailureMessage);
            fallBack();
        };
        // Without channels there is no window.overlay, which this page needs.
        panel.ChannelsFailed += () =>
        {
            Log.LogWarning("in-game panel has no page channels");
            fallBack();
        };

        Use(panel);
        return true;
    }

    private void OpenWindow()
    {
        // A window cannot be shown in exclusive fullscreen, and a handle
        // would only stay hidden. Not latched: the player may change the mode.
        if (!WebOverlayPlugin.IsDisplayModeSupported)
        {
            ReportNoOverlay("a window cannot be shown in exclusive fullscreen");
            return;
        }

        // The title shows in the window's title bar.
        var window = WebOverlays.Create("My panel - F7 or Escape closes", PanelOptions());
        if (window == null)
        {
            ReportNoOverlay("overlays are unavailable (is the WebView2 runtime installed?)");
            return;
        }

        // The last step: both handlers may call it, only the first finds the
        // window still in use.
        Action giveUp = () =>
        {
            window.Dispose();
            if (!ReferenceEquals(overlay, window))
                return;
            overlay = null;
            noOverlay = true;
            ReportNoOverlay("the window does not work either");
        };
        window.Failed += () =>
        {
            Log.LogWarning("window failed (" + window.Failure + "): " + window.FailureMessage);
            giveUp();
        };
        window.ChannelsFailed += () =>
        {
            Log.LogWarning("window has no page channels");
            giveUp();
        };

        Use(window);
    }

    // The one place that says no overlay can be had. Put your mod's own
    // interface here if it has one.
    private void ReportNoOverlay(string why)
    {
        Log.LogWarning("My panel cannot be shown: " + why + ".");
    }

    // The same page and the same channels, whichever it is.
    private void Use(IWebOverlay created)
    {
        overlay = created;
        created.ChannelMessage += (channel, payload) =>
        {
            if (channel == "ask")
                created.Post("answer", "seconds since the game started: " + (int)Time.realtimeSinceStartup);
        };
        created.LoadHtml(Page);
    }

    internal void DriverDestroy()
    {
        overlay?.Dispose();
    }
}

// Rename it together with the plugin. The constructor taking an IntPtr is how
// the game's side builds the component, so nothing else can be passed in; the
// plugin is held in a static.
internal sealed class InGameDriver : MonoBehaviour
{
    internal static InGamePlugin Owner;

    public InGameDriver(IntPtr pointer) : base(pointer)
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

// The two other shapes, as outlines. Nothing above uses this class: take what
// you need into your plugin and delete the rest. It is here as code, not as a
// comment, so that it is compiled with the file.
internal sealed class InGameShapes
{
    private IInGameOverlay hud;
    private IInGameOverlay page;
    private Material material;
    private Renderer dressed;
    private Material original;

    // A HUD is Transparent: it covers the whole picture and never takes input.
    // Show and hide it yourself; HudPlugin.cs says where a HUD should not be.
    public void OpenHud()
    {
        if (hud != null)
            return;
        var created = InGameOverlays.Create("My HUD", new OverlayOptions { Transparent = true });
        if (created == null)
            return;
        // A failed overlay stays failed: dispose it, and create a new one
        // when you want to try again.
        created.Failed += () =>
        {
            created.Dispose();
            if (ReferenceEquals(hud, created))
                hud = null;
        };
        // The page leaves its background unpainted, as in a window HUD.
        created.LoadHtml("<body style='margin:0;background:transparent;color:#fff'>my HUD</body>");
        hud = created;
    }

    // Detached: the library draws nothing. You put the picture on an object of
    // yours and tell the page where the pointer is. A window cannot stand in
    // here, so there is no fallback; dispose on Failed.
    public void OpenOnObject(Renderer target)
    {
        if (page != null)
            return;
        page = InGameOverlays.Create("My screen",
            new OverlayOptions { Width = 1280, Height = 720 },
            new InGameOptions { Surface = InGameSurface.Detached });
        if (page == null)
            return;

        // CreateMaterial and Texture: main thread only, null before Ready. A
        // replaced texture needs a new material.
        page.Ready += () => Dress(target);
        page.TextureChanged += () => Dress(target);
        page.Failed += ClosePage;
        page.LoadHtml("<body style='background:#10110d;color:#d0cdbd'><input placeholder='type here'></body>");
    }

    private void Dress(Renderer target)
    {
        // The object may be gone by the time the overlay is ready. Asked first,
        // so that no material is made for nothing.
        if (page == null || target == null)
            return;
        Material next = page.CreateMaterial();
        if (next == null)
            return;
        // The object's own material, noted once: ClosePage gives it back.
        if (dressed == null)
        {
            dressed = target;
            original = target.sharedMaterial;
        }
        target.sharedMaterial = next;
        // The material is yours: destroy the one it replaces.
        if (material != null)
            UnityEngine.Object.Destroy(material);
        material = next;
    }

    // x and y run from 0 to 1 over the page, origin top left. The texture
    // coordinate of a ray hit on a Quad counts from the bottom: pass 1 - v.
    // Call Move while the pointer is over your object, Down and Up on a click.
    // Hitting the object is the mod's own job: cast the ray against your
    // object's own collider (a scene-wide cast can hit something else first),
    // then call these. If input is lost while a button is down, send Up.
    // A panel drawn over your object gets the same click: start no press (and
    // send no wheel) while InGameOverlays.PanelCovers(Input.mousePosition).
    public void Move(float x, float y) => page?.PointerMove(x, y);

    public void Down(float x, float y) => page?.PointerDown(x, y, 0);

    public void Up(float x, float y) => page?.PointerUp(x, y, 0);

    // A detached overlay takes input only when you say so. While it has it,
    // typing goes to the page, the game's controls are held back, clicks do
    // not reach the game's interface (see IInGameOverlay.SetInput if yours has
    // to stay clickable), and a close key (Escape unless CloseKeys says
    // otherwise) gives the input back.
    public void SetInput(bool on) => page?.SetInput(on);

    // From your driver's OnDestroy.
    public void Close()
    {
        hud?.Dispose();
        hud = null;
        ClosePage();
    }

    private void ClosePage()
    {
        page?.Dispose();
        page = null;
        // Give the object its own material back, unless something else has
        // dressed it since.
        if (dressed != null && material != null && dressed.sharedMaterial == material)
            dressed.sharedMaterial = original;
        dressed = null;
        original = null;
        if (material != null)
            UnityEngine.Object.Destroy(material);
        material = null;
    }
}
