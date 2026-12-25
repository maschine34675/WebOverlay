using System;
using System.Globalization;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP.Configuration;
using UnityEngine;
using WebOverlay;

namespace WebOverlay.Demo
{
    /// <summary>
    /// SPT 5.0 only: the in-game half of the demo. The overlays in
    /// DemoPlugin.cs are windows over the game; the three here are drawn by
    /// the game itself, with the browser the game ships, so they also show in
    /// exclusive fullscreen.
    ///
    /// F6 toggles a panel that takes keyboard and mouse while it is shown, F5
    /// a HUD that never takes input, and F3 puts a page on an object in the
    /// world, a good metre in front of the camera.
    ///
    /// In-game events arrive on the game's main thread, so the handlers here
    /// touch Unity objects directly. The window overlays in DemoPlugin.cs
    /// queue instead, because their events come from the library's thread.
    /// </summary>
    public partial class DemoPlugin
    {
        // The world screen: 80 cm wide in the page's own 16:10.
        private const int ScreenPageWidth = 1024;
        private const int ScreenPageHeight = 640;
        private const float ScreenWidth = 0.8f;
        private const float ScreenDistance = 1.2f;

        private ConfigEntry<KeyboardShortcut> inGamePanelKey;
        private ConfigEntry<KeyboardShortcut> inGameHudKey;
        private ConfigEntry<KeyboardShortcut> inGameScreenKey;
        private IInGameOverlay inGamePanel;
        private IInGameOverlay inGameHud;
        private IInGameOverlay inGameScreen;
        private GameObject screenObject;
        private Material screenMaterial;
        private float nextInGamePush;

        private void bindInGame()
        {
            inGamePanelKey = this.Config.Bind("Demo", "Toggle in-game panel", new KeyboardShortcut(KeyCode.F6),
                "Shows the in-game panel demo: a page the game draws itself, also in exclusive fullscreen. " +
                "It takes keyboard and mouse while it is shown.");
            inGameHudKey = this.Config.Bind("Demo", "Toggle in-game HUD", new KeyboardShortcut(KeyCode.F5),
                "Shows the in-game HUD demo: drawn by the game over its own picture, never takes input.");
            inGameScreenKey = this.Config.Bind("Demo", "Toggle in-game screen", new KeyboardShortcut(KeyCode.F3),
                "Puts a page on an object in the world, in front of the camera. Display only.");
        }

        private void updateInGame()
        {
            if (isPressed(inGamePanelKey.Value))
                toggleInGamePanel();
            if (isPressed(inGameHudKey.Value))
                toggleInGameHud();
            if (isPressed(inGameScreenKey.Value))
                toggleInGameScreen();

            // A scene change destroys the object the screen was put on; the
            // page has nowhere to show then.
            if (inGameScreen != null && screenObject == null)
            {
                this.Logger.LogInfo("The in-game screen's object went with its scene; the screen is closed.");
                closeInGameScreen();
            }

            pushInGameValues();
        }

        /// <summary>
        /// False, with a line in the log, when the game cannot draw a page.
        /// Asking does not start the game's browser.
        /// </summary>
        private bool inGameAvailable()
        {
            if (InGameOverlays.IsAvailable)
                return true;
            this.Logger.LogWarning("In-game overlays are unavailable in this game; the demo's window overlays still work.");
            return false;
        }

