using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using UnityEngine;
using Vuplex.WebView;
using Vuplex.WebView.Internal;
using Il2CppTask = Il2CppSystem.Threading.Tasks.Task;

namespace WebOverlay
{
    /// <summary>How far a browser's start-up has come.</summary>
    internal enum InGameInit
    {
        NotStarted = 0,
        Pending,
        Done,
        Failed,
    }

    /// <summary>What a top-level load reported.</summary>
    internal enum InGameLoad
    {
        Started = 0,
        Finished,
        Failed,
    }

    /// <summary>
    /// SPT 5.0 only. One browser view of the game's own browser, and the only
    /// class besides <see cref="InGameScreen"/> that names a type of the
    /// browser's interop assembly. It knows nothing of overlays: it creates,
    /// loads, talks, takes input and disposes, and it turns the browser's
    /// events into plain managed ones.
    ///
    /// Main thread only, every member. The game's tasks are never awaited:
    /// <see cref="Init"/> is polled through <see cref="Poll"/>. Events are
    /// raised on the main thread; an event the browser raises on another
    /// thread is carried over with <see cref="InGameHost.Post"/>. No member
    /// throws once <see cref="Create"/> returned an object: a failing call is
    /// logged once per kind and otherwise ignored.
    /// </summary>
    internal sealed class InGameBrowser
    {
        // How long a view that was disposed while still starting is watched,
        // so that it can be closed once the browser accepts that.
        private const long orphanPatienceMs = 120000;

        // Views the static "browser process failed" event is passed on to.
        // Main thread only.
        private static readonly List<InGameBrowser> live = new List<InGameBrowser>();
        private static readonly HashSet<string> warned = new HashSet<string>();
        private static Action<Il2CppSystem.Object, BrowserProcessFailedEventArgs> processFailedHandler;
        private static bool processFailedSubscribed;

        private IWebView view;
        private StandaloneWebView standalone;
        private Il2CppTask initTask;
        private InGameInit initState;
        private string initError;
        private bool disposed;
        private int width;
        private int height;

        private Texture2D lastTexture;
        private IntPtr lastTexturePointer;

        // Kept so that the same instances can be handed to the browser again
        // when unsubscribing, and so that they live as long as they are
        // subscribed.
        private Action<Il2CppSystem.Object, EventArgs<string>> messageHandler;
        private Action<Il2CppSystem.Object, UrlChangedEventArgs> urlHandler;
        private Action<Il2CppSystem.Object, ProgressChangedEventArgs> progressHandler;
        private Action<Il2CppSystem.Object, LoadFailedEventArgs> loadFailedHandler;
        private Action<Il2CppSystem.Object, TerminatedEventArgs> terminatedHandler;
        private Action<Il2CppSystem.Object, PopupRequestedEventArgs> popupHandler;

        // The browser reports one failed load through two events. The one
        // without details waits for the next poll in case the other follows.
        private bool failurePending;
        private bool failureReported;

        private GameObject keyboardObject;
        private Action keyboardUnsubscribe;

        // Each waiter is converted to a native delegate once and then used
        // again, because the interop keeps every converted delegate alive.
        private readonly List<Waiter> waiters = new List<Waiter>();
        private readonly Stack<Waiter> idleWaiters = new Stack<Waiter>();

        private InGameBrowser()
        {
        }

        /// <summary>Whether a browser process of the game already runs. False when that cannot be told.</summary>
        internal static bool ProcessRunning
        {
            get
            {
                if (!onMainThread("ProcessRunning"))
                    return false;
                try
                {
                    return readProcessRunning();
                }
                catch (Exception ex)
                {
                    failed("tell whether a browser process already runs", ex);
                    return false;
                }
            }
        }

        /// <summary>
        /// A new, not yet started browser view. Null with <paramref name="error"/>
        /// set when the browser refused; never throws. A missing or mismatched
        /// part of the browser also marks the whole engine as failed for good.
        /// The error texts, like those of <see cref="InitError"/> and
        /// <see cref="Terminated"/>, are bare reasons for the caller's sentence.
        /// </summary>
        internal static InGameBrowser Create(out string error)
        {
            if (!onMainThread("Create"))
            {
                error = "browser views can only be created on the game's main thread";
                return null;
            }

            try
            {
                return createView(out error);
            }
            catch (Exception ex)
            {
                error = "the game's browser threw " + describe(ex);
                if (isPermanent(ex))
                {
                    InGameHost.FailForGood("a part of the game's browser is missing or does not fit this version of"
                        + " the library (" + describe(ex) + ")");
                }

                return null;
            }
        }

