using System;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;

namespace WebOverlay.Demo
{
    /// <summary>
    /// SPT 5.0 only. Under BepInEx 6 on IL2CPP the plugin class is a plain
    /// object, so Unity sends it no messages. This component sits on BepInEx's
    /// manager object and hands <c>Update</c> and <c>OnDestroy</c> to the
    /// plugin, which keeps all of the logic.
    ///
    /// The plugin is held in a static: the interop builds this managed object
    /// through the <see cref="IntPtr"/> constructor, so nothing can be passed
    /// in there.
    ///
    /// Both forwarders catch everything, because the interop logs an exception
    /// that escapes a message each time, which for Update is every frame.
    /// </summary>
    internal sealed class DemoDriver : MonoBehaviour
    {
        internal static DemoPlugin Owner;

        private static bool updateFailed;

        public DemoDriver(IntPtr pointer) : base(pointer)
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
                if (!updateFailed)
                {
                    updateFailed = true;
                    warn("Update failed, further failures are not logged", ex);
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
                warn("OnDestroy failed", ex);
            }
        }

        // Kept out of the class the game sees: it has no type for an Exception.
        [HideFromIl2Cpp]
        private static void warn(string message, Exception error)
        {
            try
            {
                Owner?.Log.LogWarning(message + " (" + error.GetType().Name + ": " + error.Message + ").");
            }
            catch
            {
            }
        }
    }
}
