using BepInEx;
using BepInEx.Configuration;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using UnityEngine;
using WebOverlay;

namespace WebOverlay.GameTest
{
    /// <summary>The quit event at which the plugin disposes its overlays.</summary>
    public enum DisposeAt
    {
        OnDestroy,
        OnApplicationQuit,
        Quitting,
        Never,
    }

    /// <summary>
    /// A test consumer of the WebOverlay library: three overlays switched by
    /// config entries (a framed panel, a click-through HUD, an interactive
    /// transparent HUD with image cursors) and a log of the order in which the
    /// game's quit events arrive. Compiled against the oldest library it has
    /// to run with; whatever is newer is reached by reflection.
    /// Nothing here is part of a release.
    /// </summary>
    [BepInPlugin("com.anvil.weboverlay.gametest", "WebOverlay game test", "1.0.0")]
    [BepInDependency("com.anvil.weboverlay", "1.13.0")]
    public class GameTestPlugin : BaseUnityPlugin
    {
        private const string PanelTitle = "GameTest panel";
        private const string HudTitle = "GameTest hud";
        private const string CursorTitle = "GameTest cursor";

        private ConfigEntry<bool> panelSwitch;
        private ConfigEntry<bool> hudSwitch;
        private ConfigEntry<bool> cursorSwitch;
        private ConfigEntry<bool> recoverSwitch;
        private ConfigEntry<DisposeAt> disposeAt;
        private ConfigEntry<bool> reportSwitch;
        private ConfigEntry<int> stallSwitch;
        private ConfigEntry<bool> disposeQuitSwitch;

        private IWebOverlay panel;
        private IWebOverlay hud;
        private IWebOverlay cursorHud;

        private int mainThreadId;
        private readonly ConcurrentQueue<Action> deferred = new ConcurrentQueue<Action>();
        // Set by the first certain quit signal; nothing is created after it.
        private volatile bool quitSeen;
        private string lastRegions;

        private void Awake()
        {
            QuitTrace.Init(this.Logger);
            mainThreadId = Thread.CurrentThread.ManagedThreadId;

            panelSwitch = this.Config.Bind("Test", "Panel", false,
                "True creates the framed window 'GameTest panel' on first use and shows it; false hides it.");
            hudSwitch = this.Config.Bind("Test", "Hud", false,
                "True shows a click-through transparent HUD 'GameTest hud'; false hides it.");
            cursorSwitch = this.Config.Bind("Test", "Cursor hud", false,
                "True shows the interactive transparent HUD 'GameTest cursor' with the two image cursors; false hides it.");
            recoverSwitch = this.Config.Bind("Test", "Recover stuck cursor", true,
                "OverlayOptions.RecoverStuckCursor for the cursor HUD (reflection; a library without the option ignores it)."
                + " Read when the HUD is created; changing it while the HUD exists disposes the HUD and creates it again.");
            disposeAt = this.Config.Bind("Test", "Dispose at", DisposeAt.OnDestroy,
                "The quit event at which the plugin disposes its overlays: OnDestroy, OnApplicationQuit, Quitting (Application.quitting) or Never.");
            reportSwitch = this.Config.Bind("Test", "Report", false,
                "Set to true to log one report; it sets itself back to false.");

            stallSwitch = this.Config.Bind("Test", "Stall overlay thread ms", 0,
                "Set above 0 to make the library's own thread sleep that long, from now; it sets itself back to 0."
                + " Stands in for an overlay thread that is late when the game quits.");

            // A value left in the .cfg never opens anything at start. Done before
            // the handlers are attached.
            panelSwitch.Value = false;
            hudSwitch.Value = false;
            cursorSwitch.Value = false;
            reportSwitch.Value = false;
            stallSwitch.Value = 0;
            disposeQuitSwitch = this.Config.Bind("Test", "Dispose and quit", false,
                "Trigger: dispose every overlay and call Application.Quit() in the same frame, the way an exit button of a page would.");
            disposeQuitSwitch.Value = false;

            panelSwitch.SettingChanged += (s, e) => react(applyPanel);
            hudSwitch.SettingChanged += (s, e) => react(applyHud);
            cursorSwitch.SettingChanged += (s, e) => react(applyCursorHud);
            recoverSwitch.SettingChanged += (s, e) => react(applyRecover);
            reportSwitch.SettingChanged += (s, e) => react(applyReport);
            stallSwitch.SettingChanged += (s, e) => react(applyStall);
            disposeQuitSwitch.SettingChanged += (s, e) => react(applyDisposeAndQuit);

            Application.wantsToQuit += onWantsToQuit;
            Application.quitting += onQuitting;
            Application.focusChanged += onFocusChanged;
            // Never unsubscribed: it may come after OnDestroy, and the process ends anyway.
            Application.unloading += onUnloading;

            try
            {
                var witness = new GameObject("GameTestQuitWitness");
                DontDestroyOnLoad(witness);
                witness.AddComponent<QuitWitness>();
            }
            catch (Exception ex)
            {
                this.Logger.LogWarning("The witness object could not be created: " + ex.GetType().Name + ": " + ex.Message);
            }

            this.Logger.LogInfo("WebOverlay game test ready; library " + LibraryReflection.LibraryVersion()
                + "; main thread " + mainThreadId + "; "
                + (LibraryReflection.RecoverOption() != null
                    ? "the library has OverlayOptions.RecoverStuckCursor"
                    : "the library has no OverlayOptions.RecoverStuckCursor")
                + "; OverlayHost.Stopping reads " + QuitTrace.LibraryStopping() + ".");
            // The version number does not tell two builds of the library apart; the file does.
            this.Logger.LogInfo("library file: " + LibraryReflection.FileIdentity(typeof(WebOverlays).Assembly));
            this.Logger.LogInfo("test plugin file: " + LibraryReflection.FileIdentity(typeof(GameTestPlugin).Assembly));
        }

