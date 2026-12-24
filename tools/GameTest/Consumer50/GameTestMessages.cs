using System;
using System.Runtime.Versioning;
using UnityEngine;

// The library is marked as Windows only, and so is the game.
[assembly: SupportedOSPlatform("windows")]

namespace WebOverlay.GameTest
{
    /// <summary>
    /// SPT 5.0 only. The plugin class is a plain object under BepInEx 6 on
    /// IL2CPP, so this component sits on BepInEx's manager object - where the
    /// 4.1 plugin itself sits - and hands Unity's messages to it. The plugin is
    /// held in a static because the interop builds this object through the
    /// pointer constructor, which can carry nothing else.
    /// </summary>
    internal sealed class GameTestMessages : MonoBehaviour
    {
        internal static GameTestPlugin Owner;

        public GameTestMessages(IntPtr pointer) : base(pointer)
        {
        }

        private void Update() => Owner?.DriverUpdate();

        private void OnApplicationQuit() => Owner?.DriverApplicationQuit();

        private void OnApplicationFocus(bool focus) => Owner?.DriverApplicationFocus(focus);

        private void OnApplicationPause(bool pause) => Owner?.DriverApplicationPause(pause);

        private void OnDisable() => Owner?.DriverDisable();

        private void OnDestroy() => Owner?.DriverDestroy();
    }
}