        /// <summary>Starts the browser view at that size in pixels. <see cref="InitState"/> becomes Pending.</summary>
        internal void Init(int width, int height)
        {
            if (!onMainThread("Init") || disposed || initState != InGameInit.NotStarted)
                return;

            this.width = Math.Max(1, width);
            this.height = Math.Max(1, height);
            try
            {
                startView();
            }
            catch (Exception ex)
            {
                initState = InGameInit.Failed;
                initError = "the start call threw " + describe(ex);
            }
        }

        /// <summary>
        /// Call once per frame: moves <see cref="InitState"/> on when the
        /// start-up finished or failed, raises <see cref="TextureChanged"/>,
        /// and notices a view that something else disposed.
        /// </summary>
        internal void Poll()
        {
            if (!onMainThread("Poll") || disposed)
                return;

            if (disposedElsewhere())
            {
                Dispose();
                return;
            }

            if (initState == InGameInit.Pending)
                pollStart();

            flushFailure();

            if (initState == InGameInit.Done)
                pollTexture();
        }

        internal InGameInit InitState => initState;

        /// <summary>Why <see cref="InitState"/> is Failed; null otherwise.</summary>
        internal string InitError => initState == InGameInit.Failed ? initError : null;

        internal bool IsDisposed => disposed;

        /// <summary>
        /// After <see cref="InitState"/> is Done and before the first load:
        /// no default background, so a page without one is see-through.
        /// </summary>
        internal void MakeTransparent() =>
            call("make the page background transparent", () => view.SetDefaultBackgroundEnabled(false));

        /// <summary>
        /// After Done: popups are reported and not loaded; downloads, the
        /// browser's own script dialogs and its native file dialog are off,
        /// as far as the view offers those switches. Each switch in its own
        /// try/catch.
        /// </summary>
        internal void Restrict()
        {
            // Each switch is a lambda of its own: a member that a later game
            // version lacks throws when the method naming it is compiled.
            call("keep popups from loading", () =>
            {
                IWithPopups popups = view.TryCast<IWithPopups>();
                if (popups == null)
                {
                    missing("popup control");
                    return;
                }

                popups.SetPopupMode(PopupMode.NotifyWithoutLoading);
                if (popupHandler == null)
                {
                    Action<Il2CppSystem.Object, PopupRequestedEventArgs> handler = onPopupRequested;
                    popups.PopupRequested += handler;
                    popupHandler = handler;
                }
            });

            // In the one run that tried it, this switch alone did not keep a
            // page from writing a file into the user's Downloads folder, so
            // InGameView also sends the browser a DevTools message that
            // refuses downloads (docs/INTERNALS.md).
            call("switch downloads off", () =>
            {
                IWithDownloads downloads = view.TryCast<IWithDownloads>();
                if (downloads == null)
                    missing("download switch");
                else
                    downloads.SetDownloadsEnabled(false);
            });

            call("switch the browser's script dialogs off", () =>
            {
                IWithNativeJavaScriptDialogs dialogs = view.TryCast<IWithNativeJavaScriptDialogs>();
                if (dialogs == null)
                    missing("script dialog switch");
                else
                    dialogs.SetNativeJavaScriptDialogsEnabled(false);
            });

            call("switch the browser's file dialog off", () =>
            {
                if (standalone == null)
                    missing("file dialog switch");
                else
                    standalone.SetNativeFileDialogEnabled(false);
            });
        }

        /// <summary>A text message from the page (<c>window.vuplex.postMessage</c>).</summary>
        internal event Action<string> Message;

        /// <summary>The top-level address changed; the new address.</summary>
        internal event Action<string> UrlChanged;

        /// <summary>A top-level load started, finished or failed; for Failed the second value says why.</summary>
        internal event Action<InGameLoad, string> Load;

        /// <summary>
        /// The page's renderer process ended; a text that says how. Also
        /// raised for every live view when the browser process itself
        /// failed (the browser's static event for that is subscribed once
        /// per process).
        /// </summary>
        internal event Action<string> Terminated;

        /// <summary>The page asked for a popup, which was not opened; its address.</summary>
        internal event Action<string> PopupBlocked;

        /// <summary>
        /// The texture object was replaced. The browser has no event for
        /// that on this platform, so <see cref="Poll"/> compares the native
        /// pointer of <see cref="Texture"/> with the last frame's. (A resize
        /// kept the object in the one run that measured it.)
        /// </summary>
        internal event Action TextureChanged;

        /// <summary>The current top-level address; empty when none.</summary>
        internal string Url => read("read the page's address", () => view.Url, null) ?? "";

