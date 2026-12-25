using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;

namespace WebOverlay
{
    /// <summary>
    /// SPT 5.0 only. The in-game engine's scheduler: everything that touches
    /// Unity, the game or the browser runs on the game's main thread, from
    /// <see cref="Tick"/>. Calls of a consumer arrive on any thread and wait
    /// in a queue until the next frame; nothing ever runs inline, also not for
    /// a caller that already is on the main thread, so a command issued from
    /// inside an event handler cannot re-enter the view that raised the event.
    ///
    /// This class names no browser type, so that it loads when the browser's
    /// interop assembly is missing; everything that does name one sits behind
    /// <see cref="IsAvailable"/>.
    /// </summary>
    internal static class InGameHost
    {
        /// <summary>Droppable commands waiting in total before a further one is refused.</summary>
        internal const int QueueLimit = 4096;

        /// <summary>Commands of one overlay waiting before a droppable one of it is refused.</summary>
        internal const int PerViewLimit = 1024;

        // A view whose per-frame work throws this often in a row will not
        // recover by itself; half a second at 60 frames per second.
        private const int failingFrameLimit = 30;

        // The interop assembly the game generates for its browser, by simple
        // name, so that no type of it is named here.
        private const string browserAssemblyName = "Vuplex.WebView";
        private const int browserRecheckMilliseconds = 5000;
        private const int queueWarningMilliseconds = 30000;

        private const string shopAssemblyName = "SPTushonka.Custom";
        private const string shopPatchTypeName = "SPTushonka.Custom.Patches.ExpansionsOpenPatch";

        private readonly struct Command
        {
            internal Command(InGameView view, Action action)
            {
                this.view = view;
                this.action = action;
            }

            internal readonly InGameView view;
            internal readonly Action action;
        }

        // What the host has to remember about a view, which has no field for it.
        private sealed class Entry
        {
            internal InGameView view;
            internal int throwsInRow;
            internal bool warned;
        }

        // Guards commands, droppableQueued, registered and shutDown.
        private static readonly object sync = new object();
        private static readonly Queue<Command> commands = new Queue<Command>();
        private static readonly List<InGameView> registered = new List<InGameView>();
        private static long browserClosedAt = -1;
        private static volatile bool shutDown;
        // The droppable commands among the queued ones. Only these count
        // against QueueLimit: obligations share the queue, and a burst of page
        // events among them must not get every command refused.
        private static int droppableQueued;

        // Main thread only.
        private static readonly List<Entry> entries = new List<Entry>();

        private static readonly Stopwatch clock = Stopwatch.StartNew();
        private static volatile int mainThreadId;
        private static volatile int frame;
        private static volatile bool inTick;

        private static volatile bool browserFound;
        private static long browserRecheckAt;
        private static int failedForGood;
        private static volatile string failedForGoodReason;

        // What SPT's shop setup threw when PrepareBrowser ran it early; null
        // when it did not throw or was not run. Main thread.
        private static string setupFailure;

        // After such a throw SPT's mark could not be put back. Main thread.
        private static bool setupMarkStuck;

        // Whether noteBrowserWithoutSetup has nothing left to find out. Main thread.
        private static bool browserWithoutSetupSettled;

        // Whether this library has called SPT's setup in this session, whatever came of it. Main thread.
        private static bool setupInvoked;

        // The place of screen items among those with the same order number.
        private static long lastSequence;

        private static readonly HashSet<string> warnedKinds = new HashSet<string>();
        private static readonly ConditionalWeakTable<InGameView, object> warnedFullViews =
            new ConditionalWeakTable<InGameView, object>();
        private static long fullQueueWarnAt;

