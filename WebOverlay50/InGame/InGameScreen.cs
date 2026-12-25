using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;
using UnityEngine.UI;
using Vuplex.WebView;
using InitTask = Il2CppSystem.Threading.Tasks.Task;

namespace WebOverlay
{
    /// <summary>
    /// SPT 5.0 only. What a screen overlay looks like to Unity: one item on
    /// the library's own canvas (screen space overlay, kept across scenes,
    /// one unit is one pixel), drawn by the browser's own canvas component
    /// around the view's browser, because that component shows the page
    /// upright, in the page's colours and see-through where the page is, and
    /// passes pointer and keyboard on (measured, see docs/INTERNALS.md).
    /// Besides <see cref="InGameBrowser"/> the only class that names a type
    /// of the browser's interop assembly.
    ///
    /// The item's object is never deactivated: the component starts itself
    /// in Unity's Start message, which an inactive object does not get.
    /// Hidden means fully transparent and no pointer target.
    ///
    /// Main thread only. No member throws: a failing call is logged once per
    /// kind and otherwise ignored.
    /// </summary>
    internal sealed class InGameScreen
    {
        // Above the game's own interface (measured, see docs/INTERNALS.md).
        private const int CanvasOrder = 29000;

        // The page sizes the view starts a browser with; a later size keeps
        // to the same range.
        private const int SmallestSide = 16;
        private const int LargestSide = 4096;

        // A panel's size where the mod gave none, in percent of the picture.
        internal const int DefaultWidthPercent = 80;
        internal const int DefaultHeightPercent = 85;

        // Frames the browser component gets to resize the page by itself
        // before the library asks the browser.
        private const int ResizeGraceFrames = 10;

        // What the component's own scrolling sensitivity is multiplied by.
        // Measured in the game: with the component's own value one wheel notch
        // arrived in the page as deltaY 12. This factor aims at about 100 page
        // pixels a notch, taking that value to be the component's default.
        private const float WheelNotchFactor = 100f / 12f;

        // Every item that was created and not destroyed.
        private static readonly List<InGameScreen> live = new List<InGameScreen>();
        private static readonly HashSet<object> blockerOwners = new HashSet<object>();
        private static readonly HashSet<string> warned = new HashSet<string>();
        private static GameObject canvasObject;
        private static GameObject blocker;

        private InGameBrowser browser;
        private string title;
        private bool hud;
        private int order;
        private long sequence;

        private GameObject containerObject;
        private RectTransform container;
        private CanvasGroup group;
        private CanvasWebViewPrefab prefab;

        // Kept referenced for as long as it is subscribed: native code holds it.
        private Action<Il2CppSystem.Object, ClickedEventArgs> clickHandler;

        private InitTask initialization;
        private bool initialized;
        private bool initializationFailed;
        private bool destroyed;

        // What was asked for.
        private bool visible;
        private bool parked;
        private bool pointerAsked;
        private bool keyboardAsked;
        private float opacity = 1f;

        // What the component and the canvas order were last given.
        private bool appliedPointer;
        private bool appliedKeyboard;
        private bool orderedWithPointer;

        // A panel's place, from the top left of the picture, and size.
        private int left;
        private int top;
        private int panelWidth;
        private int panelHeight;
        // What the mod gave, as an option or through SetBounds. What it did
        // not give follows the picture: the default share of it, centred.
        private bool widthGiven;
        private bool heightGiven;
        private bool leftGiven;
        private bool topGiven;
        private int wishedLeft;
        private int wishedTop;
        private int pictureWidth;
        private int pictureHeight;
        private int framesUntilSizeCheck;

        private InGameScreen()
        {
        }

