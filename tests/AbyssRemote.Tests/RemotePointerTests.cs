using System.Drawing;
using AbyssRemote.Host;

namespace AbyssRemote.Tests;

/// <summary>A remote user points at a place on the screen. These tests run on a pretend screen
/// that treats the pointer the way Windows does, with a pretend game that holds the mouse the
/// way a game does: confined to its window, and put back when the game loses the focus. The
/// real mouse is never moved.</summary>
[TestClass]
public sealed class RemotePointerTests
{
    /// <summary>Three monitors side by side, and a game in a window on the middle one.</summary>
    private static readonly Rectangle Desktop = Rectangle.FromLTRB(-1920, 0, 5888, 1564);
    private static readonly Rectangle GameWindow = Rectangle.FromLTRB(995, 560, 2275, 1280);
    private static readonly (int X, int Y) MiddleOfGame = (1635, 920);
    private static readonly (int X, int Y) OtherWindow = (3000, 400);

    private sealed class PretendScreen : IPointerDevice
    {
        public Rectangle Confinement { get; private set; } = Desktop;
        public (int X, int Y)? Position { get; private set; } = (100, 100);
        public int Freed { get; private set; }
        public int Moves { get; private set; }

        public void Free()
        {
            Freed++;
            Confinement = Desktop;
        }

        /// <summary>Like Windows: the pointer never leaves its confinement.</summary>
        public void MoveTo(int x, int y)
        {
            Moves++;
            Position = (Math.Clamp(x, Confinement.Left, Confinement.Right - 1), Math.Clamp(y, Confinement.Top, Confinement.Bottom - 1));
        }

        /// <summary>A game takes the mouse: confined to its window, in the middle of it.</summary>
        public void GameTakesTheMouse()
        {
            Confinement = GameWindow;
            Position = MiddleOfGame;
        }

        /// <summary>The game lost the focus: it lets the mouse go and puts the pointer back.</summary>
        public void GameLosesTheFocus()
        {
            Confinement = Desktop;
            Position = MiddleOfGame;
        }

        /// <summary>The lock screen or a secure prompt: Windows does not say where the pointer is.</summary>
        public void Hide() => Position = null;
    }

    [TestMethod]
    public void ThePretendScreenKeepsAConfinedPointerInLikeWindows()
    {
        var screen = new PretendScreen();
        screen.GameTakesTheMouse();
        screen.MoveTo(OtherWindow.X, OtherWindow.Y);
        Assert.AreEqual((GameWindow.Right - 1, GameWindow.Top), screen.Position, "moved as far as the game's window goes, no further");
    }

    [TestMethod]
    public void ATapOutsideAGameThatHoldsTheMouseGoesWhereItWasTapped()
    {
        var screen = new PretendScreen();
        var pointer = new RemotePointer(screen);
        screen.GameTakesTheMouse();

        pointer.PointAt(OtherWindow.X, OtherWindow.Y, buttonHeld: false);

        Assert.AreEqual(OtherWindow, screen.Position);
        Assert.AreEqual(1, screen.Freed, "the mouse was taken back from the game");
    }

    [TestMethod]
    public void ATapInsideTheGameLeavesTheGameItsMouse()
    {
        var screen = new PretendScreen();
        var pointer = new RemotePointer(screen);
        screen.GameTakesTheMouse();

        pointer.PointAt(1200, 700, buttonHeld: false);

        Assert.AreEqual((1200, 700), screen.Position);
        Assert.AreEqual(0, screen.Freed);
        Assert.AreEqual(GameWindow, screen.Confinement);
    }

    [TestMethod]
    public void WithNothingHoldingTheMouseItIsJustMoved()
    {
        var screen = new PretendScreen();
        var pointer = new RemotePointer(screen);
        pointer.PointAt(-1900, 1500, buttonHeld: false); // the far corner of the left monitor
        Assert.AreEqual((-1900, 1500), screen.Position);
        Assert.AreEqual(0, screen.Freed);
    }

    [TestMethod]
    public void TheButtonIsReleasedWhereTheUserPointedThoughTheGamePutThePointerBack()
    {
        var screen = new PretendScreen();
        var pointer = new RemotePointer(screen);
        screen.GameTakesTheMouse();

        // A tap on another window: point, press, and the press takes the focus from the game.
        pointer.PointAt(OtherWindow.X, OtherWindow.Y, buttonHeld: false);
        pointer.Settle(buttonHeld: false);
        Assert.AreEqual(1, screen.Moves, "nothing moved the pointer, so the press needs no second move");
        screen.GameLosesTheFocus();
        Assert.AreEqual(MiddleOfGame, screen.Position, "the game put the pointer back into its window");

        pointer.Settle(buttonHeld: true); // before the release
        Assert.AreEqual(OtherWindow, screen.Position, "the release completes the click where it began");
    }

    [TestMethod]
    public void AConfinementThatStartsDuringADragStays()
    {
        var screen = new PretendScreen();
        var pointer = new RemotePointer(screen);
        pointer.PointAt(1200, 700, buttonHeld: false);
        screen.GameTakesTheMouse(); // the program's answer to the button that is now held down

        pointer.PointAt(OtherWindow.X, OtherWindow.Y, buttonHeld: true);

        Assert.AreEqual(0, screen.Freed);
        Assert.AreEqual((GameWindow.Right - 1, GameWindow.Top), screen.Position, "as far as the program allows");
    }

    [TestMethod]
    public void AfterAMoveByAmountThereIsNoPlaceToGoBackTo()
    {
        var screen = new PretendScreen();
        var pointer = new RemotePointer(screen);
        pointer.PointAt(OtherWindow.X, OtherWindow.Y, buttonHeld: false);
        pointer.MovedByAmount(); // a trackpad or a game's camera took over
        screen.GameLosesTheFocus();
        int moves = screen.Moves;

        pointer.Settle(buttonHeld: false);

        Assert.AreEqual(moves, screen.Moves);
        Assert.AreEqual(MiddleOfGame, screen.Position);
    }

    [TestMethod]
    public void BeforeTheUserPointedAnywhereNothingIsMoved()
    {
        var screen = new PretendScreen();
        var pointer = new RemotePointer(screen);
        pointer.Settle(buttonHeld: false);
        Assert.AreEqual(0, screen.Moves);
    }

    [TestMethod]
    public void NothingIsMovedWhileWindowsWillNotSayWhereThePointerIs()
    {
        var screen = new PretendScreen();
        var pointer = new RemotePointer(screen);
        pointer.PointAt(OtherWindow.X, OtherWindow.Y, buttonHeld: false);
        screen.Hide();
        int moves = screen.Moves;

        pointer.Settle(buttonHeld: false);

        Assert.AreEqual(moves, screen.Moves);
    }

    /// <summary>Reads the real pointer, which moves nothing: the calls into Windows work, and
    /// what comes back is usable on a desktop and in a session without one.</summary>
    [TestMethod]
    public void TheRealPointerCanBeReadWithoutMovingIt()
    {
        var real = new NativePointer();
        var area = real.Confinement;
        Assert.IsTrue(area.Width > 0 && area.Height > 0, $"a usable confinement: {area}");
        if (real.Position is { } place)
            Assert.IsTrue(place.X is > -100_000 and < 100_000 && place.Y is > -100_000 and < 100_000, $"a place on a desktop: {place}");
    }
}