        private void toggleInGamePanel()
        {
            if (inGamePanel != null)
            {
                inGamePanel.Toggle();
                return;
            }
            if (!inGameAvailable())
                return;

            // No InGameOptions: a panel on the game's picture that takes
            // keyboard and mouse when it is shown and gives them back when it
            // is hidden. The game keeps the keyboard focus, so Update still
            // sees the hotkey while the panel is open; as a close key it also
            // closes the panel, and the library ignores the Toggle that the
            // same key press causes here.
            IInGameOverlay created = InGameOverlays.Create("WebOverlay in-game panel demo", new OverlayOptions
            {
                Width = 720,
                Height = 460,
                CloseKeys = WebOverlayPlugin.CloseKeysFor(inGamePanelKey.Value),
            });
            if (created == null)
            {
                this.Logger.LogWarning("The in-game panel could not be created.");
                return;
            }

            created.ChannelMessage += (channel, payload) =>
                this.Logger.LogInfo("The in-game panel said on '" + channel + "': " + payload);
            // On the main thread, so Time is fine here.
            created.OnRequest("fps", _ => framesPerSecond());
            created.InputChanged += has =>
                this.Logger.LogDebug("The in-game panel " + (has ? "took" : "gave back") + " keyboard and mouse.");
            // A failed overlay stays failed: drop it, the next press tries again.
            created.Failed += () =>
            {
                this.Logger.LogWarning("The in-game panel failed (" + created.Failure + "): " + created.FailureMessage);
                created.Dispose();
                if (ReferenceEquals(inGamePanel, created))
                    inGamePanel = null;
            };
            // Without channels the page has no window.overlay, and this page
            // is built on it: better no panel than one that holds keyboard and
            // mouse and answers nothing.
            created.ChannelsFailed += () =>
            {
                this.Logger.LogWarning("The in-game panel has no page channels and is closed.");
                created.Dispose();
                if (ReferenceEquals(inGamePanel, created))
                    inGamePanel = null;
            };
            created.LoadHtml(InGamePanelPage);
            inGamePanel = created;
        }

        private void toggleInGameHud()
        {
            if (inGameHud != null)
            {
                inGameHud.Toggle();
                return;
            }
            if (!inGameAvailable())
                return;

            // Transparent on the game's picture is a HUD: it covers the whole
            // picture and never takes input.
            IInGameOverlay created = InGameOverlays.Create("WebOverlay in-game HUD demo", new OverlayOptions
            {
                Transparent = true,
            });
            if (created == null)
            {
                this.Logger.LogWarning("The in-game HUD could not be created.");
                return;
            }

            created.Failed += () =>
            {
                this.Logger.LogWarning("The in-game HUD failed (" + created.Failure + "): " + created.FailureMessage);
                created.Dispose();
                if (ReferenceEquals(inGameHud, created))
                    inGameHud = null;
            };
            // It takes no input, so it may stay; it only shows no values.
            created.ChannelsFailed += () =>
                this.Logger.LogWarning("The in-game HUD has no page channels, so it shows no values.");
            created.LoadHtml(InGameHudPage);
            inGameHud = created;
        }

        private void toggleInGameScreen()
        {
            if (inGameScreen != null)
            {
                closeInGameScreen();
                this.Logger.LogInfo("The in-game screen is removed.");
                return;
            }
            Camera gameCamera = Camera.main;
            if (gameCamera == null)
            {
                this.Logger.LogInfo("There is no main camera right now; the in-game screen needs one to be placed.");
                return;
            }
            if (!inGameAvailable())
                return;

            // Detached: the library draws nothing. The page arrives as a
            // texture, and the mod puts it on an object of its own.
            IInGameOverlay created = InGameOverlays.Create("WebOverlay in-game screen demo",
                new OverlayOptions { Width = ScreenPageWidth, Height = ScreenPageHeight },
                new InGameOptions { Surface = InGameSurface.Detached });
            if (created == null)
            {
                this.Logger.LogWarning("The in-game screen could not be created.");
                return;
            }

            screenObject = placeScreen(gameCamera.transform);
            inGameScreen = created;
            // Nothing else says that it is there: it may stand behind a wall
            // or a menu of the game.
            this.Logger.LogInfo("The in-game screen stands " + ScreenDistance.ToString(CultureInfo.InvariantCulture)
                + " m in front of the camera; the same key removes it.");

            // The texture is there from Ready on, and a change of size can
            // replace it; either way the object needs a new material.
            created.Ready += () => dressScreen(created);
            created.TextureChanged += () => dressScreen(created);
            created.Failed += () =>
            {
                this.Logger.LogWarning("The in-game screen failed (" + created.Failure + "): " + created.FailureMessage);
                if (ReferenceEquals(inGameScreen, created))
                    closeInGameScreen();
                else
                    created.Dispose();
            };
            created.ChannelsFailed += () =>
                this.Logger.LogWarning("The in-game screen has no page channels, so it shows no values.");
            created.LoadHtml(InGameScreenPage);
        }