        internal void LoadUrl(string url)
        {
            if (string.IsNullOrEmpty(url))
                return;
            forgetFailure();
            call("load an address", () => view.LoadUrl(url));
        }

        internal void LoadHtml(string html)
        {
            if (html == null)
                return;
            forgetFailure();
            call("load an HTML page", () => view.LoadHtml(html));
        }

        internal void StopLoad() => call("stop loading", () => view.StopLoad());

        /// <summary>Delivers a text to the page's <c>vuplexmessage</c> event.</summary>
        internal void PostMessage(string text)
        {
            if (text == null)
                return;
            call("send a message to the page", () => view.PostMessage(text));
        }

        /// <summary>Runs a script in the top frame; the result is not asked for.</summary>
        internal void ExecuteJavaScript(string script)
        {
            if (script == null)
                return;
            // The task form, with the task left alone: the call that was run in
            // the game without asking for a result.
            call("run a script", () => view.ExecuteJavaScript(script));
        }

        /// <summary>
        /// Runs a script in the top frame and reports the browser's own text
        /// form of the result (a plain string conversion, not JSON), on the
        /// main thread, exactly once; null when the call failed or the view
        /// was disposed first.
        /// </summary>
        internal void ExecuteJavaScript(string script, Action<string> result)
        {
            if (result == null)
            {
                ExecuteJavaScript(script);
                return;
            }

            if (!onMainThread("ExecuteJavaScript") || disposed || initState != InGameInit.Done || script == null)
            {
                InGameHost.Post(() => answer(result, null));
                return;
            }

            Waiter waiter = null;
            try
            {
                waiter = takeWaiter();
                waiter.Pending = result;
                runForResult(script, waiter);
            }
            catch (Exception ex)
            {
                failed("run a script and report its result", ex);
                // The waiter is not used again: the browser may still hold it.
                if (waiter != null)
                    waiter.Pending = null;
                InGameHost.Post(() => answer(result, null));
            }
        }

        /// <summary>
        /// Sends one DevTools protocol message (a JSON text with id, method
        /// and params). False when this view has no DevTools channel. There
        /// is no reply.
        /// </summary>
        internal bool SendDevToolsMessage(string json)
        {
            if (json == null)
                return false;
            return read("send a DevTools message", () =>
            {
                if (standalone == null)
                    return false;
                standalone.SendDevToolsMessage(json);
                return true;
            }, false);
        }

        /// <summary>Size of the page in pixels.</summary>
        internal int Width => width;

        internal int Height => height;

        /// <summary>
        /// Asks the browser for the page size in pixels, and takes it over into
        /// <see cref="Width"/> and <see cref="Height"/>. Those otherwise hold
        /// only what was asked for through this class, so a resize made by the
        /// screen item's canvas component does not show in them before this
        /// call. False, and nothing taken over, before Done, after dispose,
        /// when the read fails or when the size has no area.
        /// </summary>
        internal bool TryReadSize(out int width, out int height)
        {
            Vector2Int size = read("read the page's size", () => view.Size, default(Vector2Int));
            width = size.x;
            height = size.y;
            if (size.x <= 0 || size.y <= 0)
                return false;

            this.width = size.x;
            this.height = size.y;
            return true;
        }

        /// <summary>
        /// Loads the current document again. Like a new load it forgets a failure
        /// still waiting to be reported. Does nothing before Done and after
        /// dispose. Run in the game once: the page loaded again and reported in
        /// (docs/INTERNALS.md).
        /// </summary>
        internal void Reload()
        {
            forgetFailure();
            call("reload the page", () => view.Reload());
        }

        internal void Resize(int width, int height)
        {
            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            call("resize the page", () =>
            {
                view.Resize(w, h);
                this.width = w;
                this.height = h;
            });
        }

        /// <summary>Switches rendering of the page into the texture on or off; the page keeps running.</summary>
        internal void SetRendering(bool on) => call("switch rendering", () => view.SetRenderingEnabled(on));

        /// <summary>The page's picture; null before Done and after dispose.</summary>
        internal Texture2D Texture => read("hand out the page's texture", () => view.Texture, null);

        /// <summary>A new material that shows the texture upright; the caller owns it. Null before Done.</summary>
        internal Material CreateMaterial() => read("create a material", () => view.CreateMaterial(), null);

        /// <summary>Gives or takes the page's keyboard focus.</summary>
        internal void SetFocused(bool focused) => call("set the page's focus", () => view.SetFocused(focused));

