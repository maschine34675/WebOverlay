using BepInEx;
using BepInEx.Configuration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;
using WebOverlay;
#if SPT50
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using BepInEx.Unity.IL2CPP.Configuration;
#endif

namespace WebOverlay.Demo
{
    /// <summary>
    /// Shows what the library is for: a panel written in HTML, with no web
    /// server anywhere, that talks to the game in both directions.
    ///
    /// Press F10 to toggle it. The page pushes button presses to the game and
    /// the game pushes a live value back every second; the panel also shows
    /// how to read a value back out of the page. F11 toggles the
    /// click-through HUD, F8 the interactive glass panel (image cursor on its
    /// buttons, the mouse passing through while the game holds it, F9 to force
    /// that), and F7 a Three.js WebGL cube that follows the player camera.
    ///
    /// The SPT 5.0 build adds three overlays that the game draws itself (F6,
    /// F5 and F3); they are in DemoInGame.cs.
    /// </summary>
    [BepInPlugin("com.anvil.weboverlay.demo", "Anvil-WebOverlayDemo", Branding.PluginVersion)]
    // With the version, not just the GUID: this demo uses members up to 1.13.0
    // (SetClickThrough, ClickThroughWhileGameHoldsMouse), and a body touching a
    // member an older library does not have fails
    // at JIT time - long after BepInEx would have called the dependency
    // satisfied. The constant is the library's own, so the two cannot drift.
#if SPT50
    // BepInEx 6 reads a bare version as "exactly this one"; a newer library
    // has to satisfy the demo as well.
    [BepInDependency(Branding.PluginGuid, ">=" + Branding.PluginVersion)]
    // Partial for DemoInGame.cs, the in-game overlays that only SPT 5.0 has.
    public partial class DemoPlugin : BasePlugin
#else
    [BepInDependency(Branding.PluginGuid, Branding.PluginVersion)]
    public class DemoPlugin : BaseUnityPlugin
#endif
    {
        private ConfigEntry<KeyboardShortcut> toggleKey;
        private ConfigEntry<KeyboardShortcut> hudKey;
        private ConfigEntry<KeyboardShortcut> glassKey;
        private ConfigEntry<KeyboardShortcut> cubeKey;
        private ConfigEntry<KeyboardShortcut> glassThroughKey;
        private IWebOverlay overlay;
        private IWebOverlay hud;
        private IWebOverlay glass;
        private IWebOverlay cube;
        private readonly Queue<string> fromPage = new Queue<string>();
        private float nextPush;
        // What the demo last asked of SetClickThrough, kept only to flip it
        // and to tell the page; the library holds the real state.
        private bool glassForcedThrough;

#if SPT50
        // Under IL2CPP the plugin class is a plain object that Unity sends no
        // messages to; DemoDriver hands them on to the methods below.
        private ManualLogSource Logger => Log;

        public override void Load()
        {
            Awake();
            bindInGame();
            DemoDriver.Owner = this;
            AddComponent<DemoDriver>();
        }

        internal void DriverUpdate()
        {
            Update();
            answerSlowCounts();
            updateInGame();
        }

        internal void DriverDestroy()
        {
            OnDestroy();
            disposeInGame();
        }

#endif
        private void Awake()
        {
            toggleKey = this.Config.Bind("Demo", "Toggle", new KeyboardShortcut(KeyCode.F10),
                "Shows the WebOverlay demo panel.");
            hudKey = this.Config.Bind("Demo", "Toggle HUD", new KeyboardShortcut(KeyCode.F11),
                "Shows the transparent HUD demo. Click-through: the game stays fully playable.");
            glassKey = this.Config.Bind("Demo", "Toggle glass panel", new KeyboardShortcut(KeyCode.F8),
                "Shows the interactive glass panel demo: real transparency AND clickable HTML.");
            cubeKey = this.Config.Bind("Demo", "Toggle 3D cube", new KeyboardShortcut(KeyCode.F7),
                "Shows the Three.js demo: a WebGL compass cube following the player camera.");
            glassThroughKey = this.Config.Bind("Demo", "Force glass click-through", new KeyboardShortcut(KeyCode.F9),
                "Flips IWebOverlay.SetClickThrough on the glass panel: forced, the mouse passes through it " +
                "whatever the cursor does; released, the panel follows its automatic rule again.");
        }

        private void Update()
        {
            if (isPressed(toggleKey.Value))
                toggle();
            if (isPressed(hudKey.Value))
                toggleHud();
            if (isPressed(glassKey.Value))
                toggleGlass();
            if (isPressed(cubeKey.Value))
                toggleCube();
            if (isPressed(glassThroughKey.Value))
                toggleGlassThrough();

            drainPageMessages();
            pushLiveValue();
            pushCameraView();
        }

        /// <summary>
        /// BepInEx's KeyboardShortcut.IsDown blocks while ANY unrelated key is
        /// held, so a toggle would be swallowed whenever the player is walking.
        /// Honor configured modifiers, ignore everything else.
        /// </summary>
        private static bool isPressed(KeyboardShortcut shortcut)
        {
            if (!Input.GetKeyDown(shortcut.MainKey))
                return false;
            foreach (KeyCode modifier in shortcut.Modifiers)
                if (!Input.GetKey(modifier))
                    return false;
            return true;
        }

        private void toggleCube()
        {
            if (cube != null)
            {
                cube.Toggle();
                return;
            }

            if (!WebOverlayPlugin.IsDisplayModeSupported)
            {
                this.Logger.LogWarning("Exclusive fullscreen cannot show an overlay; use borderless windowed.");
                return;
            }

            string page = loadCubePage();
            if (page == null)
                return;

            // Click-through like the F11 HUD; the WebGL canvas is just another
            // thing the page paints.
            cube = WebOverlays.Create("WebOverlay cube demo", new OverlayOptions
            {
                Transparent = true
            });

            if (cube == null)
            {
                this.Logger.LogWarning("Overlays are unavailable - is the WebView2 runtime installed?");
                return;
            }

            var created = cube;
            cube.Failed += () =>
            {
                this.Logger.LogWarning("The cube demo failed (" + created.Failure + "): " + created.FailureMessage);
                created.Dispose();
                if (ReferenceEquals(cube, created))
                    cube = null;
            };
            created.LoadHtml(page);
        }

        /// <summary>
        /// The cube page ships as two embedded resources: the page itself and
        /// the bundled three.min.js, spliced into it here. LoadHtml wants one
        /// self-contained string, and at ~620 KB the result stays well under
        /// NavigateToString's 2 MB ceiling.
        /// </summary>
        private string loadCubePage()
        {
            if (cubePage != null)
                return cubePage;
            try
            {
                string html = readResource("WebOverlay.Demo.cube.html");
                string three = readResource("WebOverlay.Demo.three.min.js");
                cubePage = html.Replace("/*!THREE_MIN_JS!*/", three);
            }
            catch (Exception ex)
            {
                this.Logger.LogWarning("Could not assemble the cube page: " + ex.Message);
            }
            return cubePage;
        }

        private static string cubePage;

        private static string readResource(string name)
        {
            using (Stream stream = typeof(DemoPlugin).Assembly.GetManifestResourceStream(name))
            {
                if (stream == null)
                    throw new FileNotFoundException("embedded resource " + name);
                using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8))
                    return reader.ReadToEnd();
            }
        }

        /// <summary>
        /// Feeds the cube page one view sample per rendered frame - also a
        /// live demonstration that per-frame Post traffic is cheap. Uses the
        /// main camera only, so the demo needs no game-specific assemblies.
        /// </summary>
        private void pushCameraView()
        {
            // Through a local: the Failed handler nulls the field from the
            // overlay thread, and Update must not race it.
            IWebOverlay target = cube;
            if (target == null || !target.IsVisible)
                return;
            Camera gameCamera = Camera.main;
            if (gameCamera == null)
                return;
            Transform view = gameCamera.transform;
            Vector3 angles = view.eulerAngles;
            Vector3 position = view.position;
            float pitch = angles.x > 180f ? angles.x - 360f : angles.x;
            target.Post(string.Format(CultureInfo.InvariantCulture,
                "view:{0:F2};{1:F2};{2:F2};{3:F2};{4:F2};{5:F3}",
                angles.y, pitch, position.x, position.y, position.z, Time.time));
        }

        private void toggleGlass()
        {
            if (glass != null)
            {
                glass.Toggle();
                return;
            }

            if (!WebOverlayPlugin.IsDisplayModeSupported)
            {
                this.Logger.LogWarning("Exclusive fullscreen cannot show an overlay; use borderless windowed.");
                return;
            }

            // Interactive glass: sized to its content, because the window
            // swallows mouse input over its whole rectangle - and, below, it
            // steps aside while the game holds the mouse.
            glass = WebOverlays.Create("WebOverlay glass demo", new OverlayOptions
            {
                Transparent = true,
                Interactive = true,
                Width = 400,
                Height = 360,
                // Take the library palette, so this panel looks like the rest
                // without repeating hex values.
                InjectTheme = true,
                // The other threading style: with this the library raises
                // this overlay's events from the game's own Update, so the
                // handler below may touch game state directly - no queue, no
                // drain. Costs up to one frame.
                DispatchOnMainThread = true,
                // Looking around in a raid works over the panel: the mouse
                // goes to the game while the cursor is locked, and the panel
                // takes clicks again as soon as the cursor is free. The same
                // rule the library applies to a panel with
                // ClickThroughWhenUnfocused, for a HUD that never has focus.
                ClickThroughWhileGameHoldsMouse = true,
            });

            if (glass == null)
            {
                this.Logger.LogWarning("Overlays are unavailable - is the WebView2 runtime installed?");
                return;
            }

            var created = glass;

            // Named channels instead of one untyped string: the page says
            // which channel it is talking on, and both sides can ask each
            // other questions instead of only shouting.
            created.ChannelMessage += (channel, payload) =>
                this.Logger.LogInfo("The glass panel said on '" + channel + "': " + payload);

            // The page may ask the game for a value and await the answer.
            created.OnRequest("fps", _ =>
                Mathf.RoundToInt(1f / Mathf.Max(0.0001f, Time.deltaTime)).ToString(CultureInfo.InvariantCulture));

            // And for an answer that is not ready yet, the deferred form: the
            // reply goes out whenever the work is done, from wherever.
            created.OnRequest("slow-count", (payload, reply) =>
            {
                int target = Mathf.Clamp(int.TryParse(payload, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int n) ? n : 3, 1, 10);
#if SPT50
                slowCounts.Add(new SlowCount { Due = Time.time + target, Seconds = target, Reply = reply });
#else
                this.StartCoroutine(countThen(target, reply));
#endif
            });

            // And the game may ask the page - here once its content exists.
            created.PageLoaded += () =>
            {
                created.Request("headline", "", answer =>
                    this.Logger.LogDebug("The glass panel calls itself " + (answer ?? "<no answer>") + "."));
                // A page loaded after the switch was flipped still shows it.
                created.Post(glassForcedThrough ? "through:on" : "through:off");
            };
            glass.Failed += () =>
            {
                this.Logger.LogWarning("The glass demo failed (" + created.Failure + "): " + created.FailureMessage);
                created.Dispose();
                if (ReferenceEquals(glass, created))
                {
                    glass = null;
                    // A recreated panel starts unforced; the flag must not
                    // claim a force the library no longer holds.
                    glassForcedThrough = false;
                }
            };
            created.LoadHtml(GlassPage);
        }

        /// <summary>
        /// The explicit switch next to the automatic rule. A hotkey rather
        /// than a page button: once the panel is forced click-through its
        /// buttons cannot be clicked, so the way back has to be the keyboard.
        /// </summary>
        private void toggleGlassThrough()
        {
            IWebOverlay target = glass;
            if (target == null)
                return;
            glassForcedThrough = !glassForcedThrough;
            // Allowed before the window exists, and the last call wins. False
            // does not make the panel clickable: it withdraws the force, and
            // the automatic rule decides again.
            target.SetClickThrough(glassForcedThrough);
            target.Post(glassForcedThrough ? "through:on" : "through:off");
        }

        private void toggleHud()
        {
            if (hud != null)
            {
                hud.Toggle();
                return;
            }

            if (!WebOverlayPlugin.IsDisplayModeSupported)
            {
                this.Logger.LogWarning("Exclusive fullscreen cannot show an overlay; use borderless windowed.");
                return;
            }

            hud = WebOverlays.Create("WebOverlay HUD demo", new OverlayOptions
            {
                Transparent = true
            });

            if (hud == null)
            {
                this.Logger.LogWarning("Overlays are unavailable - is the WebView2 runtime installed?");
                return;
            }

            var createdHud = hud;
            hud.Failed += () =>
            {
                this.Logger.LogWarning("The demo HUD failed (" + createdHud.Failure + "): " + createdHud.FailureMessage);
                createdHud.Dispose();
                if (ReferenceEquals(hud, createdHud))
                    hud = null;
            };
            createdHud.LoadHtml(HudPage);
        }

        private void toggle()
        {
            if (overlay != null)
            {
                overlay.Toggle();
                return;
            }

            if (!WebOverlayPlugin.IsDisplayModeSupported)
            {
                this.Logger.LogWarning("Exclusive fullscreen cannot show an overlay; use borderless windowed.");
                return;
            }

            overlay = WebOverlays.Create("WebOverlay demo", new OverlayOptions
            {
                Width = 720,
                Height = 460,
                DevTools = true,
                // Escape plus whatever key opened it - derived from the
                // configured shortcut rather than hard-coded, which is the
                // mistake this helper exists to prevent.
                CloseKeys = WebOverlayPlugin.CloseKeysFor(toggleKey.Value),
                // A framed window takes the foreground; without this the game
                // would keep the cursor captured and the panel unreachable in
                // a raid.
                FreeCursorWhileShown = true,
            });

            if (overlay == null)
            {
                this.Logger.LogWarning("Overlays are unavailable - is the WebView2 runtime installed?");
                return;
            }

            // Events arrive on the overlay thread, so only queue here and touch
            // game state from Update().
            overlay.MessageReceived += message =>
            {
                lock (fromPage)
                    fromPage.Enqueue(message);
            };
            // Creation is asynchronous; this is how a failure comes back. The
            // dead handle is dropped so the next F10 can try again.
            var created = overlay;
            overlay.Failed += () =>
            {
                this.Logger.LogWarning("The demo overlay failed (" + created.Failure + "): " + created.FailureMessage);
                created.Dispose();
                if (ReferenceEquals(overlay, created))
                    overlay = null;
            };

            // State, not "something happened": this fires only when the panel
            // really appears or disappears, unlike Closed, which also fires
            // for the mod's own Hide.
            created.VisibilityChanged += visible =>
                this.Logger.LogDebug("The panel is now " + (visible ? "visible" : "hidden") + ".");

            // Reading state back out of the page: the result arrives as the
            // JSON the script evaluated to. Hooked to PageLoaded, because
            // that is when the page exists - the overlay becomes visible
            // before its first page has loaded.
            created.PageLoaded += () =>
                created.ExecuteScript("document.getElementById('live').textContent",
                    json => this.Logger.LogDebug("The panel's live line reads " + json + "."));

            // Through the local: the latched Failed handler may already have
            // run during the subscription and nulled the field.
            created.LoadHtml(Page);
        }

