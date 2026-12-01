using Lightbox.Core.Documents;
using SkiaSharp;

namespace Lightbox.Raster;

/// <summary>
/// A layer's keyed opacity and placement on a frame (Q305), as every compositor
/// needs them: one place, so the canvas, the exports, the navigator and the
/// samplers cannot disagree about where a layer is.
/// </summary>
/// <remarks>
/// <b>Read these instead of <see cref="Layer.Opacity"/> wherever a frame is
/// drawn.</b> A layer nobody keyed answers its own opacity and a null matrix,
/// which is the pass every compositor built before keys existed — so an
/// unkeyed document takes exactly the arms it always took.
/// </remarks>
public static class LayerMotionRender
{
    /// <summary>The layer's opacity on a frame.</summary>
    public static double Opacity(Layer layer, int frame) =>
        layer.Motion is null ? layer.Opacity : LayerMotionOps.OpacityAt(layer, frame);

    /// <summary>
    /// The layer's placement on a frame as a document-space matrix, or null when
    /// the layer is drawn where it was drawn.
    /// </summary>
    public static SKMatrix? Matrix(Layer layer, int frame)
    {
        if (layer.Motion is null) return null;
        var placement = LayerMotionOps.At(layer, frame);
        if (!placement.MovesPixels) return null;
        var m = placement.Matrix;
        return new SKMatrix(
            (float)m[0], (float)m[1], (float)m[2],
            (float)m[3], (float)m[4], (float)m[5],
            0, 0, 1);
    }

    /// <summary>
    /// The placement nested inside an outer matrix (a parallax plane): the
    /// pixels are placed in the layer's space first, then the plane moves them.
    /// Either may be null.
    /// </summary>
    public static SKMatrix? Within(SKMatrix? outer, SKMatrix? placement) =>
        placement is not { } m ? outer
        : outer is { } o ? SKMatrix.Concat(o, m)
        : m;
}
