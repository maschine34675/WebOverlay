using System;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;

namespace WebOverlay
{
    /// <summary>
    /// SPT 5.0 only. Under BepInEx 6 on IL2CPP the plugin class is a plain
    /// object, so Unity sends it no messages. This component sits on BepInEx's
    /// manager object and hands <c>Update</c>, <c>LateUpdate</c> and
    /// <c>OnDestroy</c> to the plugin, which keeps all of the logic.
    ///
    /// The plugin is held in a static: the game creates the native component
    /// first and the interop builds this managed object for it through the
    /// <see cref="IntPtr"/> constructor, so nothing can be passed in there.
    ///
    /// Every forwarder catches everything, because the interop logs an
    /// exception that escapes a message each time, which for Update is every
    /// frame.
    /// </summary>
    internal sealed class WebOverlayDriver : MonoBehaviour
    {
        internal static WebOverlayPlugin Owner;

        private static bool updateFailed;
        private static bool lateUpdateFailed;
        private static bool destroyFailed;
        private static bool inGameFailed;

        /// <summary>
        /// Whether a driver component exists, which is what the in-game
        /// engine needs to be ticked at all. Read from any thread.
        /// </summary>
        internal static volatile bool Attached;

        public WebOverlayDriver(IntPtr pointer) : base(pointer)
        {
            Attached = true;
        }

        private void Update()
        {
            try
            {
                Owner?.DriverUpdate();
            }
            catch (Exception ex)
            {
                if (!updateFailed)
                {
                    updateFailed = true;
                    warn("Update", ex);
                }
            }

            // In a try of its own: the in-game engine has to keep running,
            // and with it the way out of a panel that holds input, when the
            // window engine's part of the frame failed.
            try
            {
                InGameHost.Tick();
            }
            catch (Exception ex)
            {
                if (!inGameFailed)
                {
                    inGameFailed = true;
                    warn("The in-game engine's frame", ex);
                }
            }
        }

        private void LateUpdate()
        {
            try
            {
                Owner?.DriverLateUpdate();
            }
            catch (Exception ex)
            {
                if (!lateUpdateFailed)
                {
                    lateUpdateFailed = true;
                    warn("LateUpdate", ex);
                }
            }

            try
            {
                InGameHost.LateTick();
            }
            catch (Exception ex)
            {
                if (!inGameFailed)
                {
                    inGameFailed = true;
                    warn("The in-game engine's frame", ex);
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
                if (!destroyFailed)
                {
                    destroyFailed = true;
                    warn("OnDestroy", ex);
                }
            }

            Attached = false;
            try
            {
                InGameHost.Shutdown();
            }
            catch
            {
                // Nothing is left to report to at this point.
            }
        }

        // Kept out of the class the game sees: it has no type for an Exception.
        [HideFromIl2Cpp]
        private static void warn(string message, Exception error)
        {
            try
            {
                OverlayHost.LogWarning(message + " failed (" + error.GetType().Name + ": " + error.Message
                    + "); further failures of it are not logged.");
            }
            catch
            {
            }
        }
    }
}
