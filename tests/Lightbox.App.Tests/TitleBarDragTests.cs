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
        bar.RaiseEvent(new PointerEventArgs(
            InputElement.PointerMovedEvent, bar, pen, w, at + new Point(60, 30), 16,
            Down(PointerUpdateKind.Other), KeyModifiers.None));

        Assert.Equal(before, w.Position);
    }
}
