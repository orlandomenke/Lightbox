using Avalonia;
using SkiaSharp;

namespace Lightbox.App.Rendering;

/// <summary>
/// The two spaces the canvas draws in, and the one place an overlay crosses
/// between them (B515).
/// </summary>
/// <remarks>
/// Stroke coordinates are the record's; surface pixels are the composited
/// bitmap's, whose (0,0) is the paper's corner. They differ on paper grown
/// left or up, and everything here exists because overlays, guides and the
/// view's re-anchoring once treated them as one. Split out of
/// <c>CanvasControl.cs</c> for the monolith ratchet's reason.
/// </remarks>
public partial class CanvasControl
{
    /// <summary>
    /// Draw what the canvas puts over the ink — every overlay, in the view the
    /// screen shows — onto <paramref name="canvas"/>. Tests only (B515).
    /// </summary>
    /// <remarks>
    /// The draw op runs only inside a Skia lease the headless platform never
    /// hands out, so without this nothing could say where an overlay lands.
    /// It is the op's own overlay pass, not a copy of it.
    /// </remarks>
    internal void PaintOverlaysForTests(SKCanvas canvas)
    {
        if (_snapshot is not { } snapshot || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        using var op = ComposeDrawOp(snapshot, null);
        op.PaintOverlaysInView(canvas);
    }

    /// <summary>The guides as the op hands them to <see cref="GuidePainter"/>. Tests only (B515).</summary>
    internal IReadOnlyList<GuidePainter.Line>? PaintedGuidesForTests()
    {
        if (_snapshot is not { } snapshot || Bounds.Width <= 0 || Bounds.Height <= 0) return null;
        using var op = ComposeDrawOp(snapshot, null);
        return op.PaintedGuides();
    }

    /// <summary>A stroke coordinate as the surface point <see cref="ReanchorAt"/> takes.</summary>
    /// <remarks>
    /// <b>B515.</b> Zoom, rotate and mirror read the point under the pointer
    /// with <see cref="ViewToDoc"/>, which answers in stroke coordinates, and
    /// re-anchored it through the view matrix, which works in surface pixels.
    /// On paper grown left or up the two differ by the paper's corner, so
    /// every wheel step slid the view by the grown distance and zoom stopped
    /// following the cursor.
    /// </remarks>
    private Point SurfacePoint(double x, double y)
    {
        var (sx, sy) = DocToSurface(x, y);
        return new Point(sx, sy);
    }

    private sealed partial class DrawOp
    {
        /// <summary>The guides as <see cref="GuidePainter"/> is handed them: on the surface.</summary>
        /// <remarks>
        /// A guide is placed and grabbed in stroke coordinates (<c>ViewToDoc</c>
        /// adds the paper's corner), and painted here inside the artwork's call,
        /// which works in surface pixels — so it is moved by the corner, or on
        /// paper grown left or up it is drawn the grown distance from where a
        /// press finds it (B515). Every kind is a position and directions, so
        /// moving the position moves the whole guide.
        /// </remarks>
        internal IReadOnlyList<GuidePainter.Line>? PaintedGuides() =>
            view.Origin == default || guides is null
                ? ToPainterLines(guides)
                : [.. guides.Select(g => OnSurface(ToPainterLine(g)))];

        private GuidePainter.Line OnSurface(GuidePainter.Line line) =>
            view.Origin == default ? line : line with { X = line.X - view.Origin.X, Y = line.Y - view.Origin.Y };

        /// <summary>
        /// Draw <paramref name="paint"/> with stroke coordinates mapped onto the
        /// surface the view is in.
        /// </summary>
        /// <remarks>
        /// <b>B515.</b> The transform box, the rig, the fill preview, picked
        /// lines and the rest are handed over in stroke coordinates — the space
        /// the pointer is read in and the record is written in. The canvas draws
        /// in surface pixels, whose (0,0) is the paper's corner, so on paper
        /// grown left or up every one of them was drawn the grown distance from
        /// the ink it belongs to. One translate here rather than a conversion
        /// in each producer, so an overlay added later is right by default. The
        /// ants and the crop frame are built in surface pixels already and are
        /// drawn outside it.
        /// </remarks>
        private int EnterStrokeSpace(SKCanvas canvas)
        {
            var saved = canvas.Save();
            canvas.Translate(-view.Origin.X, -view.Origin.Y);
            return saved;
        }

        /// <summary>
        /// The overlays alone, in the view the screen shows: what
        /// <see cref="CanvasControl.PaintOverlaysForTests"/> reads back.
        /// </summary>
        internal void PaintOverlaysInView(SKCanvas canvas)
        {
            canvas.Save();
            canvas.Translate(view.CenterX, view.CenterY);
            canvas.RotateDegrees(view.RotationDeg);
            canvas.Scale(view.Mirrored ? -view.Scale : view.Scale, view.Scale);
            canvas.Translate(-view.DocW / 2f, -view.DocH / 2f);
            DrawOverlays(canvas);
            canvas.Restore();
        }

        /// <summary>The page in stroke coordinates — what an overlay in stroke space measures against.</summary>
        private SKRect Page => new(
            view.Origin.X, view.Origin.Y, view.Origin.X + view.DocW, view.Origin.Y + view.DocH);

        /// <summary>Everything drawn over the artwork and the guides.</summary>
        /// <remarks>
        /// Two spaces, in the order the sandwich needs: stroke coordinates under
        /// <see cref="EnterStrokeSpace"/> for everything handed over in them, and
        /// surface pixels for the ants and the crop frame, which are built there.
        /// </remarks>
        private void DrawOverlays(SKCanvas canvas)
        {
            var strokeSpace = EnterStrokeSpace(canvas);
            DrawCameraFrame(canvas);
            DrawSymmetryAxis(canvas);
            DrawGradientAxis(canvas);
            // B58. Over the artwork and over the guides, under the selection ants:
            // a rig is furniture you aim with, and the reason guides sit over the
            // art (an opaque background layer) applies to sockets just as much.
            RigOverlayPainter.Paint(canvas, rigMarks, view.Scale);
            RigOverlayPainter.PaintLabels(canvas, rigMarks, view.Scale);
            // The balance arc is furniture you judge against, same layer of
            // the sandwich as the rig.
            BalanceOverlayPainter.Paint(canvas, balanceDots, view.Scale);
            // The trail is judged against too, and sits under the armature so
            // the bones stay aimable over it.
            MotionTrailPainter.Paint(canvas, trail, view.Scale, motionArc);
            // Heat under the bones, both over the rig marks: the armature is
            // aimed with the same hand, and the heat is what a weight brush
            // corrects against.
            ArmatureOverlayPainter.PaintHeat(canvas, heat, view.Scale);
            ArmatureOverlayPainter.Paint(canvas, bones, view.Scale, bonesArePosed);
            // Under the ants: a committed selection outranks a would-be one.
            FillPreviewPainter.Draw(canvas, fillPreview, fillPreviewWand, fillPreviewColor, view.Scale);
            LineMatchPainter.Paint(canvas, lineMatch, view.Scale); CleanupPainter.Paint(canvas, cleanup, view.Scale);
            canvas.RestoreToCount(strokeSpace);
            DrawAnts(canvas);
            strokeSpace = EnterStrokeSpace(canvas);
            DrawLazyGizmo(canvas);
            DrawTransformGizmo(canvas);
            ReferenceBoxPainter.Paint(canvas, referenceBoxes, newBox, sheetBox, view.Scale);
            DrawObjectSelections(canvas);
            canvas.RestoreToCount(strokeSpace);
            // Last of the overlays: the dim is a judgement about everything
            // underneath it, so anything drawn after would float outside the
            // crop and read as being kept.
            CropOverlayPainter.Paint(
                canvas, cropFrame, new SKRect(0, 0, view.DocW, view.DocH), view.Scale);
        }
    }
}
