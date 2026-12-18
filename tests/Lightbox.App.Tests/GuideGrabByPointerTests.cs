using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lightbox.App.ViewModels;
using Lightbox.Core.Documents;

namespace Lightbox.App.Tests;

/// <summary>
/// A guide is picked up and moved with a real press and drag on the canvas.
/// </summary>
/// <remarks>
/// <c>RulerAndGuideEditTests</c> checks the switch that allows a grab, never a
/// grab: every test there sets a flag and reads <c>GuideDragEnabled</c>. These go
/// through the headless window's own mouse, so the press meets the canvas's
/// handlers in the order an artist's would.
/// </remarks>
[Collection("BrushState")]
public class GuideGrabByPointerTests(ITestOutputHelper output) : BrushStateIsolated
{
    private static (Views.MainWindow Window, MainViewModel Vm, Rendering.CanvasControl Canvas) Open()
    {
        var window = new Views.MainWindow { Width = 1400, Height = 900 };
        window.Show();
        Pump(window);
        var vm = (MainViewModel)window.DataContext!;
        vm.NewDocument(new NewDocumentSettings("Guides", 800, 600, 12, 72, "#ffffff", false));
        Pump(window);
        var canvas = window.GetVisualDescendants().OfType<Rendering.CanvasControl>().First();
        return (window, vm, canvas);
    }

    private static void Pump(Layoutable? settle = null)
    {
        Dispatcher.UIThread.RunJobs();
        settle?.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Press on the guide at stroke (x, y), drag 40 pixels down the screen, let go.</summary>
    private void DragDown(Views.MainWindow window, Rendering.CanvasControl canvas, double x, double y)
    {
        var (vx, vy) = canvas.DocToView(x, y);
        var at = canvas.TranslatePoint(new Point(vx, vy), window)!.Value;
        output.WriteLine($"guide at stroke ({x},{y}) is view ({vx:F1},{vy:F1}), window {at}; grab enabled {canvas.GuideDragEnabled}");
        window.MouseMove(at, RawInputModifiers.None);
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
        Pump(window);
        for (var i = 1; i <= 4; i++)
        {
            window.MouseMove(at + new Point(0, 10 * i), RawInputModifiers.LeftMouseButton);
            Pump(window);
        }
        window.MouseUp(at + new Point(0, 40), MouseButton.Left, RawInputModifiers.None);
        Pump(window);
    }

    [AvaloniaFact]
    public void TheMoveToolDragsAGuide()
    {
        var (window, vm, canvas) = Open();
        vm.AddGuide(GuideKind.Line, 0, 100);
        vm.ActiveTool = ToolId.Move;
        Pump(window);

        DragDown(window, canvas, 200, 100);

        output.WriteLine($"guide now at y {vm.Guides[0].Y}");
        Assert.True(vm.Guides[0].Y > 100.5, $"the guide stayed at y {vm.Guides[0].Y}");
    }

    [AvaloniaFact]
    public void TheArrowDragsAGuide()
    {
        var (window, vm, canvas) = Open();
        vm.AddGuide(GuideKind.Line, 0, 100);
        vm.ActiveTool = ToolId.Arrow;
        Pump(window);

        DragDown(window, canvas, 200, 100);

        output.WriteLine($"guide now at y {vm.Guides[0].Y}");
        Assert.True(vm.Guides[0].Y > 100.5, $"the guide stayed at y {vm.Guides[0].Y}");
    }

    [AvaloniaFact]
    public void GuidesShownAgainCanBeGrabbedWithTheToolAlreadyInHand()
    {
        var (window, vm, canvas) = Open();
        vm.AddGuide(GuideKind.Line, 0, 100);
        vm.ActiveTool = ToolId.Move;
        vm.Workspace.GuidesVisible = false;
        Pump(window);
        vm.Workspace.GuidesVisible = true;
        Pump(window);

        DragDown(window, canvas, 200, 100);

        output.WriteLine($"guide now at y {vm.Guides[0].Y}");
        Assert.True(vm.Guides[0].Y > 100.5, $"the guide stayed at y {vm.Guides[0].Y}");
    }

    [AvaloniaFact]
    public void AGuideIsDraggedOnPaperGrownLeftAndUp()
    {
        var (window, vm, canvas) = Open();
        var choice = new ResizeDialogViewModel(vm.Doc.Scene, ResizeMode.Canvas) { Anchor = ResizeAnchor.BottomRight };
        choice.Width = vm.Doc.Scene.Width + 120;
        choice.Height = vm.Doc.Scene.Height + 80;
        Assert.True(vm.ApplyResize(choice));
        vm.AddGuide(GuideKind.Line, 0, -40);
        vm.ActiveTool = ToolId.Move;
        Pump(window);

        DragDown(window, canvas, 0, -40);

        output.WriteLine($"guide now at y {vm.Guides[0].Y}");
        Assert.True(vm.Guides[0].Y > -39.5, $"the guide stayed at y {vm.Guides[0].Y}");
    }
}