        /// <summary>Pointer input, coordinates 0 to 1 over the page, origin top left. Button 0 left, 1 right, 2 middle.</summary>
        internal void PointerMove(float x, float y)
        {
            if (!float.IsFinite(x) || !float.IsFinite(y))
                return;
            call("move the pointer", () =>
            {
                IWithMovablePointer pointer = view.TryCast<IWithMovablePointer>();
                if (pointer == null)
                    missing("pointer movement");
                else
                    pointer.MovePointer(point(x, y), false);
            });
        }

        internal void PointerDown(float x, float y, int button)
        {
            if (!float.IsFinite(x) || !float.IsFinite(y) || button < 0 || button > 2)
                return;
            call("press a mouse button", () =>
            {
                IWithPointerDownAndUp pointer = view.TryCast<IWithPointerDownAndUp>();
                if (pointer == null)
                    missing("separate button presses, so only left clicks arrive");
                else if (button == 0)
                    pointer.PointerDown(point(x, y));
                else
                    pointer.PointerDown(point(x, y), options(button));
            });
        }

        internal void PointerUp(float x, float y, int button)
        {
            if (!float.IsFinite(x) || !float.IsFinite(y) || button < 0 || button > 2)
                return;
            call("release a mouse button", () =>
            {
                IWithPointerDownAndUp pointer = view.TryCast<IWithPointerDownAndUp>();
                if (pointer == null)
                {
                    missing("separate button presses, so only left clicks arrive");
                    if (button == 0)
                        view.Click(point(x, y));
                }
                else if (button == 0)
                    pointer.PointerUp(point(x, y));
                else
                    pointer.PointerUp(point(x, y), options(button));
            });
        }

        /// <summary>
        /// Wheel input at a point; the deltas in page pixels, positive y
        /// scrolls down. The browser's overload that takes a point wants a
        /// normalized delta, and in the one run that measured it 0.1 gave a
        /// wheel delta of 30 on a page 360 pixels high; so the wrapper passes
        /// pixels * 1.2 / page size and names that measurement in a comment.
        /// </summary>
        internal void Scroll(float x, float y, float deltaX, float deltaY)
        {
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(deltaX) || !float.IsFinite(deltaY))
                return;
            call("scroll the page", () =>
            {
                // A normalized delta of 0.1 arrived as a wheel delta of 30 on a
                // page 360 pixels high (measured, see docs/INTERNALS.md), so a
                // pixel is 1.2 / page size. Only the vertical axis was measured.
                var delta = new Vector2(deltaX * 1.2f / width, deltaY * 1.2f / height);
                view.Scroll(delta, point(x, y));
            });
        }

        /// <summary>One key press: a single character or a <c>KeyboardEvent.key</c> name.</summary>
        internal void SendKey(string key)
        {
            if (string.IsNullOrEmpty(key))
                return;
            call("send a key", () => view.SendKey(key));
        }

        /// <summary>
        /// For a view that is not shown through <see cref="InGameScreen"/>:
        /// on, the keys the player presses go to the page, key down and key
        /// up with modifiers, read by the browser's own keyboard listener
        /// (the one its canvas component uses); off, the listener is
        /// destroyed. Never on while the same view sits in a screen item
        /// with the keyboard, or every key would arrive twice.
        /// </summary>
        internal void SetKeyboard(bool on)
        {
            if (!onMainThread("SetKeyboard"))
                return;
            if (!on)
            {
                stopKeyboard();
                return;
            }

            // Unity's comparison: a listener that was destroyed counts as none.
            if (disposed || initState != InGameInit.Done || keyboardObject != null)
                return;

            try
            {
                startKeyboard();
            }
            catch (Exception ex)
            {
                stopKeyboard();
                warnOnce("keyboard", "the game's keyboard listener could not be started (" + describe(ex)
                    + "), so this overlay gets no typed keys; send keys with SendKey instead.");
            }
        }

        /// <summary>
        /// The browser's own object for this view, for <see cref="InGameScreen"/>
        /// only (typed as object so that no other class names its type).
        /// </summary>
        internal object Native => disposed ? null : (object)view;

