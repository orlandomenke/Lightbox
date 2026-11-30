using Avalonia.Headless.XUnit;
using Lightbox.App.ViewModels;
using Lightbox.Core.Documents;
using Lightbox.Raster;
using SkiaSharp;

namespace Lightbox.App.Tests;

/// <summary>
/// Paper grown on its left or top, and the fast paths around the frame cache:
/// appending a stroke at pen-up, and the two ways undo repairs a mark's region —
/// putting back the saved pixels (Q167) and replaying the strokes that reach it
/// (B327).
/// </summary>
/// <remarks>
/// <para>
/// <b>What B409 left.</b> It made the cached picture of moved paper right by
/// rendering it with the paper's corner, and stood every one of these paths down
/// on such paper, because each indexed the bitmap as though the paper began at
/// stroke zero. So a grown document re-rendered the whole drawing from its
/// record at every pen-up and every undo: exact, and as slow as the drawing is
/// long — B327's 3 s per Ctrl+Z, back on exactly those documents.
/// </para>
/// <para>
/// <b>Two things are asserted every time, because either alone passes vacuously.</b>
/// That the path ran — the drop counter did not move — and that the pixels it
/// left are a render of the record with the paper's corner, byte for byte. A
/// test that checked only the pixels would pass on the stood-down code, which
/// rebuilds from the record and so is always right; one that checked only the
/// counter would pass on a fast path that patched the wrong rectangle.
/// </para>
/// <para>
/// Each grows the paper first. Until the corner moves the two coordinate spaces
/// coincide, and everything here passes whichever way the code is.
/// </para>
/// </remarks>
[Collection("BrushState")]
public class GrownPaperBoundedWorkTests(Xunit.ITestOutputHelper output) : BrushStateIsolated
{
    private const int GrewX = 40, GrewY = 30;

    private static void Pump() => Avalonia.Threading.Dispatcher.UIThread.RunJobs();

    private static MainViewModel GrownVm(int width = 200, int height = 160, bool grow = true)
    {
        var vm = new MainViewModel();
        vm.NewDocument(new NewDocumentSettings("Grown", width, height, 12, 72, "#ffffff", true));
        if (grow) Grow(vm);
        vm.SmoothStrokes = false;
        vm.ColorHex = "#000000";
        vm.BrushSize = 14;
        vm.BrushHardness = 1;
        vm.BrushOpacity = 1;
        vm.BrushFlow = 1;
        return vm;
    }

    private static void Grow(MainViewModel vm)
    {
        var choice = new ResizeDialogViewModel(vm.Doc.Scene, ResizeMode.Canvas)
        {
            Anchor = ResizeAnchor.BottomRight,
        };
        choice.Width = vm.Doc.Scene.Width + GrewX;
        choice.Height = vm.Doc.Scene.Height + GrewY;
        Assert.True(vm.ApplyResize(choice));
        Assert.Equal((-GrewX, -GrewY), (vm.Doc.Scene.Left, vm.Doc.Scene.Top));
    }

    private static void Stroke(MainViewModel vm, double x, double y, double dx, double dy)
    {
        vm.BeginStroke(x, y, 1);
        vm.MoveStroke(x + dx / 2, y + dy / 2, 1);
        vm.MoveStroke(x + dx, y + dy, 1);
        vm.EndStroke();
        Pump();
    }

    private static Frame Painted(MainViewModel vm) =>
        (Frame)vm.Doc.Scene.Layers[vm.ActiveLayerIndex].Cels[0].Frame!;

    private static void Warm(MainViewModel vm)
    {
        var scene = vm.Doc.Scene;
        vm.FrameCache.Get(Painted(vm), scene.Width, scene.Height);
    }

