using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace WebOverlay
{
    /// <summary>
    /// SPT 5.0 only. What a consumer holds for an in-game overlay: the
    /// counterpart of the window engine's handle. It carries the part of the
    /// contract that has nothing to do with how a page is shown (where events
    /// run, the events that are remembered for late subscribers, answers that
    /// are given exactly once, request handlers) and passes everything else
    /// to its <see cref="InGameView"/> through <see cref="InGameHost"/>.
    /// Every member is safe on any thread except the two that return Unity
    /// objects.
    /// </summary>
    internal sealed class InGameOverlayHandle : IInGameOverlay
    {
        // Far above a frame's worth of events at any sane rate; a consumer
        // that never pumps should notice, not grow without bound.
        private const int manualQueueLimit = 4096;

        private readonly string title;
        private readonly EventDispatch dispatch;
        private readonly InGameView view;
        private int disposed;

        // Only used by EventDispatch.Manual. Answers wait in a queue of their
        // own: a full event queue may drop events and a disposed handle stops
        // delivering them, but an answer is a promise made to one caller and
        // neither may swallow it.
        private readonly ConcurrentQueue<Action> manualEvents = new ConcurrentQueue<Action>();
        private readonly ConcurrentQueue<Action> manualAnswers = new ConcurrentQueue<Action>();
        private int manualQueued;

        // One responder per channel, set from the consumer's thread and read
        // on the main thread.
        private readonly Dictionary<string, Action<string, Action<string>>> responders =
            new Dictionary<string, Action<string, Action<string>>>(StringComparer.Ordinal);

        // The latched events: creation can finish, or fail, before the
        // consumer had a chance to subscribe.
        private readonly object stateSync = new object();
        private Action readyHandlers;
        private Action failedHandlers;
        private Action channelsFailedHandlers;
        private bool readyAlready;
        private bool failedAlready;
        private bool channelsFailedAlready;

        // 0 unknown, 1 available, 2 failed. An int, because it is read from
        // consumer threads and a bool? cannot be read in one step.
        private int channelsState;

        private int overflowWarned;
        private int handlerThrewWarned;
        private int requestThrewWarned;
        private int offThreadWarned;
        private int pictureFailedWarned;
        private int callFailedWarned;
        private int devToolsReported;

        internal InGameOverlayHandle(string title, string ownerName, OverlayOptions options, InGameOptions inGame)
        {
            this.title = title;
            dispatch = options.Dispatch;
            view = new InGameView(title, ownerName, options, inGame);

            view.MessageReceived = message => raise(() => each(MessageReceived, handler => handler(message)));
            view.ChannelMessage = (channel, payload) =>
                raise(() => each(ChannelMessage, handler => handler(channel, payload)));
            view.RequestReceived = requestReceived;
            view.Closed = () => raise(() => each(Closed, handler => handler()));
            view.VisibilityChanged = visible => raise(() => each(VisibilityChanged, handler => handler(visible)));
            view.PageLoaded = () => raise(() => each(PageLoaded, handler => handler()));
            view.TextureChanged = () => raise(() => each(TextureChanged, handler => handler()));
            view.InputChanged = held => raise(() => each(InputChanged, handler => handler(held)));
            view.Ready = () => fire(ref readyHandlers, ref readyAlready);
            view.Failed = () => fire(ref failedHandlers, ref failedAlready);
            view.ChannelsOk = () => Interlocked.CompareExchange(ref channelsState, 1, 0);
            view.ChannelsBroken = () =>
            {
                // Only the first outcome counts, so that a second report can
                // neither fire the latch twice nor flip an answered question.
                if (Interlocked.CompareExchange(ref channelsState, 2, 0) == 0)
                    fire(ref channelsFailedHandlers, ref channelsFailedAlready);
            };
        }

        /// <summary>Registers the view and posts its creation. False when the engine refused.</summary>
        internal bool Start()
        {
            if (!InGameHost.CanCreate)
                return false;
            InGameHost.Register(view);
            // A handle disposed before the next drain must not start a browser,
            // nor the preparation that goes with a start. The close that
            // Dispose queues still runs and settles what was recorded.
            InGameHost.Post(() =>
            {
                if (Volatile.Read(ref disposed) == 0)
                    view.Create();
            });
            return true;
        }

        /// <inheritdoc/>
        public bool IsVisible => view.IsVisible;

        /// <inheritdoc/>
        public bool IsPageLoaded => view.IsPageLoaded;

        /// <inheritdoc/>
        public OverlayTransparency Transparency => view.Transparency;

        /// <inheritdoc/>
        public OverlayFailure Failure => view.Failure;

        /// <inheritdoc/>
        public string FailureMessage => view.FailureMessage;

        /// <inheritdoc/>
        public bool HasInput => view.HasInput;

        /// <inheritdoc/>
        public bool? ChannelsAvailable
        {
            get
            {
                int state = Volatile.Read(ref channelsState);
                return state == 0 ? (bool?)null : state == 1;
            }
        }

        /// <inheritdoc/>
        public Texture2D Texture
        {
            get
            {
                if (disposed != 0 || !mayTouchPicture())
                    return null;
                try
                {
                    return view.Texture;
                }
                catch (Exception ex)
                {
                    pictureFailed(ex);
                    return null;
                }
            }
        }

        /// <inheritdoc/>
        public Material CreateMaterial()
        {
            if (disposed != 0 || !mayTouchPicture())
                return null;
            try
            {
                return view.CreateMaterial();
            }
            catch (Exception ex)
            {
                pictureFailed(ex);
                return null;
            }
        }

        /// <inheritdoc/>
        public void Show()
        {
            int frame = callFrame();
            post(() => view.Show(null, frame));
        }

        /// <inheritdoc/>
        public void Hide()
        {
            if (disposed != 0)
                return;
            // An obligation: a lost Hide leaves a panel on the picture that
            // may hold the player's mouse and keyboard.
            owe(() => view.Hide(null));
        }

        /// <inheritdoc/>
        public void Toggle()
        {
            int frame = callFrame();
            post(() => view.Toggle(frame));
        }

        /// <inheritdoc/>
        public void Show(Action<VisibilityOutcome> completed)
        {
            if (completed == null)
            {
                Show();
                return;
            }
            int frame = callFrame();
            withOutcome(completed, settle => view.Show(settle, frame));
        }

        /// <inheritdoc/>
        public void Hide(Action<VisibilityOutcome> completed)
        {
            if (completed == null)
            {
                Hide();
                return;
            }
            withOutcome(completed, settle => view.Hide(settle));
        }

        /// <inheritdoc/>
        public void Navigate(string url) => post(() => view.Navigate(url));

        /// <inheritdoc/>
        public void LoadHtml(string html) => post(() => view.LoadHtml(html));

        /// <inheritdoc/>
        public void Post(string message) => post(() => view.PostMessageToPage(message));

        /// <inheritdoc/>
        public void Post(string channel, string payload) => Post(channel, payload, PostOptions.None);

        /// <inheritdoc/>
        public void Post(string channel, string payload, PostOptions options) =>
            post(() => view.PostToChannel(channel, payload, options));

        /// <inheritdoc/>
        public bool TryPost(string message) => disposed == 0 && admit(() => view.PostMessageToPage(message));

        /// <inheritdoc/>
        public bool TryPost(string channel, string payload) => TryPost(channel, payload, PostOptions.None);

        /// <inheritdoc/>
        public bool TryPost(string channel, string payload, PostOptions options) =>
            disposed == 0 && admit(() => view.PostToChannel(channel, payload, options));

        /// <inheritdoc/>
        public void Request(string channel, string payload, Action<string> answer) =>
            Request(channel, payload, answer, 5000);

        /// <inheritdoc/>
        public void Request(string channel, string payload, Action<string> answer, int timeoutMilliseconds)
        {
            if (answer == null)
            {
                // No answer wanted: that is just a message on a channel.
                Post(channel, payload);
                return;
            }
            withValue(answer, reply => view.RequestFromPage(channel, payload, reply, timeoutMilliseconds));
        }

        /// <inheritdoc/>
        public void OnRequest(string channel, Func<string, string> handler) =>
            OnRequest(channel, handler == null
                ? (Action<string, Action<string>>)null
                : (payload, reply) => reply(handler(payload)));

        /// <inheritdoc/>
        public void OnRequest(string channel, Action<string, Action<string>> handler)
        {
            if (channel == null)
                return;
            lock (responders)
            {
                if (handler == null)
                    responders.Remove(channel);
                else
                    responders[channel] = handler;
            }
        }

        /// <inheritdoc/>
        public void ExecuteScript(string script) => post(() => view.ExecuteScript(script, null));

        /// <inheritdoc/>
        public void ExecuteScript(string script, Action<string> result)
        {
            if (result == null)
            {
                ExecuteScript(script);
                return;
            }
            withValue(result, reply => view.ExecuteScript(script, reply));
        }

        /// <summary>Has no effect but one Info line: the game's browser offers no developer tools here.</summary>
        public void OpenDevTools()
        {
            if (disposed != 0 || Interlocked.Exchange(ref devToolsReported, 1) != 0)
                return;
            try
            {
                OverlayHost.LogInfo?.Invoke("DevTools are not available with the in-game engine, so OpenDevTools"
                    + " did nothing for the overlay '" + title + "'.");
            }
            catch
            {
                // A broken log must not reach the consumer.
            }
        }

        /// <inheritdoc/>
        public void PumpEvents()
        {
            // Answers first: somebody is waiting for one, nobody is waiting
            // for an event.
            drainAnswers();
            while (manualEvents.TryDequeue(out Action action))
            {
                Interlocked.Decrement(ref manualQueued);
                run(action);
            }
        }

        /// <inheritdoc/>
        public void SetBounds(int? x, int? y, int? width, int? height) =>
            post(() => view.SetBounds(x, y, width, height));

        /// <inheritdoc/>
        public void SetShape(OverlayRegion[] regions)
        {
            // Copied: the view reads them in a later frame, long after the
            // caller may have reused the array.
            OverlayRegion[] copy = regions == null || regions.Length == 0 ? null : (OverlayRegion[])regions.Clone();
            post(() => view.SetShape(copy));
        }

        /// <summary>Has no effect: there is no window the mouse could be let through.</summary>
        public void SetClickThrough(bool through)
        {
        }

        /// <inheritdoc/>
        public void SetInput(bool on)
        {
            if (disposed != 0)
                return;
            // The frame of the call goes along, as for Show and Toggle, so
            // that the view can tell a SetInput(true) made for the very press
            // of a close key, from a mod that has that key as its toggle.
            int frame = callFrame();
            if (on)
                admit(() => view.SetInput(true, frame));
            else
                owe(() => view.SetInput(false, frame));
        }

        /// <inheritdoc/>
        public void PointerMove(float x, float y) => post(() => view.PointerMove(x, y));

        /// <inheritdoc/>
        public void PointerDown(float x, float y, int button) => post(() => view.PointerDown(x, y, button));

        /// <inheritdoc/>
        public void PointerUp(float x, float y, int button)
        {
            if (disposed != 0)
                return;
            // An obligation: a lost release leaves the page dragging.
            owe(() => view.PointerUp(x, y, button));
        }

        /// <inheritdoc/>
        public void Scroll(float x, float y, float deltaX, float deltaY) =>
            post(() => view.Scroll(x, y, deltaX, deltaY));

        /// <inheritdoc/>
        public void SendKey(string key) => post(() => view.SendKey(key));

        /// <inheritdoc/>
        public void Dispose()
        {
            // Atomic: a Failed handler and a plugin's OnDestroy may both get
            // here, and only one of them may close the view.
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            // Nobody pumps a handle they have thrown away. Events queued for
            // one are dropped on purpose; answers owed to a caller go out here
            // instead of waiting for a pump that will not come.
            drainAnswers();
            owe(view.CloseFromHost);
        }

        /// <inheritdoc/>
        public event Action<string> MessageReceived;

        /// <inheritdoc/>
        public event Action<string, string> ChannelMessage;

        /// <summary>Never raised: the game keeps the keyboard focus, so a mod sees its keys itself.</summary>
        public event Action<int> KeyPressed
        {
            add { }
            remove { }
        }

        /// <inheritdoc/>
        public event Action PageLoaded;

        /// <inheritdoc/>
        public event Action Closed;

        /// <inheritdoc/>
        public event Action<bool> VisibilityChanged;

        /// <inheritdoc/>
        public event Action TextureChanged;

        /// <inheritdoc/>
        public event Action<bool> InputChanged;

        /// <inheritdoc/>
        public event Action Ready
        {
            add { addLatched(ref readyHandlers, ref readyAlready, value); }
            remove { lock (stateSync) readyHandlers -= value; }
        }

        /// <inheritdoc/>
        public event Action Failed
        {
            add { addLatched(ref failedHandlers, ref failedAlready, value); }
            remove { lock (stateSync) failedHandlers -= value; }
        }

        /// <inheritdoc/>
        public event Action ChannelsFailed
        {
            add { addLatched(ref channelsFailedHandlers, ref channelsFailedAlready, value); }
            remove { lock (stateSync) channelsFailedHandlers -= value; }
        }

        private void addLatched(ref Action handlers, ref bool already, Action value)
        {
            if (value == null)
                return;
            bool fireNow;
            lock (stateSync)
            {
                handlers += value;
                fireNow = already;
            }
            if (fireNow)
                raise(() => each(value, handler => handler()), insideCall: true);
        }

        private void fire(ref Action handlers, ref bool already)
        {
            Action snapshot;
            lock (stateSync)
            {
                already = true;
                snapshot = handlers;
            }
            if (snapshot == null)
                return;
            // Queued one by one, as the window engine does it; the latch was
            // set above, so a handler that subscribes while these still wait
            // is not lost.
            foreach (Delegate one in snapshot.GetInvocationList())
            {
                Action handler = (Action)one;
                raise(() => each(handler, latched => latched()));
            }
        }

        // Hands an event to the consumer. insideCall says that the consumer's
        // own call is on the stack: such a handler is always posted, also
        // during a tick, so that it never runs inside that call.
        private void raise(Action invoke, bool insideCall = false)
        {
            if (disposed != 0 || InGameHost.Stopping)
                return;
            if (dispatch == EventDispatch.Manual)
            {
                if (Interlocked.Increment(ref manualQueued) > manualQueueLimit)
                {
                    Interlocked.Decrement(ref manualQueued);
                    warnOnce(ref overflowWarned, "the event queue of the in-game overlay '" + title + "' is full ("
                        + manualQueueLimit + "), so events are being dropped; call PumpEvents every frame.");
                    return;
                }
                manualEvents.Enqueue(invoke);
                return;
            }
            // Both other modes mean the main thread here, out of the host's tick.
            if (!insideCall && InGameHost.InTick)
                run(invoke);
            else
                owe(() => run(invoke));
        }

        // Every subscriber on its own: one that throws must not silence the
        // others, and one that disposes the handle ends the raise. The list is
        // read at delivery, so what waited in a queue reaches the handlers
        // subscribed by then.
        private void each<T>(T handlers, Action<T> call) where T : Delegate
        {
            if (handlers == null)
                return;
            foreach (Delegate one in handlers.GetInvocationList())
            {
                if (disposed != 0 || InGameHost.Stopping)
                    return;
                try
                {
                    call((T)one);
                }
                catch (Exception ex)
                {
                    warnOnce(ref handlerThrewWarned, "an event handler of the in-game overlay '" + title
                        + "' threw (" + ex.GetType().Name + ": " + ex.Message + "); catch it in the handler.");
                }
            }
        }

        // Delivers what was promised to one caller. Unlike an event it is
        // never dropped and still given after Dispose.
        private void answerCaller(Action invoke, bool insideCall)
        {
            if (InGameHost.Stopping)
                return;
            if (dispatch == EventDispatch.Manual)
            {
                if (disposed == 0)
                {
                    manualAnswers.Enqueue(invoke);
                    // Dispose may have run between the check and the enqueue,
                    // and then nothing else would come for this one.
                    if (disposed != 0)
                        drainAnswers();
                    return;
                }
                // Nobody pumps a disposed handle, so it goes out on the spot,
                // as with a window overlay.
                run(invoke);
                return;
            }
            if (!insideCall && InGameHost.InTick)
                run(invoke);
            else
                owe(() => run(invoke));
        }

        private void drainAnswers()
        {
            // Only what waited when the drain began. A callback that asks again
            // while the command queue is full is refused and answered into this
            // queue at once; draining until empty would then never return when
            // the caller is the main thread, which alone empties that queue.
            for (int left = manualAnswers.Count; left > 0 && manualAnswers.TryDequeue(out Action action); left--)
                run(action);
        }

        private void run(Action invoke)
        {
            if (InGameHost.Stopping)
                return;
            try
            {
                invoke();
            }
            catch (Exception ex)
            {
                warnOnce(ref handlerThrewWarned, "a callback of the in-game overlay '" + title + "' threw ("
                    + ex.GetType().Name + ": " + ex.Message + "); catch it in the callback.");
            }
        }

        private void requestReceived(string channel, string payload, Action<string> reply)
        {
            int replied = 0;
            Action<string> once = value =>
            {
                if (Interlocked.Exchange(ref replied, 1) != 0)
                    return;
                try
                {
                    reply?.Invoke(value);
                }
                catch (Exception ex)
                {
                    callFailed(ex);
                }
            };

            Action<string, Action<string>> handler = null;
            if (channel != null)
            {
                lock (responders)
                    responders.TryGetValue(channel, out handler);
            }
            if (handler == null)
            {
                // Nobody answers this channel; say so rather than let the page
                // wait out its own timeout.
                once(null);
                return;
            }

            // Queued with the answers: a full event queue must not leave the
            // page without a reply.
            answerCaller(() =>
            {
                // A consumer that let go of the overlay is not called again.
                if (disposed != 0)
                {
                    once(null);
                    return;
                }
                try
                {
                    handler(payload, once);
                }
                catch (Exception ex)
                {
                    warnOnce(ref requestThrewWarned, "a request handler of the in-game overlay '" + title
                        + "' threw (" + ex.GetType().Name + ": " + ex.Message
                        + "), so the page was answered with null unless the handler had already replied.");
                    once(null);
                }
            }, insideCall: false);
        }

        // A Show or Hide whose end the consumer wants to hear, exactly once,
        // wherever the answer comes from.
        private void withOutcome(Action<VisibilityOutcome> completed, Action<Action<VisibilityOutcome>> command)
        {
            int settled = 0;
            Action<VisibilityOutcome, bool> settle = (outcome, insideCall) =>
            {
                if (Interlocked.Exchange(ref settled, 1) != 0 || InGameHost.Stopping)
                    return;
                // The outcome must agree with what the consumer can still observe.
                VisibilityOutcome final = disposed != 0 ? VisibilityOutcome.Disposed : outcome;
                answerCaller(() => completed(final), insideCall);
            };

            if (disposed != 0)
            {
                settle(VisibilityOutcome.Disposed, true);
                return;
            }
            if (!admit(() =>
                {
                    // Disposed between the call and this frame: the view is
                    // still there, but nothing it does now reaches the consumer.
                    if (disposed != 0)
                    {
                        settle(VisibilityOutcome.Disposed, false);
                        return;
                    }
                    try
                    {
                        command(outcome => settle(outcome, false));
                    }
                    catch
                    {
                        settle(VisibilityOutcome.Failed, false);
                        throw;
                    }
                }))
            {
                settle(VisibilityOutcome.QueueRefused, true);
            }
        }

        // A request or a script whose value the consumer waits for.
        private void withValue(Action<string> callback, Action<Action<string>> command)
        {
            int settled = 0;
            Action<string, bool> settle = (value, insideCall) =>
            {
                if (Interlocked.Exchange(ref settled, 1) == 0)
                    answerCaller(() => callback(value), insideCall);
            };

            // A refused question never leaves, so it is answered now instead
            // of leaving the caller to wait for a deadline that nobody keeps.
            if (disposed != 0 || !admit(() =>
                {
                    try
                    {
                        command(value => settle(value, false));
                    }
                    catch
                    {
                        settle(null, false);
                        throw;
                    }
                }))
            {
                settle(null, true);
            }
        }

        // A command nobody waits for.
        private void post(Action command)
        {
            if (disposed == 0)
                admit(command);
        }

        // The droppable path: fire-and-forget commands are the flood vector.
        // The host warns about a refusal.
        private bool admit(Action command)
        {
            try
            {
                return InGameHost.TryPost(view, command);
            }
            catch (Exception ex)
            {
                callFailed(ex);
            }
            return false;
        }

        // The path that is never refused: answers, disposal, and what would
        // leave the player stuck if it were lost.
        private void owe(Action command)
        {
            try
            {
                InGameHost.Post(command);
            }
            catch (Exception ex)
            {
                callFailed(ex);
            }
        }

        private static int callFrame()
        {
            try
            {
                return InGameHost.IsMainThread ? Time.frameCount : InGameHost.Frame;
            }
            catch
            {
                // No frame matches this one (the view starts from -1), so the
                // call is not taken for a repeat of the press that closed the
                // overlay.
                return int.MinValue;
            }
        }

        private bool mayTouchPicture()
        {
            try
            {
                if (InGameHost.IsMainThread)
                    return true;
                // Before the first frame the main thread is not known yet and
                // there is no picture either, so there is nothing to report.
                if (InGameHost.Frame > 0)
                {
                    warnOnce(ref offThreadWarned, "Texture or CreateMaterial of the in-game overlay '" + title
                        + "' was used off the game's main thread and answered null; use them on the main thread only.");
                }
            }
            catch (Exception ex)
            {
                callFailed(ex);
            }
            return false;
        }

        private void pictureFailed(Exception error)
        {
            warnOnce(ref pictureFailedWarned, "the picture of the in-game overlay '" + title + "' could not be read ("
                + error.GetType().Name + ": " + error.Message + "), so the answer is null.");
        }

        private void callFailed(Exception error)
        {
            warnOnce(ref callFailedWarned, "a call on the in-game overlay '" + title + "' failed inside the library ("
                + error.GetType().Name + ": " + error.Message + ") and had no effect.");
        }

        // The first of a kind is a warning; repeats go to the diagnostic log,
        // because a handler can throw once per message.
        private static void warnOnce(ref int warned, string message)
        {
            if (Interlocked.Exchange(ref warned, 1) == 0)
            {
                warn(message);
                return;
            }
            try
            {
                OverlayHost.LogDiagnostic(message);
            }
            catch
            {
                // A broken log must not reach the consumer.
            }
        }

        private static void warn(string message)
        {
            try
            {
                OverlayHost.LogWarning?.Invoke(message);
            }
            catch
            {
                // A broken log must not reach the consumer.
            }
        }
    }
}