        // A handler that arrives on another thread (a config file reload) is
        // carried to Update, where Unity may be touched.
        private void react(Action action)
        {
            if (Thread.CurrentThread.ManagedThreadId == mainThreadId)
                run(action);
            else
                deferred.Enqueue(action);
        }

        private void Update()
        {
            while (deferred.TryDequeue(out Action action))
                run(action);
        }

        private void run(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                this.Logger.LogWarning("A switch handler failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ---- the three overlays ----------------------------------------------

        private void applyPanel()
        {
            if (!panelSwitch.Value)
            {
                panel?.Hide();
                return;
            }

            if (quitSeen)
                return;
            if (panel != null)
            {
                panel.Show();
                return;
            }

            if (!displayModeOk())
                return;
            IWebOverlay created = WebOverlays.Create(PanelTitle, new OverlayOptions
            {
                Width = 640,
                Height = 420,
                // A framed window takes the foreground; the game then lets go of the cursor.
                FreeCursorWhileShown = true,
                DispatchOnMainThread = true,
            });
            if (created == null)
            {
                this.Logger.LogWarning("Overlays are unavailable (Create returned null) for '" + PanelTitle + "'.");
                return;
            }

            panel = created;
            wire(created, PanelTitle, null);
            created.LoadHtml(PanelPage);
        }

        private void applyHud()
        {
            if (!hudSwitch.Value)
            {
                hud?.Hide();
                return;
            }

            if (quitSeen)
                return;
            if (hud != null)
            {
                hud.Show();
                return;
            }

            if (!displayModeOk())
                return;
            IWebOverlay created = WebOverlays.Create(HudTitle, new OverlayOptions
            {
                Transparent = true,
                DispatchOnMainThread = true,
            });
            if (created == null)
            {
                this.Logger.LogWarning("Overlays are unavailable (Create returned null) for '" + HudTitle + "'.");
                return;
            }

            hud = created;
            wire(created, HudTitle, null);
            created.LoadHtml(HudPage);
        }

        // The library reads the option when an overlay is created. An existing
        // cursor HUD is therefore disposed and made anew, so that both values can
        // be compared in one game process (one browser process, one cursor cache).
        private void applyRecover()
        {
            if (cursorHud == null)
            {
                this.Logger.LogInfo("Recover stuck cursor is now " + recoverSwitch.Value
                    + "; it applies when the cursor HUD is created.");
                return;
            }

            if (quitSeen)
                return;
            this.Logger.LogInfo("Recover stuck cursor is now " + recoverSwitch.Value
                + "; disposing the cursor HUD and creating it again with that value.");
            IWebOverlay old = cursorHud;
            cursorHud = null;
            try
            {
                old.Dispose();
            }
            catch (Exception ex)
            {
                this.Logger.LogWarning("Disposing the cursor HUD failed: " + ex.GetType().Name + ": " + ex.Message);
            }

            if (cursorSwitch.Value)
                applyCursorHud();
        }

        private void applyCursorHud()
        {
            if (!cursorSwitch.Value)
            {
                cursorHud?.Hide();
                return;
            }

            if (quitSeen)
                return;
            if (cursorHud != null)
            {
                cursorHud.Show();
                return;
            }

            if (!displayModeOk())
                return;
            var options = new OverlayOptions
            {
                Transparent = true,
                Interactive = true,
                Width = CursorPage.WindowWidth,
                Height = CursorPage.WindowHeight,
                DispatchOnMainThread = true,
            };
            this.Logger.LogInfo("cursor hud: " + LibraryReflection.ApplyRecover(options, recoverSwitch.Value));
            IWebOverlay created = WebOverlays.Create(CursorTitle, options);
            if (created == null)
            {
                this.Logger.LogWarning("Overlays are unavailable (Create returned null) for '" + CursorTitle + "'.");
                return;
            }

            cursorHud = created;
            lastRegions = null;
            wire(created, CursorTitle, handle =>
            {
                // The page also pushes its boxes on its own; asking again covers a
                // push that was made before the channel was up.
                handle.ChannelMessage += (channel, payload) =>
                {
                    if (channel == "regions")
                        logRegions(payload, "pushed by the page");
                };
                handle.PageLoaded += () =>
                    handle.Request("regions", "", answer => logRegions(answer, "asked at PageLoaded"), 3000);
            });
            created.LoadHtml(CursorPage.Html());
        }

        private bool displayModeOk()
        {
            if (WebOverlayPlugin.IsDisplayModeSupported)
                return true;
            this.Logger.LogWarning("Exclusive fullscreen cannot show an overlay; use borderless windowed.");
            return false;
        }

        /// <summary>
        /// The common wiring, after the handle is stored in its field. Failure:
        /// log it, Dispose, forget the handle. VisibilityChanged and PageLoaded
        /// are test evidence and go to the log at Info.
        /// </summary>
        private void wire(IWebOverlay handle, string title, Action<IWebOverlay> extra)
        {
            handle.Failed += () =>
            {
                this.Logger.LogWarning("'" + title + "' failed (" + handle.Failure + "): " + handle.FailureMessage);
                handle.Dispose();
                forget(handle);
            };
            handle.VisibilityChanged += visible =>
                this.Logger.LogInfo("'" + title + "' VisibilityChanged: " + (visible ? "visible" : "hidden"));
            handle.PageLoaded += () => this.Logger.LogInfo("'" + title + "' PageLoaded");
            handle.Closed += () => this.Logger.LogInfo("'" + title + "' Closed");
            extra?.Invoke(handle);
        }

        private void forget(IWebOverlay handle)
        {
            if (ReferenceEquals(panel, handle))
                { panel = null; panelSwitch.Value = false; }
            if (ReferenceEquals(hud, handle))
                { hud = null; hudSwitch.Value = false; }
            if (ReferenceEquals(cursorHud, handle))
                { cursorHud = null; cursorSwitch.Value = false; }
        }

        // ---- the cursor HUD's evidence ---------------------------------------

        // payload: "<devicePixelRatio>|<innerWidth>x<innerHeight>|name:kind:x,y,w,h;..."
        private void logRegions(string payload, string source)
        {
            if (string.IsNullOrEmpty(payload) || payload == lastRegions)
                return;
            string[] parts = payload.Split('|');
            if (parts.Length != 3 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double scale))
            {
                this.Logger.LogWarning("cursor hud: unreadable regions payload from the page: " + payload);
                return;
            }

            lastRegions = payload;
            this.Logger.LogInfo("cursor hud regions: --scale " + parts[0] + " --regions \"" + parts[2] + "\"");
            this.Logger.LogInfo("cursor hud page: client area " + parts[1] + " CSS px, devicePixelRatio "
                + scale.ToString(CultureInfo.InvariantCulture) + " (" + source + ")");
        }

        private void applyReport()
        {
            if (!reportSwitch.Value)
                return;
            reportSwitch.Value = false;

            this.Logger.LogInfo("report: library " + LibraryReflection.LibraryVersion()
                + "; " + describe(PanelTitle, panel) + "; " + describe(HudTitle, hud) + "; " + describe(CursorTitle, cursorHud)
                + "; OverlayHost.Stopping reads " + QuitTrace.LibraryStopping());

            IWebOverlay target = cursorHud;
            if (target == null)
            {
                this.Logger.LogInfo("cursor hud counters: n/a (the cursor HUD does not exist)");
                this.Logger.LogInfo("cursor hud library counters: n/a (the cursor HUD does not exist)");
                return;
            }

            if (lastRegions != null)
            {
                string[] parts = lastRegions.Split('|');
                if (parts.Length == 3)
                    this.Logger.LogInfo("cursor hud regions: --scale " + parts[0] + " --regions \"" + parts[2] + "\"");
            }

            // Both lines are taken when the page has answered (or the deadline has
            // passed), so that they describe the same moment.
            target.Request("counters", "", answer =>
            {
                this.Logger.LogInfo("cursor hud counters: " + (answer ?? "<no answer from the page>"));
                this.Logger.LogInfo("cursor hud library counters: " + LibraryReflection.Counters(target));
            }, 3000);
        }

        /// <summary>
        /// Makes the library's own thread sleep, starting now. The race this
        /// test is about is the overlay thread reaching the end of its work
        /// after the game's main thread has stopped dispatching; on a machine
        /// where that thread is always early, this makes it late on purpose.
        /// A managed sleep, so the runtime's abort at shutdown ends it at the
        /// moment the main thread starts waiting for this thread.
        /// </summary>
        private void applyStall()
        {
            int ms = stallSwitch.Value;
            if (ms <= 0)
                return;
            stallSwitch.Value = 0;
            string failure = LibraryReflection.PostToOverlayThread(() =>
            {
                var watch = Stopwatch.StartNew();
                QuitTrace.Info("stall: the overlay thread sleeps now, for up to " + ms + " ms; thread="
                    + Thread.CurrentThread.ManagedThreadId + "; t=" + QuitTrace.ElapsedMilliseconds);
                try
                {
                    Thread.Sleep(ms);
                    QuitTrace.Info("stall: the sleep ran out after " + watch.ElapsedMilliseconds + " ms; t="
                        + QuitTrace.ElapsedMilliseconds + "; library stopping=" + QuitTrace.LibraryStopping());
                }
                catch (ThreadAbortException)
                {
                    // The runtime raises it again when this block ends.
                    QuitTrace.Info("stall: the sleep was ended by the runtime's thread abort after "
                        + watch.ElapsedMilliseconds + " ms; t=" + QuitTrace.ElapsedMilliseconds
                        + "; library stopping=" + QuitTrace.LibraryStopping());
                }
            });
            this.Logger.LogInfo(failure == null
                ? "stall: posted to the overlay thread (" + ms + " ms)"
                : "stall: not posted (" + failure + ")");
        }

        private static string describe(string title, IWebOverlay handle)
        {
            if (handle == null)
                return "'" + title + "' not created";
            try
            {
                return "'" + title + "' visible=" + handle.IsVisible + " pageLoaded=" + handle.IsPageLoaded
                    + " transparency=" + handle.Transparency;
            }
            catch (Exception ex)
            {
                return "'" + title + "' unreadable (" + ex.GetType().Name + ")";
            }
        }

        // ---- the quit --------------------------------------------------------

        // Returns true always: this handler only watches and never blocks the quit.
        private bool onWantsToQuit()
        {
            try
            {
                QuitTrace.Line("quit order: ", "Application.wantsToQuit");
            }
            catch
            {
            }
            return true;
        }

        private void onQuitting()
        {
            try
            {
                quitSeen = true;
                QuitTrace.Line("quit order: ", "Application.quitting");
                disposeOverlays(DisposeAt.Quitting, "Application.quitting");
            }
            catch
            {
            }
        }

        private void OnApplicationQuit()
        {
            try
            {
                quitSeen = true;
                QuitTrace.Line("quit order: ", "OnApplicationQuit");
                disposeOverlays(DisposeAt.OnApplicationQuit, "OnApplicationQuit");
            }
            catch
            {
            }
        }

        // Focus signals, with the managed call stack once a quit signal was
        // seen: a focus signal that arrives nested inside a quit event (because
        // something on the main thread let sent window messages through there)
        // shows the quit handler below it in the stack.
        private void OnApplicationFocus(bool focus)
        {
            focusSignal("OnApplicationFocus(" + focus + ")");
        }

        private void OnApplicationPause(bool pause)
        {
            focusSignal("OnApplicationPause(" + pause + ")");
        }

        private void onUnloading()
        {
            try
            {
                QuitTrace.Line("quit order: ", "Application.unloading");
            }
            catch
            {
            }
        }

        private void onFocusChanged(bool focus)
        {
            focusSignal("Application.focusChanged(" + focus + ")");
        }

        private void focusSignal(string name)
        {
            try
            {
                if (!quitSeen)
                {
                    this.Logger.LogInfo("focus signal: " + name + QuitTrace.Describe());
                    return;
                }
                string stack;
                try
                {
                    string[] lines = Environment.StackTrace.Replace(((char)13).ToString(), string.Empty).Split((char)10);
                    var kept = new System.Text.StringBuilder();
                    int taken = 0;
                    for (int i = 0; i < lines.Length && taken < 24; i++)
                    {
                        string line = lines[i].Trim();
                        if (line.Length == 0 || line.Contains("get_StackTrace") || line.Contains("focusSignal"))
                            continue;
                        int cut = line.IndexOf(" [0x", StringComparison.Ordinal);
                        if (cut > 0)
                            line = line.Substring(0, cut);
                        if (kept.Length > 0)
                            kept.Append(" <- ");
                        kept.Append(line.StartsWith("at ", StringComparison.Ordinal) ? line.Substring(3) : line);
                        taken++;
                    }
                    stack = kept.ToString();
                }
                catch (Exception ex)
                {
                    stack = "unreadable (" + ex.GetType().Name + ")";
                }
                QuitTrace.Line("quit order: ", name + " [focus signal during the quit]");
                QuitTrace.Info("quit order: stack of " + name + ": " + stack);
            }
            catch
            {
            }
        }

        private void OnDisable()
        {
            try
            {
                QuitTrace.Line("quit order: ", "OnDisable");
            }
            catch
            {
            }
        }

        private void OnDestroy()
        {
            try
            {
                Application.wantsToQuit -= onWantsToQuit;
                Application.quitting -= onQuitting;
                Application.focusChanged -= onFocusChanged;
                QuitTrace.Line("quit order: ", "OnDestroy");
                disposeOverlays(DisposeAt.OnDestroy, "OnDestroy");
            }
            catch
            {
            }
        }

        // Stands in for a page whose exit button disposes its overlay and quits the game
        // in one go: the dispose is live (the library is not stopping yet) and the quit
        // follows in the same frame.
        private void applyDisposeAndQuit()
        {
            if (!disposeQuitSwitch.Value)
                return;
            disposeQuitSwitch.Value = false;
            QuitTrace.Line("quit order: ", "dispose and quit (the test's own trigger)");
            disposeAll("the trigger, before Application.Quit()");
            QuitTrace.Info("dispose and quit: calling Application.Quit() now");
            Application.Quit();
        }

        private void disposeOverlays(DisposeAt moment, string eventName)
        {
            if (disposeAt.Value != moment)
                return;
            disposeAll(eventName);
        }

        private void disposeAll(string eventName)
        {
            var all = new List<KeyValuePair<string, IWebOverlay>>();
            if (panel != null)
                all.Add(new KeyValuePair<string, IWebOverlay>(PanelTitle, panel));
            if (hud != null)
                all.Add(new KeyValuePair<string, IWebOverlay>(HudTitle, hud));
            if (cursorHud != null)
                all.Add(new KeyValuePair<string, IWebOverlay>(CursorTitle, cursorHud));
            { panel = null; panelSwitch.Value = false; }
            { hud = null; hudSwitch.Value = false; }
            { cursorHud = null; cursorSwitch.Value = false; }

            QuitTrace.Info("disposing " + all.Count + " overlays at " + eventName);
            foreach (var pair in all)
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    pair.Value.Dispose();
                }
                catch (Exception ex)
                {
                    QuitTrace.Info("Dispose of '" + pair.Key + "' threw " + ex.GetType().Name + ": " + ex.Message);
                }

                watch.Stop();
                QuitTrace.Info("disposed '" + pair.Key + "' in "
                    + watch.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture) + " ms");
            }
        }

        // ---- pages -----------------------------------------------------------

        private const string PanelPage = @"<!doctype html>
