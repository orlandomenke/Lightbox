using System.Collections.Concurrent;
using System.Globalization;
using Lightbox.Core.Documents;
using Lightbox.Core.Timeline;
using SkiaSharp;

namespace Lightbox.Raster;

/// <summary>
/// Placements → pixels: the render pass that makes a symbol appear where it
/// was put.
/// </summary>
/// <remarks>
/// <para>
/// A placement is rendered by rasterising the symbol <b>in symbol space</b>
/// and then transforming that image onto the canvas. That ordering is the
/// whole design, and it follows from invariant 2 rather than from convenience.
/// </para>
/// <para>
/// Every dab dynamic — scatter, size, flow, roundness, rotation and all three
/// colour jitters — is seeded by <c>Hash01</c> from the IEEE-754 bits of a dab
/// position. Rewriting a placement's stroke coordinates would therefore re-roll
/// all ten: the sword placed at (100, 40) and the sword placed at (300, 40)
/// would not be the same sword, and two characters carrying one would boil
/// against each other at twelve frames a second. Rasterising once in the
/// symbol's own coordinates and moving the <em>image</em> makes the seed a
/// property of the symbol instead of a property of where somebody dropped it.
/// This is invariant 7 pointed at a second axis, and
/// <see cref="SymbolRenderTests"/> keeps the reason written down.
/// </para>
/// <para>
/// The consequence worth stating plainly: a placement is resampled, not
/// re-rasterised, when it is rotated or squashed. The cache is built at the
/// resolution the placement actually occupies, so a symbol scaled up is sharp
/// rather than magnified; a symbol scaled non-uniformly is sharp along its
/// larger axis. Re-rasterising per placement would be sharper still and would
/// cost the determinism above, which is not a trade this application makes.
/// </para>
/// </remarks>
public static class SymbolRasterizer
{
    /// <summary>
    /// A symbol frame rendered once, and where it sits in symbol space.
    /// </summary>
    /// <param name="Bitmap">Ink only, at <paramref name="Scale"/> pixels per symbol unit.</param>
    /// <param name="Rect">The ink's bounding box, in symbol coordinates.</param>
    private sealed record Rendered(SKBitmap Bitmap, SKRect Rect, double Scale) : IDisposable
    {
        public void Dispose() => Bitmap.Dispose();
    }

    private static readonly ConcurrentDictionary<string, Rendered> Cache = new();

    /// <summary>
    /// How many rendered symbol frames to hold.
    /// </summary>
    /// <remarks>
    /// A cap rather than a byte budget, because the entries are ink-cropped and
    /// a prop is small — the frame cache next door needs a budget because one
    /// of its entries can be a hundred megabytes. What this number is really
    /// protecting against is a cache keyed partly by scale growing an entry per
    /// zoom step; when it is exceeded the whole thing goes, which is a stutter
    /// and never a leak.
    /// </remarks>
    private const int MaxCached = 64;

    /// <summary>Render every placement on a frame, in record order.</summary>
    /// <param name="celIndex">
    /// Where on the timeline this cel sits — what makes a placed cycle advance
    /// with the sequence rather than freezing on one drawing.
    /// </param>
    public static void StampPlacements(
        SKCanvas target, Frame frame, SKImageInfo info, int celIndex, double outputScale = 1.0)
    {
        if (!frame.HasPlacements) return;
        StampPlacements(target, frame.Placements!, info, celIndex, outputScale);
    }

    /// <summary>
    /// Render a list of placements that live nowhere on a frame.
    /// </summary>
    /// <remarks>
    /// Q143's entry point: a variant's attachments resolve to ephemeral
    /// placements, and the pixels have to come from the same pass a stored
    /// placement uses or the two kinds of symbol would drift apart.
    /// </remarks>
    public static void StampPlacements(
        SKCanvas target, IReadOnlyList<SymbolPlacement> placements, SKImageInfo info,
        int celIndex, double outputScale = 1.0)
    {
        foreach (var placement in placements)
        {
            Stamp(target, placement, info, celIndex, outputScale);
        }
    }

