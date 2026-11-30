using Lightbox.Core.Documents;
using Lightbox.Raster;

namespace Lightbox.App.ViewModels;

/// <summary>
/// Painting on a layer its keys have moved (Q305 answer 6): the pen is mapped
/// into the layer's own space so the mark lands under it, and is recorded there
/// so it moves with the layer from then on.
/// </summary>
/// <remarks>
/// <para>
/// <b>The preview needs nothing.</b> The stroke in flight is stamped into a
/// scratch in the layer's space and drawn on the layer's own pass, which the
/// pass builder already places through the layer's matrix — so once the points
/// are in layer space, the live mark and the commit are both under the pen.
/// </para>
/// <para>
/// <b>Hand steadying stays on the page.</b> The stabiliser, the guides and the
/// tile wrap see document points, because they are about the hand and the page;
/// the point is mapped last, as it is stored.
/// </para>
/// </remarks>
public partial class MainViewModel
{
    /// <summary>
    /// The active layer's placement for the stroke in flight, or null when the
    /// layer is drawn where it was drawn — every layer nobody keyed.
    /// </summary>
    private LayerPlacement? _penPlacement;

    /// <summary>
    /// Take the active layer's placement at the playhead for a stroke about to
    /// begin. False — and a sentence — when the layer is scaled flat there and
    /// no point of it lies under the pen.
    /// </summary>
    private bool TakePenPlacement()
    {
        _penPlacement = null;
        if (Scene.Layers.Count == 0 || ActiveLayer.Motion is null) return true;
        var placement = LayerMotionOps.At(ActiveLayer, CurrentFrameIndex);
        if (!placement.MovesPixels) return true;
        if (!placement.TryInverse(0, 0, out _, out _))
        {
            AiStatus = $"“{ActiveLayer.Name}” is scaled flat by its keys on this frame, so there is nothing under the pen to draw on.";
            return false;
        }
        _penPlacement = placement;
        return true;
    }

    /// <summary>
    /// Refuse a point tool on a layer its keys have moved on this frame, and
    /// say why. Brushes, erasers and mask strokes follow the placement; the
    /// tools that call this do not yet, and a fill or a box landing somewhere
    /// other than where it was aimed is worse than one that says it cannot.
    /// </summary>
    private bool RefusedOnMovedLayer(string what)
    {
        if (Scene.Layers.Count == 0 || LayerMotionRender.Matrix(ActiveLayer, CurrentFrameIndex) is null) return false;
        AiStatus = $"{what} does not follow a layer's keys yet, and “{ActiveLayer.Name}” is moved by its keys on this frame. "
            + "Brushes do — or go to a frame where the layer is at rest.";
        return true;
    }

    /// <summary>A document point in the active layer's space, for the stroke in flight.</summary>
    private (double X, double Y) OntoLayer(double x, double y) =>
        _penPlacement is { } p && p.TryInverse(x, y, out var lx, out var ly) ? (lx, ly) : (x, y);

    /// <inheritdoc cref="OntoLayer(double, double)"/>
    private (double X, double Y) OntoLayer((double X, double Y) point) => OntoLayer(point.X, point.Y);

    /// <summary>A point recorded on the active layer, where it is drawn now.</summary>
    private (double X, double Y)? OntoPage((double X, double Y)? point) =>
        point is { } pt && _penPlacement is { } p ? p.Map(pt.X, pt.Y) : point;

    /// <summary>
    /// A symmetry axis set on the page, as the same axis in the active layer's
    /// space: its centre mapped back and its angle turned against the layer's
    /// turn. A non-uniform scale shears an angled axis off its line — the same
    /// limit a non-uniform image resize has.
    /// </summary>
    private SymmetryAxis OntoLayer(SymmetryAxis axis)
    {
        if (_penPlacement is not { } p) return axis;
        var (cx, cy) = OntoLayer(axis.CenterX, axis.CenterY);
        var copy = axis.Clone();
        copy.CenterX = cx;
        copy.CenterY = cy;
        copy.AngleDeg = axis.AngleDeg - p.RotationDeg;
        return copy;
    }

    /// <summary>Contours on the page, in a moved layer's space; untouched when nothing moved.</summary>
    private static List<List<StrokePoint>> OntoLayer(List<List<StrokePoint>> contours, LayerPlacement? onto)
    {
        if (onto is not { } p) return contours;
        return [.. contours.Select(c => c.Select(pt =>
            p.TryInverse(pt.X, pt.Y, out var lx, out var ly) ? pt with { X = lx, Y = ly } : pt).ToList())];
    }

    /// <summary>How much a placement scales lengths: a feather radius on the page is this much shorter on the layer.</summary>
    private static double FeatherScale(LayerPlacement p) =>
        Math.Max(1e-6, Math.Sqrt(Math.Abs(p.ScaleX * p.ScaleY)));

    /// <summary>
    /// A repaint rectangle on the active layer, widened to where its keys draw
    /// it — the parallax widening's counterpart (Q305). Null in, null out.
    /// </summary>
    private SkiaSharp.SKRectI? CoverActivePlacement(SkiaSharp.SKRectI? dirty)
    {
        if (dirty is not { } rect || Scene.Layers.Count == 0) return dirty;
        if (LayerMotionRender.Matrix(ActiveLayer, CurrentFrameIndex) is not { } placed) return dirty;
        return Rendering.ParallaxTransform.CoverPlane(rect, placed);
    }
}