    /// <summary>The cached picture against a render of the record from nothing, with the paper's corner.</summary>
    private void AssertCacheIsTheRecord(MainViewModel vm, string when)
    {
        var frame = Painted(vm);
        var scene = vm.Doc.Scene;
        Assert.True(vm.FrameCache.Holds(frame.Id), $"{when}: the entry should still be held");
        var cached = vm.FrameCache.Get(frame, scene.Width, scene.Height);
        using var fresh = FrameRasterizer.Materialize(
            frame, scene.Width, scene.Height, origin: new SKPointI(scene.Left, scene.Top));
        var differ = 0;
        var a = cached.Bytes;
        var b = fresh.Bytes;
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++) if (a[i] != b[i]) differ++;
        output.WriteLine($"{when}: {differ} bytes differ from a render of the record");
        Assert.Equal((fresh.Width, fresh.Height), (cached.Width, cached.Height));
        Assert.Equal(0, differ);
    }

    [AvaloniaFact]
    public void AGrownDocumentPaintsAndUndoesInBoundedWork()
    {
        var vm = GrownVm();
        // One stroke in the old paper, one in the new margin (negative stroke
        // coordinates), one across the seam — overlapping, so a replay of the
        // wrong strokes or the wrong rectangle shows.
        Stroke(vm, 40, 40, 100, 30);
        Warm(vm);

        var drops = vm.FrameRenderDrops;
        Stroke(vm, -30, -20, 60, 40);
        Stroke(vm, 10, 60, -40, -70);
        output.WriteLine($"pen-ups dropped the drawing {vm.FrameRenderDrops - drops} times; why: {string.Join(", ", vm.FrameDropCallers)}");
        Assert.Equal(drops, vm.FrameRenderDrops);
        AssertCacheIsTheRecord(vm, "after painting");

        // Undo by putting back the saved pixels (Q167).
        var restores = vm.FrameRegionRestores;
        vm.UndoCommand.Execute(null);
        Pump();
        Assert.Equal(2, Painted(vm).Strokes.Count);
        output.WriteLine($"restores {vm.FrameRegionRestores - restores}, drops {vm.FrameRenderDrops - drops}");
        Assert.Equal(restores + 1, vm.FrameRegionRestores);
        Assert.Equal(drops, vm.FrameRenderDrops);
        AssertCacheIsTheRecord(vm, "after an undo from the saved pixels");

        // Undo by replaying the strokes that reach the region (B327).
        vm.MarkSnapshots.Clear();
        var repaints = vm.FrameRegionRepaints;
        vm.UndoCommand.Execute(null);
        Pump();
        Assert.Single(Painted(vm).Strokes);
        output.WriteLine($"repaints {vm.FrameRegionRepaints - repaints}, drops {vm.FrameRenderDrops - drops}");
        Assert.Equal(repaints + 1, vm.FrameRegionRepaints);
        Assert.Equal(drops, vm.FrameRenderDrops);
        AssertCacheIsTheRecord(vm, "after an undo by replay");

        // And redo, by the same replay.
        vm.MarkSnapshots.Clear();
        vm.RedoCommand.Execute(null);
        Pump();
        Assert.Equal(2, Painted(vm).Strokes.Count);
        Assert.Equal(drops, vm.FrameRenderDrops);
        AssertCacheIsTheRecord(vm, "after a redo");
    }

    /// <summary>
    /// B236 on grown paper: an eraser is asked whether it rubbed anything out by
    /// reading the cached pixels across the stamp. B409 stood the probe down with
    /// the append; with the append back, the probe has to read the right place —
    /// or a real erasure in the new margin is thrown away as having done nothing.
    /// </summary>
    [AvaloniaFact]
    public void AnErasureInTheNewMarginIsKeptAndBounded()
    {
        var vm = GrownVm();
        Stroke(vm, -30, -20, 50, 0);
        Warm(vm);
        var drops = vm.FrameRenderDrops;

        vm.IsEraser = true;
        Stroke(vm, -10, -25, 0, 12);
        Assert.Equal(2, Painted(vm).Strokes.Count);
        Assert.Equal(drops, vm.FrameRenderDrops);
        AssertCacheIsTheRecord(vm, "after the erasure");

        // And one that rubs nothing out, far from any ink, is still recognised as such.
        Stroke(vm, 150, 120, 10, 0);
        Assert.Equal(2, Painted(vm).Strokes.Count);
    }

    /// <summary>
    /// Reshaping a line with the white arrow repaints the rectangle it could
    /// reach (B448). That rectangle is worked out in the reshape itself, not by
    /// <c>RepaintBoundsOf</c>, so it is the one producer of repaint bounds that
    /// could still be in stroke coordinates — and a patch a corner away would
    /// leave the old line standing and wipe a stranger's ink.
    /// </summary>
    [AvaloniaFact]
    public void AReshapeOnGrownPaperRepaintsWhereTheLineIs()
    {
        var vm = GrownVm(960, 540);
        vm.ActiveTool = ToolId.Brush;
        // Ink the reshape cannot reach, so a patch is the cheaper answer.
        for (var row = 0; row < 4; row++)
        {
            vm.BeginStroke(600, 440 + row * 20, 1);
            for (var i = 1; i <= 60; i++) vm.MoveStroke(600 + 300 * i / 60.0, 440 + row * 20 + (i % 2) * 3, 1);
            vm.EndStroke();
        }
        // A line crossing where the pen line will be, partly in the new margin.
        Stroke(vm, -20, -20, 0, 200);

        vm.ActiveTool = ToolId.Pen;
        vm.ColorHex = "#2244cc";
        foreach (var (x, y) in new[] { (-35.0, 40.0), (40.0, 40.0), (115.0, 40.0) })
        {
            vm.PenPress(x, y, tolerance: 6);
            vm.PenRelease();
        }
        vm.FinishPen();
        var lineId = Painted(vm).Strokes[^1].Id;
        Pump();
        Warm(vm);

        var drops = vm.FrameRenderDrops;
        var repaints = vm.FrameRegionRepaints;
        vm.ActiveTool = ToolId.DirectSelect;
        Assert.True(vm.BeginPathEdit(lineId));
        var grabbed = vm.GrabPathPart(40, 40, tolerance: 6);
        Assert.True(grabbed.IsHit);
        vm.DragPathPart(grabbed, 40, 120, 0, 80);
        Assert.True(vm.CommitPathEdit());
        Pump();

        output.WriteLine($"repaints {vm.FrameRegionRepaints - repaints}, drops {vm.FrameRenderDrops - drops}; why: {string.Join(", ", vm.FrameDropCallers)}");
        Assert.Equal(repaints + 1, vm.FrameRegionRepaints);
        Assert.Equal(drops, vm.FrameRenderDrops);
        AssertCacheIsTheRecord(vm, "after the reshape");
    }

    /// <summary>
    /// A stroke under a mirror is stamped twice, and undo has to take both
    /// copies back out. The adversary's question: the rectangle a step carries
    /// comes from <c>CommitBounds</c>, which knows the drawn copy only, so the
    /// reflection might be left standing. Asked on unmoved paper too, so a
    /// failure says whether the corner is to blame.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void UndoingAMirroredStrokeTakesBothCopiesBackOut(bool grown)
    {
        var vm = GrownVm(grow: grown);
        Stroke(vm, 60, 50, 60, 40);
        Warm(vm);
        vm.ActiveSymmetry = new SymmetryAxis { CenterX = 80, CenterY = 80, AngleDeg = 90, Order = 1, Mirror = true };
        Stroke(vm, 20, 20, 20, 90);
        vm.ActiveSymmetry = null;
        AssertCacheIsTheRecord(vm, "after the mirrored stroke");

        vm.UndoCommand.Execute(null);
        Pump();
        Assert.Single(Painted(vm).Strokes);
        AssertCacheIsTheRecord(vm, "after undoing it from the saved pixels");

        vm.RedoCommand.Execute(null);
        Pump();
        vm.MarkSnapshots.Clear();
        vm.UndoCommand.Execute(null);
        Pump();
        AssertCacheIsTheRecord(vm, "after undoing it by replay");
    }
}