        /// <summary>
        /// A plain quad in the middle of the view, facing the camera from
        /// where the player looked when the key was pressed. It stays there:
        /// walk around it.
        /// </summary>
        private static GameObject placeScreen(Transform view)
        {
            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.name = "WebOverlayDemoScreen";
            // It must not push the player or catch the game's rays.
            Collider collider = quad.GetComponent<Collider>();
            if (collider != null)
                UnityEngine.Object.Destroy(collider);
            // Shown once it has the page's material.
            quad.GetComponent<Renderer>().enabled = false;

            // Along the view, so that it is in the picture wherever the camera
            // looks: one that looks down from above, as over the hideout,
            // would not see a screen at its own height.
            Vector3 forward = view.forward;
            Vector3 level = new Vector3(forward.x, 0f, forward.z);
            Transform place = quad.transform;
            place.position = view.position + forward * ScreenDistance;
            // A quad is seen from its local -Z, which is where the camera is.
            // Upright while the camera looks roughly ahead, as a screen stands
            // in a room; turned to the camera when it looks steeply up or down.
            place.rotation = Mathf.Abs(forward.y) < 0.5f
                ? Quaternion.LookRotation(level.normalized, Vector3.up)
                : Quaternion.LookRotation(forward, view.up);
            place.localScale = new Vector3(ScreenWidth, ScreenWidth * ScreenPageHeight / ScreenPageWidth, 1f);
            return quad;
        }

        private void dressScreen(IInGameOverlay source)
        {
            // An event of a screen that was closed meanwhile, or an object
            // that went with its scene: nothing to dress.
            if (!ReferenceEquals(inGameScreen, source) || screenObject == null)
                return;
            // Null before Ready and after a failure.
            Material next = source.CreateMaterial();
            if (next == null)
                return;
            Renderer renderer = screenObject.GetComponent<Renderer>();
            renderer.sharedMaterial = next;
            renderer.enabled = true;
            // The material is the mod's: destroy the one it replaces.
            if (screenMaterial != null)
                UnityEngine.Object.Destroy(screenMaterial);
            screenMaterial = next;
        }

        private void closeInGameScreen()
        {
            IInGameOverlay closing = inGameScreen;
            inGameScreen = null;
            // Dispose raises no event on an in-game overlay, so the mod's own
            // state is put back here.
            closing?.Dispose();
            if (screenObject != null)
                UnityEngine.Object.Destroy(screenObject);
            if (screenMaterial != null)
                UnityEngine.Object.Destroy(screenMaterial);
            screenObject = null;
            screenMaterial = null;
        }

        private void pushInGameValues()
        {
            if (Time.time < nextInGamePush)
                return;
            nextInGamePush = Time.time + 1f;
            string value = framesPerSecond();
            if (inGamePanel != null && inGamePanel.IsVisible)
                inGamePanel.Post("fps", value);
            if (inGameHud != null && inGameHud.IsVisible)
                inGameHud.Post("fps", value);
            if (inGameScreen != null)
                inGameScreen.Post("fps", value);
        }

        private static string framesPerSecond() =>
            Mathf.RoundToInt(1f / Mathf.Max(0.0001f, Time.deltaTime)).ToString(CultureInfo.InvariantCulture);

        private void disposeInGame()
        {
            inGamePanel?.Dispose();
            inGameHud?.Dispose();
            closeInGameScreen();
        }