#if SPT50
        // A list polled from Update instead of a coroutine: a C# iterator
        // would have to be wrapped for the IL2CPP side first. Both ends are
        // the main thread, so no lock.
        private struct SlowCount
        {
            public float Due;
            public int Seconds;
            public Action<string> Reply;
        }

        private readonly List<SlowCount> slowCounts = new List<SlowCount>();

        /// <summary>
        /// Stands in for real work that takes a while - a scan, a file, a
        /// server round trip. The page waits on its promise meanwhile.
        /// </summary>
        private void answerSlowCounts()
        {
            for (int i = slowCounts.Count - 1; i >= 0; i--)
            {
                SlowCount pending = slowCounts[i];
                if (Time.time < pending.Due)
                    continue;
                slowCounts.RemoveAt(i);
                pending.Reply("waited " + pending.Seconds.ToString(CultureInfo.InvariantCulture) + " s");
            }
        }
#else
        /// <summary>
        /// Stands in for real work that takes a while - a scan, a file, a
        /// server round trip. The page waits on its promise meanwhile.
        /// </summary>
        private System.Collections.IEnumerator countThen(int seconds, Action<string> reply)
        {
            yield return new WaitForSeconds(seconds);
            reply("waited " + seconds.ToString(CultureInfo.InvariantCulture) + " s");
        }
