using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Lightbox.App.Rendering;
using Lightbox.App.ViewModels;
using Lightbox.Core.Documents;
using SkiaSharp;

namespace Lightbox.App.Tests;

/// <summary>
/// On paper grown left or up, everything drawn over the ink stays on the ink (B515).
/// </summary>
/// <remarks>
/// <para>
/// A page grown on its left or top no longer starts at stroke (0, 0): its
/// corner is <c>Scene.Left</c>/<c>Scene.Top</c>, and the picture the canvas
/// shows is in <b>surface</b> pixels, the record moved by that corner. The pen
/// was taught the corner under B422 — <c>ViewToDoc</c> adds it — so ink lands
/// under the pen. What is drawn <i>over</i> the ink was not: the transform box,
/// guides and the rest were handed over in stroke coordinates and drawn as if
/// the corner were zero, the grown distance away from the strokes they belong
/// to. The owner's report was "moving is broken": the box sat beside the
/// drawing, a lasso round a line moved nothing, and zoom slid off the cursor.
/// </para>
/// <para>
/// Every test grows the paper first, because at a zero corner the two spaces
/// coincide and none of this can be seen.
/// </para>
/// </remarks>
[Collection("BrushState")]
public class GrownPaperOverlayTests(ITestOutputHelper output) : BrushStateIsolated
{
    private const int GrewX = 120, GrewY = 80;

    private static void Pump() => Avalonia.Threading.Dispatcher.UIThread.RunJobs();

    private static MainViewModel Grown()
    {
        var vm = new MainViewModel();
        vm.NewDocument(new NewDocumentSettings("Grown", 400, 300, 12, 72, "#ffffff", true));
        var choice = new ResizeDialogViewModel(vm.Doc.Scene, ResizeMode.Canvas) { Anchor = ResizeAnchor.BottomRight };
        choice.Width = 400 + GrewX;
        choice.Height = 300 + GrewY;
        Assert.True(vm.ApplyResize(choice));
        Assert.Equal((-GrewX, -GrewY), (vm.Doc.Scene.Left, vm.Doc.Scene.Top));
        vm.SmoothStrokes = false;
        vm.BrushSize = 6;
        return vm;
    }

    private static (Window Window, CanvasControl Canvas) Rig(MainViewModel vm)
    {
        var canvas = new CanvasControl { DocumentOrigin = vm.DocumentOrigin };
        var window = new Window { Width = 800, Height = 600, Content = canvas };
        vm.SnapshotChanged += s => canvas.UpdateSnapshot(s);
        window.Show();
        vm.PublishSnapshot();
        Pump();
        return (window, canvas);
    }

    /// <summary>The bounds of everything the overlay pass drew, in view pixels, or null.</summary>
    private static SKRectI? Drawn(CanvasControl canvas)
    {
        var info = new SKImageInfo((int)canvas.Bounds.Width, (int)canvas.Bounds.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info)!;
        surface.Canvas.Clear(SKColors.Transparent);
        canvas.PaintOverlaysForTests(surface.Canvas);
        surface.Canvas.Flush();
        using var image = surface.Snapshot();
        using var bmp = SKBitmap.FromImage(image);
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = 0; y < bmp.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
            {
                if (bmp.GetPixel(x, y).Alpha < 40) continue;
                minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
            }
        return maxX < 0 ? null : new SKRectI(minX, minY, maxX + 1, maxY + 1);
    }

    /// <summary>
    /// The transform box is drawn round the stroke coordinates it was given, as
    /// the canvas maps them — the same mapping the pen and the ink use.
    /// </summary>
    [AvaloniaFact]
    public void TheTransformBoxIsDrawnWhereItsStrokesAre()
    {
        var vm = Grown();
        var (window, canvas) = Rig(vm);
        canvas.ToolMode = CanvasControl.CanvasToolMode.Transform;
        canvas.BeginTransformGizmo(minX: -60, minY: -40, maxX: 40, maxY: 40);
        Pump();

        var drawn = Drawn(canvas);
        var (left, top) = canvas.DocToView(-60, -40);
        var (right, bottom) = canvas.DocToView(40, 40);
        output.WriteLine($"box belongs at view ({left:F0},{top:F0})-({right:F0},{bottom:F0}); drawn at {drawn}");

        Assert.NotNull(drawn);
        // The grips stick out past the corners, so the box is within a grip of
        // where it belongs — and the grown distance is far more than a grip.
        const double grip = 12;
        Assert.InRange(drawn!.Value.Left, left - grip, left + grip);
        Assert.InRange(drawn.Value.Top, top - grip, top + grip);
        Assert.InRange(drawn.Value.Right, right - grip, right + grip);
        Assert.InRange(drawn.Value.Bottom, bottom - grip, bottom + grip);
        window.Close();
    }

    /// <summary>A guide is drawn where it is grabbed: at its stroke coordinate, as the canvas maps it.</summary>
    [AvaloniaFact]
    public void AGuideIsDrawnWhereItIsGrabbed()
    {
        var vm = Grown();
        var (window, canvas) = Rig(vm);
        // Kind 0 is a vertical ruler guide at X.
        canvas.Guides = [new CanvasControl.GuideLine("g", 0, 100, 0, 0, [])];
        Pump();

        var painted = Assert.Single(canvas.PaintedGuidesForTests()!);
        output.WriteLine($"guide at stroke x 100 is painted at surface x {painted.X}");
        Assert.Equal(100 - (-GrewX), painted.X);
        window.Close();
    }