    /// <summary>Render one placement.</summary>
    public static void Stamp(
        SKCanvas target, SymbolPlacement placement, SKImageInfo info, int celIndex, double outputScale = 1.0)
    {
        if (SymbolRegistry.Resolve(placement.SymbolId) is not { } symbol)
        {
            // Nothing in the pixels. A missing asset that renders as a pink box
            // gets exported by somebody in a hurry; the complaint belongs on
            // the registry, where a panel can read it and a render cannot.
            SymbolRegistry.NoteUnresolved(placement.SymbolId);
            return;
        }
        if (symbol.FrameCount == 0 || symbol.Layers.Count == 0) return;
        if (placement.Opacity <= 0) return;

        var index = placement.FrameIndexAt(celIndex, symbol.FrameCount);
        if (index < 0 || index >= symbol.FrameCount) return;

        var scale = RenderScale(placement, outputScale);
        if (Resolve(symbol, index, info, scale) is not { } rendered) return;

        target.Save();
        // Device ← document. Materialize hands us a canvas in device pixels
        // with no transform, so the output scale has to be reapplied here or a
        // placement would render at 1× on a 2× surface.
        if (outputScale != 1.0) target.Scale((float)outputScale);

        // Document ← symbol, about the pivot. A hand symbol is placed by the
        // wrist, not by the corner of its bounding box. Shared with
        // PlacementBounds so where a placement draws and where it can be
        // clicked cannot drift apart.
        var placed = PlacementMatrix(placement, symbol);
        target.Concat(in placed);

        // Symbol ← the cached image, which covers Rect at Scale px per unit.
        target.Translate(rendered.Rect.Left, rendered.Rect.Top);
        target.Scale((float)(1.0 / rendered.Scale));

        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha(
                (byte)Math.Round(Math.Clamp(placement.Opacity, 0, 1) * 255)),
            // Linear rather than nearest: a placement is an image being moved,
            // and nearest-neighbour on a rotated sword is a staircase.
            IsAntialias = true,
        };
        using var image = SKImage.FromBitmap(rendered.Bitmap);
        target.DrawImage(
            image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        target.Restore();
    }

    /// <summary>
    /// What a symbol would look like dropped fresh, and the box it would occupy
    /// with its pivot at the origin: the picture a drag shows before the drop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Takes the symbol rather than an id, because the symbol being dragged may
    /// be one from the artist's library that no document has adopted yet — the
    /// registry does not hold it until the drop places it.
    /// </para>
    /// <para>
    /// The same cached render and the same matrix <see cref="Stamp"/> and
    /// <see cref="PlacementBounds"/> use, so the preview cannot disagree with
    /// the drop about where the ink lands: move the box by the drop point and it
    /// is the placement's bounds. A symbol of several drawings shows the one a
    /// fresh placement shows at <paramref name="celIndex"/>, which is not always
    /// the first.
    /// </para>
    /// </remarks>
    /// <returns>A bitmap the caller owns and disposes, or null when the symbol has no ink.</returns>
    public static (SKBitmap Bitmap, SKRect Box)? Ghost(Symbol symbol, SKImageInfo info, int celIndex = 0)
    {
        if (symbol.Layers.Count == 0 || symbol.FrameCount == 0) return null;
        var fresh = new SymbolPlacement();
        var index = fresh.FrameIndexAt(celIndex, symbol.FrameCount);
        if (Resolve(symbol, index, info, RenderScale(fresh, 1.0)) is not { } rendered) return null;
        // A fresh placement at the origin has nothing to rotate or scale, so
        // its matrix is the pivot shift alone and the box is the rendered
        // rectangle moved by it.
        var box = PlacementMatrix(fresh, symbol).MapRect(rendered.Rect);
        // A copy: the cache owns the one it rendered, and a ghost outlives a
        // cache that an edit to the symbol clears.
        return (rendered.Bitmap.Copy(), box);
    }

