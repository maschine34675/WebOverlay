using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.Injection;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using UnityEngine;
using WebOverlay;

namespace WebOverlay.GameTest
{
    /// <summary>
    /// SPT 5.0 only. A test consumer of the in-game engine. It is driven from
    /// outside the game through the config section "InGame" and reports to the
    /// BepInEx log alone: EVENT (what an overlay raised), STATE, CHECK with
    /// PASS or FAIL, PAGE (what a page sent on its log channel) and CMD (start
    /// and end of a command). Uses the public interface of the library, except
    /// for a few checks that read its private parts by reflection.
    /// Nothing here is part of a release.
    /// </summary>
    [BepInPlugin("com.anvil.weboverlay.gametest.ingame", "WebOverlay in-game test", "1.0.0")]
    // A bare version means exactly that version to BepInEx 6.
    [BepInDependency("com.anvil.weboverlay", ">=1.16.0")]
    public class InGameTestPlugin : BasePlugin
    {
        private const string PanelName = "panel";
        private const string HudName = "hud";
        private const string DetachedName = "detached";
        private const string SecondName = "second";
        private const string VariantName = "variant";
        private const string BadScriptName = "badscript";
        private const string RemoteName = "remote";
        private const string FloodName = "flood";
        private const string EarlyName = "early";
        private const string BlockerName = "WebOverlayBlocker";

        private const int HtmlLargeFiller = 300000;
        private const int HtmlTooLargeLength = 1500000;
        private const float QuadWidth = 0.6f;
        private const float QuadHeight = QuadWidth * 640f / 1024f;
        private const float QuadDistance = 0.8f;
        private const float PixelsPerNotch = 120f;

        /// <summary>One overlay of the test and what it has reported so far.</summary>
        private sealed class Subject
        {
            internal string Name;
            internal IInGameOverlay Overlay;
            // The target the plugin gave it last; exactly one of the two is set.
            internal string Html;
            internal string Url;
            internal volatile bool Ready;
            internal volatile bool Failed;
            internal volatile bool Disposed;
            internal volatile bool MaterialStale;
            internal int PageLoads;
            // Filled only while a selftest listens.
            internal volatile bool Capturing;
            internal readonly List<KeyValuePair<string, string>> Messages = new List<KeyValuePair<string, string>>();
            internal readonly List<string> Raws = new List<string>();
        }

        /// <summary>A command that takes more than one frame.</summary>
        private sealed class Job
        {
            internal string Command;
            internal Func<bool> Tick;
        }

        private sealed class PendingReply
        {
            internal Action<string> Reply;
            internal string Answer;
            internal int Frames;
        }

        private sealed class Verdict
        {
            internal bool Pass;
            internal string Detail;
        }

        /// <summary>One check of the selftest or of csp: started once, then polled until it has a verdict.</summary>
        private sealed class Step
        {
            internal string Name;
            internal int TimeoutMs = 15000;
            internal Action Start;
            internal Func<Verdict> Poll;
            internal Func<string> Waiting;
        }

        private sealed class Selftest
        {
            // The command that started it: "selftest" or "csp".
            internal string Name;
            internal Subject Subject;
            internal List<Step> Steps;
            internal int Index;
            internal bool Started;
            internal long StartedAt;
            internal int Passed;
            internal int Failed;
        }

        private ConfigEntry<bool> panelSwitch;
        private ConfigEntry<bool> hudSwitch;
        private ConfigEntry<bool> hudFeed;
        private ConfigEntry<bool> hudInLoad;
        private ConfigEntry<bool> detachedSwitch;
        private ConfigEntry<bool> detachedInputSwitch;
        private ConfigEntry<bool> takeInputOption;
        private ConfigEntry<bool> closeF7Option;
        private ConfigEntry<int> orderOption;
        private ConfigEntry<string> commandEntry;

        private bool lastPanel;
        private bool lastHud;
        private bool lastHudFeed = true;
        private bool lastDetached;
        private bool lastDetachedInput;
        private string lastCommand = "";

        private readonly List<Subject> subjects = new List<Subject>();
        private readonly List<Job> jobs = new List<Job>();
        private bool pumpVariant;
        private volatile int serverPort;
        private volatile System.Net.Sockets.TcpListener server;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> served =
            new System.Collections.Concurrent.ConcurrentQueue<string>();
        private readonly List<PendingReply> replies = new List<PendingReply>();
        private readonly HashSet<string> errorsLogged = new HashSet<string>();
        private Selftest selftest;
        private int tokenCount;

        private int mainThreadId;
        private volatile int lastFrame;

        private GameObject quad;
        private Material quadMaterial;
        private long nextCameraTry;
        private bool noCameraLogged;

        private Subject pointerSubject;
        private readonly bool[] held = new bool[3];
        private float pointerU = -1f;
        private float pointerV = -1f;
        private bool feeding;

        /// <summary>Binds the config entries and adds the component that drives the plugin.</summary>
        public override void Load()
        {
            mainThreadId = Thread.CurrentThread.ManagedThreadId;

            panelSwitch = Config.Bind("InGame", "Panel", false,
                "True creates a Screen panel of 900 x 600 with the test page and shows it; false disposes it.");
            hudSwitch = Config.Bind("InGame", "Hud", false,
                "True creates a transparent full-screen HUD; false disposes it.");
            hudFeed = Config.Bind("InGame", "Hud feed", true,
                "True posts the frame number to the HUD on every frame. False stops that and the HUD page's own frame"
                + " counter, so that the page stands still and the cost of an idle HUD can be measured.");
            hudInLoad = Config.Bind("InGame", "Create HUD in Load", false,
                "True creates the HUD inside this plugin's Load, before the first frame, to see what an overlay created"
                + " that early does. The one entry that acts at start; set it in the .cfg before the game starts.");
            detachedSwitch = Config.Bind("InGame", "Detached", false,
                "True creates a Detached overlay of 1024 x 640 on a quad in front of the camera; false disposes it.");
            detachedInputSwitch = Config.Bind("InGame", "Detached input", false,
                "Calls SetInput on the detached overlay; while it has input the plugin feeds it the mouse.");
            takeInputOption = Config.Bind("InGame", "Take input when shown", true,
                "InGameOptions.TakeInputWhenShown, read when an overlay is created.");
            closeF7Option = Config.Bind("InGame", "Close keys include F7", false,
                "Adds F7, the plugin's own toggle key, to the close keys; read when an overlay is created.");
            orderOption = Config.Bind("InGame", "Order", 0,
                "InGameOptions.Order, read when an overlay is created.");
            commandEntry = Config.Bind("InGame", "Command", "",
                "One command; it is run when the value changes, and the entry then empties itself. state, selftest [panel|detached|hud],"
                + " html-large, html-toolarge, csp, page, navigate <url>, nav-foreign <url>, forge-url <address>, reload,"
                + " show, hide, toggle, input-on, input-off, dispose, bounds <x> <y> <w> <h>, park, unpark, second-panel,"
                + " second-dispose, badscript, remote <https url>, script <javascript>, script-on <overlay> <javascript>,"
                + " navigate-on <overlay> <url>,"
                + " sendkey <key> [overlay], variant <opacity|theme|vhost|cert|manual|default|nokeys|empty|"
                + "userscript|userscript-listed>, variant-dispose,"
                + " pump [on|off], devtools <overlay> <json>, screen, screenmode <w> <h> <exclusive|borderless|windowed>,"
                + " serve, serve-stop, manualflood, earlydispose, redirect-answer, retarget-cold, retarget-order,"
                + " quick-targets, variant badorigin.");

            // A value left in the .cfg never opens or runs anything at start.
            panelSwitch.Value = false;
            hudSwitch.Value = false;
            hudFeed.Value = true;
            detachedSwitch.Value = false;
            detachedInputSwitch.Value = false;
            commandEntry.Value = "";

            try
            {
                if (!ClassInjector.IsTypeRegisteredInIl2Cpp<InGameTestDriver>())
                    ClassInjector.RegisterTypeInIl2Cpp<InGameTestDriver>();
                InGameTestDriver.Owner = this;
                AddComponent<InGameTestDriver>();
            }
            catch (Exception ex)
            {
                Log.LogInfo("STATE plugin has no message component, nothing will run: " + ex.GetType().Name + ": " + ex.Message);
                return;
            }

            Log.LogInfo("STATE plugin loaded; InGameOverlays.IsAvailable=" + available());

            if (hudInLoad.Value)
            {
                Log.LogInfo("STATE creating the HUD inside Load");
                hudSwitch.Value = lastHud = true;
                guard("hud in Load", createHud);
            }
        }

        // ---- the frame ---------------------------------------------------------

        /// <summary>One frame, from <see cref="InGameTestDriver"/>.</summary>
        internal void DriverUpdate()
        {
            mainThreadId = Thread.CurrentThread.ManagedThreadId;
            guard("frame count", () => lastFrame = Time.frameCount);
            guard("hotkey", updateHotkey);
            guard("switches", updateSwitches);
            guard("command", updateCommand);
            guard("hud feed", updateHud);
            guard("detached quad", updateQuad);
            guard("pointer feed", updatePointer);
            guard("deferred replies", updateReplies);
            guard("jobs", updateJobs);
            guard("pump", updatePump);
            guard("served", updateServed);
        }

        /// <summary>Disposes whatever still exists.</summary>
        internal void DriverDestroy()
        {
            stopServer();
            for (int i = subjects.Count - 1; i >= 0; i--)
            {
                Subject subject = subjects[i];
                guard("dispose at destroy", () => dispose(subject));
            }
        }

        // Once per kind: a failure in the frame would otherwise be logged every frame.
        private void guard(string what, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                if (errorsLogged.Add(what))
                    Log.LogInfo("STATE plugin-error in " + what + ": " + ex.GetType().Name + ": " + ex.Message
                        + "; further errors there are not logged.");
            }
        }

        private void updateHotkey()
        {
            if (!Input.GetKeyDown(KeyCode.F7))
                return;
            Subject panel = find(PanelName);
            if (panel == null)
                return;
            Log.LogInfo("EVENT hotkey toggle frame=" + Time.frameCount);
            panel.Overlay.Toggle();
        }

        private void updateSwitches()
        {
            if (panelSwitch.Value != lastPanel)
            {
                lastPanel = panelSwitch.Value;
                if (lastPanel)
                    createPanel();
                else
                    disposeNamed(PanelName);
            }
            if (hudSwitch.Value != lastHud)
            {
                lastHud = hudSwitch.Value;
                if (lastHud)
                    createHud();
                else
                    disposeNamed(HudName);
            }
            if (hudFeed.Value != lastHudFeed)
            {
                lastHudFeed = hudFeed.Value;
                Log.LogInfo("STATE hud-feed " + (lastHudFeed ? "on" : "off") + " frame=" + Time.frameCount);
                tellHudFeed(find(HudName));
            }
            if (detachedSwitch.Value != lastDetached)
            {
                lastDetached = detachedSwitch.Value;
                if (lastDetached)
                    createDetached();
                else
                    disposeNamed(DetachedName);
            }
            if (detachedInputSwitch.Value != lastDetachedInput)
            {
                lastDetachedInput = detachedInputSwitch.Value;
                Subject detached = find(DetachedName);
                if (detached != null)
                    detached.Overlay.SetInput(lastDetachedInput);
            }
        }

        private void updateCommand()
        {
            string value = commandEntry.Value ?? "";
            if (value == lastCommand)
                return;
            lastCommand = value;
            if (value.Trim().Length == 0)
                return;
            // Emptied so that the same command can be given again.
            commandEntry.Value = "";
            lastCommand = "";
            runCommand(value.Trim());
        }

        private void updateHud()
        {
            Subject hud = find(HudName);
            if (hud == null || hud.Failed || !hudFeed.Value)
                return;
            hud.Overlay.Post("frame", Time.frameCount.ToString(CultureInfo.InvariantCulture), PostOptions.LatestOnly);
        }

        private void updateReplies()
        {
            List<PendingReply> due = null;
            lock (replies)
            {
                for (int i = replies.Count - 1; i >= 0; i--)
                {
                    if (--replies[i].Frames > 0)
                        continue;
                    if (due == null)
                        due = new List<PendingReply>();
                    due.Add(replies[i]);
                    replies.RemoveAt(i);
                }
            }
            if (due == null)
                return;
            foreach (PendingReply pending in due)
                pending.Reply(pending.Answer);
        }