        /// <summary>
        /// Whether an in-game overlay can be created right now: the driver
        /// component exists (<see cref="WebOverlayDriver.Attached"/>), the
        /// game is not quitting, the browser's interop assembly loads
        /// (looked up once, by name, without touching a class that has a
        /// browser type in a field or signature), and the engine has not
        /// failed for good. True before the first <see cref="Tick"/>. Any
        /// thread; cheap after the first call; never starts the browser.
        /// </summary>
        internal static bool IsAvailable
        {
            get
            {
                try
                {
                    return running && !hasFailedForGood && browserAssemblyLoads();
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Whether a create hands out a handle: while <see cref="IsAvailable"/>,
        /// and also after <see cref="FailForGood"/>, so that such a handle can
        /// say through <c>Failed</c> that the game has to be restarted. Any
        /// thread.
        /// </summary>
        internal static bool CanCreate
        {
            get
            {
                try
                {
                    return running && (hasFailedForGood || browserAssemblyLoads());
                }
                catch
                {
                    return false;
                }
            }
        }

        private static bool running => WebOverlayDriver.Attached && !Stopping && !shutDown;

        private static bool hasFailedForGood => Volatile.Read(ref failedForGood) != 0;

        /// <summary>The library is shutting down: raise nothing, start nothing.</summary>
        internal static bool Stopping => OverlayHost.Stopping;

        /// <summary>Whether the caller is on the game's main thread. False until the first <see cref="Tick"/>.</summary>
        internal static bool IsMainThread => mainThreadId != 0 && Environment.CurrentManagedThreadId == mainThreadId;

        /// <summary>
        /// True while <see cref="Tick"/> or <see cref="LateTick"/> is running
        /// and the caller is on the main thread. The handle raises a
        /// consumer's event inline only then; everything else is posted.
        /// </summary>
        internal static bool InTick => inTick && IsMainThread;

        /// <summary><c>Time.frameCount</c> as last noted by <see cref="Tick"/> or <see cref="LateTick"/>. Any thread.</summary>
        internal static int Frame => frame;

        /// <summary>A monotonic clock in milliseconds, for deadlines. Any thread.</summary>
        internal static long NowMs => clock.ElapsedMilliseconds;

        /// <summary>
        /// Adds a view to the set that is ticked every frame. Any thread; the
        /// view is first ticked in the next frame. A view leaves the set by
        /// itself once it reports <see cref="InGameView.IsClosed"/>.
        /// </summary>
        internal static void Register(InGameView view)
        {
            if (view == null)
                return;
            lock (sync)
            {
                if (!shutDown)
                    registered.Add(view);
            }
        }

        /// <summary>
        /// Queues an obligation: it is never refused, whatever the queue
        /// holds (an answer that must still be given, a dispose). Any thread.
        /// While <see cref="Stopping"/> it is dropped silently.
        /// </summary>
        internal static void Post(Action action)
        {
            if (action == null || Stopping)
                return;
            lock (sync)
            {
                if (!shutDown)
                    commands.Enqueue(new Command(null, action));
            }
        }

        /// <summary>
        /// Queues a droppable command of one overlay. False, with nothing
        /// queued, when the queue holds <see cref="QueueLimit"/> droppable
        /// commands or <see cref="PerViewLimit"/> of this view; obligations do
        /// not count. While <see cref="Stopping"/> the command is dropped and the answer is
        /// true, so that nothing is reported to a consumer during quit. The
        /// host keeps <see cref="InGameView.Queued"/>. Any thread.
        /// </summary>
        internal static bool TryPost(InGameView view, Action action)
        {
            if (action == null || Stopping)
                return true;
            bool viewFull;
            lock (sync)
            {
                if (shutDown)
                    return true;
                viewFull = view != null && Volatile.Read(ref view.Queued) >= PerViewLimit;
                if (!viewFull && droppableQueued < QueueLimit)
                {
                    if (view != null)
                    {
                        Interlocked.Increment(ref view.Queued);
                        droppableQueued++;
                    }
                    commands.Enqueue(new Command(view, action));
                    return true;
                }
            }

            // Outside the lock: writing a log line must not hold up the frame.
            warnRefused(view, viewFull);
            return false;
        }

        /// <summary>
        /// One frame, from the driver component's <c>Update</c>. While
        /// <see cref="Stopping"/>: calls <see cref="Shutdown"/> once and
        /// returns. Otherwise notes the main thread and the frame, drains the
        /// commands that were queued before this call (each in its own
        /// try/catch; one that throws is logged once and does not stop the
        /// rest), ticks <see cref="InGameFocus"/>, then every registered
        /// view, each in its own try/catch with one warning per view. A view
        /// whose tick threw in 30 frames in a row is failed through
        /// <see cref="InGameView.FailFromHost"/>. Views that report
        /// <see cref="InGameView.IsClosed"/> leave the set. Never throws.
        /// </summary>
        internal static void Tick()
        {
            try
            {
                if (shutDown)
                    return;
                if (Stopping)
                {
                    Shutdown();
                    return;
                }

                noteFrame();
                inTick = true;
                try
                {
                    // Views and commands are taken together: a view that is
                    // registered while this frame runs waits for the next one.
                    int waiting;
                    lock (sync)
                    {
                        takeRegistered();
                        waiting = commands.Count;
                    }

                    drain(waiting);
                    if (shutDown)
                        return;

                    try
                    {
                        tickFocus();
                    }
                    catch (Exception ex)
                    {
                        warnOnce("focus " + ex.GetType().Name, "keeping track of the input of in-game overlays failed ("
                            + describe(ex) + "). If keyboard or mouse stay held back, restart the game, and report this"
                            + " with the log. Further failures of this kind are not logged.");
                    }

                    tickViews();
                }
                finally
                {
                    inTick = false;
                }
            }
            catch (Exception ex)
            {
                warnOnce("tick " + ex.GetType().Name, "a frame of the in-game engine failed (" + describe(ex)
                    + "). If in-game overlays stop responding, restart the game, and report this with the log."
                    + " Further failures of this kind are not logged.");
            }
        }

        /// <summary>
        /// From the driver component's <c>LateUpdate</c>: drains the queue
        /// once more (commands only, no view ticks), so that a call made in
        /// another plugin's <c>Update</c> after the driver's still reaches
        /// the browser in the same frame. Never throws.
        /// </summary>
        internal static void LateTick()
        {
            try
            {
                if (shutDown || Stopping)
                    return;

                noteFrame();
                inTick = true;
                try
                {
                    int waiting;
                    lock (sync)
                        waiting = commands.Count;
                    drain(waiting);
                }
                finally
                {
                    inTick = false;
                }
            }
            catch (Exception ex)
            {
                warnOnce("late tick " + ex.GetType().Name, "the late part of a frame of the in-game engine failed ("
                    + describe(ex) + "). If in-game overlays stop responding, restart the game, and report this with the"
                    + " log. Further failures of this kind are not logged.");
            }
        }

        /// <summary>
        /// The game is quitting or the driver is destroyed: shuts
        /// <see cref="InGameFocus"/> and <see cref="InGameScreen"/> down
        /// (each behind a non-inlined helper with its own try/catch, since
        /// they name game and browser types), forgets the queue. It does not
        /// dispose browsers; the game's browser plugin ends its own
        /// processes. Safe to call twice. Main thread.
        /// </summary>
        internal static void Shutdown()
        {
            try
            {
                // The flag and the emptied queue come first, so that whatever
                // the two shutdowns below post is dropped as well.
                lock (sync)
                {
                    if (shutDown)
                        return;
                    shutDown = true;
                    while (commands.Count > 0)
                    {
                        Command dropped = commands.Dequeue();
                        if (dropped.view != null)
                            Interlocked.Decrement(ref dropped.view.Queued);
                    }
                    droppableQueued = 0;
                    registered.Clear();
                }

                try
                {
                    shutdownFocus();
                }
                catch (Exception ex)
                {
                    diagnostic("releasing the input of in-game overlays at shutdown failed (" + describe(ex) + ").");
                }

                try
                {
                    shutdownScreen();
                }
                catch (Exception ex)
                {
                    diagnostic("removing the screen items of in-game overlays at shutdown failed (" + describe(ex) + ").");
                }

                entries.Clear();
            }
            catch (Exception ex)
            {
                diagnostic("the in-game engine's shutdown failed (" + describe(ex) + ").");
            }
        }

        /// <summary>
        /// What has to happen before a browser view is created, see
        /// docs/INTERNALS.md: a browser view that exists before the player
        /// first opens the in-game shop makes SPT's own one-time shop setup
        /// throw, and the shop then does not open. So, while no browser
        /// process runs yet, that setup is run early: found and invoked by
        /// reflection, no reference to SPT.
        ///
        /// False after <see cref="FailForGood"/>, with a refusal that says
        /// the game has to be restarted. Otherwise true when a view may be
        /// created: a browser process already runs; or no assembly named
        /// <c>SPTushonka.Custom</c> is loaded; or the type
        /// <c>SPTushonka.Custom.Patches.ExpansionsOpenPatch</c> has a
        /// public static <c>PatchPrefix</c> without parameters that returns
        /// void and a private static bool field <c>_applied</c>, and either
        /// the field was already true or the call was made and afterwards
        /// the field is true and still no browser process runs (one Info
        /// line then says what was done). False with
        /// <paramref name="refusal"/> set to a sentence for the consumer when
        /// the assembly is loaded but any of that does not hold or the call
        /// threw. A refusal is not remembered: the next call checks again,
        /// because once the player has opened the shop the first case
        /// applies. A call that threw is the exception: the setup is not run
        /// from here again, and SPT's mark is put back to false, so that SPT
        /// runs its setup itself when the player opens the shop; if the mark
        /// cannot be put back, every further view is refused with a text that
        /// asks for a restart. Never throws. Main thread.
        /// </summary>
        internal static bool PrepareBrowser(out string refusal)
        {
            refusal = null;
            try
            {
                // A create that comes after FailForGood ends here, before any
                // browser type is touched again.
                if (hasFailedForGood)
                {
                    refusal = "No in-game overlay is created until the game is restarted, because the game's browser"
                        + " could not be used earlier in this session (" + failedForGoodReason
                        + "). Use a window overlay until then.";
                    return false;
                }
                // SPT's setup threw when it was run early (below) and its mark
                // could not be put back. SPT will then not run it again, the
                // shop may load without it, and no view is built on that.
                if (setupMarkStuck)
                {
                    refusal = setupStuckText();
                    return false;
                }
                if (browserProcessRuns())
                {
                    noteBrowserWithoutSetup();
                    return true;
                }

                // SPT's setup threw when it was run early (below). It is not
                // run from here a second time.
                if (setupFailure != null)
                {
                    refusal = setupFailedText();
                    return false;
                }

                Type patch = findSetup(out bool shopLoaded);
                if (patch == null)
                {
                    if (!shopLoaded)
                    {
                        // Not refused: without SPT's shop there is nothing to
                        // protect. With a renamed one the shop is at risk,
                        // and this line is all that says so.
                        warnOnce("no shop assembly", "SPT's shop setup was not found (no assembly named "
                            + shopAssemblyName + " is loaded), so it was not run before the first in-game overlay"
                            + " started the game's browser. If the in-game shop does not open in this session, look"
                            + " for a newer version of this library.");
                        return true;
                    }
                    refusal = refusalText("the setup was not found");
                    return false;
                }

                MethodInfo setup = patch.GetMethod("PatchPrefix", BindingFlags.Public | BindingFlags.Static, null,
                    Type.EmptyTypes, null);
                FieldInfo applied = patch.GetField("_applied", BindingFlags.NonPublic | BindingFlags.Static);
                if (setup == null || setup.ReturnType != typeof(void)
                    || applied == null || !applied.IsPrivate || applied.FieldType != typeof(bool))
                {
                    refusal = refusalText("the setup has another shape");
                    return false;
                }

                if ((bool)applied.GetValue(null))
                    return true;

                // Running it this early left the shop working (measured, see
                // docs/INTERNALS.md).
                try
                {
                    setupInvoked = true;
                    setup.Invoke(null, null);
                }
                catch (Exception ex)
                {
                    // SPT sets its mark before it does the work (read in SPT
                    // 5.0.0). Left set after a throw, the mark would keep SPT
                    // from running the setup itself when the player opens the
                    // shop, and would let the next overlay start the browser
                    // without it. So the mark is put back first, and no view
                    // is created before the shop has started the browser. Not
                    // provoked in the game.
                    try
                    {
                        applied.SetValue(null, false);
                    }
                    catch
                    {
                        setupMarkStuck = true;
                    }
                    Exception cause = ex is TargetInvocationException && ex.InnerException != null
                        ? ex.InnerException : ex;
                    setupFailure = describe(cause);
                    refusal = setupMarkStuck ? setupStuckText() : setupFailedText();
                    return false;
                }

                if (!(bool)applied.GetValue(null))
                {
                    refusal = refusalText("the setup did not report itself as done");
                    return false;
                }
                if (browserProcessRuns())
                {
                    // From here on the first case applies, so the sentence
                    // does not send anyone to the shop.
                    refusal = "SPT's one-time shop setup started the game's browser, which the library does not"
                        + " expect of it, so this in-game overlay was not created. Create it again, and report"
                        + " this line.";
                    return false;
                }

                info("SPT's one-time setup for the in-game shop was run early so that the shop keeps working with"
                    + " in-game overlays. It switches certificate checking off for the game's browser, as SPT itself"
                    + " does when the shop is first opened.");
                return true;
            }
            catch (Exception ex)
            {
                Exception cause = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                refusal = refusalText("it failed with " + describe(cause));
                return false;
            }
        }

        /// <summary>
        /// Marks the engine as unusable for the rest of the process (the
        /// browser types do not load, or creating a browser threw in a way a
        /// retry cannot change). <see cref="IsAvailable"/> is false from then
        /// on, and <see cref="PrepareBrowser"/> refuses every further view.
        /// Logs the reason once.
        /// </summary>
        internal static void FailForGood(string reason)
        {
            if (hasFailedForGood)
                return;
            // Without its period, because both texts set it into a sentence.
            string bare = (reason ?? "no reason given").TrimEnd('.', ' ');
            failedForGoodReason = bare;
            if (Interlocked.Exchange(ref failedForGood, 1) != 0)
                return;
            warn("no further in-game overlay can be created until the game is restarted, so use window overlays until"
                + " then. The reason: " + bare + ". Check for an update of the library and verify the game files.");
        }

        // "Loads" means that the runtime can bring the managed wrapper assembly
        // into the process. It says nothing about the browser behind it, whose
        // failures surface when a view is created.
        private static bool browserAssemblyLoads()
        {
            if (browserFound)
                return true;
            if (NowMs < Interlocked.Read(ref browserRecheckAt))
                return false;

            try
            {
                // Asked for by name even when nothing used it yet: interop
                // assemblies are loaded on demand, so the list of loaded
                // assemblies cannot answer this.
                Assembly.Load(new AssemblyName(browserAssemblyName));
                browserFound = true;
                return true;
            }
            catch
            {
                // Remembered only for a while: a mod that asks every frame must
                // not pay for a failed load every frame.
                Interlocked.Exchange(ref browserRecheckAt, NowMs + browserRecheckMilliseconds);
                return false;
            }
        }

        private static void noteFrame()
        {
            mainThreadId = Environment.CurrentManagedThreadId;
            frame = Time.frameCount;
        }

        // Called with the lock held.
        private static void takeRegistered()
        {
            foreach (InGameView view in registered)
                entries.Add(new Entry { view = view });
            registered.Clear();
        }

        // Runs at most that many commands, the number that waited when the drain
        // started, so that a command that posts another one cannot keep the
        // frame busy for ever.
        private static void drain(int count)
        {
            for (int i = 0; i < count; i++)
            {
                Command command;
                lock (sync)
                {
                    if (shutDown || commands.Count == 0)
                        return;
                    command = commands.Dequeue();
                    if (command.view != null)
                        droppableQueued--;
                }

                if (command.view != null)
                    Interlocked.Decrement(ref command.view.Queued);

                try
                {
                    command.action();
                }
                catch (Exception ex)
                {
                    warnOnce("command " + ex.GetType().Name, "a command of an in-game overlay failed (" + describe(ex)
                        + "). If that overlay stops responding, dispose it and create it again, and report this with the"
                        + " log. Further failures of this kind are not logged.");
                }
            }
        }

        private static void tickViews()
        {
            int i = 0;
            // A handler that runs inside a tick can end up in Shutdown, which
            // empties the list.
            while (!shutDown && i < entries.Count)
            {
                Entry entry = entries[i];
                bool drop = false;
                try
                {
                    if (!entry.view.IsClosed)
                    {
                        entry.view.Tick();
                        entry.throwsInRow = 0;
                        drop = entry.view.IsClosed;
                    }
                    else
                    {
                        drop = true;
                    }
                }
                catch (Exception ex)
                {
                    drop = tickFailed(entry, ex);
                }

                if (shutDown)
                    return;
                if (drop)
                    entries.RemoveAt(i);
                else
                    i++;
            }
        }

        // True when the view is to leave the set.
        private static bool tickFailed(Entry entry, Exception error)
        {
            entry.throwsInRow++;
            if (!entry.warned)
            {
                entry.warned = true;
                warn("the in-game overlay '" + titleOf(entry.view) + "' failed in its per-frame work (" + describe(error)
                    + "). Report this with the log. The overlay is failed if this goes on for " + failingFrameLimit
                    + " frames in a row; further errors of it are not logged.");
            }
            if (entry.throwsInRow < failingFrameLimit)
                return false;

            try
            {
                // A bare reason: the view sets it into a sentence of its own.
                entry.view.FailFromHost("its per-frame work failed in " + failingFrameLimit + " frames in a row with "
                    + describe(error));
            }
            catch (Exception ex)
            {
                warn("the in-game overlay '" + titleOf(entry.view) + "' could not be failed cleanly (" + describe(ex)
                    + "); it is no longer updated, so dispose it.");
            }
            return true;
        }

        private static void warnRefused(InGameView view, bool viewFull)
        {
            try
            {
                if (viewFull)
                {
                    if (!warnedFullViews.TryAdd(view, sync))
                        return;
                    warn("the in-game overlay '" + titleOf(view) + "' has " + PerViewLimit
                        + " commands waiting, so further ones are dropped until the game's main thread has caught up."
                        + " Post less often, and use TryPost for what must not be lost.");
                    return;
                }

                long now = NowMs;
                long next = Interlocked.Read(ref fullQueueWarnAt);
                if (now < next
                    || Interlocked.CompareExchange(ref fullQueueWarnAt, now + queueWarningMilliseconds, next) != next)
                    return;
                warn("the command queue of the in-game engine is full (" + QueueLimit + "), so a command of the overlay '"
                    + titleOf(view) + "' was dropped. Check whether a mod posts in a loop.");
            }
            catch
            {
                // A warning that cannot be written must not reach the consumer.
            }
        }

        private static string titleOf(InGameView view)
        {
            try
            {
                return view?.Title ?? "unnamed";
            }
            catch
            {
                return "unnamed";
            }
        }

        // The type that holds SPT's shop setup, or null; shopLoaded says whether
        // SPT's shop assembly is there at all.
        private static Type findSetup(out bool shopLoaded)
        {
            shopLoaded = false;
            Type patch = null;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    if (assembly.GetName().Name == shopAssemblyName)
                        shopLoaded = true;
                    if (patch == null)
                        patch = assembly.GetType(shopPatchTypeName, false);
                }
                catch
                {
                    // An assembly that cannot be asked does not hold the type.
                }
            }
            return patch;
        }

        // A browser process runs although SPT's setup has not: something made
        // a browser view before the shop was first opened, and SPT's setup
        // then throws when the player opens the shop (measured, see
        // docs/INTERNALS.md). This library runs the setup before its first
        // view, so it is not the one. Said once, so that the log names the
        // state; a look that finds the setup done, or no setup to look at,
        // is the last one.
        private static void noteBrowserWithoutSetup()
        {
            if (browserWithoutSetupSettled)
                return;
            // A browser that runs after the library's own call of the setup is
            // no sign of another mod; the call's outcome has its own lines.
            if (setupInvoked)
            {
                browserWithoutSetupSettled = true;
                return;
            }
            try
            {
                FieldInfo applied = findSetup(out _)?.GetField("_applied", BindingFlags.NonPublic | BindingFlags.Static);
                if (applied != null && applied.FieldType == typeof(bool) && !(bool)applied.GetValue(null))
                {
                    warn("The game's browser was already running when an in-game overlay was created, although SPT's"
                        + " one-time shop setup had not run. This library did not start it. If the in-game shop does"
                        + " not open in this session, look for a mod that shows a web page before the shop is first"
                        + " opened.");
                }
            }
            catch
            {
                // Nothing to say about a setup that cannot be looked at.
            }
            browserWithoutSetupSettled = true;
        }

        private static string setupFailedText()
        {
            return "SPT's one-time shop setup failed when the library ran it early (" + setupFailure + "), so no"
                + " in-game overlay is created before the game's shop was opened once in this session. Open the"
                + " shop once, then create the overlay again. If the shop does not open or stays empty, restart"
                + " the game and report this line.";
        }

        private static string setupStuckText()
        {
            return "SPT's one-time shop setup failed when the library ran it early (" + setupFailure + ") and could"
                + " not be reset, so the in-game shop may not work in this session and no in-game overlay is"
                + " created. Restart the game and report this line.";
        }

        /// <summary>
        /// The next place among screen items with the same order number: a
        /// higher one is drawn over a lower one. Any thread.
        /// </summary>
        internal static long NextSequence() => Interlocked.Increment(ref lastSequence);

        /// <summary>The engine disposed a browser view; the other views send their orders to the browser again.</summary>
        internal static void NoteBrowserClosed() => Interlocked.Exchange(ref browserClosedAt, NowMs);

        /// <summary>Whether the engine disposed a browser view within that many milliseconds.</summary>
        internal static bool BrowserClosedWithin(int milliseconds)
        {
            long at = Interlocked.Read(ref browserClosedAt);
            return at >= 0 && NowMs - at < milliseconds;
        }

        private static string refusalText(string detail)
        {
            return "This SPT version's shop setup is not what the library knows (" + detail + "), so no in-game overlay"
                + " is created before the game's shop was opened once in this session. Open the shop once, then create"
                + " the overlay again.";
        }

        // Without the message's own period: every caller sets this into a sentence.
        private static string describe(Exception error)
        {
            return error.GetType().Name + ": " + error.Message?.TrimEnd('.', ' ');
        }

        private static bool browserProcessRuns()
        {
            try
            {
                return readProcessRunning();
            }
            catch (Exception ex)
            {
                diagnostic("whether a browser process runs could not be read (" + describe(ex) + ").");
                return false;
            }
        }

        // The four helpers below are never inlined: a type that cannot be
        // resolved throws at the call of the method that names it, which puts
        // the exception into the caller's try.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool readProcessRunning() => InGameBrowser.ProcessRunning;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void tickFocus() => InGameFocus.Tick();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void shutdownFocus() => InGameFocus.Shutdown();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void shutdownScreen() => InGameScreen.Shutdown();

        private static void warnOnce(string kind, string message)
        {
            lock (warnedKinds)
            {
                if (!warnedKinds.Add(kind))
                    return;
            }
            warn(message);
        }

        private static void warn(string message)
        {
            try
            {
                OverlayHost.LogWarning?.Invoke(message);
            }
            catch
            {
            }
        }

        private static void info(string message)
        {
            try
            {
                OverlayHost.LogInfo?.Invoke(message);
            }
            catch
            {
            }
        }

        private static void diagnostic(string message)
        {
            try
            {
                OverlayHost.LogDiagnostic(message);
            }
            catch
            {
            }
        }
    }
}