    /// <summary>
    /// Where a placement's ink lands in document coordinates, or null when
    /// nothing of it renders.
    /// </summary>
    /// <remarks>
    /// Derived from the same cached render the drawing uses, rather than from
    /// the symbol's stroke coordinates. That is deliberate: a hit test built on
    /// the strokes would disagree with the pixels wherever a brush reaches past
    /// its path — scatter, wet edge, a soft tip — and clicking a symbol you can
    /// plainly see and having nothing happen is the kind of small lie an artist
    /// stops trusting the tool over.
    /// </remarks>
    public static SKRect? PlacementBounds(
        SymbolPlacement placement, SKImageInfo info, int celIndex, double outputScale = 1.0)
    {
        if (SymbolRegistry.Resolve(placement.SymbolId) is not { } symbol) return null;
        if (symbol.Layers.Count == 0) return null;
        var index = placement.FrameIndexAt(celIndex, symbol.FrameCount);
        if (index < 0 || index >= symbol.FrameCount) return null;
        var scale = RenderScale(placement, outputScale);
        if (Resolve(symbol, index, info, scale) is not { } rendered) return null;

        var m = PlacementMatrix(placement, symbol);
        // Mapped as four corners rather than as a rectangle, so a rotated
        // placement reports the box it actually occupies.
        var r = rendered.Rect;
        Span<SKPoint> corners =
        [
            m.MapPoint(r.Left, r.Top), m.MapPoint(r.Right, r.Top),
            m.MapPoint(r.Right, r.Bottom), m.MapPoint(r.Left, r.Bottom),
        ];
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var c in corners)
        {
            minX = Math.Min(minX, c.X);
            maxX = Math.Max(maxX, c.X);
            minY = Math.Min(minY, c.Y);
            maxY = Math.Max(maxY, c.Y);
        }
        return new SKRect(minX, minY, maxX, maxY);
    }

    /// <summary>Document ← symbol, about the pivot.</summary>
    private static SKMatrix PlacementMatrix(SymbolPlacement placement, Symbol symbol)
    {
        var m = SKMatrix.CreateTranslation((float)placement.X, (float)placement.Y);
        if (placement.Angle != 0)
        {
            m = m.PreConcat(SKMatrix.CreateRotationDegrees((float)placement.Angle));
        }
        if (placement.ScaleX != 1 || placement.ScaleY != 1)
        {
            m = m.PreConcat(SKMatrix.CreateScale((float)placement.ScaleX, (float)placement.ScaleY));
        }
        return m.PreConcat(
            SKMatrix.CreateTranslation(-(float)symbol.PivotX, -(float)symbol.PivotY));
    }

    /// <summary>
    /// Pixels per symbol unit to rasterise at: enough that the placement is
    /// sharp at the size it lands.
    /// </summary>
    /// <remarks>
    /// Quantised so the cache is keyed by a scale somebody meant rather than by
    /// a float. A slider or a drag produces 1.0000001× as readily as 1×, and an
    /// unrounded key would rasterise the symbol again for each one — a cache
    /// that grows with the number of distinct floats anybody has dragged
    /// through, which is the shape of a leak rather than of a cache.
    /// </remarks>
    private static double RenderScale(SymbolPlacement placement, double outputScale)
    {
        var stretch = Math.Max(Math.Abs(placement.ScaleX), Math.Abs(placement.ScaleY));
        if (stretch <= 0 || double.IsNaN(stretch)) return 0;
        var scale = outputScale * stretch;
        // Clamped so a placement scaled to 400× cannot ask for a bitmap that
        // does not fit in memory, and one scaled to nothing still renders.
        return Math.Round(Math.Clamp(scale, 1.0 / 16, 8), 3);
    }

    private static Rendered? Resolve(Symbol symbol, int index, SKImageInfo info, double scale)
    {
        if (scale <= 0) return null;
        // B487: a symbol that holds itself has no picture, and asking for one
        // recursed until the process died. Nothing, rather than as far as the
        // loop goes: where a loop is cut depends on which symbol was asked for
        // first, and the cache would keep whichever came first. Asked on every
        // resolve, cache hits included, because a loop can be closed by an edit
        // to a symbol whose own render is already cached.
        // Q289: and one nested past the limit, for the same reason and in the
        // same way: the depth is the symbol's, not the render's. One walk
        // answers both.
        if (!SymbolRegistry.Draws(symbol)) return null;
        var key = string.Create(
            CultureInfo.InvariantCulture,
            // The scale goes in unformatted on purpose. Rounding it here too
            // would mean two roundings, and the key's would silently cover for
            // RenderScale dropping its own — leaving the cache correct and the
            // reason for it untested.
            $"{symbol.Id}|v{symbol.Version}|f{index}|{info.Width}x{info.Height}@{scale}");
        if (Cache.TryGetValue(key, out var hit)) return hit;

        if (Render(symbol, index, info, scale) is not { } rendered) return null;
        if (Cache.Count >= MaxCached) ClearCache();
        return Cache.GetOrAdd(key, rendered);
    }

    /// <summary>
    /// Composite a symbol's layer stack at one moment, and crop it to its ink.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Q171's payoff, and it is one method.</b> A symbol holds a stack —
    /// lines, colour, shading, effects — and this is where the stack becomes a
    /// picture. Everything downstream is untouched: the ink crop, the cache key
    /// and the placement matrix all sit after it, which is why giving a symbol
    /// layers changed the rendering in exactly one place.
    /// </para>
    /// <para>
    /// <b>The layer-list overloads, not the scene ones.</b> A symbol is
    /// precisely what <see cref="LayerShapes"/> calls <i>layers without a scene
    /// around them</i> — the shape built for a reference view of another
    /// document — so masks, clipping, adjustment layers and per-layer effects
    /// all arrive here without a symbol having to pretend to be a document. It
    /// is also why the compositor had to come down into this assembly first:
    /// none of this was reachable from Raster before.
    /// </para>
    /// <para>
    /// <b>Determinism is untouched and that is not luck.</b> The composite
    /// happens in <em>symbol space</em>, before the placement transform, so no
    /// stroke coordinate is rewritten and no <c>Hash01</c> seed moves — the same
    /// symbol placed twice is still the same mark twice. Scale is a canvas
    /// scale on the compose surface rather than a multiplier on geometry, which
    /// is invariant 7 pointed at this pass.
    /// </para>
    /// <para>
    /// Rendered at the placing document's size first, and cropped afterwards,
    /// rather than straight into a small surface. The full-size pass is what
    /// lets a smudge or blur stroke inside a symbol read the strokes beneath
    /// it: those brushes sample the target bitmap by document coordinate, so a
    /// pre-cropped surface would have them sampling the wrong place. The crop
    /// is what keeps the cached entry the size of a sword rather than the size
    /// of the canvas.
    /// </para>
    /// </remarks>
    private static Rendered? Render(Symbol symbol, int index, SKImageInfo info, double scale)
    {
        var layers = symbol.Layers;
        if (layers.Count == 0) return null;

        // Local, because the entry this method produces is itself cached by
        // symbol, version, frame, size and scale — so this runs on a miss and
        // the masks it holds have nothing to outlive.
        using var masks = new FrameBitmapCache();
        // B392: a symbol with more layers than the budget fits would evict its
        // first layer while fetching its last. Declared after the cache, so it
        // is released before the cache is.
        using var hold = masks.HoldFetches();
        var passes = new List<RenderPass>(layers.Count);

        for (var i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            if (!layer.Visible) continue;

            // An adjustment layer filters what the loop has already composed,
            // exactly as it does on a document.
            if (layer.IsAdjustment)
            {
                if (EffectPasses.AdjustmentPass(
                        layers, Shown, i, index, masks, info.Width, info.Height) is { } adjust)
                {
                    passes.Add(adjust);
                }
                continue;
            }

            if (ExposureSheet.ExposedFrame(layer, index) is not { } frame) continue;
            // An empty shape list is a clipped layer over nothing at this frame,
            // which draws nothing rather than drawing unclipped.
            var shapes = LayerShapes.For(layers, Shown, i, index);
            if (shapes is { Count: 0 }) continue;

            passes.Add(new RenderPass(
                masks.Get(frame, info.Width, info.Height, celIndex: index),
                null,
                LayerMotionRender.Opacity(layer, index),
                SceneRenderer.ToSkia(layer.BlendMode),
                Matrix: LayerMotionRender.Matrix(layer, index),
                Shapes: LayerShapes.Resolve(shapes, masks, info.Width, info.Height, index),
                Effect: EffectPasses.SelfFilter(layer, index),
                Style: EffectPasses.SelfStyle(layer, index)));
        }

        if (passes.Count == 0) return null;

        // Transparent, always: a symbol is placed over a drawing, and paper
        // behind it would be a lie about what it looks like in use.
        using var image = SceneRenderer.Compose(
            info.Width, info.Height, passes, SKColors.Transparent, scale: scale);
        using var full = SKBitmap.FromImage(image);
        if (full is null) return null;
        if (InkBounds(full) is not { } ink) return null;

        static bool Shown(Layer layer) => layer.Visible;

        var cropped = new SKBitmap(
            new SKImageInfo(ink.Width, ink.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(cropped))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(full, -ink.Left, -ink.Top);
            canvas.Flush();
        }

        // Back to symbol coordinates: the crop was measured in device pixels of
        // a surface that is `scale` pixels per symbol unit.
        var rect = new SKRect(
            (float)(ink.Left / scale), (float)(ink.Top / scale),
            (float)(ink.Right / scale), (float)(ink.Bottom / scale));
        return new Rendered(cropped, rect, scale);
    }

    /// <summary>The smallest rectangle holding every non-transparent pixel, or null.</summary>
    private static SKRectI? InkBounds(SKBitmap bitmap)
    {
        using var pixmap = bitmap.PeekPixels();
        if (pixmap is null) return null;
        var pixels = pixmap.GetPixelSpan();
        var stride = pixmap.RowBytes;
        int w = bitmap.Width, h = bitmap.Height;

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (var y = 0; y < h; y++)
        {
            var row = pixels.Slice(y * stride, w * 4);
            for (var x = 0; x < w; x++)
            {
                if (row[x * 4 + 3] == 0) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                maxY = y;
            }
        }
        return maxX < 0 ? null : new SKRectI(minX, minY, maxX + 1, maxY + 1);
    }

    /// <summary>Drop every rendered symbol frame.</summary>
    internal static void ClearCache()
    {
        foreach (var key in Cache.Keys)
        {
            if (Cache.TryRemove(key, out var entry)) entry.Dispose();
        }
    }

    /// <summary>How many rendered symbol frames are held right now.</summary>
    public static int CachedFrames => Cache.Count;
}