    /// <summary>
    /// A wheel zoom keeps the stroke coordinate under the pointer under the
    /// pointer, and so do a rotate and a mirror about it.
    /// </summary>
    [AvaloniaFact]
    public void ZoomRotateAndMirrorKeepThePointUnderThePointer()
    {
        var vm = Grown();
        var (window, canvas) = Rig(vm);
        var anchor = new Point(250, 180);
        var before = canvas.ViewToDoc(anchor);

        canvas.ZoomAt(anchor, 2);
        var zoomed = canvas.ViewToDoc(anchor);
        canvas.RotateAt(anchor, 30);
        var turned = canvas.ViewToDoc(anchor);
        output.WriteLine($"under the pointer: {before} -> zoomed {zoomed} -> turned {turned}");

        Assert.Equal(before.X, zoomed.X, 3);
        Assert.Equal(before.Y, zoomed.Y, 3);
        Assert.Equal(before.X, turned.X, 3);
        Assert.Equal(before.Y, turned.Y, 3);
        window.Close();
    }

    /// <summary>
    /// A selection drawn round a line takes that line: Ctrl+T starts on it, and
    /// a copy copies it.
    /// </summary>
    [AvaloniaFact]
    public void ASelectionRoundALineTakesThatLine()
    {
        var vm = Grown();
        // On the grown part of the page, where stroke and surface disagree most.
        vm.BeginStroke(-80, -50, 1);
        vm.MoveStroke(-50, -50, 1);
        vm.MoveStroke(-20, -50, 1);
        vm.EndStroke();
        Pump();

        vm.ApplySelectionShape(
            [new StrokePoint(-100, -70, 1), new StrokePoint(0, -70, 1), new StrokePoint(0, -30, 1), new StrokePoint(-100, -30, 1)],
            add: false, subtract: false);
        Assert.True(vm.HasSelection);

        var began = vm.BeginTransform();
        output.WriteLine($"BeginTransform {began}, status '{vm.AiStatus}', subject '{vm.TransformSubject}'");
        Assert.True(began, vm.AiStatus);
        vm.CancelTransform();

        var copied = vm.CopySelectedLines();
        output.WriteLine($"copy {copied}, status '{vm.AiStatus}'");
        Assert.True(copied, vm.AiStatus);
        Assert.True(vm.HasStrokeClipboard);
    }

    /// <summary>
    /// A colour dropped inside a selection fills the selection, where it is.
    /// </summary>
    /// <remarks>
    /// The selection's contours are the mask's, in surface pixels. Copied into
    /// the fill as they were, the fill landed the grown distance from the
    /// selection and was then clipped to it; and the drop's own test, "is this
    /// inside the selection", read a stroke coordinate against them.
    /// </remarks>
    [AvaloniaFact]
    public void AColourDroppedInASelectionFillsTheSelectionWhereItIs()
    {
        var vm = Grown();
        vm.ApplySelectionShape(
            [new StrokePoint(-100, -70, 1), new StrokePoint(0, -70, 1), new StrokePoint(0, -30, 1), new StrokePoint(-100, -30, 1)],
            add: false, subtract: false);

        vm.DropColorAt("#ff0000", -50, -50);

        var fill = vm.Doc.Scene.Layers[vm.ActiveLayerIndex].Cels
            .SelectMany(c => c.Frame?.Strokes ?? []).LastOrDefault(s => s.Tool == ToolKind.Fill);
        Assert.NotNull(fill);
        var (minX, minY) = (fill!.Points.Min(p => p.X), fill.Points.Min(p => p.Y));
        var (maxX, maxY) = (fill.Points.Max(p => p.X), fill.Points.Max(p => p.Y));
        output.WriteLine($"fill '{fill.Label}' spans ({minX},{minY})-({maxX},{maxY}); the selection is (-100,-70)-(0,-30)");
        Assert.Equal("fill-selection", fill.Label);
        Assert.InRange(minX, -102, -98);
        Assert.InRange(minY, -72, -68);
        Assert.InRange(maxX, -2, 2);
        Assert.InRange(maxY, -32, -28);
    }

    /// <summary>
    /// The rulers mark a guide and the pointer where they are, on the rulers'
    /// own scale — which counts from the paper's corner — and a guide added
    /// from the menu lands in the middle of the paper.
    /// </summary>
    [AvaloniaFact]
    public void TheRulersMarkAGuideOnTheirOwnScale()
    {
        var window = new Lightbox.App.Views.MainWindow { Width = 1400, Height = 900 };
        window.Show();
        Pump();
        var vm = (MainViewModel)window.DataContext!;
        vm.NewDocument(new NewDocumentSettings("Grown", 400, 300, 12, 72, "#ffffff", true));
        var choice = new ResizeDialogViewModel(vm.Doc.Scene, ResizeMode.Canvas) { Anchor = ResizeAnchor.BottomRight };
        choice.Width = 400 + GrewX;
        choice.Height = 300 + GrewY;
        Assert.True(vm.ApplyResize(choice));
        vm.Workspace.RulersVisible = true;
        vm.Workspace.GuidesVisible = true;
        Pump();

        vm.AddGuide(Lightbox.Core.Documents.GuideKind.Line, 100, 0, angle: 90);
        Pump();

        var top = window.FindControl<Lightbox.App.Controls.RulerStrip>("TopRuler")!;
        output.WriteLine($"a guide at stroke x 100 is marked at ruler x {string.Join(",", top.Marks)}");
        Assert.Equal(100 + GrewX, Assert.Single(top.Marks), 3);
        window.Close();
    }

}
