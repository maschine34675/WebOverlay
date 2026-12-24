using System;
using UnityEngine;

namespace WebOverlay
{
    /// <summary>
    /// SPT 5.0 only. Where an in-game overlay puts its picture. Arrived in
    /// 1.16.0.
    /// </summary>
    public enum InGameSurface
    {
        /// <summary>
        /// The library draws the page over the game's picture, inside the
        /// game: a panel of <see cref="OverlayOptions.Width"/> by
        /// <see cref="OverlayOptions.Height"/> pixels, or with
        /// <see cref="OverlayOptions.Transparent"/> a HUD that covers the
        /// whole picture and never takes input.
        /// </summary>
        Screen = 0,

        /// <summary>
        /// The library draws nothing. The mod takes
        /// <see cref="IInGameOverlay.Texture"/> or
        /// <see cref="IInGameOverlay.CreateMaterial"/> and puts the page on
        /// an object of its own, in the game world or in its own interface,
        /// and tells the page where the pointer is.
        /// </summary>
        Detached = 1,
    }

    /// <summary>
    /// SPT 5.0 only. What an in-game overlay needs beyond
    /// <see cref="OverlayOptions"/>. Arrived in 1.16.0.
    /// </summary>
    public sealed class InGameOptions
    {
        /// <summary>Where the picture goes. <see cref="InGameSurface.Screen"/> by default.</summary>
        public InGameSurface Surface { get; set; }

        /// <summary>
        /// Whether a panel takes keyboard and mouse the moment it is shown
        /// and gives them back when it is hidden. On by default. Off leaves
        /// that to <see cref="IInGameOverlay.SetInput"/>. A HUD
        /// (<see cref="OverlayOptions.Transparent"/> on
        /// <see cref="InGameSurface.Screen"/>) never takes input, and a
        /// <see cref="InGameSurface.Detached"/> overlay only when the mod
        /// says so.
        /// </summary>
        public bool TakeInputWhenShown { get; set; } = true;

        /// <summary>
        /// The place among the in-game overlays on
        /// <see cref="InGameSurface.Screen"/>: a higher number is drawn over
        /// a lower one. Among overlays with the same number a HUD is drawn
        /// under a panel, and otherwise the later created over the earlier;
        /// a panel that takes input or is clicked moves over the other
        /// panels of its number.
        /// </summary>
        public int Order { get; set; }
    }

    /// <summary>
    /// SPT 5.0 only. An overlay that the game itself draws: the page is
    /// rendered by the browser the game ships and arrives as a texture, with
    /// no window of its own. It is used like any <see cref="IWebOverlay"/>:
    /// pages, channels, requests, scripts, visibility and events. Two
    /// differences to know before writing event handlers:
    /// <see cref="IWebOverlay.KeyPressed"/> is never raised, and
    /// <see cref="IDisposable.Dispose"/> raises no event here (no
    /// <see cref="IWebOverlay.Closed"/>, <see cref="IWebOverlay.VisibilityChanged"/>
    /// or <see cref="InputChanged"/>), so a mod restores its own state where
    /// it calls Dispose. The other differences (virtual hosts,
    /// AcceptCertificates, remote https pages, navigations that cannot be
    /// stopped, SetShape and what belongs to a window) are listed under
    /// "Differences to a window overlay" in docs/API.md. Arrived in 1.16.0.
    /// </summary>
    /// <remarks>
    /// Members that touch Unity objects (<see cref="Texture"/>,
    /// <see cref="CreateMaterial"/>) are for the game's main thread only.
    /// Everything else may be called from any thread and returns at once; the
    /// work is done on the game's main thread after the call has returned, in
    /// the same frame or a later one. Events arrive on the game's main thread
    /// unless the overlay asked for <see cref="EventDispatch.Manual"/>.
    /// <para>
    /// For a panel, <see cref="IWebOverlay.SetBounds"/> takes x and y in
    /// pixels of the game picture, counted from its top left, not in desktop
    /// coordinates. A panel that fits is kept wholly on the picture, also
    /// after the picture's size changed; a place and a size the mod never
    /// gave stay the default (centred, 80 by 85 percent of the picture).
    /// </para>
    /// </remarks>
    public interface IInGameOverlay : IWebOverlay
    {
        /// <summary>
        /// The page's picture; null until <see cref="IWebOverlay.Ready"/> has
        /// fired and after the overlay failed or was disposed. The library
        /// owns it: do not destroy it. Main thread only.
        /// </summary>
        Texture2D Texture { get; }

