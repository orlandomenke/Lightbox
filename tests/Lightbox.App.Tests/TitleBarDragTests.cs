using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Lightbox.App.Views;
using Xunit;

namespace Lightbox.App.Tests;

/// <summary>
/// Moving the window by its title bar, which is ours (the system chrome is off).
/// </summary>
/// <remarks>
/// <b>B507.</b> Avalonia's Win32 <c>BeginMoveDrag</c> serves only the
/// primary pointer: for any other it throws "BeginMoveDrag Failed" from inside
/// a dispatcher callback, where nothing can catch it, and the app dies. A pen
/// whose driver also emulates a mouse is two devices, and the second is not
/// primary — the owner's tablet press on the title bar was a crash. The
/// headless platform's move is a no-op either way, so these tests pin the half
/// that can be seen: a non-primary press never reaches the system move and
/// moves the window itself instead.
/// </remarks>
[Collection("BrushState")]
public sealed class TitleBarDragTests : BrushStateIsolated
{
    private static (MainWindow Window, Border Bar) Open()
    {
        var window = new MainWindow { Width = 1200, Height = 800 };
        window.Show();
        for (var i = 0; i < 4; i++) Dispatcher.UIThread.RunJobs();
        window.WindowState = WindowState.Normal;
        window.Position = new PixelPoint(100, 100);
        Dispatcher.UIThread.RunJobs();
        return (window, window.FindControl<Border>("TitleBar")!);
    }

    private static PointerPointProperties Down(PointerUpdateKind kind) =>
        new(RawInputModifiers.LeftMouseButton, kind);

    /// <summary>A bare spot on the bar: right of the menu, left of the caption buttons.</summary>
    private static Point BareSpot(MainWindow w, Border bar) =>
        bar.TranslatePoint(new Point(bar.Bounds.Width / 2, bar.Bounds.Height / 2), w)!.Value;