        /// <summary>
        /// A hidden item for that browser, which must have finished its
        /// start-up. <paramref name="hud"/>: stretched over the whole
        /// picture, never a pointer target, no keyboard. Otherwise a panel of
        /// that size in pixels, centred, with pointer and keyboard off until
        /// asked; a side the mod gave no size for
        /// (<paramref name="ownWidth"/>, <paramref name="ownHeight"/> false)
        /// keeps the default share of the picture when the picture changes.
        /// <paramref name="order"/> places it among the library's
        /// items: higher numbers are drawn later; within one number HUDs
        /// below panels, then in the order of creation. A drag on a panel
        /// reaches the page and does not scroll it. Null with
        /// <paramref name="error"/> set when Unity or the browser's component
        /// refused; the browser must then be treated as disposed.
        /// </summary>
        internal static InGameScreen Create(InGameBrowser browser, string name, bool hud, int width, int height,
            bool ownWidth, bool ownHeight, int order, long sequence, out string error)
        {
            error = null;
            InGameScreen item = null;
            try
            {
                IWebView view = viewOf(browser?.Native);
                if (view == null)
                {
                    error = "the browser has no view to show";
                    return null;
                }

                ensureCanvas();
                item = new InGameScreen
                {
                    browser = browser,
                    title = name,
                    hud = hud,
                    order = order,
                    sequence = sequence,
                    panelWidth = clampSide(width),
                    panelHeight = clampSide(height),
                    widthGiven = ownWidth,
                    heightGiven = ownHeight,
                    pictureWidth = Screen.width,
                    pictureHeight = Screen.height,
                };
                item.build(view);
                live.Add(item);
                applyOrder();
                return item;
            }
            catch (Exception ex)
            {
                error = "making the screen item failed with " + ex.GetType().Name + ": "
                    + ex.Message.TrimEnd('.', ' ', '\r', '\n');
                item?.Destroy();
                return null;
            }
        }

        /// <summary>Whether the browser's component has finished its own start-up; poll from the view's tick.</summary>
        internal bool IsReady
        {
            get
            {
                try
                {
                    if (isGone)
                        return false;
                    pollInitialization();
                    return initialized;
                }
                catch (Exception ex)
                {
                    warnOnce("ready", "ask the browser's canvas component whether it has started", ex);
                    return false;
                }
            }
        }

        /// <summary>Per frame: follows a changed game picture (HUD size, a panel kept inside the picture).</summary>
        internal void Tick()
        {
            try
            {
                if (isGone)
                    return;
                pollInitialization();
                followPicture();
                checkPageSize();
            }
            catch (Exception ex)
            {
                warnOnce("tick", "update a screen item", ex);
            }
        }

        /// <summary>Shown or hidden; hiding also takes the pointer away until shown again.</summary>
        internal void SetVisible(bool visible)
        {
            try
            {
                this.visible = visible;
                refresh();
            }
            catch (Exception ex)
            {
                warnOnce("visible", "show or hide a screen item", ex);
            }
        }

        /// <summary>
        /// Kept off the picture without being hidden for the contract: the
        /// page asked for a shape with no area. Fully transparent and no
        /// pointer target while on.
        /// </summary>
        internal void SetParked(bool parked)
        {
            try
            {
                this.parked = parked;
                refresh();
            }
            catch (Exception ex)
            {
                warnOnce("parked", "park a screen item", ex);
            }
        }

        /// <summary>
        /// Clicks, wheel, hover and the page's cursor shapes go to the page,
        /// and the item is a pointer target. While at least one item has the
        /// pointer, the canvas's one invisible blocker sits directly below
        /// the lowest such item and keeps clicks beside the panels from the
        /// game's own interface (see also <see cref="HoldBlocker"/>). No
        /// effect on a HUD.
        /// </summary>
        internal void SetPointer(bool on)
        {
            try
            {
                pointerAsked = on;
                refresh();
            }
            catch (Exception ex)
            {
                warnOnce("pointer", "switch the pointer of a screen item", ex);
            }
        }

        /// <summary>The page gets the keyboard through the browser component's own listener. No effect on a HUD.</summary>
        internal void SetKeyboard(bool on)
        {
            try
            {
                keyboardAsked = on;
                refresh();
            }
            catch (Exception ex)
            {
                warnOnce("keyboard", "switch the keyboard of a screen item", ex);
            }
        }

        /// <summary>Moves a panel to the end of its order number, above the other items of that number.</summary>
        internal void BringToFront()
        {
            try
            {
                if (hud || isGone)
                    return;
                sequence = InGameHost.NextSequence();
                applyOrder();
            }
            catch (Exception ex)
            {
                warnOnce("front", "bring a screen item to the front", ex);
            }
        }

        /// <summary>The item was clicked (the browser component's own click event); raised while it has the pointer.</summary>
        internal event Action Clicked;

