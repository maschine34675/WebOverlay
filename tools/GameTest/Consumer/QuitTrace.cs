using BepInEx.Logging;
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using UnityEngine;
using WebOverlay;

namespace WebOverlay.GameTest
{
    /// <summary>
    /// The quit instrumentation: one log line per quit event with the frame,
    /// the time since the plugin woke up, the thread and whether the library
    /// says it is stopping, and a flush of every BepInEx log listener after it,
    /// because the disk log is flushed on a timer and the last lines of a
    /// process are the ones the timer never reaches.
    /// </summary>
    internal static class QuitTrace
    {
        private static readonly Stopwatch clock = new Stopwatch();
        private static ManualLogSource log;
        private static int flusherStarted;
        private static bool stoppingLooked;
        private static PropertyInfo stoppingProperty;
        private static FieldInfo stoppingField;

        internal static void Init(ManualLogSource source)
        {
            log = source;
            if (!clock.IsRunning)
                clock.Start();
        }

        /// <summary>Milliseconds since Init, for lines that are not quit events.</summary>
        internal static long ElapsedMilliseconds => clock.ElapsedMilliseconds;

        /// <summary>
        /// WebOverlay.OverlayHost.Stopping (internal static) by reflection:
        /// "True", "False", or "unknown" when this library has no such member.
        /// </summary>
        internal static string LibraryStopping()
        {
            try
            {
                if (!stoppingLooked)
                {
                    stoppingLooked = true;
                    const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    Type host = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost", false);
                    stoppingProperty = host?.GetProperty("Stopping", all);
                    if (stoppingProperty == null)
                        stoppingField = host?.GetField("stopping", all);
                }

                object value = stoppingProperty != null ? stoppingProperty.GetValue(null, null)
                    : stoppingField?.GetValue(null);
                return value is bool b ? (b ? "True" : "False") : "unknown";
            }
            catch
            {
                return "unknown";
            }
        }

        /// <summary>The shared tail of every quit-order line.</summary>
        internal static string Describe()
        {
            int frame;
            try
            {
                frame = Time.frameCount;
            }
            catch
            {
                frame = -1;
            }
            return "; frame=" + frame
                + "; t=" + clock.ElapsedMilliseconds
                + "; thread=" + Thread.CurrentThread.ManagedThreadId
                + "; library stopping=" + LibraryStopping();
        }

        /// <summary>
        /// Logs "quit order: &lt;name&gt;" plus the tail and flushes. Nothing escapes:
        /// a throwing Application.quitting handler would skip the handlers of
        /// every other mod after it.
        /// </summary>
        internal static void Line(string prefix, string eventName)
        {
            try
            {
                StartFlusher();
                log?.LogInfo(prefix + eventName + Describe());
            }
            catch
            {
            }
            FlushNow();
        }

        /// <summary>An ordinary Info line during the quit, flushed at once.</summary>
        internal static void Info(string message)
        {
            try
            {
                log?.LogInfo(message);
            }
            catch
            {
            }
            FlushNow();
        }

        /// <summary>
        /// From the first quit event on: flushes every 15 ms until the process
        /// ends, so that lines the library writes from its own thread reach the
        /// disk as well. A background thread cannot hold the process up, and it
        /// swallows everything.
        /// </summary>
        internal static void StartFlusher()
        {
            if (Interlocked.Exchange(ref flusherStarted, 1) != 0)
                return;
            try
            {
                var thread = new Thread(() =>
                {
                    while (true)
                    {
                        try
                        {
                            FlushNow();
                        }
                        catch
                        {
                        }
                        try
                        {
                            Thread.Sleep(15);
                        }
                        catch
                        {
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = "GameTest log flusher"
                };
                thread.Start();
            }
            catch
            {
            }
        }

        /// <summary>
        /// Flushes what can be flushed: the disk listener's writer (a public
        /// LogWriter property), any other listener that offers a LogWriter or a
        /// public parameterless Flush, and nothing else.
        /// </summary>
        internal static void FlushNow()
        {
            try
            {
                foreach (ILogListener listener in BepInEx.Logging.Logger.Listeners)
                {
                    try
                    {
                        TextWriter writer = (listener as DiskLogListener)?.LogWriter;
                        if (writer == null)
                            writer = listener.GetType().GetProperty("LogWriter")?.GetValue(listener, null) as TextWriter;
                        if (writer != null)
                            writer.Flush();
                        else
                            listener.GetType().GetMethod("Flush", Type.EmptyTypes)?.Invoke(listener, null);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }
    }
}