    [AvaloniaFact]
    public void APenThatIsNotThePrimaryPointerStillMovesTheWindow()
    {
        var (w, bar) = Open();
        var pen = new Pointer(Pointer.GetNextFreeId(), PointerType.Pen, isPrimary: false);
        var at = BareSpot(w, bar);
        var before = w.Position;

        bar.RaiseEvent(new PointerPressedEventArgs(
            bar, pen, w, at, 0, Down(PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        Dispatcher.UIThread.RunJobs();
        bar.RaiseEvent(new PointerEventArgs(
            InputElement.PointerMovedEvent, bar, pen, w, at + new Point(60, 30), 16,
            Down(PointerUpdateKind.Other), KeyModifiers.None));
        bar.RaiseEvent(new PointerReleasedEventArgs(
            bar, pen, w, at + new Point(60, 30), 32,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left));

        Assert.Equal(before + new PixelPoint(60, 30), w.Position);

        // Released: a later move with no press behind it does not drag.
        bar.RaiseEvent(new PointerEventArgs(
            InputElement.PointerMovedEvent, bar, pen, w, at + new Point(200, 200), 48,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None));
        Assert.Equal(before + new PixelPoint(60, 30), w.Position);
    }

    /// <summary>
    /// Snapping (drag to the top to maximise, to a side to take half the
    /// screen) belongs to Windows' own move loop, so a pen press hands the move
    /// to it — the call Avalonia makes for the mouse, minus the primary-only
    /// check that made B507 a crash. The window does not also follow the pen
    /// itself afterwards.
    /// </summary>
    [AvaloniaFact]
    public void APenPressHandsTheMoveToWindowsSoItSnaps()
    {
        var (w, bar) = Open();
        var calls = 0;
        w.SystemMove = () => { calls++; w.Position += new PixelPoint(50, 0); return true; };
        var pen = new Pointer(Pointer.GetNextFreeId(), PointerType.Pen, isPrimary: false);
        var at = BareSpot(w, bar);
        var before = w.Position;

        bar.RaiseEvent(new PointerPressedEventArgs(
            bar, pen, w, at, 0, Down(PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        Dispatcher.UIThread.RunJobs();
        bar.RaiseEvent(new PointerEventArgs(
            InputElement.PointerMovedEvent, bar, pen, w, at + new Point(60, 30), 16,
            Down(PointerUpdateKind.Other), KeyModifiers.None));

        Assert.Equal(1, calls);
        Assert.Equal(before + new PixelPoint(50, 0), w.Position);
    }

    /// <summary>
    /// If Windows' loop returns at once without moving anything — a pen it does
    /// not see as a held button — the drag falls back to the move this window
    /// does itself, so the pen is never left with a title bar that ignores it.
    /// </summary>
    [AvaloniaFact]
    public void ASystemMoveThatMovedNothingFallsBackToMovingHere()
    {
        var (w, bar) = Open();
        w.SystemMove = () => true;
        var pen = new Pointer(Pointer.GetNextFreeId(), PointerType.Pen, isPrimary: false);
        var at = BareSpot(w, bar);
        var before = w.Position;

        bar.RaiseEvent(new PointerPressedEventArgs(
            bar, pen, w, at, 0, Down(PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        Dispatcher.UIThread.RunJobs();
        bar.RaiseEvent(new PointerEventArgs(
            InputElement.PointerMovedEvent, bar, pen, w, at + new Point(60, 30), 16,
            Down(PointerUpdateKind.Other), KeyModifiers.None));

        Assert.Equal(before + new PixelPoint(60, 30), w.Position);
    }

    /// <summary>
    /// A plain tap: Windows' loop returns with the pen already up and nothing
    /// moved. The fallback must not hold the pen captured, or the next tap — on
    /// the menu, a caption button — lands on the title bar instead.
    /// </summary>
    [AvaloniaFact]
    public void ATapOnTheTitleBarDoesNotKeepHoldOfThePen()
    {
        var (w, bar) = Open();
        w.SystemMove = () => true;
        var pen = new Pointer(Pointer.GetNextFreeId(), PointerType.Pen, isPrimary: false);

        bar.RaiseEvent(new PointerPressedEventArgs(
            bar, pen, w, BareSpot(w, bar), 0, Down(PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        Dispatcher.UIThread.RunJobs();

        Assert.Null(pen.Captured);
    }

    /// <summary>A maximised window is Windows' to drag off its screen: its loop
    /// restores the window under the pen, which is half of what snapping is.</summary>
    [AvaloniaFact]
    public void AMaximisedWindowHandsAPenDragToWindows()
    {
        var (w, bar) = Open();
        w.WindowState = WindowState.Maximized;
        Dispatcher.UIThread.RunJobs();
        var calls = 0;
        w.SystemMove = () => { calls++; return true; };
        var pen = new Pointer(Pointer.GetNextFreeId(), PointerType.Pen, isPrimary: false);

        bar.RaiseEvent(new PointerPressedEventArgs(
            bar, pen, w, BareSpot(w, bar), 0, Down(PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, calls);
    }

    [AvaloniaFact]
    public void AMaximisedWindowIsNotDraggedOffItsScreen()
    {
        var (w, bar) = Open();
        w.WindowState = WindowState.Maximized;
        Dispatcher.UIThread.RunJobs();
        var pen = new Pointer(Pointer.GetNextFreeId(), PointerType.Pen, isPrimary: false);
        var at = BareSpot(w, bar);
        var before = w.Position;

        bar.RaiseEvent(new PointerPressedEventArgs(
            bar, pen, w, at, 0, Down(PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        Dispatcher.UIThread.RunJobs();
        bar.RaiseEvent(new PointerEventArgs(
            InputElement.PointerMovedEvent, bar, pen, w, at + new Point(60, 30), 16,
            Down(PointerUpdateKind.Other), KeyModifiers.None));

        Assert.Equal(before, w.Position);
    }
}