        /// <summary>
        /// A panel's place and size in pixels of the game picture, origin top
        /// left; null keeps a value. The browser component resizes the page
        /// to the new size. The panel is kept on the picture, see
        /// <see cref="settle"/>. No effect on a HUD.
        /// </summary>
        internal void SetBounds(int? x, int? y, int? width, int? height)
        {
            try
            {
                if (hud || isGone)
                    return;
                int newWidth = width.HasValue ? clampSide(width.Value) : panelWidth;
                int newHeight = height.HasValue ? clampSide(height.Value) : panelHeight;
                if (newWidth != panelWidth || newHeight != panelHeight)
                    framesUntilSizeCheck = ResizeGraceFrames;
                panelWidth = newWidth;
                panelHeight = newHeight;
                widthGiven |= width.HasValue;
                heightGiven |= height.HasValue;
                if (x.HasValue)
                {
                    leftGiven = true;
                    wishedLeft = x.Value;
                }
                if (y.HasValue)
                {
                    topGiven = true;
                    wishedTop = y.Value;
                }
                settlePanel();
            }
            catch (Exception ex)
            {
                warnOnce("bounds", "move or resize a screen item", ex);
            }
        }

        /// <summary>0 to 1; applied on top of shown, hidden and parked.</summary>
        internal void SetOpacity(double opacity)
        {
            try
            {
                if (double.IsNaN(opacity))
                    return;
                this.opacity = (float)Math.Clamp(opacity, 0.0, 1.0);
                refresh();
            }
            catch (Exception ex)
            {
                warnOnce("opacity", "set the opacity of a screen item", ex);
            }
        }

        /// <summary>
        /// Destroys the item. The browser component disposes the browser
        /// inside it when it is destroyed, so the view's browser is gone
        /// afterwards. Safe to call twice.
        /// </summary>
        internal void Destroy()
        {
            if (destroyed)
                return;
            destroyed = true;
            Clicked = null;
            live.Remove(this);

            try
            {
                // Unity destroys at the end of the frame; until then the item
                // must neither show nor catch a click.
                if (group != null)
                {
                    group.alpha = 0f;
                    group.blocksRaycasts = false;
                }
            }
            catch (Exception ex)
            {
                warnOnce("destroy-hide", "hide a screen item before destroying it", ex);
            }

            if (prefab != null)
            {
                if (clickHandler != null)
                    attempt("destroy-click", "stop listening for clicks", () => prefab.Clicked -= clickHandler);
                if (appliedKeyboard)
                {
                    attempt("destroy-keyboard", "take the keyboard from a screen item", () => prefab.KeyboardEnabled = false);
                    attempt("keyboard-release", "point the browser's keyboard away from a panel", releaseKeyboard);
                }
            }

            try
            {
                // The component is not yet under the container when building
                // the item failed half way.
                if (prefab != null)
                    UnityEngine.Object.Destroy(prefab.gameObject);
                if (containerObject != null)
                    UnityEngine.Object.Destroy(containerObject);
            }
            catch (Exception ex)
            {
                warnOnce("destroy", "destroy a screen item", ex);
            }

            applyOrder();
        }

        /// <summary>
        /// Holds the canvas's blocker for an overlay with input, whether or
        /// not it has an item with the pointer: a detached overlay has no item,
        /// and a panel that is not revealed yet does not take the pointer. At
        /// the very bottom of the canvas while no item has the pointer. Counted
        /// by owner.
        /// </summary>
        internal static void HoldBlocker(object owner, bool on)
        {
            try
            {
                if (owner == null)
                    return;
                if (on)
                {
                    blockerOwners.Add(owner);
                    ensureCanvas();
                }
                else if (!blockerOwners.Remove(owner))
                {
                    return;
                }
                applyOrder();
            }
            catch (Exception ex)
            {
                warnOnce("hold-blocker", "block clicks on the game's interface", ex);
            }
        }

        /// <summary>
        /// Whether an item with the pointer covers that point, given in the
        /// pixels of Input.mousePosition. The items are placed in pixels of the
        /// game picture from its top left; Unity is asked with the item's own
        /// rectangle, as for a click, so no conversion is made here.
        /// </summary>
        internal static bool PanelCovers(Vector2 screenPoint)
        {
            try
            {
                foreach (InGameScreen item in live)
                {
                    if (!item.isGone && item.hasPointer
                        && RectTransformUtility.RectangleContainsScreenPoint(item.container, screenPoint, null))
                        return true;
                }
            }
            catch (Exception ex)
            {
                warnOnce("covers", "tell whether a panel covers a point", ex);
            }
            return false;
        }