        /// <summary>
        /// Unsubscribes everything, disposes the view. Safe to call twice,
        /// and safe when the screen item this view sat in was destroyed
        /// first, which already disposed the native view. Callbacks still
        /// outstanding are answered with null.
        /// </summary>
        internal void Dispose()
        {
            if (disposed)
                return;
            if (!InGameHost.IsMainThread)
            {
                warnThread("Dispose");
                InGameHost.Post(Dispose);
                return;
            }

            // Set first: whatever the calls below raise or answer finds a
            // disposed view.
            disposed = true;
            live.Remove(this);
            stopKeyboard();

            try
            {
                releaseView();
            }
            catch (Exception ex)
            {
                failed("close a view", ex);
            }

            if (initState == InGameInit.Pending)
            {
                initState = InGameInit.Failed;
                initError = "the view was disposed while it was starting";
            }

            view = null;
            standalone = null;
            initTask = null;
            lastTexture = null;
            failurePending = false;
            Message = null;
            UrlChanged = null;
            Load = null;
            Terminated = null;
            PopupBlocked = null;
            TextureChanged = null;

            Waiter[] outstanding = waiters.ToArray();
            waiters.Clear();
            idleWaiters.Clear();
            foreach (Waiter waiter in outstanding)
                complete(waiter, null);
        }