#endif

        private void drainPageMessages()
        {
            while (true)
            {
                string message;
                lock (fromPage)
                {
                    if (fromPage.Count == 0)
                        return;
                    message = fromPage.Dequeue();
                }

                this.Logger.LogInfo("The page said: " + message);
            }
        }

        private void pushLiveValue()
        {
            if (Time.time < nextPush)
                return;
            nextPush = Time.time + 1f;
            string value = "fps:" + Mathf.RoundToInt(1f / Mathf.Max(0.0001f, Time.deltaTime));
            if (overlay != null && overlay.IsVisible)
                overlay.Post(value);
            if (hud != null && hud.IsVisible)
                hud.Post(value);
        }

        private void OnDestroy()
        {
            overlay?.Dispose();
            hud?.Dispose();
            glass?.Dispose();
            cube?.Dispose();
        }

        private const string Page = @"<!doctype html>
<meta charset='utf-8'>
<style>
  body { margin:0; padding:24px; background:#171816; color:#d0cdbd;
         font-family:'Segoe UI',system-ui,sans-serif; }
  h1 { color:#c2ad6d; font-size:1.3rem; margin:0 0 6px; }
  p { color:#918e7e; font-size:.85rem; margin:0 0 18px; }
  button { background:#c2ad6d; color:#191a17; border:0; border-radius:4px;
           padding:9px 16px; font-weight:650; cursor:pointer; margin-right:8px; }
  #live { margin-top:20px; font-size:2rem; color:#72ba80; }
</style>
<h1>Hello from HTML</h1>
<p>This panel is a string inside a mod - no web server involved.</p>
<button onclick=""say('button one')"">Send to game</button>
<button onclick=""say('button two')"">Send something else</button>
<div id='live'>waiting for the game...</div>
<script>
  function say(what) { window.chrome.webview.postMessage(what); }
  window.chrome.webview.addEventListener('message', e => {
    document.getElementById('live').textContent = e.data;
  });
</script>";

        // Everything the page does not paint shows the game. With composition
        // hosting this is true per-pixel alpha: rgba() glass and soft shadows
        // blend with the game. (On the chroma-key fallback - pre-Windows-8 or
        // ancient runtimes - semi-transparent pixels blend towards near-black
        // instead; solid panels would be the safe look there.)
        private const string HudPage = @"<!doctype html>
<meta charset='utf-8'>
<style>
  body { margin:0; font-family:'Segoe UI',system-ui,sans-serif; overflow:hidden; }
  .panel { position:absolute; background:rgba(16,17,13,0.72); border:1px solid rgba(194,173,109,0.35);
           border-radius:8px; color:#d0cdbd; padding:10px 16px;
           box-shadow:0 4px 18px rgba(0,0,0,0.45); }
  #top { top:16px; left:50%; transform:translateX(-50%);
         font-weight:650; letter-spacing:.12em; color:#c2ad6d; }
  #corner { right:16px; bottom:16px; text-align:right; }
  #fps { font-size:1.6rem; color:#72ba80; text-shadow:0 1px 6px rgba(0,0,0,0.6); }
  .label { font-size:.7rem; color:#918e7e; text-transform:uppercase; letter-spacing:.1em; }
</style>
<div class='panel' id='top'>WEBOVERLAY HUD - CLICK-THROUGH GLASS</div>
<div class='panel' id='corner'>
  <div class='label'>frames per second</div>
  <div id='fps'>-</div>
</div>
<script>
  window.chrome.webview.addEventListener('message', e => {
    const value = String(e.data);
    if (value.startsWith('fps:'))
      document.getElementById('fps').textContent = value.slice(4);
  });
</script>";

        // The cursor over the glass buttons: an image with its hotspot and a
        // keyword for when the image cannot be used. A data: URL because the
        // page is a string inside the mod; 24x24, a ring with a dot, hotspot
        // in the middle.
        private const string GlassCursor = "cursor:url(data:image/png;base64,"
            + "iVBORw0KGgoAAAANSUhEUgAAABgAAAAYCAYAAADgdz34AAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAALdSURBVEhLzZVNSJRBGMf3FF06rb0zz6zpSalFCIS+IYXYiIxKKlgCNSxQdPcQEdYlwqjDEmEQHkQSskPZvkgHD4Ekbh2i6FBEH0QdIogilIg+iKL4pbPOju+mdKkHBt535pmZ5/n//88zsdj/YvF4fJmI1DOMMXF//a9MKVUnEuSMUaPVVerujtTqx4zamsp7IsGY1qpPJEj5+xa0ZDK5xBjdVZesvt/Xu/d9OND+uRBmf7rj+sWDXy+c3je1YU3NAy5adFbGVNSKBFdb9qx7fuNy53f30OHzLR+Hzu3/cHOk+4ed4/tIx5ZXImp8wWxmIlejvUeb3tgDBnLp6VRj3SOR4I6IGjYmGOS7YeOqh2dP7H7nXr6iUt8mQP/coomonvb0phdsIHq+wZrIuLzUF7KDwebt9U/HLnV8Y8+Z4zvfMuf6FY0NYG5hmT08h3p8X9dEgkNkY2FDBFovb/X9YhAFoRYWoPKjLmcE0pPZ+pq9CIKsfR/gGbepooxEIljv+5QzFAT+NguQKFFVVVWFMGmx1zoolIv+1rXuxomhtqX+PAJAYZyR3rX2mda6objID5Ms4hRFFIcWwuyT36rJZ6YnRrq0u45ArPqAC26Ki4mEarLqoXjgw92MTeYzB6wkGZP5zDF3ncK0PHCR1sFhZ7GiFiWwSIXCh7sZI+JCmP1iL5gIsyUciah+gmONIp1XdODukgQvJQ5cks+snAyzJwthdps7D1++SLTW1a5PDNypxjkM1akShz8Y8FBw7EUkUQjEjFFpigQnMgGyeWlGGB0XidroZ/tSdHBkQbnjSMEAFWRFVbPtuBxuC/RKf9sniqxsZ4VsNkC0TXemZdApVT/Smx05DgIW62uzRpH+uSVGHyFy2oVVDOmjELgBAv+N4JuOGyXvSKNN8CYQvf8muMN9CxaM3DeLse39XEYBwVFn6+aXc28ET2oZzBdrcEOEEE5LEAmaUY/v90/sF4IY6YQI9npqAAAAAElFTkSuQmCC"
            + ") 12 12, pointer;";

        // Interactive glass: real transparency AND working buttons. The
        // window swallows the mouse over its whole rectangle, so it is sized
        // to its content instead of covering the screen.
        private const string GlassPage = @"<!doctype html>
<meta charset='utf-8'>
<style>
  body { margin:0; font-family:'Segoe UI',system-ui,sans-serif; overflow:hidden; }
  /* The library's palette, injected because this overlay asked for it. */
  .card { position:absolute; inset:12px; background:var(--wo-ink, rgba(16,17,13,0.66));
          border:1px solid rgba(194,173,109,0.4); border-radius:10px;
          box-shadow:0 6px 24px rgba(0,0,0,0.5); color:#d0cdbd; padding:16px; }
  h1 { color:#c2ad6d; font-size:1rem; letter-spacing:.1em; margin:0 0 4px; }
  p { color:#918e7e; font-size:.78rem; margin:0 0 14px; }
  p.note { margin:12px 0 0; font-size:.72rem; line-height:1.35; }
  button { background:rgba(194,173,109,0.85); color:#191a17; border:0; border-radius:5px;
           padding:8px 14px; font-weight:650; margin-right:8px;
           " + GlassCursor + @" }
  button:hover { background:#e0ca85; }
  #answer { margin-top:12px; font-size:.8rem; color:#72ba80; }
  #through { margin-top:8px; font-size:.78rem; color:#c2ad6d; }
</style>
<div class='card'>
  <h1>INTERACTIVE GLASS</h1>
  <p>The game shows through this card - and the buttons still work.</p>
  <button onclick=""overlay.send('button', 'one')"">Send to game</button>
  <button onclick=""askFps()"">Ask the game</button>
  <button onclick=""askSlow()"">Ask something slow</button>
  <div id='answer'></div>
  <div id='through'>click-through: only while the game holds the mouse</div>
  <p class='note'>The buttons show an image cursor. While you look around in a raid
  (cursor locked) the mouse goes through this panel to the game; with the cursor
  free it clicks. The hotkey ""Force glass click-through"" (F9 by default) forces
  click-through whatever the cursor does - then the buttons cannot be clicked;
  press it again to release. Both need the composition view; without it this
  panel is not created.</p>
</div>
<script>
  // window.overlay is provided by the library, before this script runs.
  overlay.onRequest('headline', function () {
    return document.querySelector('h1').textContent;
  });
  window.chrome.webview.addEventListener('message', function (e) {
    var value = String(e.data);
    if (value.indexOf('through:') !== 0) return;
    document.getElementById('through').textContent = value === 'through:on'
      ? 'click-through: forced by the game (SetClickThrough)'
      : 'click-through: only while the game holds the mouse';
  });
  function askFps() {
    overlay.request('fps', '').then(function (value) {
      document.getElementById('answer').textContent = 'the game says ' + value + ' fps';
    });
  }
  function askSlow() {
    // Three seconds is longer than the default deadline, so the page says
    // how long it is willing to wait.
    document.getElementById('answer').textContent = 'asking...';
    overlay.request('slow-count', '3', 10000).then(function (value) {
      document.getElementById('answer').textContent = 'the game ' + value;
    });
  }
</script>";
    }
}