        /// <summary>Destroys the library's canvas with everything on it, at shutdown.</summary>
        internal static void Shutdown()
        {
            try
            {
                foreach (InGameScreen item in live)
                {
                    item.destroyed = true;
                    item.Clicked = null;
                }
                live.Clear();
                blockerOwners.Clear();
                if (canvasObject != null)
                    UnityEngine.Object.Destroy(canvasObject);
                canvasObject = null;
                blocker = null;
            }
            catch (Exception ex)
            {
                warnOnce("shutdown", "destroy the library's canvas", ex);
            }
        }

        // Also true when something else destroyed the canvas or the item.
        private bool isGone => destroyed || containerObject == null || prefab == null;

        private bool hasPointer => !hud && pointerAsked && visible && !parked;

        private void build(IWebView view)
        {
            containerObject = new GameObject("WebOverlayItem " + title);
            container = containerObject.AddComponent<RectTransform>();
            container.SetParent(canvasObject.transform, false);
            group = containerObject.AddComponent<CanvasGroup>();
            group.alpha = 0f;
            group.blocksRaycasts = false;

            if (hud)
            {
                stretch(container);
            }
            else
            {
                settlePanel();
            }

            // No resolution or pixel density is set: with the component's
            // defaults one page pixel is one unit of the unscaled canvas.
            prefab = CanvasWebViewPrefab.Instantiate(view);
            attempt("drag-mode", "let a drag reach the page", () => prefab.DragMode = DragMode.DragWithinPage);
            attempt("wheel", "set how far the wheel scrolls", () => prefab.ScrollingSensitivity *= WheelNotchFactor);

            // The component starts with its inputs on; a hidden item must not
            // take any while it starts up.
            attempt("start-pointer", "switch the pointer off at start", () => setPointerSwitches(false));
            attempt("start-keyboard", "switch the keyboard off at start", () => prefab.KeyboardEnabled = false);

            // Page text reaches the log through the library's own diagnostics.
            attempt("console", "keep page messages out of the log", () => prefab.LogConsoleMessages = false);

            RectTransform rect = prefab.transform.TryCast<RectTransform>();
            rect.SetParent(container, false);
            stretch(rect);

            clickHandler = onClicked;
            attempt("click-event", "listen for clicks", () => prefab.Clicked += clickHandler);
            initialization = prefab.WaitUntilInitialized();
        }

        private void pollInitialization()
        {
            if (initialized || initializationFailed || initialization == null || !initialization.IsCompleted)
                return;

            if (initialization.IsFaulted || initialization.IsCanceled)
            {
                initializationFailed = true;
                string reason = initialization.Exception?.Message ?? "it was cancelled";
                warn("start", "The browser's canvas component did not start for \"" + title + "\" (" + reason
                    + "). The overlay cannot be shown; dispose it when it reports Failed and fall back.");
                return;
            }

            initialized = true;
            applySwitches(true);
            framesUntilSizeCheck = ResizeGraceFrames;
        }

        // Brings the canvas group, the component and the canvas order in line
        // with what was asked for.
        private void refresh()
        {
            if (isGone)
                return;
            bool pointer = hasPointer;
            group.alpha = visible && !parked ? opacity : 0f;
            group.blocksRaycasts = pointer;
            applySwitches(false);
            if (pointer != orderedWithPointer)
            {
                orderedWithPointer = pointer;
                applyOrder();
            }
        }

        // The component's switches are left alone until it has started; what
        // was asked for in between is applied then.
        private void applySwitches(bool all)
        {
            if (!initialized)
                return;

            bool pointer = hasPointer;
            if (all || pointer != appliedPointer)
            {
                appliedPointer = pointer;
                attempt("component-pointer", "switch the page's pointer input", () => setPointerSwitches(pointer));
                attempt("raycast-target", "make a screen item a pointer target", () =>
                {
                    foreach (Graphic graphic in containerObject.GetComponentsInChildren<Graphic>(true))
                        graphic.raycastTarget = pointer;
                });
            }

            // A hidden page gets no typing, whatever was asked for.
            bool keyboard = !hud && keyboardAsked && visible;
            if (all || keyboard != appliedKeyboard)
            {
                appliedKeyboard = keyboard;
                attempt("component-keyboard", "switch the page's keyboard input", () => prefab.KeyboardEnabled = keyboard);
                if (keyboard)
                    attempt("keyboard-focus", "point the browser's keyboard at a panel", focusKeyboard);
                else
                    attempt("keyboard-release", "point the browser's keyboard away from a panel", releaseKeyboard);
            }
        }