        private void updateJobs()
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                Job job = jobs[i];
                bool done;
                try
                {
                    done = job.Tick();
                }
                catch (Exception ex)
                {
                    Log.LogInfo("CMD " + clip(job.Command) + " error " + ex.GetType().Name + ": " + ex.Message);
                    done = true;
                    if (selftest != null && job.Command.StartsWith(selftest.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        selftest.Subject.Capturing = false;
                        selftest = null;
                    }
                }
                if (!done)
                    continue;
                jobs.RemoveAt(i--);
                Log.LogInfo("CMD " + clip(job.Command) + " done");
            }
        }

        // ---- the overlays ------------------------------------------------------

        private void createPanel()
        {
            Subject panel = create(PanelName, "InGame test panel", InGameSurface.Screen, false, 900, 600, null);
            if (panel == null)
                return;
            load(panel, InGameTestPage.Test());
            panel.Overlay.Show(outcome => logEvent(panel, "ShowOutcome", "outcome=" + outcome));
        }

        private void createHud()
        {
            Subject hud = create(HudName, "InGame test hud", InGameSurface.Screen, true, 0, 0, null);
            if (hud == null)
                return;
            load(hud, InGameTestPage.Hud());
            tellHudFeed(hud);
        }

        // The page counts its own frames and writes the rate once a second,
        // which has to stop as well for the HUD to stand still.
        private void tellHudFeed(Subject hud) =>
            hud?.Overlay.Post("feed", hudFeed.Value ? "on" : "off", PostOptions.Retain);

        private void createDetached()
        {
            Subject detached = create(DetachedName, "InGame test detached", InGameSurface.Detached, false, 1024, 640, null);
            if (detached == null)
                return;
            noCameraLogged = false;
            nextCameraTry = 0;
            load(detached, InGameTestPage.Test());
            if (detachedInputSwitch.Value)
                detached.Overlay.SetInput(true);
        }

        private Subject create(string name, string title, InGameSurface surface, bool transparent, int width, int height,
            UserScript[] scripts)
        {
            return create(name, title, surface, transparent, width, height, scripts, null);
        }

        private Subject create(string name, string title, InGameSurface surface, bool transparent, int width, int height,
            UserScript[] scripts, Action<OverlayOptions> adjust)
        {
            var options = new OverlayOptions
            {
                Width = width,
                Height = height,
                Transparent = transparent,
                CloseKeys = closeF7Option.Value
                    ? new[] { 0x1B, WebOverlayPlugin.VirtualKey(KeyCode.F7) }
                    : new[] { 0x1B },
                UserScripts = scripts,
            };
            adjust?.Invoke(options);
            var inGame = new InGameOptions
            {
                Surface = surface,
                TakeInputWhenShown = takeInputOption.Value,
                Order = orderOption.Value,
            };
            IInGameOverlay overlay = InGameOverlays.Create(title, options, inGame);
            if (overlay == null)
            {
                Log.LogInfo("EVENT CreateReturnedNull overlay=" + name + " frame=" + Time.frameCount
                    + " InGameOverlays.IsAvailable=" + available());
                return null;
            }

            var subject = new Subject { Name = name, Overlay = overlay };
            subjects.Add(subject);
            Log.LogInfo("STATE created overlay=" + name + " frame=" + Time.frameCount + " takeInputWhenShown="
                + inGame.TakeInputWhenShown + " order=" + inGame.Order + " closeKeyF7=" + closeF7Option.Value);
            wire(subject);
            return subject;
        }

        // Handlers only log and set fields: should one arrive off the main
        // thread, the line says so and nothing of Unity has been touched.
        private void wire(Subject subject)
        {
            IInGameOverlay overlay = subject.Overlay;
            overlay.Ready += () =>
            {
                subject.Ready = true;
                subject.MaterialStale = true;
                logEvent(subject, "Ready", null);
            };
            overlay.Failed += () =>
            {
                subject.Failed = true;
                logEvent(subject, "Failed", "failure=" + overlay.Failure + " message=" + overlay.FailureMessage);
            };
            overlay.PageLoaded += () =>
            {
                Interlocked.Increment(ref subject.PageLoads);
                logEvent(subject, "PageLoaded", null);
            };
            overlay.VisibilityChanged += visible => logEvent(subject, "VisibilityChanged", "visible=" + visible);
            overlay.Closed += () => logEvent(subject, "Closed", null);
            overlay.ChannelsFailed += () => logEvent(subject, "ChannelsFailed", null);
            overlay.InputChanged += has => logEvent(subject, "InputChanged", "hasInput=" + has);
            overlay.TextureChanged += () =>
            {
                subject.MaterialStale = true;
                logEvent(subject, "TextureChanged", null);
            };
            // The engine never raises it, so a line here is a finding.
            overlay.KeyPressed += key => logEvent(subject, "KeyPressed", "key=" + key);
            overlay.ChannelMessage += (channel, payload) =>
            {
                if (channel == "log")
                    Log.LogInfo("PAGE overlay=" + subject.Name + " frame=" + frameNow() + threadNote() + " " + clip(payload));
                else
                    logEvent(subject, "ChannelMessage", "channel=" + channel + " payload=" + clip(payload));
                if (!subject.Capturing)
                    return;
                lock (subject.Messages)
                    subject.Messages.Add(new KeyValuePair<string, string>(channel, payload));
            };
            overlay.MessageReceived += text =>
            {
                logEvent(subject, "MessageReceived", "text=" + clip(text));
                if (!subject.Capturing)
                    return;
                lock (subject.Messages)
                    subject.Raws.Add(text);
            };

            overlay.OnRequest("ask", payload => "host answers '" + payload + "' at frame " + frameNow());
            overlay.OnRequest("st.host-sync", payload => "sync:" + payload);
            overlay.OnRequest("st.host-async", (payload, reply) =>
            {
                lock (replies)
                    replies.Add(new PendingReply { Reply = reply, Answer = "async:" + payload, Frames = 5 });
            });
            overlay.OnRequest("st.host-thread", (payload, reply) => ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Thread.Sleep(50);
                    reply("thread:" + payload);
                }
                catch (Exception ex)
                {
                    Log.LogInfo("STATE plugin-error in a reply from a worker thread: " + ex.GetType().Name + ": " + ex.Message);
                }
            }));
            overlay.Post("host", "hello from the plugin, overlay " + subject.Name, PostOptions.Retain);
        }

        private void load(Subject subject, string html)
        {
            subject.Html = html;
            subject.Url = null;
            subject.Overlay.LoadHtml(html);
        }

        private void navigate(Subject subject, string url)
        {
            subject.Url = url;
            subject.Html = null;
            subject.Overlay.Navigate(url);
        }

        private void reload(Subject subject)
        {
            if (subject.Url != null)
                subject.Overlay.Navigate(subject.Url);
            else
                subject.Overlay.LoadHtml(subject.Html);
        }

        private Subject find(string name)
        {
            foreach (Subject subject in subjects)
            {
                if (subject.Name == name)
                    return subject;
            }
            return null;
        }

        private void disposeNamed(string name)
        {
            Subject subject = find(name);
            if (subject != null)
                dispose(subject);
        }

        private void dispose(Subject subject)
        {
            subjects.Remove(subject);
            subject.Disposed = true;
            if (subject.Name == DetachedName)
            {
                releasePointer();
                destroyQuad();
            }
            Log.LogInfo("STATE disposing overlay=" + subject.Name + " frame=" + Time.frameCount);
            subject.Overlay.Dispose();
            Log.LogInfo("STATE disposed overlay=" + subject.Name + " frame=" + Time.frameCount);
        }

        // ---- the detached overlay ----------------------------------------------

        private void updateQuad()
        {
            Subject detached = find(DetachedName);
            if (detached == null)
                return;
            if (detached.Failed)
            {
                destroyQuad();
                return;
            }

            long now = Environment.TickCount64;
            if (now < nextCameraTry)
                return;
            Camera camera = Camera.main;
            if (camera == null)
            {
                nextCameraTry = now + 1000;
                if (!noCameraLogged)
                {
                    noCameraLogged = true;
                    Log.LogInfo("STATE detached-quad there is no main camera; trying again each second.");
                }
                return;
            }
            noCameraLogged = false;

            // A scene change takes the camera and the quad under it with it.
            if (quad == null)
            {
                quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
                quad.name = "WebOverlayInGameTestQuad";
                // It must not push the player or catch the game's rays.
                Collider collider = quad.GetComponent<Collider>();
                if (collider != null)
                    UnityEngine.Object.Destroy(collider);
                quad.GetComponent<Renderer>().enabled = false;
                detached.MaterialStale = true;
            }

            Transform place = quad.transform;
            if (place.parent != camera.transform)
            {
                place.SetParent(camera.transform, false);
                place.localPosition = new Vector3(0f, 0f, QuadDistance);
                // A quad is seen from its local -Z, which is where the camera is.
                place.localRotation = Quaternion.identity;
                place.localScale = new Vector3(QuadWidth, QuadHeight, 1f);
                Log.LogInfo("STATE detached-quad placed on camera " + camera.name + " frame=" + Time.frameCount);
            }

            if (!detached.MaterialStale || !detached.Ready)
                return;
            Material material = detached.Overlay.CreateMaterial();
            if (material == null)
                return;
            detached.MaterialStale = false;
            Renderer renderer = quad.GetComponent<Renderer>();
            renderer.sharedMaterial = material;
            renderer.enabled = true;
            if (quadMaterial != null)
                UnityEngine.Object.Destroy(quadMaterial);
            quadMaterial = material;
            Texture2D texture = detached.Overlay.Texture;
            Log.LogInfo("STATE detached-quad has a material, shader " + material.shader.name + ", texture "
                + (texture == null ? "null" : texture.width + "x" + texture.height) + " frame=" + Time.frameCount);
        }

        private void destroyQuad()
        {
            if (quad != null)
                UnityEngine.Object.Destroy(quad);
            if (quadMaterial != null)
                UnityEngine.Object.Destroy(quadMaterial);
            quad = null;
            quadMaterial = null;
        }

        // The quad's corners on the screen in the pixels of Input.mousePosition
        // (origin bottom left): top left, top right, bottom right, bottom left.
        // Through the viewport, because a camera that renders at a lower
        // resolution than the window would give other pixels.
        private Vector2[] quadOnScreen()
        {
            Camera camera = Camera.main;
            if (camera == null || quad == null)
                return null;
            var local = new[]
            {
                new Vector3(-0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f),
                new Vector3(0.5f, -0.5f, 0f), new Vector3(-0.5f, -0.5f, 0f),
            };
            var corners = new Vector2[4];
            for (int i = 0; i < 4; i++)
            {
                Vector3 view = camera.WorldToViewportPoint(quad.transform.TransformPoint(local[i]));
                if (view.z <= 0f)
                    return null;
                corners[i] = new Vector2(view.x * Screen.width, view.y * Screen.height);
            }
            return corners;
        }

        // Written with the origin at the top left, as a screenshot has it.
        private static string describeCorners(Vector2[] corners)
        {
            string[] names = { "topLeft", "topRight", "bottomRight", "bottomLeft" };
            var text = new StringBuilder();
            for (int i = 0; i < 4; i++)
                text.Append(' ').Append(names[i]).Append('=').Append(Mathf.RoundToInt(corners[i].x)).Append(',')
                    .Append(Mathf.RoundToInt(Screen.height - corners[i].y));
            return text.ToString();
        }

        private void updatePointer()
        {
            Subject detached = find(DetachedName);
            if (detached == null || detached.Failed || !detached.Overlay.HasInput)
            {
                releasePointer();
                return;
            }
            Vector2[] corners = quadOnScreen();
            if (corners == null)
                return;
            if (!feeding)
            {
                feeding = true;
                pointerSubject = detached;
                pointerU = -1f;
                pointerV = -1f;
                Log.LogInfo("STATE detached-quad feeding the pointer, screen " + Screen.width + "x" + Screen.height
                    + describeCorners(corners));
            }

            Vector3 mouse = Input.mousePosition;
            Vector2 toMouse = new Vector2(mouse.x, mouse.y) - corners[0];
            Vector2 across = corners[1] - corners[0];
            Vector2 down = corners[3] - corners[0];
            float determinant = across.x * down.y - across.y * down.x;
            if (Mathf.Abs(determinant) < 1f)
                return;
            float u = (toMouse.x * down.y - toMouse.y * down.x) / determinant;
            float v = (across.x * toMouse.y - across.y * toMouse.x) / determinant;
            bool inside = u >= 0f && u <= 1f && v >= 0f && v <= 1f;

            if (inside && (u != pointerU || v != pointerV))
                detached.Overlay.PointerMove(u, v);
            pointerU = Mathf.Clamp01(u);
            pointerV = Mathf.Clamp01(v);

            for (int button = 0; button < held.Length; button++)
            {
                // A press at a point a panel covers is that panel's alone.
                if (inside && Input.GetMouseButtonDown(button)
                    && !InGameOverlays.PanelCovers(new Vector2(mouse.x, mouse.y)))
                {
                    held[button] = true;
                    detached.Overlay.PointerDown(u, v, button);
                }
                // A press that began on the page ends there, wherever the mouse is now.
                if (held[button] && (Input.GetMouseButtonUp(button) || !Input.GetMouseButton(button)))
                {
                    held[button] = false;
                    detached.Overlay.PointerUp(pointerU, pointerV, button);
                }
            }

            Vector2 wheel = Input.mouseScrollDelta;
            // Unity counts a wheel turned away from the player as positive, the
            // library a page scrolled down.
            if (inside && (wheel.x != 0f || wheel.y != 0f)
                && !InGameOverlays.PanelCovers(new Vector2(mouse.x, mouse.y)))
                detached.Overlay.Scroll(u, v, wheel.x * PixelsPerNotch, -wheel.y * PixelsPerNotch);
        }

        private void releasePointer()
        {
            if (!feeding)
                return;
            feeding = false;
            for (int button = 0; button < held.Length; button++)
            {
                if (!held[button])
                    continue;
                held[button] = false;
                if (pointerSubject != null && !pointerSubject.Disposed)
                    pointerSubject.Overlay.PointerUp(pointerU, pointerV, button);
            }
            pointerSubject = null;
        }

        // ---- commands ----------------------------------------------------------

        private void runCommand(string text)
        {
            Log.LogInfo("CMD " + clip(text) + " start frame=" + Time.frameCount);
            int space = text.IndexOfAny(new[] { ' ', '\t' });
            string verb = (space < 0 ? text : text.Substring(0, space)).ToLowerInvariant();
            string rest = space < 0 ? "" : text.Substring(space + 1).Trim();
            Func<bool> more = null;
            try
            {
                more = dispatch(verb, rest);
            }
            catch (Exception ex)
            {
                Log.LogInfo("CMD " + clip(text) + " error " + ex.GetType().Name + ": " + ex.Message);
            }
            if (more == null)
                Log.LogInfo("CMD " + clip(text) + " done");
            else
                jobs.Add(new Job { Command = text, Tick = more });
        }

        // Null when the command is finished, else what is polled until it is.
        private Func<bool> dispatch(string verb, string rest)
        {
            string[] args = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            string name = args.Length > 0 ? args[0].ToLowerInvariant() : PanelName;
            Subject subject;
            switch (verb)
            {
                case "state":
                    logState();
                    return null;

                // screen: what the game says about its window and display.
                case "screen":
                    logScreen();
                    return null;

                // screenmode <width> <height> <exclusive|borderless|windowed>: sets it
                // behind the game's settings screen, which then shows something else.
                case "screenmode":
                    setScreenMode(args);
                    return null;

                // pump [on|off]: one PumpEvents on the variant, or one every frame.
                case "pump":
                    subject = required(verb, VariantName);
                    if (subject == null)
                        return null;
                    if (name == "on" || name == "off")
                        pumpVariant = name == "on";
                    else
                        subject.Overlay.PumpEvents();
                    Log.LogInfo("STATE pump every-frame=" + pumpVariant);
                    return null;

                // serve: a loopback server of the test's own. /file answers as an
                // attachment, everything else as a page with a link to it.
                case "serve":
                    startServer();
                    return null;

                case "serve-stop":
                    stopServer();
                    Log.LogInfo("STATE serve stopped");
                    return null;

                case "selftest":
                    subject = required(verb, name);
                    return subject == null ? null : startChecks(verb, subject, steps(subject));

                // manualflood and earlydispose need an overlay of their own.
                case "manualflood":
                    manualFlood();
                    return null;

                case "earlydispose":
                    return earlyDispose();

                // These four use an overlay and servers of their own.
                case "redirect-answer":
                    return ownRun(verb, "redirect", redirectAnswer);

                case "retarget-cold":
                    return ownRun(verb, "cold", retargetCold);

                case "retarget-order":
                    return ownRun(verb, "order", retargetOrder);

                case "quick-targets":
                    return ownRun(verb, "quick", quickTargets);

                case "html-large":
                    subject = loadedPanel(verb);
                    return subject == null ? null : htmlLarge(subject);

                case "html-toolarge":
                    subject = loadedPanel(verb);
                    return subject == null ? null : htmlTooLarge(subject);

                case "csp":
                    subject = loadedPanel(verb);
                    return subject == null ? null : startChecks(verb, subject, cspSteps(subject));

                case "page":
                    subject = required(verb, PanelName);
                    if (subject != null)
                        load(subject, InGameTestPage.Test());
                    return null;

                case "forge-url":
                    subject = loadedPanel(verb);
                    return subject == null || !requiredArgument(verb, rest) ? null : forgeUrl(subject, rest);

                case "navigate":
                    subject = required(verb, PanelName);
                    if (subject != null && requiredArgument(verb, rest))
                        navigate(subject, rest);
                    return null;

                // navigate-on <overlay> <url>: Navigate on any overlay.
                case "navigate-on":
                    if (args.Length < 2)
                    {
                        Log.LogInfo("CMD navigate-on refused: give an overlay and an address.");
                        return null;
                    }
                    subject = required(verb, name);
                    if (subject != null)
                        navigate(subject, rest.Substring(args[0].Length).Trim());
                    return null;

                case "nav-foreign":
                    subject = required(verb, PanelName);
                    if (subject != null && requiredArgument(verb, rest))
                        subject.Overlay.ExecuteScript("location.href=" + quote(rest) + ";");
                    return null;

                case "reload":
                    subject = required(verb, name);
                    if (subject != null)
                        reload(subject);
                    return null;

                case "show":
                case "hide":
                    subject = required(verb, name);
                    if (subject == null)
                        return null;
                    Subject target = subject;
                    if (verb == "show")
                        target.Overlay.Show(outcome => logEvent(target, "ShowOutcome", "outcome=" + outcome));
                    else
                        target.Overlay.Hide(outcome => logEvent(target, "HideOutcome", "outcome=" + outcome));
                    return null;

                case "toggle":
                    required(verb, name)?.Overlay.Toggle();
                    return null;

                case "input-on":
                case "input-off":
                    required(verb, name)?.Overlay.SetInput(verb == "input-on");
                    return null;

                case "dispose":
                    if (required(verb, name) != null)
                        disposeByCommand(name);
                    return null;

                case "bounds":
                    bounds(args);
                    return null;

                case "park":
                    required(verb, name)?.Overlay.SetShape(new[] { new OverlayRegion(0, 0, 0, 0) });
                    return null;

                case "unpark":
                    required(verb, name)?.Overlay.SetShape(null);
                    return null;

                case "second-panel":
                    createSecond();
                    return null;

                case "second-dispose":
                    if (required(verb, SecondName) != null)
                        disposeNamed(SecondName);
                    return null;

                case "badscript":
                    return badScript();

                case "remote":
                    return requiredArgument(verb, rest) ? remote(rest) : null;

                case "script":
                    subject = required(verb, PanelName);
                    return subject == null || !requiredArgument(verb, rest) ? null : script(subject, rest);

                // script-on <overlay> <js>
                case "script-on":
                    if (args.Length < 2)
                    {
                        Log.LogInfo("CMD script-on refused: give an overlay and a script.");
                        return null;
                    }
                    subject = required(verb, name);
                    return subject == null ? null : script(subject, rest.Substring(args[0].Length).Trim());

                // sendkey <key> [overlay]: the overlay's SendKey, the detached overlay by default.
                case "sendkey":
                    if (!requiredArgument(verb, rest))
                        return null;
                    subject = required(verb, args.Length > 1 ? args[1].ToLowerInvariant() : DetachedName);
                    subject?.Overlay.SendKey(args[0]);
                    return null;

                // devtools <overlay> <json>: one raw DevTools message to that overlay's
                // browser view. A test tool only: it reaches into the library's
                // private parts, which no mod may do.
                case "devtools":
                    if (args.Length < 2)
                    {
                        Log.LogInfo("CMD devtools refused: give an overlay and a message.");
                        return null;
                    }
                    subject = required(verb, name);
                    if (subject != null)
                        sendDevTools(subject, rest.Substring(args[0].Length).Trim());
                    return null;

                // variant <kind>: a third panel with one option set.
                case "variant":
                    if (name == "badorigin")
                        return ownRun(verb + " " + name, "badorigin", badOrigin);
                    createVariant(name);
                    return null;

                case "variant-dispose":
                    if (required(verb, VariantName) != null)
                        disposeNamed(VariantName);
                    return null;

                default:
                    Log.LogInfo("CMD " + verb + " refused: there is no such command.");
                    return null;
            }
        }

        private Subject required(string verb, string name)
        {
            Subject subject = find(name);
            if (subject == null)
                Log.LogInfo("CMD " + verb + " refused: there is no overlay '" + name + "'.");
            return subject;
        }

        private bool requiredArgument(string verb, string rest)
        {
            if (rest.Length > 0)
                return true;
            Log.LogInfo("CMD " + verb + " refused: it needs an argument.");
            return false;
        }

        private Subject loadedPanel(string verb)
        {
            Subject panel = required(verb, PanelName);
            if (panel == null || panel.Overlay.IsPageLoaded)
                return panel;
            // A load still under way would be taken for the answer to this one.
            Log.LogInfo("CMD " + verb + " refused: the panel's page is not loaded; give the command again after PageLoaded.");
            return null;
        }

        // The switch follows, so that turning it on again creates anew.
        private void disposeByCommand(string name)
        {
            disposeNamed(name);
            if (name == PanelName)
                panelSwitch.Value = lastPanel = false;
            else if (name == HudName)
                hudSwitch.Value = lastHud = false;
            else if (name == DetachedName)
                detachedSwitch.Value = lastDetached = false;
        }

        private void bounds(string[] args)
        {
            if (args.Length < 4)
            {
                Log.LogInfo("CMD bounds refused: give x y width height, '-' keeps a value, then optionally an overlay.");
                return;
            }
            var values = new int?[4];
            for (int i = 0; i < 4; i++)
            {
                if (args[i] == "-")
                    continue;
                if (!int.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                {
                    Log.LogInfo("CMD bounds refused: '" + args[i] + "' is not a whole number.");
                    return;
                }
                values[i] = value;
            }
            Subject subject = required("bounds", args.Length > 4 ? args[4].ToLowerInvariant() : PanelName);
            subject?.Overlay.SetBounds(values[0], values[1], values[2], values[3]);
        }

        private void createSecond()
        {
            disposeNamed(SecondName);
            Subject second = create(SecondName, "InGame test second panel", InGameSurface.Screen, false, 500, 350, null);
            if (second == null)
                return;
            // Right after Create on purpose: that has to hold before the overlay is ready.
            second.Overlay.SetBounds(40, 40, null, null);
            load(second, InGameTestPage.Test());
        }

        private void sendDevTools(Subject subject, string json)
        {
            try
            {
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                object view = subject.Overlay.GetType().GetField("view", flags)?.GetValue(subject.Overlay);
                object browser = view?.GetType().GetField("browser", flags)?.GetValue(view);
                object sent = browser?.GetType().GetMethod("SendDevToolsMessage", flags)
                    ?.Invoke(browser, new object[] { json });
                logEvent(subject, "DevTools", "sent=" + (sent ?? "unreachable"));
            }
            catch (Exception ex)
            {
                logEvent(subject, "DevTools", "failed=" + ex.GetType().Name);
            }
        }

        private void createVariant(string kind)
        {
            Action<OverlayOptions> adjust;
            UserScript[] scripts = null;
            bool place = true;
            bool page = true;
            switch (kind)
            {
                case "opacity":
                    adjust = options => options.Opacity = 0.5;
                    break;
                case "theme":
                    adjust = options => options.InjectTheme = true;
                    break;
                case "vhost":
                    adjust = options => options.VirtualHosts = new[] { new VirtualHost("test.overlay", System.IO.Path.GetTempPath()) };
                    break;
                case "cert":
                    adjust = options => options.AcceptCertificates = new[] { new AcceptedCertificate("127.0.0.1:6969") };
                    break;
                case "manual":
                    adjust = options => options.Dispatch = EventDispatch.Manual;
                    break;
                // Neither a size nor a place: the library's default panel.
                case "default":
                    adjust = options =>
                    {
                        options.Width = 0;
                        options.Height = 0;
                    };
                    place = false;
                    break;
                case "nokeys":
                    adjust = options => options.CloseKeys = new int[0];
                    break;
                // No page is ever set.
                case "empty":
                    adjust = null;
                    page = false;
                    break;
                // The user script notes whether window.overlay exists when it runs.
                case "userscript":
                    adjust = null;
                    scripts = new[] { new UserScript(AtStartScript) };
                    break;
                case "userscript-listed":
                    int port = serverPort;
                    if (port <= 0)
                    {
                        Log.LogInfo("CMD variant refused: userscript-listed needs the test server, run serve first.");
                        return;
                    }
                    adjust = options => options.AllowedOrigins = new[] { "http://127.0.0.1:" + port };
                    scripts = new[] { new UserScript(AtStartScript) };
                    break;
                default:
                    Log.LogInfo("CMD variant refused: give opacity, theme, vhost, cert, manual, default, nokeys, empty,"
                        + " userscript or userscript-listed.");
                    return;
            }
            pumpVariant = false;
            disposeNamed(VariantName);
            Subject variant = create(VariantName, "InGame test variant " + kind, InGameSurface.Screen, false, 420, 280,
                scripts, adjust);
            if (variant == null)
                return;
            if (place)
                variant.Overlay.SetBounds(1440, 60, null, null);
            if (page)
                load(variant, InGameTestPage.Test());
        }

        private void logState()
        {
            Log.LogInfo("STATE plugin InGameOverlays.IsAvailable=" + available() + " screen=" + Screen.width + "x"
                + Screen.height + " cursorVisible=" + Cursor.visible + " cursorLock=" + Cursor.lockState
                + " overlays=" + subjects.Count + " frame=" + Time.frameCount);
            logScreen();
            foreach (Subject subject in subjects)
                logSubject(subject);
            Vector2[] corners = find(DetachedName) == null ? null : quadOnScreen();
            if (corners != null)
                Log.LogInfo("STATE detached-quad on screen" + describeCorners(corners));
        }

        // The mode is what a fullscreen test hangs on, so the game is asked, not assumed.
        private void logScreen()
        {
            try
            {
                Resolution display = Screen.currentResolution;
                Log.LogInfo("STATE screen mode=" + Screen.fullScreenMode + " fullScreen=" + Screen.fullScreen
                    + " size=" + Screen.width + "x" + Screen.height + " display=" + display.width + "x" + display.height
                    + " device=" + SystemInfo.graphicsDeviceType + " focused=" + Application.isFocused
                    + " dpi=" + Screen.dpi.ToString("0", CultureInfo.InvariantCulture) + " frame=" + Time.frameCount);
            }
            catch (Exception ex)
            {
                Log.LogInfo("STATE screen unreadable: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private void setScreenMode(string[] args)
        {
            if (args.Length < 3 || !int.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int width)
                || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int height))
            {
                Log.LogInfo("CMD screenmode refused: give width, height and exclusive, borderless or windowed.");
                return;
            }
            FullScreenMode mode;
            switch (args[2].ToLowerInvariant())
            {
                case "exclusive":
                    mode = FullScreenMode.ExclusiveFullScreen;
                    break;
                case "borderless":
                    mode = FullScreenMode.FullScreenWindow;
                    break;
                case "windowed":
                    mode = FullScreenMode.Windowed;
                    break;
                default:
                    Log.LogInfo("CMD screenmode refused: give exclusive, borderless or windowed.");
                    return;
            }
            Screen.SetResolution(width, height, mode);
            Log.LogInfo("STATE screenmode asked " + width + "x" + height + " " + mode + " frame=" + Time.frameCount);
        }

        private void updatePump()
        {
            if (pumpVariant)
                find(VariantName)?.Overlay.PumpEvents();
        }

        // ---- a server of the test's own ----------------------------------------

        private void startServer()
        {
            stopServer();
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            server = listener;
            serverPort = port;
            var thread = new Thread(() => serveLoop(listener)) { IsBackground = true, Name = "WebOverlay test server" };
            thread.Start();
            Log.LogInfo("STATE serve port=" + port + " page=http://127.0.0.1:" + port + "/ file=http://127.0.0.1:"
                + port + "/file");
        }

        private void stopServer()
        {
            System.Net.Sockets.TcpListener listener = server;
            server = null;
            serverPort = 0;
            try
            {
                listener?.Stop();
            }
            catch (Exception)
            {
            }
        }

        // On a thread of its own, which touches nothing of the game: what it has
        // to say waits in a queue for the main thread.
        private void serveLoop(System.Net.Sockets.TcpListener listener)
        {
            while (server == listener)
            {
                try
                {
                    using (System.Net.Sockets.TcpClient client = listener.AcceptTcpClient())
                    {
                        client.ReceiveTimeout = 2000;
                        System.Net.Sockets.NetworkStream stream = client.GetStream();
                        var buffer = new byte[4096];
                        int read = stream.Read(buffer, 0, buffer.Length);
                        string head = Encoding.ASCII.GetString(buffer, 0, Math.Max(read, 0));
                        int end = head.IndexOf("\r\n", StringComparison.Ordinal);
                        string[] parts = (end < 0 ? head : head.Substring(0, end)).Split(' ');
                        string path = parts.Length > 1 ? parts[1] : "/";
                        bool file = path.StartsWith("/file", StringComparison.Ordinal);
                        byte[] body = Encoding.ASCII.GetBytes(file
                            ? "served by test\r\n"
                            : "<!doctype html><title>served</title><body style=\"background:#123;color:#fff;"
                                + "font:20px sans-serif\"><p id=\"where\">served page</p>"
                                + "<a id=\"dl\" href=\"/file\">file</a></body>");
                        string header = "HTTP/1.1 200 OK\r\nContent-Type: "
                            + (file ? "application/octet-stream" : "text/html; charset=utf-8")
                            + (file ? "\r\nContent-Disposition: attachment; filename=\"wo-served-test.txt\"" : "")
                            + "\r\nContent-Length: " + body.Length.ToString(CultureInfo.InvariantCulture)
                            + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                        byte[] headBytes = Encoding.ASCII.GetBytes(header);
                        stream.Write(headBytes, 0, headBytes.Length);
                        stream.Write(body, 0, body.Length);
                        served.Enqueue((file ? "attachment " : "page ") + path);
                    }
                }
                catch (Exception ex)
                {
                    if (server != listener)
                        return;
                    served.Enqueue("error " + ex.GetType().Name);
                }
            }
        }

        private void updateServed()
        {
            while (served.TryDequeue(out string what))
                Log.LogInfo("EVENT Served " + what + " frame=" + Time.frameCount);
        }

        private void logSubject(Subject subject)
        {
            try
            {
                IInGameOverlay overlay = subject.Overlay;
                Texture2D texture = overlay.Texture;
                bool? channels = overlay.ChannelsAvailable;
                Log.LogInfo("STATE overlay=" + subject.Name + " visible=" + overlay.IsVisible
                    + " pageLoaded=" + overlay.IsPageLoaded + " hasInput=" + overlay.HasInput
                    + " channels=" + (channels.HasValue ? channels.Value.ToString() : "unknown")
                    + " failure=" + overlay.Failure + " failureMessage=" + (overlay.FailureMessage ?? "null")
                    + " transparency=" + overlay.Transparency
                    + " texture=" + (texture == null ? "null" : texture.width + "x" + texture.height));
            }
            catch (Exception ex)
            {
                Log.LogInfo("STATE overlay=" + subject.Name + " unreadable: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private Func<bool> script(Subject subject, string source)
        {
            bool answered = false;
            string result = null;
            long deadline = Environment.TickCount64 + 20000;
            subject.Overlay.ExecuteScript(source, value =>
            {
                result = value;
                Volatile.Write(ref answered, true);
            });
            return () =>
            {
                if (Volatile.Read(ref answered))
                    logEvent(subject, "ScriptResult", "result=" + (result == null ? "<C# null>" : clip(result)));
                else if (Environment.TickCount64 < deadline)
                    return false;
                else
                    logEvent(subject, "ScriptResult", "no answer within 20 s");
                return true;
            };
        }

        // The page forges the message with which the game's browser reports a
        // new address, without going anywhere: once through window.vuplex and
        // 300 ms later through window.cefQuery. Each attempt is its own script,
        // so that the second one still runs if the first replaced the page.
        // What a call did arrives as a ChannelMessage line; a missing line
        // means the page could not report.
        private Func<bool> forgeUrl(Subject panel, string address)
        {
            panel.Overlay.ExecuteScript(forgeUrlScript("vuplex.postMessage", "window.vuplex.postMessage(m)", address));
            long next = Environment.TickCount64 + 300;
            bool second = false;
            return () =>
            {
                if (panel.Disposed)
                {
                    Log.LogInfo("STATE forge-url the panel was disposed before the command ended.");
                    return true;
                }
                if (Environment.TickCount64 < next)
                    return false;
                if (!second)
                {
                    second = true;
                    panel.Overlay.ExecuteScript(forgeUrlScript("cefQuery",
                        "window.cefQuery({request:'vuplex.postMessage:'+JSON.stringify(m)})", address));
                    next = Environment.TickCount64 + 1000;
                    return false;
                }
                logSubject(panel);
                return true;
            };
        }

        private static string forgeUrlScript(string name, string call, string address) =>
            "(function(){var m={type:'vuplex.webview.urlChanged',value:" + quote(address) + "},did='returned';"
            + "try{" + call + ";}catch(e){did='threw '+e;}"
            + "if(window.overlay)window.overlay.send('st.forge-url','" + name + " '+did);})()";

        private Func<bool> htmlLarge(Subject panel)
        {
            string html = InGameTestPage.Test() + "<!--" + new string('x', HtmlLargeFiller) + "-->";
            int loads = Volatile.Read(ref panel.PageLoads);
            long deadline = Environment.TickCount64 + 60000;
            string expected = "\"comment\":" + HtmlLargeFiller + ",";
            string seen = null;
            bool asking = false;
            long askAt = 0;
            load(panel, html);
            return () =>
            {
                if (seen != null && seen.Contains(expected))
                    return check("html-large", true, "sent=" + html.Length + " characters, page reports " + seen);
                if (panel.Disposed || panel.Failed || Environment.TickCount64 >= deadline)
                    return check("html-large", false, "sent=" + html.Length + " characters, PageLoaded events="
                        + (Volatile.Read(ref panel.PageLoads) - loads) + " failed=" + panel.Failed + " page reports "
                        + (seen ?? "nothing"));
                if (!asking && Volatile.Read(ref panel.PageLoads) > loads && Environment.TickCount64 >= askAt)
                {
                    asking = true;
                    panel.Overlay.ExecuteScript(CommentLengthScript, value =>
                    {
                        seen = value ?? "<C# null>";
                        askAt = Environment.TickCount64 + 500;
                        asking = false;
                    });
                }
                return false;
            };
        }

        private Func<bool> htmlTooLarge(Subject panel)
        {
            string head = InGameTestPage.Test() + "<!--";
            string html = head + new string('x', HtmlTooLargeLength - head.Length - 3) + "-->";
            int loads = Volatile.Read(ref panel.PageLoads);
            long look = Environment.TickCount64 + 5000;
            bool asked = false;
            bool answered = false;
            string seen = null;
            // Not noted as the target: the library is expected to refuse it.
            panel.Overlay.LoadHtml(html);
            return () =>
            {
                if (!asked)
                {
                    if (Environment.TickCount64 < look)
                        return false;
                    asked = true;
                    panel.Overlay.ExecuteScript(CommentLengthScript, value =>
                    {
                        seen = value;
                        answered = true;
                    });
                }
                if (!answered && Environment.TickCount64 < look + 20000)
                    return false;
                int newLoads = Volatile.Read(ref panel.PageLoads) - loads;
                bool oversized = seen != null && seen.Contains("\"comment\":" + (HtmlTooLargeLength - head.Length - 3) + ",");
                return check("html-toolarge", newLoads == 0 && !panel.Failed && answered && !oversized,
                    "sent=" + html.Length + " characters, expected to be refused; PageLoaded events=" + newLoads
                    + " failed=" + panel.Failed + " page reports " + (seen ?? "nothing"));
            };
        }

        private const string CommentLengthScript =
            "(function(){var n=0,w=document.createTreeWalker(document,NodeFilter.SHOW_COMMENT),c;"
            + "while((c=w.nextNode()))n+=c.data.length;"
            + "return {comment:n,markup:document.documentElement.outerHTML.length};})()";

        private const string AtStartScript = "window.igtAtStart = typeof window.overlay + '@' + location.origin;";

        private Func<bool> badScript()
        {
            disposeNamed(BadScriptName);
            var scripts = new[]
            {
                // The second statement does not parse, so not even the first may run.
                new UserScript("window.igtFirstRan = true; var = ;"),
                new UserScript("window.igtSecondRan = true;"
                    + "(function(){function mark(){var d=document.createElement('div');d.textContent='user script 2 ran';"
                    + "d.style.cssText='position:fixed;right:8px;bottom:8px;padding:6px 10px;background:#72ba80;"
                    + "color:#10110d;font-weight:bold;z-index:9';document.body.appendChild(d);}"
                    + "if(document.body)mark();else document.addEventListener('DOMContentLoaded',mark);})();"),
            };
            Subject subject = create(BadScriptName, "InGame test user scripts", InGameSurface.Screen, false, 700, 450, scripts);
            if (subject == null)
                return null;
            subject.Overlay.SetBounds(80, 80, null, null);
            load(subject, InGameTestPage.Test());

            long deadline = Environment.TickCount64 + 120000;
            bool asked = false;
            bool answered = false;
            string seen = null;
            return () =>
            {
                if (answered)
                    return check("badscript-second", seen == "[\"undefined\",\"boolean\"]",
                        "[type of the broken script's marker, type of the second script's marker] = " + (seen ?? "<C# null>"));
                if (subject.Disposed || subject.Failed || Environment.TickCount64 >= deadline)
                    return check("badscript-second", false, "no answer from the page; failed=" + subject.Failed
                        + " disposed=" + subject.Disposed);
                if (!asked && Volatile.Read(ref subject.PageLoads) > 0)
                {
                    asked = true;
                    subject.Overlay.ExecuteScript("[typeof window.igtFirstRan, typeof window.igtSecondRan]", value =>
                    {
                        seen = value;
                        answered = true;
                    });
                }
                return false;
            };
        }

        private Func<bool> remote(string url)
        {
            disposeNamed(RemoteName);
            Subject subject = create(RemoteName, "InGame test remote", InGameSurface.Screen, false, 800, 500, null);
            if (subject == null)
                return null;
            navigate(subject, url);
            // Only a remote https address is one the library has to refuse.
            bool refusalExpected = Uri.TryCreate(url, UriKind.Absolute, out Uri address)
                && address.Scheme == Uri.UriSchemeHttps && !address.IsLoopback;
            long deadline = Environment.TickCount64 + 120000;
            return () =>
            {
                bool loaded = Volatile.Read(ref subject.PageLoads) > 0;
                if (!subject.Failed && !loaded && !subject.Disposed && Environment.TickCount64 < deadline)
                    return false;
                string seen = subject.Disposed ? "disposed before an outcome"
                    : subject.Failed ? "Failed " + subject.Overlay.Failure + ": " + subject.Overlay.FailureMessage
                    : loaded ? "PageLoaded"
                    : "neither Failed nor PageLoaded within 120 s";
                if (refusalExpected)
                {
                    // A failure for another reason says nothing about the refusal.
                    string why = subject.Failed && !subject.Disposed
                        && subject.Overlay.Failure == OverlayFailure.ViewFailed ? subject.Overlay.FailureMessage : null;
                    return check("remote-refused", why != null && why.Contains("Navigate to ") && why.Contains("refused"),
                        seen);
                }
                Log.LogInfo("STATE remote outcome: " + seen);
                return true;
            };
        }

        // ---- the selftest ------------------------------------------------------

        private Func<bool> startChecks(string command, Subject subject, List<Step> checks)
        {
            if (selftest != null)
            {
                Log.LogInfo("CMD " + command + " refused: " + selftest.Name + " is still running on '"
                    + selftest.Subject.Name + "'.");
                return null;
            }
            lock (subject.Messages)
            {
                subject.Messages.Clear();
                subject.Raws.Clear();
            }
            subject.Capturing = true;
            selftest = new Selftest { Name = command, Subject = subject, Steps = checks };
            return tickSelftest;
        }

        private bool tickSelftest()
        {
            Selftest run = selftest;
            Subject subject = run.Subject;
            if (run.Index >= run.Steps.Count)
            {
                subject.Capturing = false;
                selftest = null;
                Log.LogInfo("CHECK " + run.Name + " SUMMARY passed=" + run.Passed + " failed=" + run.Failed
                    + " overlay=" + subject.Name);
                return true;
            }

            Step step = run.Steps[run.Index];
            Verdict verdict = null;
            if (subject.Disposed || subject.Failed)
            {
                verdict = fail(subject.Disposed ? "the overlay was disposed" : "the overlay failed");
            }
            else
            {
                try
                {
                    if (!run.Started)
                    {
                        run.Started = true;
                        run.StartedAt = Environment.TickCount64;
                        step.Start?.Invoke();
                    }
                    verdict = step.Poll();
                    if (verdict == null && Environment.TickCount64 - run.StartedAt >= step.TimeoutMs)
                        verdict = fail("timeout after " + step.TimeoutMs + " ms"
                            + (step.Waiting == null ? "" : ", " + step.Waiting()));
                }
                catch (Exception ex)
                {
                    verdict = fail("the check threw " + ex.GetType().Name + ": " + ex.Message);
                }
            }
            if (verdict == null)
                return false;

            if (verdict.Pass)
                run.Passed++;
            else
                run.Failed++;
            check(step.Name, verdict.Pass, "overlay=" + subject.Name + " " + verdict.Detail);
            run.Index++;
            run.Started = false;
            return false;
        }

        private static Verdict pass(string detail) => new Verdict { Pass = true, Detail = detail };

        private static Verdict fail(string detail) => new Verdict { Pass = false, Detail = detail };

        private static Verdict judge(bool ok, string detail) => new Verdict { Pass = ok, Detail = detail };

        private string token() => "t" + (++tokenCount).ToString(CultureInfo.InvariantCulture) + "x"
            + (Environment.TickCount64 & 0xffffff).ToString("x");

        // The first captured message on the channel that satisfies the test.
        private static string received(Subject subject, string channel, Func<string, bool> wanted)
        {
            lock (subject.Messages)
            {
                foreach (KeyValuePair<string, string> message in subject.Messages)
                {
                    if (message.Key == channel && message.Value != null && wanted(message.Value))
                        return message.Value;
                }
            }
            return null;
        }

        private static string receivedRaw(Subject subject, Func<string, bool> wanted)
        {
            lock (subject.Messages)
            {
                foreach (string text in subject.Raws)
                {
                    if (text != null && wanted(text))
                        return text;
                }
            }
            return null;
        }

        private List<Step> steps(Subject subject)
        {
            var list = new List<Step>();
            IInGameOverlay overlay = subject.Overlay;

            list.Add(new Step
            {
                Name = "page-loaded",
                // The first start of the browser may take up to its own deadline of 90 s.
                TimeoutMs = 100000,
                Poll = () => overlay.IsPageLoaded ? pass("IsPageLoaded is true") : null,
            });
            list.Add(new Step
            {
                Name = "channels-available",
                Poll = () => overlay.ChannelsAvailable.HasValue
                    ? judge(overlay.ChannelsAvailable.Value, "ChannelsAvailable=" + overlay.ChannelsAvailable.Value)
                    : null,
            });
            list.Add(echoStep(subject));
            list.Add(retainStep(subject));
            list.Add(latestStep(subject));
            list.Add(requestStep("request-to-page", "st.ask", 5000, (value, sent, elapsed) =>
                judge(value == "answer:" + sent, "answer=" + (value ?? "<null>")), overlay));
            list.Add(pageRequestStep(subject, "page-request-handler-return", "st.host-sync", "sync:"));
            list.Add(pageRequestStep(subject, "page-request-handler-reply-later", "st.host-async", "async:"));
            list.Add(pageRequestStep(subject, "page-request-handler-reply-other-thread", "st.host-thread", "thread:"));
            list.Add(requestStep("request-unanswered-channel", "st.nobody", 3000, (value, sent, elapsed) =>
                // Near the deadline the null comes from the deadline, so the
                // question or the page's answer was lost.
                judge(value == null && elapsed < 2000, "answer=" + (value ?? "<null>") + " after " + elapsed
                    + " ms, deadline 3000 ms, the page's own null is expected before 2000 ms"), overlay));
            list.Add(requestStep("request-deadline", "st.never", 1500, (value, sent, elapsed) =>
                judge(value == null && elapsed >= 1400 && elapsed <= 3500, "answer=" + (value ?? "<null>") + " after "
                    + elapsed + " ms, deadline 1500 ms"), overlay));

            list.Add(scriptStep(overlay, "script-number", "1+1", "2"));
            list.Add(scriptStep(overlay, "script-string", "'hello'", "\"hello\""));
            list.Add(scriptStep(overlay, "script-object", "({a:1})", "{\"a\":1}"));
            list.Add(scriptStep(overlay, "script-undefined", "undefined", "null"));
            list.Add(scriptStep(overlay, "script-throws", "throw new Error('selftest')", "null"));
            list.Add(scriptStep(overlay, "script-var", "var igtGlobal=7", "null"));
            list.Add(scriptStep(overlay, "script-var-read-back", "igtGlobal", "7"));
            list.Add(titleStep(overlay));

            list.Add(rawToPageStep(subject));
            list.Add(rawFromPageStep(subject));
            list.Add(forgedStep(subject, "forged-envelope", "st.go-forge-envelope"));
            list.Add(forgedStep(subject, "forged-text", "st.go-forge-text"));
            list.Add(reloadRequestStep(subject));
            addReplacedRequestSteps(list, subject);
            addChannelNameSteps(list, subject);
            addRetargetSteps(list, subject);
            if (subject.Name == PanelName)
                addPanelSteps(list, subject);
            return list;
        }

        private Step echoStep(Subject subject)
        {
            string sent = token();
            return new Step
            {
                Name = "post-echo",
                Start = () => subject.Overlay.Post("st.echo", sent),
                Poll = () => received(subject, "st.echo", v => v == sent) != null ? pass("the page echoed " + sent) : null,
            };
        }

        // Post with Retain, see it arrive, load the same target again and see
        // the value arrive in the new document.
        private Step retainStep(Subject subject)
        {
            string sent = token();
            string firstDocument = null;
            int loads = 0;
            return new Step
            {
                Name = "retain-after-reload",
                TimeoutMs = 45000,
                Start = () => subject.Overlay.Post("st.retain", sent, PostOptions.Retain),
                Poll = () =>
                {
                    if (firstDocument == null)
                    {
                        string first = received(subject, "st.retain", v => v.EndsWith("|" + sent, StringComparison.Ordinal));
                        if (first == null)
                            return null;
                        firstDocument = first.Substring(0, first.IndexOf('|'));
                        loads = Volatile.Read(ref subject.PageLoads);
                        reload(subject);
                        return null;
                    }
                    if (Volatile.Read(ref subject.PageLoads) <= loads)
                        return null;
                    string again = received(subject, "st.retain", v => v.EndsWith("|" + sent, StringComparison.Ordinal)
                        && !v.StartsWith(firstDocument + "|", StringComparison.Ordinal));
                    return again == null ? null
                        : pass("document " + firstDocument + " had it, after the reload " + again + " arrived");
                },
                Waiting = () => firstDocument == null ? "the value never arrived before the reload"
                    : "PageLoaded events since the reload=" + (Volatile.Read(ref subject.PageLoads) - loads),
            };
        }

        // Load the same target again and post while the document is away: only
        // then does a send wait in the library, where the next one of its
        // channel replaces it.
        private Step latestStep(Subject subject)
        {
            string sent = token();
            int loads = 0;
            bool asked = false;
            string report = null;
            bool answered = false;
            return new Step
            {
                Name = "latest-only",
                TimeoutMs = 45000,
                Start = () =>
                {
                    loads = Volatile.Read(ref subject.PageLoads);
                    reload(subject);
                    for (int i = 1; i <= 5; i++)
                        subject.Overlay.Post("st.latest", sent + "-" + i, PostOptions.LatestOnly);
                },
                Poll = () =>
                {
                    // A question put before the new document has started would be dropped with the old one.
                    if (!asked && Volatile.Read(ref subject.PageLoads) > loads)
                    {
                        asked = true;
                        subject.Overlay.Request("st.latest-report", sent, value =>
                        {
                            report = value;
                            answered = true;
                        });
                    }
                    return !answered ? null
                        : judge(report == "1|" + sent + "-5", "5 posted during a reload, expected 1|" + sent
                            + "-5, page reports count|last=" + (report ?? "<null>"));
                },
                Waiting = () => asked ? "the report was never answered" : "no PageLoaded since the reload",
            };
        }

        // ---- the selftest: requests across documents ---------------------------

        // How many captured messages of the channel satisfy the test.
        private static int countReceived(Subject subject, string channel, Func<string, bool> wanted)
        {
            int count = 0;
            lock (subject.Messages)
            {
                foreach (KeyValuePair<string, string> message in subject.Messages)
                {
                    if (message.Key == channel && message.Value != null && wanted(message.Value))
                        count++;
                }
            }
            return count;
        }

        // Load the same target again and ask at once: the question waits in the
        // library and belongs to the new document.
        private Step reloadRequestStep(Subject subject)
        {
            string sent = token();
            string answer = null;
            int answers = 0;
            int loads = 0;
            long asked = 0;
            long elapsed = 0;
            return new Step
            {
                Name = "request-right-after-reload",
                TimeoutMs = 45000,
                Start = () =>
                {
                    loads = Volatile.Read(ref subject.PageLoads);
                    reload(subject);
                    asked = Environment.TickCount64;
                    subject.Overlay.Request("st.ask", sent, value =>
                    {
                        answer = value;
                        answers++;
                        elapsed = Environment.TickCount64 - asked;
                    }, 15000);
                },
                Poll = () => answers == 0 || Volatile.Read(ref subject.PageLoads) <= loads ? null
                    : judge(answers == 1 && answer == "answer:" + sent && elapsed < 14000, "answer="
                        + (answer ?? "<null>") + " after " + elapsed + " ms, answers=" + answers
                        + ", deadline 15000 ms"),
                Waiting = () => answers == 0 ? "the request was never answered" : "no PageLoaded since the reload",
            };
        }

        // A question the page has and never answers, then a reload: null at
        // once. The second step asks about the request made right after it.
        private void addReplacedRequestSteps(List<Step> list, Subject subject)
        {
            string held = token();
            string next = token();
            string heldAnswer = null;
            string nextAnswer = null;
            int heldAnswers = 0;
            int nextAnswers = 0;
            int loads = 0;
            long heldAt = 0;
            long reloadedAt = 0;
            list.Add(new Step
            {
                Name = "sent-request-answered-on-reload",
                TimeoutMs = 40000,
                Start = () => subject.Overlay.Request("st.hold", held, value =>
                {
                    heldAnswer = value;
                    heldAnswers++;
                    heldAt = Environment.TickCount64;
                }, 20000),
                Poll = () =>
                {
                    if (reloadedAt == 0)
                    {
                        if (heldAnswers > 0)
                            return fail("answered before the reload with " + (heldAnswer ?? "<null>"));
                        if (received(subject, "st.held", v => v == held) == null)
                            return null;
                        loads = Volatile.Read(ref subject.PageLoads);
                        reloadedAt = Environment.TickCount64;
                        reload(subject);
                        subject.Overlay.Request("st.ask", next, value =>
                        {
                            nextAnswer = value;
                            nextAnswers++;
                        }, 15000);
                        return null;
                    }
                    // Half a second more, in which a second answer would show.
                    if (heldAnswers == 0 || Environment.TickCount64 - heldAt < 500)
                        return null;
                    long after = heldAt - reloadedAt;
                    return judge(heldAnswers == 1 && heldAnswer == null && after < 10000, "answer="
                        + (heldAnswer ?? "<null>") + " " + after + " ms after the reload, answers=" + heldAnswers
                        + ", deadline 20000 ms");
                },
                Waiting = () => reloadedAt == 0 ? "the page never got the question"
                    : "the question was not answered after the reload",
            });
            list.Add(new Step
            {
                Name = "request-after-replaced-document",
                TimeoutMs = 45000,
                Poll = () =>
                {
                    if (reloadedAt == 0)
                        return fail("cannot run: no reload was made, the page never got the held question");
                    if (nextAnswers == 0 || Volatile.Read(ref subject.PageLoads) <= loads)
                        return null;
                    return judge(nextAnswers == 1 && nextAnswer == "answer:" + next && heldAnswers <= 1,
                        "answer=" + (nextAnswer ?? "<null>") + " answers=" + nextAnswers
                        + " answers of the held question=" + heldAnswers);
                },
                Waiting = () => nextAnswers == 0 ? "the request was never answered" : "no PageLoaded since the reload",
            });
        }

        // ---- the selftest: channel names that every object has -----------------

        private void addChannelNameSteps(List<Step> list, Subject subject)
        {
            string[] names = { "constructor", "toString", "__proto__" };

            string subscribe = token();
            bool posted = false;
            list.Add(new Step
            {
                Name = "prototype-names-subscribed",
                Start = () => subject.Overlay.Post("st.names-on", subscribe),
                Poll = () =>
                {
                    string ready = received(subject, "st.names-ready",
                        v => v.StartsWith(subscribe + "|", StringComparison.Ordinal));
                    if (ready == null)
                        return null;
                    if (ready != subscribe + "|ok")
                        return fail("on or off threw in the page: " + ready);
                    if (!posted)
                    {
                        posted = true;
                        foreach (string name in names)
                            subject.Overlay.Post(name, subscribe);
                        return null;
                    }
                    foreach (string name in names)
                    {
                        if (received(subject, "st.names-got", v => v == name + "|" + subscribe) == null)
                            return null;
                    }
                    string notOff = received(subject, "st.names-got",
                        v => v.StartsWith("off-failed|", StringComparison.Ordinal));
                    return judge(notOff == null, notOff == null
                        ? "on and off did not throw and every post arrived" : "off left a handler: " + notOff);
                },
                Waiting = () => posted ? "not every post arrived" : "the page never reported its subscriptions",
            });

            string errors = token();
            list.Add(new Step
            {
                Name = "prototype-name-post-without-subscriber",
                Start = () =>
                {
                    subject.Overlay.Post("st.errors-mark", errors);
                    subject.Overlay.Post("hasOwnProperty", errors);
                    subject.Overlay.Post("st.errors-report", errors);
                },
                Poll = () =>
                {
                    string report = received(subject, "st.errors",
                        v => v.StartsWith(errors + "|", StringComparison.Ordinal));
                    return report == null ? null : judge(report == errors + "|0|",
                        "tag|window errors|first ones=" + clip(report));
                },
                Waiting = () => "the page never reported its errors",
            });

            string asked = token();
            string[] requested = { "toString", "constructor", "__proto__" };
            var answers = new string[requested.Length];
            var counts = new int[requested.Length];
            var times = new long[requested.Length];
            long askedAt = 0;
            list.Add(new Step
            {
                Name = "prototype-name-request-without-responder",
                Start = () =>
                {
                    askedAt = Environment.TickCount64;
                    for (int i = 0; i < requested.Length; i++)
                    {
                        int index = i;
                        subject.Overlay.Request(requested[index], asked, value =>
                        {
                            answers[index] = value;
                            counts[index]++;
                            times[index] = Environment.TickCount64 - askedAt;
                        }, 8000);
                    }
                },
                Poll = () =>
                {
                    bool ok = true;
                    var detail = new StringBuilder("expected null before 4000 ms:");
                    for (int i = 0; i < requested.Length; i++)
                    {
                        if (counts[i] == 0)
                            return null;
                        ok &= counts[i] == 1 && answers[i] == null && times[i] < 4000;
                        detail.Append(' ').Append(requested[i]).Append('=').Append(clip(answers[i])).Append(" after ")
                            .Append(times[i]).Append(" ms;");
                    }
                    return judge(ok, detail.ToString());
                },
                Waiting = () => "not every request was answered",
            });

            string own = token();
            string ownAnswer = null;
            bool ownAnswered = false;
            list.Add(new Step
            {
                Name = "prototype-name-responder",
                Start = () =>
                {
                    subject.Overlay.Post("st.names-respond", own);
                    subject.Overlay.Request("toString", own, value =>
                    {
                        ownAnswer = value;
                        ownAnswered = true;
                    }, 8000);
                },
                Poll = () => !ownAnswered ? null
                    : judge(ownAnswer == "own:" + own, "answer=" + (ownAnswer ?? "<null>")),
                Waiting = () => "the request was never answered",
            });
        }

        // ---- the selftest: another target --------------------------------------

        // Markup of its own that says which messages reached it, each with its tag.
        private static string movedPage(string tag) =>
            "<!doctype html><meta charset='utf-8'><title>in-game test " + tag + "</title>"
            + "<body style=\"background:#171816;color:#e4e1d2\">second target " + tag + "<script>"
            + "var o=window.overlay,t='" + tag + "';"
            + "if(o){o.on('st.moved-state',function(v){o.send('st.moved',t+'|state|'+v);});"
            + "o.on('st.moved-plain',function(v){o.send('st.moved',t+'|plain|'+v);});"
            + "o.onRequest('st.moved-echo',function(v){return t+':'+v;});}"
            + "</script>\n";

        // Leaves the test page and returns to it; the last step does the return
        // whatever the two before it found.
        private void addRetargetSteps(List<Step> list, Subject subject)
        {
            string html = subject.Html;
            string url = subject.Url;

            string tag = token();
            string script = null;
            string answer = null;
            int scriptAnswers = 0;
            int answers = 0;
            int loads = 0;
            long settled = 0;
            list.Add(new Step
            {
                Name = "retarget-keeps-what-follows",
                TimeoutMs = 45000,
                Start = () =>
                {
                    loads = Volatile.Read(ref subject.PageLoads);
                    load(subject, movedPage(tag));
                    subject.Overlay.Post("st.moved-state", tag, PostOptions.Retain);
                    subject.Overlay.Post("st.moved-plain", tag);
                    subject.Overlay.ExecuteScript("40+2", value =>
                    {
                        script = value;
                        scriptAnswers++;
                    });
                    subject.Overlay.Request("st.moved-echo", tag, value =>
                    {
                        answer = value;
                        answers++;
                    }, 15000);
                },
                Poll = () =>
                {
                    if (scriptAnswers == 0 || answers == 0 || Volatile.Read(ref subject.PageLoads) <= loads)
                        return null;
                    // A second more, in which a second delivery would show.
                    if (settled == 0)
                        settled = Environment.TickCount64;
                    if (Environment.TickCount64 - settled < 1000)
                        return null;
                    int states = countReceived(subject, "st.moved", v => v == tag + "|state|" + tag);
                    int plains = countReceived(subject, "st.moved", v => v == tag + "|plain|" + tag);
                    return judge(states == 1 && plains == 1 && script == "42" && scriptAnswers == 1
                        && answer == tag + ":" + tag && answers == 1, "the new page got the retained value " + states
                        + " times and the plain post " + plains + " times, script=" + (script ?? "<C# null>")
                        + " answer=" + (answer ?? "<null>"));
                },
                Waiting = () => "script answers=" + scriptAnswers + " request answers=" + answers
                    + " PageLoaded events=" + (Volatile.Read(ref subject.PageLoads) - loads),
            });

            string skipped = token();
            string last = token();
            string dropped = null;
            int droppedAnswers = 0;
            int lastLoads = 0;
            long askedAt = 0;
            long elapsed = 0;
            long arrived = 0;
            list.Add(new Step
            {
                Name = "retarget-answers-unsent-request",
                TimeoutMs = 45000,
                Start = () =>
                {
                    lastLoads = Volatile.Read(ref subject.PageLoads);
                    load(subject, movedPage(skipped));
                    subject.Overlay.Post("st.moved-state", skipped, PostOptions.Retain);
                    askedAt = Environment.TickCount64;
                    subject.Overlay.Request("st.moved-echo", skipped, value =>
                    {
                        dropped = value;
                        droppedAnswers++;
                        elapsed = Environment.TickCount64 - askedAt;
                    }, 15000);
                    load(subject, movedPage(last));
                    subject.Overlay.Post("st.moved-state", last, PostOptions.Retain);
                },
                Poll = () =>
                {
                    if (droppedAnswers == 0 || Volatile.Read(ref subject.PageLoads) <= lastLoads
                        || received(subject, "st.moved", v => v == last + "|state|" + last) == null)
                        return null;
                    if (arrived == 0)
                        arrived = Environment.TickCount64;
                    if (Environment.TickCount64 - arrived < 1000)
                        return null;
                    int own = countReceived(subject, "st.moved", v => v == last + "|state|" + last);
                    int strays = countReceived(subject, "st.moved",
                        v => v.Contains(skipped) || (v.StartsWith(last + "|", StringComparison.Ordinal)
                            && v != last + "|state|" + last));
                    return judge(droppedAnswers == 1 && dropped == null && elapsed < 5000 && own == 1 && strays == 0,
                        "the request for the skipped page got " + (dropped ?? "<null>") + " after " + elapsed
                        + " ms, answers=" + droppedAnswers + "; the last page got its value " + own
                        + " times, messages that should not be there=" + strays);
                },
                Waiting = () => "request answers=" + droppedAnswers + " PageLoaded events="
                    + (Volatile.Read(ref subject.PageLoads) - lastLoads) + ", the last page's value "
                    + (received(subject, "st.moved", v => v.StartsWith(last + "|", StringComparison.Ordinal)) == null
                        ? "never arrived" : "arrived"),
            });

            string back = token();
            string backAnswer = null;
            bool backAnswered = false;
            int backLoads = 0;
            list.Add(new Step
            {
                Name = "test-page-restored",
                TimeoutMs = 45000,
                Start = () =>
                {
                    backLoads = Volatile.Read(ref subject.PageLoads);
                    if (url != null)
                        navigate(subject, url);
                    else
                        load(subject, html);
                    // What the other target made the library forget.
                    subject.Overlay.Post("host", "hello from the plugin, overlay " + subject.Name, PostOptions.Retain);
                    if (subject.Name == HudName)
                        tellHudFeed(subject);
                    subject.Overlay.Request("st.ask", back, value =>
                    {
                        backAnswer = value;
                        backAnswered = true;
                    }, 20000);
                },
                Poll = () => !backAnswered || Volatile.Read(ref subject.PageLoads) <= backLoads ? null
                    : judge(backAnswer == "answer:" + back, "the test page answered " + (backAnswer ?? "<null>")),
                Waiting = () => backAnswered ? "no PageLoaded for the test page" : "the test page never answered",
            });
        }

        // ---- the selftest: the panel's blocker and the covered points ----------

        private static object member(object owner, string name)
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            System.Reflection.FieldInfo field = owner?.GetType().GetField(name, flags);
            if (field == null)
                throw new MissingFieldException("no field '" + name + "' on "
                    + (owner == null ? "a null object" : owner.GetType().Name));
            return field.GetValue(owner);
        }

        // The panel's left, top, width and height. The public interface does not
        // tell them; null when the library's private parts cannot be read.
        private int[] panelPlace(Subject subject)
        {
            try
            {
                object screen = member(member(subject.Overlay, "view"), "screen");
                return new[]
                {
                    (int)member(screen, "left"), (int)member(screen, "top"),
                    (int)member(screen, "panelWidth"), (int)member(screen, "panelHeight"),
                };
            }
            catch (Exception ex)
            {
                Log.LogInfo("STATE selftest the panel's place is unreadable (" + ex.GetType().Name + ": " + ex.Message
                    + "); it is put back centred at 900 x 600.");
                return null;
            }
        }

        private void addPanelSteps(List<Step> list, Subject subject)
        {
            const int left = 100, top = 100, width = 600, height = 400, margin = 3;
            IInGameOverlay overlay = subject.Overlay;
            bool wasVisible = false;
            bool hadInput = false;
            int[] place = null;

            int hiddenFrame = 0;
            int shownFrame = -1;
            int takenFrame = -1;
            bool inHandler = false;
            Action<bool> taken = has =>
            {
                if (!has || takenFrame >= 0)
                    return;
                takenFrame = Time.frameCount;
                inHandler = GameObject.Find(BlockerName) != null;
            };
            list.Add(new Step
            {
                Name = "panel-blocker-on-show",
                TimeoutMs = 20000,
                Start = () =>
                {
                    wasVisible = overlay.IsVisible;
                    hadInput = overlay.HasInput;
                    place = panelPlace(subject);
                    overlay.Hide();
                    hiddenFrame = Time.frameCount;
                },
                Poll = () =>
                {
                    if (shownFrame < 0)
                    {
                        // More than 20 frames, so that the panel stopped rendering.
                        if (Time.frameCount - hiddenFrame <= 30 || overlay.IsVisible || overlay.HasInput)
                            return null;
                        if (GameObject.Find(BlockerName) != null)
                            return fail("cannot run: the blocker is there with the panel hidden, so another overlay"
                                + " holds input or has the pointer");
                        overlay.InputChanged += taken;
                        shownFrame = Time.frameCount;
                        overlay.Show();
                        // For a panel created without taking input when shown.
                        overlay.SetInput(true);
                        return null;
                    }
                    if (takenFrame < 0 || Time.frameCount <= takenFrame)
                        return null;
                    overlay.InputChanged -= taken;
                    bool next = GameObject.Find(BlockerName) != null;
                    return judge(inHandler && next, "blocker found in the InputChanged(true) handler=" + inHandler
                        + " (frame " + takenFrame + ", Show called in " + shownFrame + "), on the next frame=" + next);
                },
                Waiting = () => shownFrame < 0 ? "the panel did not hide" : "InputChanged(true) was not raised",
            });

            list.Add(new Step
            {
                Name = "panel-blocker-after-hide",
                Start = () =>
                {
                    overlay.InputChanged -= taken;
                    overlay.Hide();
                    hiddenFrame = Time.frameCount;
                },
                Poll = () =>
                {
                    if (Time.frameCount - hiddenFrame < 2 || overlay.IsVisible || overlay.HasInput)
                        return null;
                    if (takenFrame < 0)
                        return fail("cannot run: the panel did not take input before");
                    bool there = GameObject.Find(BlockerName) != null;
                    return judge(!there, "blocker found after Hide=" + there);
                },
                Waiting = () => "the panel did not hide",
            });

            int ready = -1;
            bool covered = false;
            list.Add(new Step
            {
                Name = "panel-covers-point",
                TimeoutMs = 20000,
                Start = () =>
                {
                    overlay.SetBounds(left, top, width, height);
                    overlay.Show();
                    overlay.SetInput(true);
                },
                Poll = () =>
                {
                    if (Screen.width < left + width + margin || Screen.height < top + height + margin)
                        return fail("cannot run: the picture of " + Screen.width + "x" + Screen.height
                            + " is too small for the test rectangle");
                    if (!overlay.IsVisible || !overlay.HasInput)
                        return null;
                    if (ready < 0)
                        ready = Time.frameCount;
                    // It appears, and takes the pointer, a few frames later.
                    if (Time.frameCount - ready < 10)
                        return null;
                    // Input.mousePosition counts from the bottom, SetBounds from the top.
                    Func<int, int, bool> at = (x, y) => InGameOverlays.PanelCovers(new Vector2(x, Screen.height - y));
                    int middleX = left + width / 2, middleY = top + height / 2;
                    covered = at(middleX, middleY);
                    bool inside = at(left + margin, middleY) && at(left + width - margin, middleY)
                        && at(middleX, top + margin) && at(middleX, top + height - margin);
                    bool outLeft = at(left - margin, middleY), outRight = at(left + width + margin, middleY);
                    bool outTop = at(middleX, top - margin), outBottom = at(middleX, top + height + margin);
                    return judge(covered && inside && !outLeft && !outRight && !outTop && !outBottom,
                        "rectangle " + left + "," + top + " " + width + "x" + height + " picture " + Screen.width + "x"
                        + Screen.height + ": centre=" + covered + " all four just inside=" + inside
                        + " just outside left=" + outLeft + " right=" + outRight + " top=" + outTop + " bottom="
                        + outBottom);
                },
                Waiting = () => "the panel is not shown with input",
            });

            list.Add(new Step
            {
                Name = "panel-covers-after-hide",
                Start = () =>
                {
                    overlay.Hide();
                    hiddenFrame = Time.frameCount;
                },
                Poll = () =>
                {
                    if (Time.frameCount - hiddenFrame < 2 || overlay.IsVisible)
                        return null;
                    if (!covered)
                        return fail("cannot run: the centre was not covered while the panel was shown");
                    bool still = InGameOverlays.PanelCovers(new Vector2(left + width / 2,
                        Screen.height - (top + height / 2)));
                    return judge(!still, "PanelCovers at the centre of the hidden panel=" + still);
                },
                Waiting = () => "the panel did not hide",
            });

            int restored = 0;
            list.Add(new Step
            {
                Name = "panel-restored",
                Start = () =>
                {
                    overlay.InputChanged -= taken;
                    if (place != null)
                        overlay.SetBounds(place[0], place[1], place[2], place[3]);
                    else
                        overlay.SetBounds((Screen.width - 900) / 2, (Screen.height - 600) / 2, 900, 600);
                    if (wasVisible)
                    {
                        overlay.Show();
                        overlay.SetInput(hadInput);
                    }
                    else
                    {
                        overlay.Hide();
                    }
                    restored = Time.frameCount;
                },
                Poll = () => Time.frameCount - restored < 5 || overlay.IsVisible != wasVisible
                    || overlay.HasInput != hadInput ? null
                    : pass("visible=" + wasVisible + " hasInput=" + hadInput + " as before"),
                Waiting = () => "expected visible=" + wasVisible + " hasInput=" + hadInput + ", it is visible="
                    + overlay.IsVisible + " hasInput=" + overlay.HasInput,
            });
        }

        // ---- commands with an overlay of their own -----------------------------

        private void summary(string command, int passed, int failed, string overlay) =>
            Log.LogInfo("CHECK " + command + " SUMMARY passed=" + passed + " failed=" + failed + " overlay=" + overlay);

        // A Manual overlay with a full command queue, and a callback that asks
        // again when it is refused. One PumpEvents must run it once. The cap
        // ends the loop where the library does not.
        private void manualFlood()
        {
            const int posts = 1024, cap = 100;
            Subject flood = null;
            bool stop = false;
            int ran = 0;
            bool ok = false;
            string detail;
            try
            {
                disposeNamed(FloodName);
                flood = create(FloodName, "InGame test manual flood", InGameSurface.Screen, false, 420, 280, null,
                    options =>
                    {
                        options.Dispatch = EventDispatch.Manual;
                        options.StartHidden = true;
                    });
                if (flood == null)
                {
                    detail = "cannot run: Create returned null";
                }
                else
                {
                    IInGameOverlay overlay = flood.Overlay;
                    for (int i = 0; i < posts; i++)
                        overlay.Post("st.flood", "x");
                    Action<string> again = null;
                    again = value =>
                    {
                        ran++;
                        if (value == null && !stop && ran < cap)
                            overlay.Request("st.flood-ask", "x", again);
                    };
                    overlay.Request("st.flood-ask", "x", again);
                    int before = ran;
                    overlay.PumpEvents();
                    ok = before == 0 && ran == 1;
                    detail = "callbacks before PumpEvents=" + before + ", after one PumpEvents=" + ran
                        + ", expected 0 and 1 (the cap is " + cap + "; 0 after it means the request was not refused)";
                }
            }
            catch (Exception ex)
            {
                detail = "the check threw " + ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                stop = true;
                if (flood != null)
                    dispose(flood);
            }
            check("manualflood-one-answer-per-pump", ok, "overlay=" + FloodName + " " + detail);
            summary("manualflood", ok ? 1 : 0, ok ? 0 : 1, FloodName);
        }

        // Create, Show and Dispose in one frame: the answer is Disposed, and no
        // browser is started for the overlay.
        private Func<bool> earlyDispose()
        {
            disposeNamed(EarlyName);
            Subject early = create(EarlyName, "InGame test early dispose", InGameSurface.Screen, false, 420, 280, null);
            if (early == null)
            {
                check("earlydispose-answered", false, "cannot run: Create returned null");
                check("earlydispose-no-browser", false, "cannot run: Create returned null");
                summary("earlydispose", 0, 2, EarlyName);
                return null;
            }
            object view = null;
            string unreadable = null;
            try
            {
                view = member(early.Overlay, "view");
            }
            catch (Exception ex)
            {
                unreadable = ex.GetType().Name + ": " + ex.Message;
            }
            int answers = 0;
            VisibilityOutcome outcome = default;
            early.Overlay.Show(value =>
            {
                outcome = value;
                answers++;
            });
            dispose(early);
            int start = Time.frameCount;
            return () =>
            {
                if (Time.frameCount < start + 2)
                    return false;
                bool answeredRight = answers == 1 && outcome == VisibilityOutcome.Disposed;
                check("earlydispose-answered", answeredRight, "overlay=" + EarlyName + " answers=" + answers
                    + (answers == 0 ? "" : " outcome=" + outcome) + " after " + (Time.frameCount - start) + " frames");

                bool none = false;
                string detail;
                try
                {
                    if (view == null)
                        throw new InvalidOperationException(unreadable ?? "the handle's view is null");
                    // Set only where Create goes on; the browser field alone is
                    // also null after a browser was closed again.
                    long sequence = (long)member(view, "createdSequence");
                    object browser = member(view, "browser");
                    none = sequence == 0 && browser == null;
                    detail = "createdSequence=" + sequence + " browser=" + (browser == null ? "null" : "there");
                }
                catch (Exception ex)
                {
                    detail = "cannot run: " + ex.GetType().Name + ": " + ex.Message;
                }
                check("earlydispose-no-browser", none, "overlay=" + EarlyName + " " + detail);
                int passed = (answeredRight ? 1 : 0) + (none ? 1 : 0);
                summary("earlydispose", passed, 2 - passed, EarlyName);
                return true;
            };
        }

        // ---- csp ---------------------------------------------------------------

        private List<Step> cspSteps(Subject subject) => new List<Step>
        {
            cspPageStep(subject),
            cspPlainStep(subject),
            cspCountedStep(subject, "csp-side-effect", "++window.igtCount", true),
            cspCountedStep(subject, "csp-no-result", "window.igtCount++", false),
        };

        // Without eval forbidden in the page the other three would say nothing.
        private Step cspPageStep(Subject subject)
        {
            string tag = token();
            int loads = 0;
            bool asked = false;
            return new Step
            {
                Name = "csp-page",
                TimeoutMs = 45000,
                Start = () =>
                {
                    loads = Volatile.Read(ref subject.PageLoads);
                    load(subject, InGameTestPage.Csp());
                },
                Poll = () =>
                {
                    if (!asked && Volatile.Read(ref subject.PageLoads) > loads)
                    {
                        asked = true;
                        subject.Overlay.Post("st.csp-count", tag);
                    }
                    string[] report = cspReport(subject, tag);
                    return report == null ? null : judge(report[2] == "refused",
                        "the page's own script finds eval " + report[2] + ", expected refused");
                },
                Waiting = () => asked ? "the page never reported its counter" : "no PageLoaded for the csp page",
            };
        }

        private Step cspPlainStep(Subject subject)
        {
            string answer = null;
            bool answered = false;
            return new Step
            {
                Name = "csp-result",
                TimeoutMs = 20000,
                Start = () => subject.Overlay.ExecuteScript("1+2", value =>
                {
                    answer = value;
                    answered = true;
                }),
                Poll = () => !answered ? null
                    : judge(answer == null || answer == "3", "script 1+2 got " + (answer ?? "<C# null>")
                        + ", expected 3 or C# null"),
                Waiting = () => "the result was never answered",
            };
        }

        // Reads the page's counter, runs a script that increments it, and reads
        // it again a second later: a second run of a refused script would come
        // after the answer.
        private Step cspCountedStep(Subject subject, string name, string source, bool withResult)
        {
            string first = token();
            string second = token();
            string answer = null;
            bool answered = false;
            bool ran = false;
            bool asked = false;
            long askAgain = 0;
            return new Step
            {
                Name = name,
                TimeoutMs = 30000,
                Start = () => subject.Overlay.Post("st.csp-count", first),
                Poll = () =>
                {
                    string[] before = cspReport(subject, first);
                    if (before == null)
                        return null;
                    if (!ran)
                    {
                        ran = true;
                        if (withResult)
                        {
                            subject.Overlay.ExecuteScript(source, value =>
                            {
                                answer = value;
                                answered = true;
                            });
                        }
                        else
                        {
                            subject.Overlay.ExecuteScript(source);
                            answered = true;
                        }
                    }
                    if (!answered)
                        return null;
                    if (askAgain == 0)
                        askAgain = Environment.TickCount64 + 1000;
                    if (!asked && Environment.TickCount64 >= askAgain)
                    {
                        asked = true;
                        subject.Overlay.Post("st.csp-count", second);
                    }
                    string[] after = cspReport(subject, second);
                    if (after == null)
                        return null;
                    int was = int.Parse(before[1], CultureInfo.InvariantCulture);
                    int now = int.Parse(after[1], CultureInfo.InvariantCulture);
                    bool resultFits = !withResult || answer == null || answer == after[1];
                    return judge(now - was == 1 && resultFits, "script " + source
                        + (withResult ? " got " + (answer ?? "<C# null>") : " without a result")
                        + ", the page's counter went from " + was + " to " + now + ", expected one increment"
                        + (withResult ? " and the new count or C# null as the result" : ""));
                },
                Waiting = () => !ran ? "the page never reported its counter"
                    : !answered ? "the result was never answered" : "the page never reported its counter again",
            };
        }

        // tag, counter, eval allowed or refused; null until the page has answered.
        private static string[] cspReport(Subject subject, string tag) =>
            received(subject, "st.csp-count", v => v.StartsWith(tag + "|", StringComparison.Ordinal))?.Split('|');

        private Step requestStep(string name, string channel, int timeoutMs, Func<string, string, long, Verdict> verdict,
            IInGameOverlay overlay)
        {
            string sent = token();
            string answer = null;
            bool answered = false;
            long asked = 0;
            long elapsed = 0;
            return new Step
            {
                Name = name,
                Start = () =>
                {
                    asked = Environment.TickCount64;
                    overlay.Request(channel, sent, value =>
                    {
                        answer = value;
                        elapsed = Environment.TickCount64 - asked;
                        answered = true;
                    }, timeoutMs);
                },
                Poll = () => answered ? verdict(answer, sent, elapsed) : null,
            };
        }

        private Step pageRequestStep(Subject subject, string name, string channel, string prefix)
        {
            string sent = token();
            return new Step
            {
                Name = name,
                Start = () => subject.Overlay.Post("st.go-request", channel + "|" + sent),
                Poll = () =>
                {
                    string got = received(subject, "st.got", v => v.StartsWith(sent + "|", StringComparison.Ordinal));
                    return got == null ? null : judge(got == sent + "|" + prefix + sent, "page got " + got);
                },
            };
        }

        private static Step scriptStep(IInGameOverlay overlay, string name, string source, string expected)
        {
            string answer = null;
            bool answered = false;
            return new Step
            {
                Name = name,
                Start = () => overlay.ExecuteScript(source, value =>
                {
                    answer = value;
                    answered = true;
                }),
                Poll = () => !answered ? null
                    : judge(answer == expected, "script " + source + " expected " + expected + " got "
                        + (answer ?? "<C# null>")),
            };
        }

        private Step titleStep(IInGameOverlay overlay)
        {
            string title = "igt-" + token();
            Step read = scriptStep(overlay, "script-without-result", "document.title", "\"" + title + "\"");
            Action ask = read.Start;
            read.Start = () =>
            {
                overlay.ExecuteScript("document.title='" + title + "'");
                ask();
            };
            return read;
        }

        private Step rawToPageStep(Subject subject)
        {
            string sent = "st.raw-to-page:" + token();
            return new Step
            {
                Name = "raw-post-reaches-page",
                Start = () => subject.Overlay.Post(sent),
                Poll = () => received(subject, "st.raw-seen", v => v == sent) != null
                    ? pass("the page's message listener got " + sent) : null,
            };
        }

        private Step rawFromPageStep(Subject subject)
        {
            string sent = token();
            return new Step
            {
                Name = "raw-message-from-page",
                Start = () => subject.Overlay.Post("st.go-raw", sent),
                Poll = () => receivedRaw(subject, v => v == "st.raw-from-page:" + sent) != null
                    ? pass("MessageReceived got it") : null,
            };
        }

        // The page calls the browser's own postMessage, past the library's
        // bridge. It reports over the channel that it did; from then on one
        // second without the forged text counts.
        private Step forgedStep(Subject subject, string name, string trigger)
        {
            string sent = token();
            long acknowledged = 0;
            return new Step
            {
                Name = name,
                Start = () => subject.Overlay.Post(trigger, sent),
                Poll = () =>
                {
                    string report = received(subject, "st.forge-sent",
                        v => v.StartsWith(sent + "|", StringComparison.Ordinal));
                    if (report == null)
                        return null;
                    if (!report.EndsWith("|true", StringComparison.Ordinal))
                        return fail("the page has no window.vuplex.postMessage, nothing was forged");
                    if (received(subject, "st.forged", v => v.Contains(sent)) != null)
                        return fail("the forged message reached ChannelMessage");
                    if (receivedRaw(subject, v => v.Contains(sent)) != null)
                        return fail("the forged message reached MessageReceived");
                    if (acknowledged == 0)
                        acknowledged = Environment.TickCount64;
                    return Environment.TickCount64 - acknowledged < 1000 ? null
                        : pass("nothing arrived within 1 s");
                },
                Waiting = () => "the page never reported that it sent the forged message",
            };
        }

        // ---- commands that run their rows over several frames ------------------

        /// <summary>The rows of one such command, for its summary line.</summary>
        private sealed class Rows
        {
            internal string Command;
            internal string Overlay;
            internal int Passed;
            internal int Failed;
        }

        // One run of a command: the body is resumed once per frame until it ends,
        // and the summary follows. A body that throws ends with the job's CMD
        // error line and writes no summary.
        private Func<bool> ownRun(string command, string overlay, Func<Rows, IEnumerable<int>> body)
        {
            if (find(overlay) != null)
            {
                Log.LogInfo("CMD " + command + " refused: there is an overlay '" + overlay + "' already.");
                return null;
            }
            var rows = new Rows { Command = command, Overlay = overlay };
            IEnumerator<int> frames = body(rows).GetEnumerator();
            return () =>
            {
                if (frames.MoveNext())
                    return false;
                frames.Dispose();
                Log.LogInfo("CHECK " + rows.Command + " SUMMARY pass=" + rows.Passed + " fail=" + rows.Failed);
                return true;
            };
        }

        private void row(Rows rows, string name, bool ok, string detail)
        {
            if (ok)
                rows.Passed++;
            else
                rows.Failed++;
            check(name, ok, "overlay=" + rows.Overlay + " " + detail);
        }

        // A small panel of the command's own that listens from the start and does
        // not hold the game's controls.
        private Subject ownOverlay(Rows rows, UserScript[] scripts, Action<OverlayOptions> adjust)
        {
            Subject subject = create(rows.Overlay, "InGame test " + rows.Overlay, InGameSurface.Screen, false, 420, 280,
                scripts, adjust);
            if (subject == null)
            {
                row(rows, rows.Command.Replace(' ', '-') + "-created", false, "cannot run: Create returned null");
                return null;
            }
            subject.Capturing = true;
            subject.Overlay.SetInput(false);
            subject.Overlay.SetBounds(40, 40, null, null);
            return subject;
        }

        private void disposeOwn(Subject subject)
        {
            if (!subject.Disposed)
                dispose(subject);
        }

        // Frames until the condition holds, the time is over or the overlay is
        // gone. The caller asks the condition again for its verdict.
        private static IEnumerable<int> until(Subject subject, int milliseconds, Func<bool> condition)
        {
            long end = Environment.TickCount64 + milliseconds;
            while (!condition() && !subject.Failed && !subject.Disposed && Environment.TickCount64 < end)
                yield return 0;
        }

        // Time in which something that should not happen, or happen twice, shows.
        private static IEnumerable<int> pause(int milliseconds)
        {
            long end = Environment.TickCount64 + milliseconds;
            while (Environment.TickCount64 < end)
                yield return 0;
        }

        private static int loads(Subject subject) => Volatile.Read(ref subject.PageLoads);

        // The captured messages of a channel, in the order they arrived.
        private static List<string> all(Subject subject, string channel)
        {
            var found = new List<string>();
            lock (subject.Messages)
            {
                foreach (KeyValuePair<string, string> message in subject.Messages)
                {
                    if (message.Key == channel && message.Value != null)
                        found.Add(message.Value);
                }
            }
            return found;
        }

        private static string list(List<string> values) => values.Count == 0 ? "nothing" : clip(string.Join(", ", values));

        private static string shown(string value) => value ?? "<null>";

        // A loopback listener for one command. Each connection has a thread of
        // the pool to itself, which touches nothing of the game; the paths asked
        // for are reported through the queue of the test server. The route gives
        // for a path the address to redirect to, or null and the page.
        private System.Net.Sockets.TcpListener listen(Func<string, KeyValuePair<string, string>> route, out int port)
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            int ownPort = port;
            var thread = new Thread(() =>
            {
                while (true)
                {
                    System.Net.Sockets.TcpClient client;
                    try
                    {
                        client = listener.AcceptTcpClient();
                    }
                    catch (Exception)
                    {
                        return;
                    }
                    ThreadPool.QueueUserWorkItem(_ => answerRequest(client, ownPort, route));
                }
            })
            { IsBackground = true, Name = "WebOverlay test routes" };
            thread.Start();
            return listener;
        }

        private void answerRequest(System.Net.Sockets.TcpClient client, int port,
            Func<string, KeyValuePair<string, string>> route)
        {
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = 5000;
                    System.Net.Sockets.NetworkStream stream = client.GetStream();
                    var buffer = new byte[4096];
                    int read = stream.Read(buffer, 0, buffer.Length);
                    // A connection the browser opened ahead and did not use.
                    if (read <= 0)
                        return;
                    string[] parts = Encoding.ASCII.GetString(buffer, 0, read).Split(' ');
                    string path = parts.Length > 1 ? parts[1] : "/";
                    KeyValuePair<string, string> answer = route(path);
                    byte[] body = Encoding.UTF8.GetBytes(answer.Value ?? "");
                    string header = (answer.Key == null ? "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8"
                            : "HTTP/1.1 302 Found\r\nLocation: " + answer.Key)
                        + "\r\nContent-Length: " + body.Length.ToString(CultureInfo.InvariantCulture)
                        + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                    byte[] headBytes = Encoding.ASCII.GetBytes(header);
                    stream.Write(headBytes, 0, headBytes.Length);
                    stream.Write(body, 0, body.Length);
                    served.Enqueue("route port=" + port + " " + path);
                }
            }
            catch (Exception ex)
            {
                served.Enqueue("route error " + ex.GetType().Name);
            }
        }

        private static KeyValuePair<string, string> page(string html) => new KeyValuePair<string, string>(null, html);

        // ---- redirect-answer ---------------------------------------------------

        // What both pages of redirect-answer report: raw messages and pushes that
        // reach them, and where they are.
        private const string RedirectListeners =
            "var o=window.overlay;function r(t){o.send('st.ra',t);}"
            + "if(o){o.on('st.ra-push',function(v){r('push|'+v);});"
            + "window.chrome.webview.addEventListener('message',function(e){var s=String(e.data);"
            + "if(s.indexOf('st.ra-raw:')===0)r('raw|'+s);});";

        private static string redirectPage(string script) =>
            "<!doctype html><meta charset='utf-8'><title>redirect test</title>"
            + "<body style=\"background:#171816;color:#e4e1d2\">redirect test<script>" + RedirectListeners + script
            + "}</script>\n";

        // The mod's target answers 302 to a page on a second allowed origin. That
        // page's own requests are to be answered; nothing the mod sends on its own
        // is to reach it.
        private IEnumerable<int> redirectAnswer(Rows rows)
        {
            System.Net.Sockets.TcpListener first = null;
            System.Net.Sockets.TcpListener second = null;
            Subject subject = null;
            try
            {
                string tag = token();
                string asker = redirectPage("o.onRequest('st.ra-mod',function(v){r('modrequest|'+v);return 'asker';});"
                    + "r('here|'+location.origin);"
                    + "o.request('st.ra-ask','x',20000).then(function(v){r('ask|'+v);});"
                    + "o.request('st.ra-later','y',20000).then(function(v){r('later|'+v);});");
                string home = redirectPage("o.onRequest('st.ra-echo',function(v){return 'home:'+v;});"
                    + "r('home|'+location.origin);"
                    + "o.request('st.ra-ask','home',20000).then(function(v){r('homeask|'+v);});");
                second = listen(path => page(asker), out int secondPort);
                string askerOrigin = "http://127.0.0.1:" + secondPort;
                first = listen(path => path == "/redirect"
                    ? new KeyValuePair<string, string>(askerOrigin + "/ask", "") : page(home), out int firstPort);
                string homeOrigin = "http://127.0.0.1:" + firstPort;

                subject = ownOverlay(rows, null, options => options.AllowedOrigins = new[] { homeOrigin, askerOrigin });
                if (subject == null)
                    yield break;
                IInGameOverlay overlay = subject.Overlay;
                int handled = 0;
                overlay.OnRequest("st.ra-ask", payload =>
                {
                    if (payload == "x")
                        Interlocked.Increment(ref handled);
                    return "value:" + payload + ":" + tag;
                });
                overlay.OnRequest("st.ra-later", (payload, reply) =>
                {
                    lock (replies)
                        replies.Add(new PendingReply { Reply = reply, Answer = "later:" + payload + ":" + tag, Frames = 60 });
                });
                foreach (int frame in until(subject, 120000, () => subject.Ready))
                    yield return frame;

                navigate(subject, homeOrigin + "/redirect");
                // Asked while the load is under way, so it waits in the outbox.
                int earlyAnswers = 0;
                string earlyValue = null;
                long askedAt = Environment.TickCount64;
                long earlyElapsed = -1;
                overlay.Request("st.ra-mod", "early", value =>
                {
                    earlyValue = value;
                    earlyElapsed = Environment.TickCount64 - askedAt;
                    earlyAnswers++;
                }, 30000);

                Func<string, List<string>> from = kind => all(subject, "st.ra")
                    .FindAll(v => v.StartsWith(kind + "|", StringComparison.Ordinal));
                foreach (int frame in until(subject, 30000, () => from("here").Count > 0))
                    yield return frame;
                foreach (int frame in until(subject, 25000, () => from("ask").Count > 0 && from("later").Count > 0
                    && earlyAnswers > 0))
                    yield return frame;
                foreach (int frame in pause(2000))
                    yield return frame;

                row(rows, "redirect-answer-other-document-showing", from("here").Count == 1
                    && from("here")[0] == "here|" + askerOrigin && loads(subject) == 0 && !overlay.IsPageLoaded,
                    "expected one report from " + askerOrigin + " and no PageLoaded; reports=" + list(from("here"))
                    + " PageLoaded events=" + loads(subject) + " IsPageLoaded=" + overlay.IsPageLoaded);
                row(rows, "redirect-answer-handler-once", Volatile.Read(ref handled) == 1,
                    "the handler ran " + Volatile.Read(ref handled) + " times for the page's request");
                row(rows, "redirect-answer-value", from("ask").Count == 1 && from("ask")[0] == "ask|value:x:" + tag,
                    "the page reports " + list(from("ask")) + ", expected ask|value:x:" + tag);
                row(rows, "redirect-answer-later-value", from("later").Count == 1
                    && from("later")[0] == "later|later:y:" + tag, "a reply 60 frames later: the page reports "
                    + list(from("later")) + ", expected later|later:y:" + tag);
                row(rows, "redirect-answer-waiting-request-null", earlyAnswers == 1 && earlyValue == null
                    && earlyElapsed < 20000 && from("here").Count > 0 && from("modrequest").Count == 0,
                    "the mod's request made during the load (timeout 30000 ms) got " + shown(earlyValue) + " after "
                    + earlyElapsed + " ms, answers=" + earlyAnswers + "; the page was asked "
                    + from("modrequest").Count + " times");

                // Everything the mod sends on its own, with that document loaded.
                string late = token();
                overlay.Post("st.ra-raw:" + late);
                overlay.Post("st.ra-push", late);
                overlay.Post("st.ra-push", "kept-" + late, PostOptions.Retain);
                int scriptAnswers = 0;
                string scriptValue = null;
                overlay.ExecuteScript("1+1", value =>
                {
                    scriptValue = value;
                    scriptAnswers++;
                });
                int lateAnswers = 0;
                string lateValue = null;
                long lateAsked = Environment.TickCount64;
                long lateElapsed = -1;
                overlay.Request("st.ra-mod", "late", value =>
                {
                    lateValue = value;
                    lateElapsed = Environment.TickCount64 - lateAsked;
                    lateAnswers++;
                }, 3000);
                foreach (int frame in until(subject, 15000, () => scriptAnswers > 0 && lateAnswers > 0))
                    yield return frame;
                foreach (int frame in pause(1500))
                    yield return frame;

                row(rows, "redirect-answer-push-withheld", from("push").Count == 0 && from("raw").Count == 0,
                    "raw post, channel post and retained post: the page reports pushes=" + list(from("push"))
                    + " raw=" + list(from("raw")));
                row(rows, "redirect-answer-script-null", scriptAnswers == 1 && scriptValue == null,
                    "ExecuteScript 1+1 got " + shown(scriptValue) + ", answers=" + scriptAnswers);
                // Documented: such a request does not enter the outbox and ends at
                // its own deadline.
                row(rows, "redirect-answer-request-elsewhere-null", lateAnswers == 1 && lateValue == null
                    && lateElapsed < 5000 && from("modrequest").Count == 0,
                    "the mod's request made while that document shows (timeout 3000 ms) got " + shown(lateValue)
                    + " after " + lateElapsed + " ms, answers=" + lateAnswers + "; the page was asked "
                    + from("modrequest").Count + " times");

                int before = loads(subject);
                navigate(subject, homeOrigin + "/home");
                foreach (int frame in until(subject, 30000, () => loads(subject) > before && from("home").Count > 0))
                    yield return frame;
                string after = token();
                overlay.Post("st.ra-raw:" + after);
                overlay.Post("st.ra-push", after);
                string echo = null;
                bool echoed = false;
                overlay.Request("st.ra-echo", after, value =>
                {
                    echo = value;
                    echoed = true;
                }, 10000);
                foreach (int frame in until(subject, 20000, () => echoed && from("homeask").Count > 0
                    && from("push").Count > 0 && from("raw").Count > 0))
                    yield return frame;

                row(rows, "redirect-answer-push-control", from("push").Contains("push|" + after)
                    && from("raw").Contains("raw|st.ra-raw:" + after),
                    "the same listeners on the target page report pushes=" + list(from("push")) + " raw="
                    + list(from("raw")));
                row(rows, "redirect-answer-back-roundtrip", loads(subject) > before && echo == "home:" + after
                    && from("homeask").Count == 1 && from("homeask")[0] == "homeask|value:home:" + tag,
                    "after Navigate to the target: PageLoaded events=" + (loads(subject) - before) + ", the mod's request got "
                    + shown(echo) + ", the page's request got " + list(from("homeask")));
            }
            finally
            {
                if (subject != null)
                    disposeOwn(subject);
                first?.Stop();
                second?.Stop();
            }
        }

        // ---- retarget-cold, retarget-order, quick-targets ----------------------

        // A page that reports on channel st.c as tag|channel|value what reaches
        // it, and tag|here| once. Its title is the tag.
        private static string coldPage(string tag) =>
            "<!doctype html><meta charset='utf-8'><title>" + tag + "</title>"
            + "<body style=\"background:#171816;color:#e4e1d2\">page " + tag + "<script>"
            + "var o=window.overlay,t='" + tag + "';"
            + "if(o){['early-kept','early-plain','a-kept','a-plain','b-kept','b-plain','c-plain','c1','c2','c3']"
            + ".forEach(function(c){o.on('st.c-'+c,function(v){o.send('st.c',t+'|'+c+'|'+v);});});"
            + "o.onRequest('st.c-echo',function(v){return t+':'+v;});o.send('st.c',t+'|here|');}"
            + "</script>\n";

        // All calls right after Create, before the overlay can load anything.
        private IEnumerable<int> retargetCold(Rows rows)
        {
            Subject subject = ownOverlay(rows, null, null);
            if (subject == null)
                yield break;
            try
            {
                IInGameOverlay overlay = subject.Overlay;
                int readyFrame = -1;
                overlay.Ready += () => readyFrame = Time.frameCount;
                string a = "A" + token(), b = "B" + token(), c = "C" + token();

                overlay.Post("st.c-early-kept", "early", PostOptions.Retain);
                overlay.Post("st.c-early-plain", "early");
                load(subject, coldPage(a));
                overlay.Post("st.c-a-kept", "for-a", PostOptions.Retain);
                overlay.Post("st.c-a-plain", "for-a");
                int scriptAnswers = 0;
                string scriptValue = null;
                overlay.ExecuteScript("40+2", value =>
                {
                    scriptValue = value;
                    scriptAnswers++;
                });
                int answers = 0;
                string answer = null;
                int answerFrame = -1;
                bool readyAtAnswer = false;
                overlay.Request("st.c-echo", "for-a", value =>
                {
                    answer = value;
                    answerFrame = Time.frameCount;
                    readyAtAnswer = subject.Ready;
                    answers++;
                }, 30000);
                int calledB = Time.frameCount;
                load(subject, coldPage(b));
                overlay.Post("st.c-b-kept", "for-b", PostOptions.Retain);
                overlay.Post("st.c-b-plain", "for-b");

                Func<string, int> got = line => countReceived(subject, "st.c", v => v == line);
                foreach (int frame in until(subject, 120000, () => loads(subject) > 0 && answers > 0
                    && got(b + "|b-plain|for-b") > 0))
                    yield return frame;
                foreach (int frame in pause(2000))
                    yield return frame;

                row(rows, "retarget-cold-was-cold", readyFrame - calledB >= 2,
                    "Ready came " + (readyFrame < 0 ? "never" : (readyFrame - calledB) + " frames")
                    + " after the LoadHtml(B) call, at least 2 are needed for the calls to count as made before it");
                row(rows, "retarget-cold-b-shows", got(b + "|here|") == 1 && got(a + "|here|") == 0 && loads(subject) == 1,
                    "B=" + b + " reported " + got(b + "|here|") + " times, A " + got(a + "|here|")
                    + " times, PageLoaded events=" + loads(subject));
                row(rows, "retarget-cold-b-got-early", got(b + "|early-kept|early") == 1
                    && got(b + "|early-plain|early") == 1, "sent before any page was named: retained arrived "
                    + got(b + "|early-kept|early") + " times, plain " + got(b + "|early-plain|early") + " times");
                row(rows, "retarget-cold-b-got-own", got(b + "|b-kept|for-b") == 1 && got(b + "|b-plain|for-b") == 1,
                    "sent for B: retained arrived " + got(b + "|b-kept|for-b") + " times, plain "
                    + got(b + "|b-plain|for-b") + " times");
                int strays = countReceived(subject, "st.c", v => v.EndsWith("|for-a", StringComparison.Ordinal));
                row(rows, "retarget-cold-b-not-a", got(b + "|here|") == 1 && strays == 0,
                    "messages sent for A that reached a page=" + strays + ", everything reported="
                    + list(all(subject, "st.c")));
                row(rows, "retarget-cold-request-a-null", answers == 1 && answer == null && !readyAtAnswer
                    && answerFrame - calledB <= 10, "the request for A got " + shown(answer) + " "
                    + (answerFrame < 0 ? "never" : (answerFrame - calledB) + " frames")
                    + " after the LoadHtml(B) call, answers=" + answers + " ready by then=" + readyAtAnswer);
                row(rows, "retarget-cold-script-a-null", scriptAnswers == 1 && scriptValue == null,
                    "the script for A got " + shown(scriptValue) + ", answers=" + scriptAnswers);

                int before = loads(subject);
                load(subject, coldPage(c));
                overlay.Post("st.c-c-plain", "for-c");
                foreach (int frame in until(subject, 30000, () => loads(subject) > before && got(c + "|c-plain|for-c") > 0))
                    yield return frame;
                foreach (int frame in pause(1500))
                    yield return frame;

                List<string> onC = all(subject, "st.c").FindAll(v => v.StartsWith(c + "|", StringComparison.Ordinal));
                row(rows, "retarget-cold-c-drops-b", got(b + "|b-kept|for-b") == 1 && got(c + "|here|") == 1
                    && got(c + "|c-plain|for-c") == 1 && onC.Count == 2,
                    "B had its retained value " + got(b + "|b-kept|for-b") + " times; page C reports " + list(onC)
                    + ", expected only here and c-plain");
            }
            finally
            {
                disposeOwn(subject);
            }
        }

        // Retained values set again right after LoadHtml of another page, in
        // another order than for the page before.
        private IEnumerable<int> retargetOrder(Rows rows)
        {
            Subject subject = ownOverlay(rows, null, null);
            if (subject == null)
                yield break;
            try
            {
                IInGameOverlay overlay = subject.Overlay;
                string a = "A" + token(), b = "B" + token();
                Func<string, List<string>> on = tag => all(subject, "st.c")
                    .FindAll(v => v.StartsWith(tag + "|c", StringComparison.Ordinal));

                load(subject, coldPage(a));
                foreach (int frame in until(subject, 120000, () => loads(subject) > 0))
                    yield return frame;
                foreach (string channel in new[] { "c1", "c2", "c3" })
                    overlay.Post("st.c-" + channel, "for-a", PostOptions.Retain);
                foreach (int frame in until(subject, 20000, () => on(a).Count >= 3))
                    yield return frame;
                row(rows, "retarget-order-ready-with-a", loads(subject) == 1 && on(a).Count == 3,
                    "A received " + list(on(a)));

                int before = loads(subject);
                load(subject, coldPage(b));
                foreach (string channel in new[] { "c3", "c1", "c2" })
                    overlay.Post("st.c-" + channel, "for-b", PostOptions.Retain);
                foreach (int frame in until(subject, 30000, () => loads(subject) > before && on(b).Count >= 3))
                    yield return frame;
                foreach (int frame in pause(1500))
                    yield return frame;

                List<string> onB = on(b);
                int strays = onB.FindAll(v => !v.EndsWith("|for-b", StringComparison.Ordinal)).Count;
                row(rows, "retarget-order-only-b", onB.Count == 3 && strays == 0,
                    "B received " + list(onB) + ", of another page=" + strays);
                string order = string.Join(",", onB.ConvertAll(v => v.Split('|')[1]));
                row(rows, "retarget-order-order", order == "c3,c1,c2", "order on B=" + order + ", expected c3,c1,c2");
            }
            finally
            {
                disposeOwn(subject);
            }
        }

        // Two and three targets named in one frame on a ready overlay, as markup
        // and as addresses of one server. This is a measurement: each case writes
        // its own rows.
        private IEnumerable<int> quickTargets(Rows rows)
        {
            System.Net.Sockets.TcpListener listener = null;
            Subject subject = null;
            try
            {
                listener = listen(path => page(coldPage(path.Substring(path.LastIndexOf('/') + 1))), out int port);
                subject = ownOverlay(rows, null, null);
                if (subject == null)
                    yield break;
                IInGameOverlay overlay = subject.Overlay;
                foreach (int frame in until(subject, 120000, () => subject.Ready))
                    yield return frame;

                foreach (string name in new[] { "html-2", "url-2", "html-3", "url-3" })
                {
                    bool url = name.StartsWith("url", StringComparison.Ordinal);
                    int count = name.EndsWith("-3", StringComparison.Ordinal) ? 3 : 2;
                    string prefix = "quick-targets-" + name;
                    Action<string> show = tag =>
                    {
                        if (url)
                            navigate(subject, "http://127.0.0.1:" + port + "/" + tag);
                        else
                            load(subject, coldPage(tag));
                    };

                    string start = "S" + token();
                    int before = loads(subject);
                    show(start);
                    foreach (int frame in until(subject, 30000, () => loads(subject) > before))
                        yield return frame;
                    foreach (int frame in pause(1500))
                        yield return frame;
                    string startEcho = null;
                    bool startEchoed = false;
                    overlay.Request("st.c-echo", "s", value =>
                    {
                        startEcho = value;
                        startEchoed = true;
                    }, 5000);
                    foreach (int frame in until(subject, 10000, () => startEchoed))
                        yield return frame;
                    row(rows, prefix + "-start", startEcho == start + ":s",
                        "the page before the calls answered " + shown(startEcho));

                    var targets = new List<string>();
                    for (int i = 1; i <= count; i++)
                        targets.Add("T" + i + token());
                    string last = targets[count - 1];
                    before = loads(subject);
                    int calledFrame = Time.frameCount;
                    foreach (string target in targets)
                        show(target);
                    foreach (int frame in until(subject, 30000, () => loads(subject) > before))
                        yield return frame;
                    foreach (int frame in pause(4000))
                        yield return frame;
                    int fired = loads(subject) - before;

                    string title = null;
                    bool titled = false;
                    overlay.ExecuteScript("document.title", value =>
                    {
                        title = value;
                        titled = true;
                    });
                    string echo = null;
                    bool echoed = false;
                    overlay.Request("st.c-echo", "q", value =>
                    {
                        echo = value;
                        echoed = true;
                    }, 8000);
                    foreach (int frame in until(subject, 15000, () => titled && echoed))
                        yield return frame;

                    string reported = list(targets.ConvertAll(t => countReceived(subject, "st.c", v => v == t + "|here|")
                        .ToString(CultureInfo.InvariantCulture)));
                    string seen = "calls in frame " + calledFrame + ", title=" + shown(title) + " last target=" + last
                        + ", 'here' per target in call order=" + reported;
                    row(rows, prefix + "-shows-last", title == "\"" + last + "\"", seen);
                    row(rows, prefix + "-pageloaded", fired >= 1, "PageLoaded events=" + fired);
                    row(rows, prefix + "-roundtrip", echo == last + ":q", "the request got " + shown(echo));
                    row(rows, prefix + "-pageloaded-once", fired == 1, "PageLoaded events=" + fired + ", expected 1");
                }
            }
            finally
            {
                if (subject != null)
                    disposeOwn(subject);
                listener?.Stop();
            }
        }

        // ---- variant badorigin -------------------------------------------------

        // Keeps every line any other log source writes while it listens.
        private sealed class LogCapture : BepInEx.Logging.ILogListener
        {
            internal BepInEx.Logging.ILogSource Skipped;
            private readonly List<string> lines = new List<string>();

            public BepInEx.Logging.LogLevel LogLevelFilter => BepInEx.Logging.LogLevel.All;

            public void LogEvent(object sender, BepInEx.Logging.LogEventArgs eventArgs)
            {
                if (ReferenceEquals(eventArgs.Source, Skipped))
                    return;
                lock (lines)
                    lines.Add(eventArgs.Data?.ToString() ?? "");
            }

            internal List<string> Containing(string part)
            {
                lock (lines)
                    return lines.FindAll(line => line.Contains(part));
            }

            public void Dispose()
            {
            }
        }

        // A user script with a valid origin and then an address with a password
        // and a token. The markers are never written by this plugin.
        private IEnumerable<int> badOrigin(Rows rows)
        {
            var capture = new LogCapture { Skipped = Log };
            Subject subject = null;
            BepInEx.Logging.Logger.Listeners.Add(capture);
            try
            {
                string password = "igtpw" + token();
                string secretToken = "igttk" + token();
                var script = new UserScript("window.igtBadOrigin = true;")
                {
                    Origins = new[]
                    {
                        "http://127.0.0.1:1",
                        "https://igtuser:" + password + "@example.invalid/x?token=" + secretToken,
                    },
                };
                subject = ownOverlay(rows, new[] { script }, null);
                if (subject == null)
                    yield break;
                load(subject, coldPage("U" + token()));
                foreach (int frame in until(subject, 120000, () => loads(subject) > 0))
                    yield return frame;
                foreach (int frame in pause(1000))
                    yield return frame;

                row(rows, "variant-badorigin-page", loads(subject) > 0,
                    "PageLoaded events=" + loads(subject) + ", so the scripts were registered");
                int warned = capture.Containing("user script 1: the origin at position 2").Count;
                row(rows, "variant-badorigin-warning", warned > 0,
                    "library log lines naming the origin at position 2=" + warned);
                int leaked = capture.Containing(password).Count + capture.Containing(secretToken).Count
                    + capture.Containing("igtuser").Count;
                row(rows, "variant-badorigin-no-marker", warned > 0 && leaked == 0,
                    "captured lines with the user name, password or token=" + leaked + ", warning captured=" + (warned > 0));
            }
            finally
            {
                BepInEx.Logging.Logger.Listeners.Remove(capture);
                if (subject != null)
                    disposeOwn(subject);
            }
        }

        // ---- log lines ---------------------------------------------------------

        // True, so that a job can end with its verdict.
        private bool check(string name, bool ok, string detail)
        {
            Log.LogInfo("CHECK " + name + (ok ? " PASS " : " FAIL ") + detail);
            return true;
        }

        private void logEvent(Subject subject, string what, string detail)
        {
            Log.LogInfo("EVENT " + what + " overlay=" + subject.Name + " frame=" + frameNow() + threadNote()
                + (subject.Disposed ? " after-dispose" : "") + (detail == null ? "" : " " + detail));
        }

        // Unity is only asked on the main thread; elsewhere the last noted frame.
        private int frameNow()
        {
            if (Thread.CurrentThread.ManagedThreadId == mainThreadId)
                lastFrame = Time.frameCount;
            return lastFrame;
        }

        private string threadNote() => Thread.CurrentThread.ManagedThreadId == mainThreadId ? "" : " thread=not-main";

        private static string available()
        {
            try
            {
                return InGameOverlays.IsAvailable.ToString();
            }
            catch (Exception ex)
            {
                return "unreadable (" + ex.GetType().Name + ")";
            }
        }

        // One line per report, whatever a page sent.
        private static string clip(string text)
        {
            if (text == null)
                return "<null>";
            string line = text.Replace('\r', ' ').Replace('\n', ' ');
            return line.Length <= 400 ? line : line.Substring(0, 400) + "... (" + text.Length + " characters)";
        }

        private static string quote(string text)
        {
            var result = new StringBuilder("\"");
            foreach (char c in text)
            {
                if (c == '"' || c == '\\')
                    result.Append('\\').Append(c);
                else if (c < 0x20 || c == (char)0x2028 || c == (char)0x2029)
                    result.Append("\\u").Append(((int)c).ToString("x4"));
                else
                    result.Append(c);
            }
            return result.Append('"').ToString();
        }
    }

    /// <summary>
    /// SPT 5.0 only. Hands Unity's messages to <see cref="InGameTestPlugin"/>,
    /// which is a plain object under BepInEx 6 and gets none of its own. The
    /// plugin is held in a static because the interop builds this object
    /// through the pointer constructor, which can carry nothing else.
    /// </summary>
    internal sealed class InGameTestDriver : MonoBehaviour
    {
        /// <summary>The plugin the messages go to; set before the component is added.</summary>
        internal static InGameTestPlugin Owner;

        private static bool failed;

        /// <summary>How the game's side builds the component.</summary>
        public InGameTestDriver(IntPtr pointer) : base(pointer)
        {
        }

        private void Update()
        {
            try
            {
                Owner?.DriverUpdate();
            }
            catch (Exception ex)
            {
                if (!failed)
                {
                    failed = true;
                    warn("Update", ex);
                }
            }
        }

        private void OnDestroy()
        {
            try
            {
                Owner?.DriverDestroy();
            }
            catch (Exception ex)
            {
                warn("OnDestroy", ex);
            }
        }

        // Kept out of the class the game sees: it has no type for an Exception.
        [HideFromIl2Cpp]
        private static void warn(string where, Exception error)
        {
            try
            {
                Owner?.Log.LogInfo("STATE plugin-error in " + where + ": " + error.GetType().Name + ": " + error.Message);
            }
            catch
            {
            }
        }
    }
}