        /// <summary>
        /// A new material that shows the page the right way up, for a
        /// renderer of the mod's own. Null until
        /// <see cref="IWebOverlay.Ready"/> has fired. The caller owns the
        /// material and destroys it. Main thread only.
        /// </summary>
        Material CreateMaterial();

        /// <summary>
        /// The texture object was replaced by another one, which a change of
        /// size can cause. A material from <see cref="CreateMaterial"/> made
        /// before that keeps the old texture: make a new one.
        /// </summary>
        event Action TextureChanged;

        /// <summary>
        /// Whether this overlay currently takes keyboard and mouse. While any
        /// in-game overlay does, the game's own controls are held back and
        /// the cursor is free.
        /// </summary>
        bool HasInput { get; }

        /// <summary>
        /// Takes keyboard and mouse for this overlay or gives them back to
        /// the game. Has no effect on a HUD, and none while the overlay is
        /// hidden or not ready: the wish is kept and applies once it shows.
        /// Hiding or disposing the overlay gives them back as well, and so
        /// does a close key (<see cref="OverlayOptions.CloseKeys"/>): it
        /// hides a panel, and on a <see cref="InGameSurface.Detached"/>
        /// overlay it only gives the input back. A call with true that comes
        /// in the frame of that key press is ignored, so a hotkey of the mod
        /// that is also a close key does not take the input straight back.
        ///
        /// While a detached overlay has input, the library keeps clicks away
        /// from the game's own interface with an invisible layer over the
        /// whole picture, on a canvas with sorting order 29000. An interface
        /// of the mod that has to stay clickable then needs a canvas above
        /// that.
        /// </summary>
        void SetInput(bool on);

        /// <summary>Raised when <see cref="HasInput"/> changed, with the new value.</summary>
        event Action<bool> InputChanged;

        /// <summary>
        /// Tells the page where the pointer is. For
        /// <see cref="InGameSurface.Detached"/> overlays; on
        /// <see cref="InGameSurface.Screen"/> the library does it. Both
        /// coordinates run from 0 to 1 over the page, origin at the top left.
        /// </summary>
        void PointerMove(float x, float y);

        /// <summary>
        /// Presses a mouse button on the page at that point. Button 0 is the
        /// left one, 1 the right one, 2 the middle one. See
        /// <see cref="PointerMove"/> for the coordinates.
        /// </summary>
        void PointerDown(float x, float y, int button);

        /// <summary>Releases a mouse button on the page at that point. See <see cref="PointerDown"/>.</summary>
        void PointerUp(float x, float y, int button);

        /// <summary>
        /// Turns the wheel over that point of the page. The deltas are in
        /// page pixels; a positive <paramref name="deltaY"/> scrolls the page
        /// down.
        /// </summary>
        void Scroll(float x, float y, float deltaX, float deltaY);

        /// <summary>
        /// Sends one key press to the page: a single character, or a key name
        /// as a page knows it from <c>KeyboardEvent.key</c>, such as
        /// <c>Enter</c>, <c>Backspace</c>, <c>Tab</c> or <c>ArrowLeft</c>. For
        /// <see cref="InGameSurface.Detached"/> overlays; on
        /// <see cref="InGameSurface.Screen"/> the library passes the keyboard
        /// on while the overlay has input.
        /// </summary>
        void SendKey(string key);
    }
}