        private void setPointerSwitches(bool on)
        {
            prefab.ClickingEnabled = on;
            prefab.ScrollingEnabled = on;
            prefab.HoveringEnabled = on;
            prefab.CursorIconsEnabled = on;
        }

        // The browser types to one of its canvas components at a time, the one
        // clicked last. A panel that was opened or brought up by a key has not
        // been clicked. A method of its own: if the game's browser lacks the
        // type, that surfaces here and is caught by the caller.
        private void focusKeyboard()
        {
            Vuplex.WebView.Internal.KeyboardManager.Instance._setFocusedWebViewPrefab(prefab);
        }

        // Added after a close key that had closed the top panel reached the
        // page of the panel below as a keydown (measured); that the leftover
        // focus was the cause was not shown, and the panel below is also held
        // back by the delayed handover in InGameView. The keyboard
        // manager's focused component is cleared when it is still this one;
        // another panel's stays. The manager is only looked up, not made. A
        // method of its own for the same reason as the one above.
        private void releaseKeyboard()
        {
            Vuplex.WebView.Internal.KeyboardManager manager = Vuplex.WebView.Internal.KeyboardManager._instance;
            if (manager != null && manager._focusedWebViewPrefab == prefab)
                manager._focusedWebViewPrefab = null;
        }

        private void placePanel()
        {
            var topLeft = new Vector2(0f, 1f);
            container.anchorMin = topLeft;
            container.anchorMax = topLeft;
            container.pivot = topLeft;
            container.sizeDelta = new Vector2(panelWidth, panelHeight);
            container.anchoredPosition = new Vector2(left, -top);
        }

        private void followPicture()
        {
            int width = Screen.width;
            int height = Screen.height;
            if (width <= 0 || height <= 0 || (width == pictureWidth && height == pictureHeight))
                return;
            pictureWidth = width;
            pictureHeight = height;

            if (hud)
            {
                framesUntilSizeCheck = ResizeGraceFrames;
                return;
            }

            settlePanel();
        }

        // A panel's size where the mod gave none, and its place. Both are
        // worked out from what the mod asked for every time, so a panel that
        // had to move for a smaller picture returns when the picture grows.
        private void settlePanel()
        {
            int width = widthGiven ? panelWidth : clampSide(pictureWidth * DefaultWidthPercent / 100);
            int height = heightGiven ? panelHeight : clampSide(pictureHeight * DefaultHeightPercent / 100);
            if (width != panelWidth || height != panelHeight)
                framesUntilSizeCheck = ResizeGraceFrames;
            panelWidth = width;
            panelHeight = height;
            left = settle(leftGiven, wishedLeft, panelWidth, pictureWidth);
            top = settle(topGiven, wishedTop, panelHeight, pictureHeight);
            placePanel();
        }

        // Whole pixels, or the page is drawn blurred. Centred where the mod
        // gave no place. A panel that fits is kept wholly on the picture, so
        // that one that holds the game's controls can be seen and reached; a
        // larger one covers the picture, and what does not fit is cut off.
        private static int settle(bool given, int wished, int size, int picture)
        {
            if (!given)
                return (picture - size) / 2;
            return size <= picture ? Math.Clamp(wished, 0, picture - size) : Math.Clamp(wished, picture - size, 0);
        }

        // The component is meant to resize the page to its rectangle. That was
        // not measured for a rectangle that changes, so the page's size is
        // looked at a few frames later and set here if it did not follow.
        private void checkPageSize()
        {
            if (!initialized || framesUntilSizeCheck <= 0 || --framesUntilSizeCheck > 0 || browser.IsDisposed)
                return;

            int wantedWidth = hud ? pictureWidth : panelWidth;
            int wantedHeight = hud ? pictureHeight : panelHeight;
            // Asked of the browser itself: Width and Height do not follow a
            // resize that the component made.
            if (!browser.TryReadSize(out int width, out int height))
                return;

            int newWidth = clampSide(wantedWidth);
            int newHeight = clampSide(wantedHeight);
            if ((width == wantedWidth && height == wantedHeight) || (width == newWidth && height == newHeight))
            {
                OverlayHost.LogDiagnostic("the page of \"" + title + "\" has the size of its item, " + width + "x"
                    + height + ".");
                return;
            }
            OverlayHost.LogDiagnostic("the page of \"" + title + "\" stayed at " + width + "x" + height
                + "; resizing it to " + newWidth + "x" + newHeight + ".");
            browser.Resize(newWidth, newHeight);
        }

