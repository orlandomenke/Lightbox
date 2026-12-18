using Avalonia.Headless.XUnit;
using Lightbox.App.Rendering;
using Lightbox.App.ViewModels;
using Lightbox.Core.Documents;
using SkiaSharp;

namespace Lightbox.App.Tests;

/// <summary>
/// On paper grown left or up, a transform shows the drawing moving while it is dragged.
/// </summary>
/// <remarks>
/// The published frame is in surface pixels — the record moved by the page's
/// corner, <c>(-Scene.Left, -Scene.Top)</c> — while the preview's matrix and its
/// repaint region are worked out from the strokes, in stroke coordinates. At a
/// zero corner the two coincide, which is why <c>TransformPreviewBoundsTests</c>
/// cannot see the difference; every test here grows the paper first.
/// </remarks>
[Collection("BrushState")]
public class GrownPaperTransformPreviewTests(ITestOutputHelper output) : BrushStateIsolated
{
    private const int GrewX = 120, GrewY = 80;

    /// <summary>A black bar along stroke y -40, from x -60 to 120, on paper grown 120 left and 80 up.</summary>
    private static MainViewModel Painted()
    {
        var vm = new MainViewModel();
        vm.NewDocument(new NewDocumentSettings("Grown", 400, 300, 12, 72, "#ffffff", true));
        var choice = new ResizeDialogViewModel(vm.Doc.Scene, ResizeMode.Canvas) { Anchor = ResizeAnchor.BottomRight };
        choice.Width = 400 + GrewX;
        choice.Height = 300 + GrewY;
        Assert.True(vm.ApplyResize(choice));
        Assert.Equal((-GrewX, -GrewY), (vm.Doc.Scene.Left, vm.Doc.Scene.Top));

        vm.SmoothStrokes = false;
        vm.ColorHex = "#000000";
        vm.BrushSize = 30;
        vm.BrushHardness = 1;
        vm.BrushOpacity = 1;
        vm.BrushFlow = 1;
        vm.AntiAliasing = false;
        vm.BeginStroke(-60, -40, 1);
        vm.MoveStroke(120, -40, 1);
        vm.EndStroke();
        return vm;
    }

    private static SKBitmap Published(MainViewModel vm)
    {
        RenderSnapshot? latest = null;
        void Capture(RenderSnapshot s) => latest = s;
        vm.SnapshotChanged += Capture;
        vm.PublishSnapshot();
        vm.SnapshotChanged -= Capture;
        return SKBitmap.FromImage(latest!.Image);
    }

    /// <summary>Surface pixel of a stroke point.</summary>
    private static (int X, int Y) Surface(double x, double y) => ((int)x + GrewX, (int)y + GrewY);

    [AvaloniaFact]
    public void AMoveDragShowsTheDrawingWhereItIsDragged()
    {
        var vm = Painted();
        using (var settled = Published(vm))
        {
            var (bx, by) = Surface(30, -40);
            Assert.True(settled.GetPixel(bx, by).Alpha > 0, "the bar is not where it was drawn before the drag");
        }

        Assert.True(vm.BeginMove(30, -40, wholeLayer: false));
        vm.UpdateMove(30, 100, axisLock: false); // drag down by 140
        using var bmp = Published(vm);

        var (nx, ny) = Surface(30, 100);
        var (ox, oy) = Surface(30, -40);
        output.WriteLine($"clip {vm.LastPublishClip}; alpha at the new place {bmp.GetPixel(nx, ny).Alpha}, at the old {bmp.GetPixel(ox, oy).Alpha}");
        Assert.True(bmp.GetPixel(nx, ny).Alpha > 0, "while dragging, the drawing is not shown where it is dragged to");
        Assert.Equal(0, bmp.GetPixel(ox, oy).Alpha);
    }

    /// <summary>
    /// A turn shows where its pivot is: a move looks the same in both spaces,
    /// a quarter turn about the bar's middle does not.
    /// </summary>
    [AvaloniaFact]
    public void ATurnIsPreviewedAboutThePivotOnTheDrawing()
    {
        var vm = Painted();
        _ = Published(vm);

        Assert.True(vm.BeginTransform());
        // The gizmo's matrix, in stroke coordinates: a quarter turn about (30, -40).
        vm.PreviewTransform(SKMatrix.CreateRotationDegrees(90, 30, -40));
        using var bmp = Published(vm);

        // Upright through the pivot now: 30 above and below it, not 30 either side.
        foreach (var (label, x, y, present) in new[]
                 {
                     ("above the pivot", 30.0, -70.0, true), ("below the pivot", 30.0, -10.0, true),
                     ("left of the pivot", 0.0, -40.0, false), ("right of the pivot", 60.0, -40.0, false),
                 })
        {
            var (px, py) = Surface(x, y);
            var alpha = bmp.GetPixel(px, py).Alpha;
            output.WriteLine($"{label} (stroke {x},{y}): alpha {alpha}");
            Assert.True(present ? alpha > 0 : alpha == 0, $"{label} the alpha is {alpha}");
        }
    }

    /// <summary>
    /// A band pass is a crop drawn from the origin, so only where it lands moves
    /// onto the surface; conjugating it like a whole-page matrix put a scaled
    /// band <c>(scale - 1) × corner</c> away from the drawing.
    /// </summary>
    [AvaloniaFact]
    public void ABandStretchIsPreviewedWhereTheBandLands()
    {
        var vm = Painted();
        _ = Published(vm);

        Assert.True(vm.BeginTransform());
        // The gizmo's band: the crop round the bar, stretched to twice its height,
        // its top at stroke y -100.
        vm.PreviewTransformBands([(new SKRectI(-80, -60, 140, -20), SKMatrix.CreateScaleTranslation(1, 2, -80, -100))]);
        using var bmp = Published(vm);

        // The bar sat 20 below the crop's top; stretched, 40 below the band's.
        var (px, py) = Surface(30, -60);
        var alpha = bmp.GetPixel(px, py).Alpha;
        output.WriteLine($"stretched bar at stroke (30,-60): alpha {alpha}");
        Assert.True(alpha > 0, "the stretched band is not drawn where it lands");
    }

    [AvaloniaFact]
    public void SuccessiveDragStepsLeaveNothingBehind()
    {
        var vm = Painted();
        _ = Published(vm);

        Assert.True(vm.BeginMove(30, -40, wholeLayer: false));
        vm.UpdateMove(30, 30, axisLock: false);
        using (Published(vm)) { }
        vm.UpdateMove(30, 100, axisLock: false);
        using var bmp = Published(vm);

        foreach (var (label, y, present) in new[] { ("new", 100.0, true), ("first step", 30.0, false), ("start", -40.0, false) })
        {
            var (px, py) = Surface(30, y);
            var alpha = bmp.GetPixel(px, py).Alpha;
            output.WriteLine($"{label}: alpha {alpha}");
            Assert.True(present ? alpha > 0 : alpha == 0, $"at the {label} position the alpha is {alpha}");
        }
    }
}
