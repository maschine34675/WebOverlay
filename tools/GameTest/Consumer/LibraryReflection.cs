using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using WebOverlay;

namespace WebOverlay.GameTest
{
    /// <summary>
    /// Everything this plugin reads from the library that is not in the 1.13.0
    /// public surface. Reflection only, and every member may be missing: the
    /// same DLL has to run against 1.13.0 and against newer builds.
    /// </summary>
    internal static class LibraryReflection
    {
        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        /// <summary>The loaded library's assembly version and, if readable, its product version.</summary>
        internal static string LibraryVersion()
        {
            try
            {
                Assembly assembly = typeof(WebOverlays).Assembly;
                string text = assembly.GetName().Version.ToString();
                try
                {
                    string product = FileVersionInfo.GetVersionInfo(assembly.Location).ProductVersion;
                    if (!string.IsNullOrEmpty(product))
                        text += " (product " + product + ")";
                }
                catch
                {
                }
                return text;
            }
            catch
            {
                return "unknown";
            }
        }

        /// <summary>
        /// Which file an assembly was loaded from: name, size, SHA-256 and time of
        /// the last write. Builds of the library that carry the same version
        /// number can only be told apart in a log by this.
        /// </summary>
        internal static string FileIdentity(Assembly assembly)
        {
            try
            {
                string path = assembly.Location;
                if (string.IsNullOrEmpty(path))
                    return "no file (loaded from memory)";
                var info = new System.IO.FileInfo(path);
                string hash;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var stream = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                    hash = string.Concat(sha.ComputeHash(stream).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
                return info.Name + ", " + info.Length.ToString(CultureInfo.InvariantCulture) + " bytes, sha256 " + hash
                    + ", written " + info.LastWriteTimeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                return "unreadable (" + ex.GetType().Name + ")";
            }
        }

        /// <summary>OverlayOptions.RecoverStuckCursor, when the loaded library has it.</summary>
        internal static PropertyInfo RecoverOption() => typeof(OverlayOptions).GetProperty("RecoverStuckCursor");

#if SPT50
        /// <summary>The window the library took for the game's, in hex; "unknown" when it cannot be read.</summary>
        internal static string GameWindow()
        {
            try
            {
                Type host = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost", false);
                object value = host?.GetProperty("GameWindow", Static)?.GetValue(null, null);
                return value is IntPtr window ? window.ToString("X") : "unknown";
            }
            catch (Exception ex)
            {
                return "unreadable (" + ex.GetType().Name + ")";
            }
        }

        /// <summary>GameCursorBridge.Available: "True", "False", or "unknown" when it cannot be read.</summary>
        internal static string CursorBridgeAvailable()
        {
            try
            {
                Type bridge = typeof(WebOverlays).Assembly.GetType("WebOverlay.GameCursorBridge", false);
                object value = bridge?.GetProperty("Available", Static)?.GetValue(null, null);
                return value is bool available ? available.ToString() : "unknown";
            }
            catch (Exception ex)
            {
                return "unreadable (" + ex.GetType().Name + ")";
            }
        }
#endif

        /// <summary>
        /// Hands an action to the library's own thread through its internal
        /// OverlayHost.Post(Action). Null when it was handed over, else why not.
        /// The thread exists once the first overlay was created, and the
        /// library takes nothing once it is stopping.
        /// </summary>
        internal static string PostToOverlayThread(Action action)
        {
            try
            {
                Type host = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost", false);
                MethodInfo post = host?.GetMethod("Post", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(Action) }, null);
                if (post == null)
                    return "this library has no OverlayHost.Post(Action)";
                post.Invoke(null, new object[] { action });
                return null;
            }
            catch (Exception ex)
            {
                return ex.GetType().Name + ": " + ex.Message;
            }
        }

        /// <summary>
        /// Sets OverlayOptions.RecoverStuckCursor on <paramref name="options"/>
        /// and returns a sentence for the log: whether the option exists in the
        /// loaded library and which value went in.
        /// </summary>
        internal static string ApplyRecover(OverlayOptions options, bool wanted)
        {
            PropertyInfo option = RecoverOption();
            if (option == null)
                return "OverlayOptions.RecoverStuckCursor exists in the loaded library: no (nothing applied; wanted "
                    + wanted + ")";
            try
            {
                option.SetValue(options, wanted, null);
                return "OverlayOptions.RecoverStuckCursor exists in the loaded library: yes; applied "
                    + option.GetValue(options, null);
            }
            catch (Exception ex)
            {
                return "OverlayOptions.RecoverStuckCursor exists in the loaded library: yes, but setting it failed ("
                    + ex.GetType().Name + ": " + ex.Message + ")";
            }
        }

        /// <summary>
        /// The library's own cursor counters for one overlay. The public handle
        /// is an internal class with a private "window" field; the window object
        /// holds int counters named cursor* and stuck* (always counted in the
        /// build the probe was written against, absent in 1.13.0), a private
        /// "options" copy and "pointerOver". The host has two refusal counters.
        /// Whatever is missing is left out.
        /// </summary>
        internal static string Counters(IWebOverlay handle)
        {
            var parts = new List<string>();
            try
            {
                object window = handle?.GetType().GetField("window", Instance)?.GetValue(handle);
                if (window == null)
                {
                    parts.Add("window object not reachable from the handle");
                }
                else
                {
                    Type type = window.GetType();
                    var counters = new List<KeyValuePair<string, string>>();
                    foreach (FieldInfo field in type.GetFields(Instance))
                    {
                        bool wanted = field.Name.StartsWith("cursor", StringComparison.Ordinal)
                            || field.Name.StartsWith("stuck", StringComparison.Ordinal);
                        if (!wanted || (field.FieldType != typeof(int) && field.FieldType != typeof(long)))
                            continue;
                        counters.Add(new KeyValuePair<string, string>(field.Name,
                            Convert.ToString(field.GetValue(window), CultureInfo.InvariantCulture)));
                    }

                    foreach (var pair in counters.OrderBy(p => p.Key, StringComparer.Ordinal))
                        parts.Add(pair.Key + "=" + pair.Value);
                    if (counters.Count == 0)
                        parts.Add("no cursor*/stuck* counters in this library build");

                    object pointer = type.GetField("pointerOver", Instance)?.GetValue(window);
                    if (pointer != null)
                        parts.Add("pointerOver=" + pointer);

                    object options = type.GetField("options", Instance)?.GetValue(window);
                    PropertyInfo recover = RecoverOption();
                    if (options != null && recover != null)
                        parts.Add("RecoverStuckCursor(effective)=" + recover.GetValue(options, null));
                    else
                        parts.Add("RecoverStuckCursor(effective)=n/a");
                }

                Type host = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost", false);
                foreach (string name in new[] { "focusRefusals", "activationRefusals" })
                {
                    FieldInfo field = host?.GetField(name, Static);
                    if (field != null)
                        parts.Add("host." + name + "=" + Convert.ToString(field.GetValue(null), CultureInfo.InvariantCulture));
                }
            }
            catch (Exception ex)
            {
                parts.Add("reading failed (" + ex.GetType().Name + ": " + ex.Message + ")");
            }

            return string.Join("; ", parts);
        }
    }
}