<meta charset='utf-8'>
<style>
  body { margin:0; padding:24px; background:#171816; color:#d0cdbd; font-family:'Segoe UI',system-ui,sans-serif; }
  h1 { color:#c2ad6d; font-size:1.3rem; margin:0 0 6px; }
  p { color:#918e7e; font-size:.9rem; margin:0 0 12px; }
</style>
<h1>GameTest panel</h1>
<p>A framed window of the WebOverlay game test. It takes the foreground when shown.</p>";

        private const string HudPage = @"<!doctype html>
<meta charset='utf-8'>
<style>
  body { margin:0; overflow:hidden; font-family:'Segoe UI',system-ui,sans-serif; }
  #line { position:absolute; top:12px; right:16px; color:#c2ad6d; font-size:14px;
          text-shadow:0 1px 4px rgba(0,0,0,0.8); }
</style>
<div id='line'>GameTest hud (click-through)</div>";
    }

    /// <summary>
    /// An object of its own, outside the BepInEx manager object, that logs the
    /// quit callbacks it gets: whether other objects see the same order.
    /// </summary>
    internal sealed class QuitWitness : MonoBehaviour
    {
        private const string Prefix = "quit order (witness object): ";

        private void OnApplicationQuit() => QuitTrace.Line(Prefix, "OnApplicationQuit");

        private void OnDisable() => QuitTrace.Line(Prefix, "OnDisable");

        private void OnDestroy() => QuitTrace.Line(Prefix, "OnDestroy");
    }
}