        private void onClicked(Il2CppSystem.Object sender, ClickedEventArgs args)
        {
            try
            {
                if (!isGone && hasPointer)
                    Clicked?.Invoke();
            }
            catch (Exception ex)
            {
                warnOnce("clicked", "handle a click on a screen item", ex);
            }
        }

        private static IWebView viewOf(object native)
        {
            if (native is IWebView view)
                return view;
            return (native as Il2CppObjectBase)?.TryCast<IWebView>();
        }

        private static int clampSide(int pixels) => Math.Clamp(pixels, SmallestSide, LargestSide);

        private static void stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            rect.anchoredPosition3D = Vector3.zero;
            rect.localScale = Vector3.one;
        }

        // Makes the canvas and the blocker, or makes them again after
        // something else destroyed them. Throws when Unity refuses.
        private static void ensureCanvas()
        {
            if (canvasObject == null)
            {
                var made = new GameObject("WebOverlayCanvas");
                try
                {
                    UnityEngine.Object.DontDestroyOnLoad(made);
                    Canvas canvas = made.AddComponent<Canvas>();
                    canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                    canvas.sortingOrder = CanvasOrder;
                    made.AddComponent<GraphicRaycaster>();
                }
                catch
                {
                    UnityEngine.Object.Destroy(made);
                    throw;
                }
                canvasObject = made;
                blocker = null;
            }

            if (blocker == null)
            {
                var made = new GameObject("WebOverlayBlocker");
                try
                {
                    RectTransform rect = made.AddComponent<RectTransform>();
                    rect.SetParent(canvasObject.transform, false);
                    stretch(rect);
                    Image image = made.AddComponent<Image>();
                    image.color = new Color(0f, 0f, 0f, 0f);
                    image.raycastTarget = true;
                    made.SetActive(false);
                }
                catch
                {
                    UnityEngine.Object.Destroy(made);
                    throw;
                }
                blocker = made;
            }
        }

        // Sibling order is drawing and click order: items by order number,
        // HUDs first, then by sequence; the blocker directly below the lowest
        // item with the pointer, or at the bottom while owners hold it and no
        // item has the pointer.
        private static void applyOrder()
        {
            try
            {
                live.RemoveAll(item => item.isGone);
                if (canvasObject == null)
                    return;
                live.Sort(compare);

                // Out of the way first, so that the items land on 0 to n-1.
                if (blocker != null)
                    blocker.transform.SetAsLastSibling();

                int lowestWithPointer = -1;
                for (int i = 0; i < live.Count; i++)
                {
                    live[i].container.SetSiblingIndex(i);
                    if (lowestWithPointer < 0 && live[i].hasPointer)
                        lowestWithPointer = i;
                }

                if (blocker == null)
                    return;
                bool needed = lowestWithPointer >= 0 || blockerOwners.Count > 0;
                blocker.SetActive(needed);
                if (needed)
                    blocker.transform.SetSiblingIndex(Math.Max(lowestWithPointer, 0));
            }
            catch (Exception ex)
            {
                warnOnce("order", "order the items on the library's canvas", ex);
            }
        }

        private static int compare(InGameScreen a, InGameScreen b)
        {
            if (a.order != b.order)
                return a.order.CompareTo(b.order);
            if (a.hud != b.hud)
                return a.hud ? -1 : 1;
            return a.sequence.CompareTo(b.sequence);
        }

        private static void attempt(string kind, string doing, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                warnOnce(kind, doing, ex);
            }
        }

        private static void warnOnce(string kind, string doing, Exception error)
        {
            warn(kind, "The in-game engine could not " + doing + " (" + error.GetType().Name + ": " + error.Message
                + "). The overlay may not look or react as asked; further failures of this kind are not logged.");
        }

        private static void warn(string kind, string message)
        {
            try
            {
                if (warned.Add(kind))
                    OverlayHost.LogWarning?.Invoke(message);
            }
            catch
            {
                // A log that fails leaves nothing to report to.
            }
        }
    }
}
