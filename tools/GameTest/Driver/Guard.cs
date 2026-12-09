using System;
using System.Globalization;

namespace GameTestDriver
{
    // The guard: the reason this tool may send input at all. Every decision is a pure
    // function of values that the caller has just read, so the self test can feed it fake
    // values. A null result means "allowed"; anything else is the text of the failed check
    // with the values seen.
    internal static class Guard
    {
        // Half-open rectangle in screen pixels: Left <= x < Right, Top <= y < Bottom.
        internal struct Rc
        {
            public int L, T, R, B;
            public Rc(int l, int t, int r, int b) { L = l; T = t; R = r; B = b; }
            public bool Contains(int x, int y) => x >= L && x < R && y >= T && y < B;
            public bool ContainsRc(Rc o) => o.L >= L && o.T >= T && o.R <= R && o.B <= B;
            public bool SameAs(Rc o) => L == o.L && T == o.T && R == o.R && B == o.B;
            public int Width => R - L;
            public int Height => B - T;
            public override string ToString() => L.ToString(CultureInfo.InvariantCulture) + "," + T.ToString(CultureInfo.InvariantCulture) + ","
                + R.ToString(CultureInfo.InvariantCulture) + "," + B.ToString(CultureInfo.InvariantCulture);
        }

        // What the guard knows about a window at one moment.
        internal struct Win
        {
            public IntPtr Hwnd;
            public bool Exists;
            public bool Visible;
            public string Class;
            public string Title;
            public uint Pid;
            public Rc Window;
            public Rc Client;     // client area in screen pixels
            public long ExStyle;

            public override string ToString() => "hwnd " + Native.Hex(Hwnd) + " exists " + Exists + " visible " + Visible + " class '" + Class + "' title '" + Title + "' pid " + Pid + " client " + Client;
        }

        // The window must still be the one that was found: it exists, is visible and has the
        // same class, title and process id.
        internal static string CheckIdentity(Win expected, Win now)
        {
            if (now.Hwnd != expected.Hwnd)
                return "target handle changed: expected " + Native.Hex(expected.Hwnd) + ", now " + Native.Hex(now.Hwnd);
            if (!now.Exists)
                return "target window " + Native.Hex(expected.Hwnd) + " no longer exists";
            if (!now.Visible)
                return "target window " + Native.Hex(expected.Hwnd) + " is no longer visible";
            if (now.Class != expected.Class)
                return "target class changed: expected '" + expected.Class + "', now '" + now.Class + "'";
            if (now.Title != expected.Title)
                return "target title changed: expected '" + expected.Title + "', now '" + now.Title + "'";
            if (now.Pid != expected.Pid)
                return "target process id changed: expected " + expected.Pid + ", now " + now.Pid;
            return null;
        }

        // Before a move: the target is still the target, its client area is where it was when
        // the run began (a window that moved or resized stops the run), and the destination
        // lies inside it.
        internal static string CheckMove(Win expected, Win now, int destX, int destY)
        {
            string id = CheckIdentity(expected, now);
            if (id != null)
                return id;
            if (!now.Client.SameAs(expected.Client))
                return "target client area changed: expected " + expected.Client + ", now " + now.Client + " (window moved or resized)";
            if (!now.Client.Contains(destX, destY))
                return "move destination " + destX + "," + destY + " is outside the target's client area " + now.Client;
            return null;
        }

        // Immediately before a press: the target is still the target, the pointer really is
        // inside the region it is supposed to be in, and the top-level window under the
        // pointer (GetAncestor(WindowFromPoint(point), GA_ROOT)) is the target.
        internal static string CheckPress(Win expected, Win now, Rc regionScreen, int cursorX, int cursorY, IntPtr rootUnderPointer)
        {
            string id = CheckIdentity(expected, now);
            if (id != null)
                return id;
            if (!regionScreen.Contains(cursorX, cursorY))
                return "pointer " + cursorX + "," + cursorY + " is outside the region " + regionScreen;
            if (rootUnderPointer != expected.Hwnd)
                return "the top-level window under the pointer at " + cursorX + "," + cursorY + " is " + Native.Hex(rootUnderPointer) + ", not the target " + Native.Hex(expected.Hwnd);
            return null;
        }
    }

    // Thrown by the walker when a guard check fails; carries the text for the summary.
    internal sealed class GuardStopException : Exception
    {
        public GuardStopException(string message) : base(message) { }
    }
}
