// The soft-dependency gate for SPT 5.0 (BepInEx 6, IL2CPP, .NET 10): your mod
// keeps working when the library is NOT installed. Copy this file for a 5.0
// plugin; ../WebOverlayGate.cs is the one for SPT 4.1. The rules and the
// reasons are in docs/SOFT-DEPENDENCY.md.
//
// DO NOT simplify this to a try/catch around Create. On .NET 10, a method that
// refers to a type of a missing assembly throws before its first line runs, so
// a try/catch inside that same method catches nothing.
//
// Declare the dependency on your BasePlugin, or your Load may run before the
// library's and IsLoaded answers false:
//
//   [BepInDependency(WebOverlayGate.LibraryGuid, BepInDependency.DependencyFlags.SoftDependency)]
//
// Wire tools/Audit-SoftDependency.ps1 into your build to keep your copy honest.

using System;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Unity.IL2CPP;

namespace YourMod.UI
{
    /// <summary>
    /// The only class in your mod allowed to touch Anvil-WebOverlay types.
    /// Everything here that uses a library type is NoInlining and called
    /// strictly behind a check that the library is there, so no library type
    /// is resolved on a machine without it.
    /// </summary>
    internal static class WebOverlayGate
    {
        public const string LibraryGuid = "com.anvil.weboverlay";

        /// <summary>
        /// 1.15.0 is the first version with a build for SPT 5.0. Raise this to
        /// the newest member the always-compiled bodies below use.
        /// </summary>
        public static readonly Version MinimumVersion = new Version(1, 15, 0);

        private static bool? loaded;
        private static Version foundVersion;
        private static object overlay;

        public static bool IsLoaded
        {
            get
            {
                if (loaded == null)
                {
                    PluginInfo info;
                    loaded = IL2CPPChainloader.Instance.Plugins.TryGetValue(LibraryGuid, out info);
                    if (loaded.Value && info != null && info.Metadata != null)
                    {
                        // BepInEx 6 hands out a SemanticVersioning.Version.
                        var v = info.Metadata.Version;
                        foundVersion = new Version(v.Major, v.Minor, v.Patch);
                    }
                }
                return loaded.Value;
            }
        }

        /// <summary>The library version actually loaded, or null when there is none.</summary>
        public static Version FoundVersion
        {
            get
            {
                bool unused = IsLoaded;
                return foundVersion;
            }
        }

        /// <summary>Present and new enough. Gate every call below on THIS, not on IsLoaded.</summary>
        public static bool IsUsable => IsLoaded && foundVersion != null && foundVersion >= MinimumVersion;

        /// <summary>
        /// Opens or toggles the overlay. Returns false when the caller should
        /// use its fallback (library missing, too old, or the browser
        /// unavailable). Call it from the game's main thread.
        /// </summary>
        public static bool Toggle(Action<string> logWarning)
        {
            if (!IsUsable)
            {
                if (IsLoaded)
                    logWarning("Anvil-WebOverlay " + FoundVersion + " is older than "
                        + MinimumVersion + "; using the fallback.");
                return false;
            }
            return toggleCore(logWarning);
        }

        /// <summary>
        /// Safe to call whether or not the library is there. Call it from your
        /// driver's OnDestroy, as PanelPlugin.cs disposes there: nothing in
        /// BepInEx 6.0.0-be.94 was found to call Unload (read from the
        /// package, not tried in the game).
        /// </summary>
        public static void Shutdown()
        {
            // overlay is only ever set by a body that ran with the library present.
            if (overlay != null)
                shutdownCore();
        }

        // From here down, library types may appear - in BODIES only. A method
        // body is resolved when the method is first about to run; a signature
        // is resolved when something reflects over this type's methods.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool toggleCore(Action<string> logWarning)
        {
            var handle = overlay as WebOverlay.IWebOverlay;
            if (handle != null)
            {
                handle.Toggle();
                return true;
            }

            // The two "overlay-create" comments, and "more-members" further
            // down, mark where tools/Check-Quickstart.ps1 puts the in-game
            // samples of docs/SOFT-DEPENDENCY.md to compile them. Delete them
            // in your copy.
            // overlay-create:begin
            handle = WebOverlay.WebOverlays.Create("Your panel", new WebOverlay.OverlayOptions
            {
                Width = 720,
                Height = 460,
                FreeCursorWhileShown = true,
                ClickThroughWhenUnfocused = true,
                // Keep this on SPT 5.0: without it the events arrive on the
                // library's thread, where game and Unity objects must not be
                // touched.
                DispatchOnMainThread = true,
                // Your hotkey closes the panel it opened: a focused overlay
                // holds the keyboard, so the game never sees the second press.
                CloseKeys = new[] { 0x1B, WebOverlay.WebOverlayPlugin.VirtualKey(UnityEngine.KeyCode.F9) },
            });
            // overlay-create:end
            if (handle == null)
            {
                logWarning("overlays are unavailable (is the WebView2 runtime installed?); using the fallback.");
                return false;
            }

            overlay = handle;

            // object, NOT the interface type: this local is captured by the
            // lambda below and becomes a FIELD of a compiler-generated closure
            // class, and reflecting over that field needs the library.
            object created = handle;
            handle.Failed += () =>
            {
                logWarning("overlay failed; using the fallback from now on.");
                ((WebOverlay.IWebOverlay)created).Dispose();
                if (ReferenceEquals(overlay, created))
                    overlay = null;
            };

            handle.LoadHtml("<!doctype html><h1>Hello from the gate</h1>");
            return true;
        }

        /// <summary>
        /// The straddle body, for an option newer than your floor: set it from
        /// a body of its own that nothing calls below the version it needs, so
        /// an older library loses one feature rather than the window. An "if"
        /// inside the same method is not enough. The parameter is object for
        /// the same signature reason as above. A type newer than your floor,
        /// such as InGameOverlays (1.16.0), takes the same shape: name it only
        /// in a body like this one, see docs/SOFT-DEPENDENCY.md.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void setNewerOption(object options)
        {
            // Example shape. Guard the CALL with:
            //   if (FoundVersion >= new Version(x, y, z)) setNewerOption(options);
            ((WebOverlay.OverlayOptions)options).AllowDownloads = false;
        }

        // more-members

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void shutdownCore()
        {
            (overlay as WebOverlay.IWebOverlay)?.Dispose();
            overlay = null;
        }
    }
}
