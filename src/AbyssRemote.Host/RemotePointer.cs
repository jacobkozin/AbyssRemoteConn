using System.Drawing;
using System.Runtime.InteropServices;

namespace AbyssRemote.Host;

/// <summary>What <see cref="RemotePointer"/> needs from the PC's mouse pointer. The real one is
/// Windows (<see cref="NativePointer"/>); the tests use a pretend screen.</summary>
internal interface IPointerDevice
{
    /// <summary>Where the pointer is, in desktop pixels, or null when Windows will not say (the
    /// lock screen, a secure prompt).</summary>
    (int X, int Y)? Position { get; }

    /// <summary>The rectangle a program has confined the pointer to, or one that holds every
    /// place on the desktop. A game does this while it has the mouse.</summary>
    Rectangle Confinement { get; }

    /// <summary>Lets the pointer go anywhere on the desktop again.</summary>
    void Free();

    /// <summary>Moves the pointer. Windows keeps it inside <see cref="Confinement"/>.</summary>
    void MoveTo(int x, int y);
}

/// <summary>The pointer of one remote user, who sees the whole screen and points at a place on
/// it. A game that has the mouse confines the pointer to its own window, hides it and keeps
/// putting it back in the middle. That is right for someone sitting at the PC and wrong for
/// someone pointing from afar: whatever they tap, the tap lands in the game. So a place
/// outside the confinement takes the mouse back first, and a button is pressed and released
/// where the remote user has the pointer, not where a program moved it in between.</summary>
internal sealed class RemotePointer(IPointerDevice device)
{
    private (int X, int Y)? _asked; // the last place the remote user pointed at; null after a move by an amount

    /// <summary>Puts the pointer on a place of the desktop. <paramref name="buttonHeld"/>: the
    /// remote user is holding a mouse button down. A confinement that starts during such a
    /// drag is most likely the answer to it (a slider, a game's camera), so it stays.</summary>
    public void PointAt(int x, int y, bool buttonHeld)
    {
        if (!buttonHeld && !device.Confinement.Contains(x, y)) device.Free();
        device.MoveTo(x, y);
        _asked = (x, y);
    }

    /// <summary>The pointer was moved by an amount, not to a place (a trackpad, a game's
    /// camera). After that the remote user has no place of their own to come back to.</summary>
    public void MovedByAmount() => _asked = null;

    /// <summary>Called before a button or the wheel acts. If a program moved the pointer since
    /// the remote user pointed at a place, it goes back there first. A game does exactly that
    /// when a click takes the focus away from it: it puts the pointer back where it was before
    /// the game took it, between the press and the release.</summary>
    public void Settle(bool buttonHeld)
    {
        if (_asked is not { } place || device.Position is not { } now || now == place) return;
        PointAt(place.X, place.Y, buttonHeld);
    }
}

/// <summary>The Windows mouse pointer.</summary>
internal sealed class NativePointer : IPointerDevice
{
    // Holds every place a pointer can be, for when Windows does not report a confinement.
    private static readonly Rectangle Everywhere = Rectangle.FromLTRB(int.MinValue / 2, int.MinValue / 2, int.MaxValue / 2, int.MaxValue / 2);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out RECT rectangle);
    [DllImport("user32.dll")] private static extern bool ClipCursor(IntPtr rectangle); // null: no confinement

    public (int X, int Y)? Position => GetCursorPos(out var point) ? (point.X, point.Y) : null;

    public Rectangle Confinement =>
        GetClipCursor(out var r) && r.Right > r.Left && r.Bottom > r.Top ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Everywhere;

    public void Free() => ClipCursor(IntPtr.Zero);

    public void MoveTo(int x, int y) => SetCursorPos(x, y);
}