        // Start-up and shutdown of the native view.

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool readProcessRunning() => StandaloneWebView.WebView_browserProcessIsRunning();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static InGameBrowser createView(out string error)
        {
            IWebView created = Web.CreateWebView();
            if (created == null)
            {
                error = "the game's browser gave no view";
                return null;
            }

            error = null;
            var browser = new InGameBrowser();
            browser.view = created;
            live.Add(browser);
            return browser;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void startView()
        {
            initTask = view.Init(width, height);
            if (initTask == null)
            {
                initState = InGameInit.Failed;
                initError = "the browser gave no start-up task";
                return;
            }

            initState = InGameInit.Pending;
        }

        private void pollStart()
        {
            try
            {
                Il2CppTask task = initTask;
                if (!task.IsCompleted)
                    return;
                initTask = null;

                if (task.IsFaulted || task.IsCanceled)
                {
                    initState = InGameInit.Failed;
                    initError = task.IsFaulted && task.Exception != null
                        ? "the start-up task failed with " + shorten(task.Exception.ToString(), 400)
                        : "the start-up task was cancelled";
                    return;
                }

                subscribe();
                initState = InGameInit.Done;
            }
            catch (Exception ex)
            {
                initTask = null;
                initState = InGameInit.Failed;
                initError = "the started view cannot be used after " + describe(ex);
            }
        }

        // Without messages, addresses and load progress the view cannot keep
        // its contract, so a failure here fails the start-up. The other events
        // are extras.
        private void subscribe()
        {
            call("offer its desktop functions", () => standalone = view.TryCast<StandaloneWebView>(), true);

            messageHandler = onMessageEmitted;
            view.MessageEmitted += messageHandler;
            urlHandler = onUrlChanged;
            view.UrlChanged += urlHandler;
            progressHandler = onLoadProgress;
            view.LoadProgressChanged += progressHandler;

            call("report why a load failed", () =>
            {
                Action<Il2CppSystem.Object, LoadFailedEventArgs> handler = onLoadFailed;
                view.LoadFailed += handler;
                loadFailedHandler = handler;
            }, true);

            call("report an ended page process", () =>
            {
                Action<Il2CppSystem.Object, TerminatedEventArgs> handler = onTerminated;
                view.Terminated += handler;
                terminatedHandler = handler;
            }, true);

            if (!processFailedSubscribed)
            {
                call("report a failed browser process", () =>
                {
                    processFailedHandler = onBrowserProcessFailed;
                    StandaloneWebView.BrowserProcessFailed += processFailedHandler;
                    // Only now, so that a later view tries again after a failure.
                    processFailedSubscribed = true;
                }, true);
            }
        }

        private bool disposedElsewhere()
        {
            try
            {
                // Unity's comparison also sees an object that was destroyed
                // without the browser's own dispose.
                if (!ReferenceEquals(standalone, null) && standalone == null)
                    return true;
                return view.IsDisposed;
            }
            catch (Exception ex)
            {
                failed("tell whether a view was disposed", ex);
                return false;
            }
        }

        private void releaseView()
        {
            if (view == null)
                return;

            if (initTask != null && !initTask.IsCompleted)
            {
                // A view that is still starting does not take calls yet.
                disposeWhenStarted(view, initTask, InGameHost.NowMs + orphanPatienceMs);
                return;
            }

            unsubscribe();
            disposeNative(view, lastTexture);
        }

        private static void disposeWhenStarted(IWebView view, Il2CppTask task, long giveUpAt)
        {
            try
            {
                if (!task.IsCompleted && InGameHost.NowMs < giveUpAt)
                {
                    InGameHost.Post(() => disposeWhenStarted(view, task, giveUpAt));
                    return;
                }

                disposeNative(view, null);
            }
            catch (Exception ex)
            {
                failed("close a view that was still starting", ex);
            }
        }

        private static void disposeNative(IWebView view, Texture2D picture)
        {
            try
            {
                if (!view.IsDisposed)
                {
                    try
                    {
                        Texture2D current = view.Texture;
                        if (current != null)
                            picture = current;
                    }
                    catch
                    {
                        // The picture seen last is the one destroyed then.
                    }

                    view.Dispose();
                    // Also from here: a view that was still starting is
                    // closed later than its overlay asked for it.
                    InGameHost.NoteBrowserClosed();
                }
            }
            catch (Exception ex)
            {
                // The view may still draw into its texture, so that stays.
                failed("close a view", ex);
                return;
            }

            try
            {
                if (picture != null)
                    UnityEngine.Object.Destroy(picture);
            }
            catch (Exception ex)
            {
                failed("destroy a view's texture", ex);
            }
        }

        private void unsubscribe()
        {
            if (messageHandler != null)
                call("end its message reports", () => view.MessageEmitted -= messageHandler, true);
            if (urlHandler != null)
                call("end its address reports", () => view.UrlChanged -= urlHandler, true);
            if (progressHandler != null)
                call("end its load reports", () => view.LoadProgressChanged -= progressHandler, true);
            if (loadFailedHandler != null)
                call("end its load failure reports", () => view.LoadFailed -= loadFailedHandler, true);
            if (terminatedHandler != null)
                call("end its process reports", () => view.Terminated -= terminatedHandler, true);
            if (popupHandler != null)
            {
                call("end its popup reports", () =>
                {
                    IWithPopups popups = view.TryCast<IWithPopups>();
                    if (popups != null)
                        popups.PopupRequested -= popupHandler;
                }, true);
            }
        }

        private void pollTexture()
        {
            try
            {
                Texture2D texture = view.Texture;
                if (texture == null || texture.Pointer == lastTexturePointer)
                    return;

                bool replaced = lastTexturePointer != IntPtr.Zero;
                lastTexturePointer = texture.Pointer;
                lastTexture = texture;
                if (replaced)
                    raise("a texture change", () => TextureChanged?.Invoke());
            }
            catch (Exception ex)
            {
                failed("watch the page's texture", ex);
            }
        }

        // Keyboard of a view without a screen item, through the browser's own
        // listener.

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void startKeyboard()
        {
            stopKeyboard();
            NativeKeyboardListener listener = NativeKeyboardListener.Instantiate();
            keyboardObject = listener.gameObject;
            // A scene change must not take the listener with it.
            UnityEngine.Object.DontDestroyOnLoad(keyboardObject);

            Action<Il2CppSystem.Object, KeyboardEventArgs> down = onKeyDown;
            Action<Il2CppSystem.Object, KeyboardEventArgs> up = onKeyUp;
            keyboardUnsubscribe = () =>
            {
                listener.KeyDownReceived -= down;
                listener.KeyUpReceived -= up;
            };
            listener.KeyDownReceived += down;
            listener.KeyUpReceived += up;
        }

        private void stopKeyboard()
        {
            Action end = keyboardUnsubscribe;
            keyboardUnsubscribe = null;
            try
            {
                end?.Invoke();
            }
            catch (Exception ex)
            {
                failed("end the keyboard listener's reports", ex);
            }

            try
            {
                if (keyboardObject != null)
                    UnityEngine.Object.Destroy(keyboardObject);
            }
            catch (Exception ex)
            {
                failed("destroy the keyboard listener", ex);
            }

            keyboardObject = null;
        }

        private void onKeyDown(Il2CppSystem.Object sender, KeyboardEventArgs args) => forwardKey(args, true);

        private void onKeyUp(Il2CppSystem.Object sender, KeyboardEventArgs args) => forwardKey(args, false);

        private void forwardKey(KeyboardEventArgs args, bool down)
        {
            try
            {
                string key = args?.Key;
                if (string.IsNullOrEmpty(key))
                    return;
                KeyModifier modifiers = args.Modifiers;
                raise("a key", () =>
                {
                    if (keyboardUnsubscribe == null)
                        return;
                    IWithKeyDownAndUp keys = view.TryCast<IWithKeyDownAndUp>();
                    if (keys == null)
                    {
                        missing("separate key down and key up, so keys arrive without modifiers");
                        if (down)
                            view.SendKey(key);
                    }
                    else if (down)
                        keys.KeyDown(key, modifiers);
                    else
                        keys.KeyUp(key, modifiers);
                });
            }
            catch (Exception ex)
            {
                failed("pass a typed key to the page", ex);
            }
        }

        // The browser's events. Values are read on the raising thread and the
        // rest happens on the main thread. Nothing may escape into native code.

        private void onMessageEmitted(Il2CppSystem.Object sender, EventArgs<string> args)
        {
            try
            {
                string text = args?.Value;
                if (text != null)
                    raise("a page message", () => Message?.Invoke(text));
            }
            catch (Exception ex)
            {
                failed("read a page message", ex);
            }
        }

        private void onUrlChanged(Il2CppSystem.Object sender, UrlChangedEventArgs args)
        {
            try
            {
                string url = args?.Url ?? "";
                raise("an address change", () => UrlChanged?.Invoke(url));
            }
            catch (Exception ex)
            {
                failed("read an address change", ex);
            }
        }

        private void onLoadProgress(Il2CppSystem.Object sender, ProgressChangedEventArgs args)
        {
            try
            {
                ProgressChangeType type = args.Type;
                if (type == ProgressChangeType.Started)
                {
                    raise("a load start", () =>
                    {
                        flushFailure();
                        failureReported = false;
                        Load?.Invoke(InGameLoad.Started, null);
                    });
                }
                else if (type == ProgressChangeType.Finished)
                {
                    raise("a finished load", () =>
                    {
                        flushFailure();
                        Load?.Invoke(InGameLoad.Finished, null);
                    });
                }
                else if (type == ProgressChangeType.Failed)
                {
                    raise("a failed load", () =>
                    {
                        if (!failureReported)
                            failurePending = true;
                    });
                }
            }
            catch (Exception ex)
            {
                failed("read the load progress", ex);
            }
        }

        private void onLoadFailed(Il2CppSystem.Object sender, LoadFailedEventArgs args)
        {
            try
            {
                string code = args?.NativeErrorCode;
                string address = args?.Url;
                string why = "error code " + (string.IsNullOrEmpty(code) ? "unknown" : code);
                if (!string.IsNullOrEmpty(address))
                    why += " for " + LogAddress.Of(address);
                raise("a failed load", () =>
                {
                    if (failureReported)
                        return;
                    failurePending = false;
                    failureReported = true;
                    Load?.Invoke(InGameLoad.Failed, why);
                });
            }
            catch (Exception ex)
            {
                failed("read a load failure", ex);
            }
        }

        private void onTerminated(Il2CppSystem.Object sender, TerminatedEventArgs args)
        {
            try
            {
                string how = args == null ? "unknown" : args.Type.ToString();
                raise("an ended page process", () => Terminated?.Invoke("the page's process ended (" + how + ")"));
            }
            catch (Exception ex)
            {
                failed("read why a page process ended", ex);
            }
        }

        private void onPopupRequested(Il2CppSystem.Object sender, PopupRequestedEventArgs args)
        {
            try
            {
                string url = args?.Url ?? "";
                raise("a blocked popup", () => PopupBlocked?.Invoke(url));
            }
            catch (Exception ex)
            {
                failed("read a popup request", ex);
            }
        }

        private static void onBrowserProcessFailed(Il2CppSystem.Object sender, BrowserProcessFailedEventArgs args)
        {
            try
            {
                string why = "the browser process failed with "
                    + shorten(trimEnd(args?.ErrorMessage ?? "no message"), 300);
                onMain(() =>
                {
                    // A handler may dispose views, so the list is copied.
                    foreach (InGameBrowser browser in live.ToArray())
                        browser.raise("a failed browser process", () => browser.Terminated?.Invoke(why));
                });
            }
            catch (Exception ex)
            {
                failed("read why the browser process failed", ex);
            }
        }

        private void flushFailure()
        {
            if (!failurePending || disposed)
                return;
            failurePending = false;
            failureReported = true;
            raise("a failed load", () => Load?.Invoke(InGameLoad.Failed, "the browser gave no error code"));
        }

        private void forgetFailure()
        {
            failurePending = false;
            failureReported = false;
        }

        // Runs the delivery of one event on the main thread unless this view
        // was disposed by then.
        private void raise(string kind, Action deliver)
        {
            onMain(() =>
            {
                if (disposed)
                    return;
                try
                {
                    deliver();
                }
                catch (Exception ex)
                {
                    warnOnce("event " + kind, "handling " + kind + " of an in-game page threw ("
                        + describe(ex) + "); further failures of it are not logged. If the overlay stops reacting,"
                        + " dispose it and create a new one, and report this with the log.");
                }
            });
        }

        private static void onMain(Action action)
        {
            if (InGameHost.IsMainThread)
                action();
            else
                InGameHost.Post(action);
        }

        // Script results.

        private Waiter takeWaiter()
        {
            if (idleWaiters.Count > 0)
                return idleWaiters.Pop();
            var waiter = new Waiter(this);
            waiters.Add(waiter);
            return waiter;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void runForResult(string script, Waiter waiter) => view.ExecuteJavaScript(script, waiter.Native);

        private void complete(Waiter waiter, string value)
        {
            Action<string> result = waiter.Pending;
            if (result == null)
                return;
            waiter.Pending = null;
            if (!disposed)
                idleWaiters.Push(waiter);
            answer(result, value);
        }

        private static void answer(Action<string> result, string value)
        {
            try
            {
                result(value);
            }
            catch (Exception ex)
            {
                warnOnce("script result", "handling a script result of an in-game page threw ("
                    + describe(ex) + "); further failures of it are not logged. A mod that waits for this result"
                    + " may not get it; report this with the log.");
            }
        }

        /// <summary>One script result the browser still owes.</summary>
        private sealed class Waiter
        {
            private readonly InGameBrowser browser;
            private readonly Action<string> managed;

            internal readonly Il2CppSystem.Action<string> Native;
            internal Action<string> Pending;

            internal Waiter(InGameBrowser browser)
            {
                this.browser = browser;
                managed = receive;
                Native = managed;
            }

            private void receive(string value)
            {
                try
                {
                    onMain(() => browser.complete(this, value));
                }
                catch (Exception ex)
                {
                    failed("pass on a script result", ex);
                }
            }
        }

        // Guards. A call goes to the browser only on the main thread, for a
        // started view that is not disposed; unguarded is for subscribing and
        // unsubscribing, which happen outside that state. Every action is a
        // lambda, so that a member the game's version lacks fails inside the
        // try.

        private void call(string what, Action action, bool unguarded = false)
        {
            if (!unguarded && (!onMainThread(what) || disposed || initState != InGameInit.Done))
                return;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failed(what, ex);
            }
        }

        private T read<T>(string what, Func<T> value, T otherwise)
        {
            if (!onMainThread(what) || disposed || initState != InGameInit.Done)
                return otherwise;
            try
            {
                return value();
            }
            catch (Exception ex)
            {
                failed(what, ex);
                return otherwise;
            }
        }

        private static Vector2 point(float x, float y) => new Vector2(Math.Clamp(x, 0f, 1f), Math.Clamp(y, 0f, 1f));

        private static PointerOptions options(int button) => new PointerOptions
        {
            Button = button == 1 ? MouseButton.Right : MouseButton.Middle,
            ClickCount = 1,
        };

        private static bool onMainThread(string what)
        {
            if (InGameHost.IsMainThread)
                return true;
            warnThread(what);
            return false;
        }

        private static void warnThread(string what)
        {
            warnOnce("thread", "an in-game browser view was used off the game's main thread (" + what
                + "); use it from the main thread only.");
        }

        private static void missing(string what)
        {
            warnOnce("missing " + what, "the game's browser offers no " + what + " in this game version.");
        }

        private static void failed(string what, Exception ex)
        {
            warnOnce("failed " + what, "the game's browser could not " + what + " (" + describe(ex)
                + "); the call is ignored and further failures of it are not logged.");
        }

        private static string describe(Exception ex) => ex.GetType().Name + ": " + shorten(trimEnd(ex.Message), 300);

        // Reasons are put into other sentences, so they end without a period.
        private static string trimEnd(string text) => text?.TrimEnd('.', ' ', '\r', '\n');

        // A type, member or assembly that is missing or does not match stays so
        // until the game or the library is changed, so a retry is of no use.
        private static bool isPermanent(Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                if (e is TypeLoadException || e is MissingMemberException || e is TypeInitializationException
                    || e is BadImageFormatException || (e is FileLoadException load && namesAssembly(load.FileName))
                    || (e is FileNotFoundException missingFile && namesAssembly(missingFile.FileName)))
                    return true;
            }

            return false;
        }

        // The runtime names an assembly it could not load by its full name or
        // by the path of its file.
        private static bool namesAssembly(string fileName) => fileName != null
            && (fileName.Contains(", Version=") || fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));

        private static string shorten(string text, int longest)
        {
            if (text == null)
                return "";
            return text.Length > longest ? text.Substring(0, longest) + "..." : text;
        }

        private static void warnOnce(string kind, string message)
        {
            try
            {
                lock (warned)
                {
                    if (!warned.Add(kind))
                        return;
                }

                OverlayHost.LogWarning?.Invoke(message);
            }
            catch
            {
                // Logging must not throw into a frame or into native code.
            }
        }
    }
}