        // window.overlay is provided by the library before a page script
        // runs, in an in-game overlay as in a window.
        private const string InGamePanelPage = @"<!doctype html>
<meta charset='utf-8'>
<style>
  body { margin:0; padding:24px; background:#171816; color:#d0cdbd;
         font-family:'Segoe UI',system-ui,sans-serif; }
  h1 { color:#c2ad6d; font-size:1.3rem; margin:0 0 6px; }
  p { color:#918e7e; font-size:.85rem; margin:0 0 16px; }
  button { background:#c2ad6d; color:#191a17; border:0; border-radius:4px;
           padding:9px 16px; font-weight:650; cursor:pointer; margin-right:8px; }
  input { background:#10110d; color:#d0cdbd; border:1px solid #5b5847; border-radius:4px;
          padding:8px 10px; width:260px; margin-top:14px; font:inherit; }
  #answer { margin-top:12px; font-size:.85rem; color:#c2ad6d; min-height:1.2em; }
  #live { margin-top:14px; font-size:2rem; color:#72ba80; }
</style>
<h1>Drawn by the game</h1>
<p>No window here: the browser the game ships renders this page and the game
draws it, also in exclusive fullscreen. While the panel is shown it has
keyboard and mouse; the key that opened it or Escape gives them back.</p>
<button id='send'>Send to game</button>
<button id='ask'>Ask the game</button>
<div><input id='text' placeholder='typing goes to the page'></div>
<div id='answer'></div>
<div id='live'>waiting for the game...</div>
<script>
  document.getElementById('send').onclick = function () {
    overlay.send('button', document.getElementById('text').value || 'pressed');
  };
  document.getElementById('ask').onclick = function () {
    overlay.request('fps', '').then(function (value) {
      document.getElementById('answer').textContent =
        value === null ? 'the game did not answer' : 'the game says ' + value + ' fps';
    });
  };
  overlay.on('fps', function (value) {
    document.getElementById('live').textContent = value + ' fps';
  });
</script>";

        // The page leaves its background unpainted; what it does not paint
        // shows the game.
        private const string InGameHudPage = @"<!doctype html>
<meta charset='utf-8'>
<style>
  html, body { background:transparent; }
  body { margin:0; font-family:'Segoe UI',system-ui,sans-serif; overflow:hidden; }
  .panel { position:absolute; background:rgba(16,17,13,0.72); border:1px solid rgba(194,173,109,0.35);
           border-radius:8px; color:#d0cdbd; padding:10px 16px; }
  #top { top:64px; left:50%; transform:translateX(-50%);
         font-weight:650; letter-spacing:.12em; color:#c2ad6d; }
  #corner { left:16px; bottom:16px; }
  #fps { font-size:1.6rem; color:#72ba80; }
  .label { font-size:.7rem; color:#918e7e; text-transform:uppercase; letter-spacing:.1em; }
</style>
<div class='panel' id='top'>WEBOVERLAY IN-GAME HUD - DRAWN BY THE GAME</div>
<div class='panel' id='corner'>
  <div class='label'>frames per second</div>
  <div id='fps'>-</div>
</div>
<script>
  overlay.on('fps', function (value) { document.getElementById('fps').textContent = value; });
</script>";

        private const string InGameScreenPage = @"<!doctype html>
<meta charset='utf-8'>
<style>
  body { margin:0; height:100vh; display:flex; flex-direction:column; align-items:center;
         justify-content:center; background:#10110d; color:#d0cdbd;
         font-family:'Segoe UI',system-ui,sans-serif; overflow:hidden; }
  h1 { color:#c2ad6d; font-size:3rem; letter-spacing:.08em; margin:0 0 12px; }
  p { color:#918e7e; font-size:1.4rem; margin:0 0 28px; }
  #fps { font-size:6rem; color:#72ba80; }
  #bar { width:70%; height:10px; background:#2a2b25; border-radius:5px; overflow:hidden; margin-top:28px; }
  #bar div { width:30%; height:100%; background:#c2ad6d; animation:slide 2.4s ease-in-out infinite alternate; }
  @keyframes slide { from { margin-left:0; } to { margin-left:70%; } }
</style>
<h1>A PAGE IN THE WORLD</h1>
<p>A texture on an object of the mod. Walk around it.</p>
<div id='fps'>-</div>
<div id='bar'><div></div></div>
<script>
  overlay.on('fps', function (value) { document.getElementById('fps').textContent = value + ' fps'; });
</script>";
    }
}
