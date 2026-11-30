using Lightbox.Core.Documents;
using Lightbox.Core.Geometry;
using SkiaSharp;

namespace Lightbox.Raster;

/// <summary>
/// The stamp-based brush. Walks a stroke's path by arc length and stamps
/// dabs — round soft/hard dabs or custom tip bitmaps — whose radius, alpha,
/// rotation and position follow pressure and the brush's parameters.
///
/// Paint strokes are stamped at dab (flow) alpha onto a scratch surface,
/// then composited once at the stroke's opacity — so overlapping dabs inside
/// one stroke build up by flow but never exceed the opacity cap, matching how
/// painting apps behave. Smudge and blur brushes operate on the target
/// pixels directly (they need to read the canvas).
///
/// Everything here is DETERMINISTIC: scatter, rotation jitter and paper
/// granulation are seeded from dab positions, never from an RNG — a stroke
/// record always re-renders to the same pixels. This is deliberately the
/// ONLY place pixels are produced from strokes: live painting, inbetween
/// re-render, AI strokes, and undo re-render all call into it, which is what
/// makes generated frames indistinguishable from hand-painted ones.
/// </summary>
public static class BrushEngine
{
    internal const double MinPressure = 0.05;
    private const double MinStepPx = 0.5;

    /// <summary>
    /// How much scratch replaying this stroke takes — all of it, or the part
    /// of it a region repaint over <paramref name="window"/> would stamp. Zero
    /// when the stroke does not reach the window at all.
    /// </summary>
    /// <remarks>
    /// The estimate a caller chooses by: patch a rectangle of a drawing, or
    /// drop it and render it again (B448, B450). In the same units either way,
    /// so the two can be compared, and from the same rules the stamp itself
    /// uses — a stroke the window refuses counts whole. An estimate: it reads
    /// the drawn copy's reach and not each mirrored copy's.
    /// <para>
    /// The <paramref name="origin"/> is the paper's corner, and the window is in
    /// stroke coordinates. On paper grown on its left or top the stamp refuses
    /// every window (see <c>StampPaint</c>), so every stroke counts whole there.
    /// </para>
    /// </remarks>
    public static long ReplayArea(
        Stroke stroke, SKImageInfo info, SKRectI? window = null, SKPointI origin = default) =>
        ReachBounds(stroke) is { } reach ? ReplayArea(stroke, reach, info, window, origin) : 0;

    /// <summary>
    /// Both answers from one walk of the stroke's points: the whole stroke,
    /// and the part a repaint over <paramref name="window"/> would stamp.
    /// </summary>
    public static (long Whole, long Patch) ReplayAreas(
        Stroke stroke, SKImageInfo info, SKRectI window, SKPointI origin = default) =>
        ReachBounds(stroke) is { } reach
            ? (ReplayArea(stroke, reach, info, null, origin), ReplayArea(stroke, reach, info, window, origin))
            : (0, 0);

    private static long ReplayArea(
        Stroke stroke, SKRectI reach, SKImageInfo info, SKRectI? window, SKPointI origin)
    {
        // The paper in stroke coordinates: its corner is the origin.
        var page = SKRectI.Intersect(reach, SKRectI.Create(origin.X, origin.Y, info.Width, info.Height));
        if (page.Width <= 0 || page.Height <= 0) return 0;
        if (window is not { } wanted) return (long)page.Width * page.Height;
        if (!page.IntersectsWith(wanted)) return 0;
        if (origin != default
            || stroke.Tool.FillsAContour() || stroke.Tool == ToolKind.Gradient
            || stroke.Brush.Kind is BrushKind.Smudge or BrushKind.Blur
            || !ReplaysInDocumentSpace(info.Width, info.Height)
            || !WindowIsExact(stroke, null))
        {
            return (long)page.Width * page.Height;
        }

        var pad = (int)Math.Ceiling(DabReach(stroke.Brush)) + CeilingReachPx(stroke.Brush, 1.0) + WindowPad;
        var cut = SKRectI.Intersect(
            page, new SKRectI(wanted.Left - pad, wanted.Top - pad, wanted.Right + pad, wanted.Bottom + pad));
        return cut.Width <= 0 || cut.Height <= 0 ? 0 : (long)cut.Width * cut.Height;
    }

    /// <summary>
    /// The runs of a stroke's dabs that can reach a rectangle, as index ranges;
    /// all of them when there is no rectangle to keep to (B450).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Runs, not a filtered list</b>, so whatever stamps them still sees
    /// each dab beside its real neighbours. A dab is kept when the box round
    /// it and the dabs either side of it touches the rectangle — its
    /// neighbours too, because a mark can be joined from one dab to the next
    /// and a join between two dabs that both miss the rectangle can still
    /// cross it.
    /// </para>
    /// <para>
    /// The rectangle is already grown by the brush's reach, so a dab's centre
    /// is all that is asked about here.
    /// </para>
    /// </remarks>
    private static IEnumerable<(int From, int To)> RunsReaching(IReadOnlyList<Dab> dabs, SKRect? keep)
    {
        if (keep is not { } box)
        {
            yield return (0, dabs.Count);
            yield break;
        }

        var start = -1;
        for (var i = 0; i < dabs.Count; i++)
        {
            var a = dabs[Math.Max(0, i - 1)].Pos;
            var b = dabs[i].Pos;
            var c = dabs[Math.Min(dabs.Count - 1, i + 1)].Pos;
            var reaches =
                Math.Min(a.X, Math.Min(b.X, c.X)) <= box.Right && Math.Max(a.X, Math.Max(b.X, c.X)) >= box.Left
                && Math.Min(a.Y, Math.Min(b.Y, c.Y)) <= box.Bottom && Math.Max(a.Y, Math.Max(b.Y, c.Y)) >= box.Top;
            if (reaches)
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                yield return (start, i);
                start = -1;
            }
        }
        if (start >= 0) yield return (start, dabs.Count);
    }

    private static long _dabsStamped;

    /// <summary>How many dabs the paint path has been asked to stamp. See <see cref="ScratchPixels"/>.</summary>
    public static long DabsStamped => System.Threading.Interlocked.Read(ref _dabsStamped);

    private static long _scratchPixels;

    /// <summary>
    /// How many pixels of scratch the paint path has used since the process
    /// started: each stroke is stamped into a scratch of its own before it
    /// reaches the drawing, and the size of that scratch is most of what a
    /// stroke costs to replay.
    /// </summary>
    /// <remarks>
    /// A count rather than a time, for the tests that hold B450: what that fix
    /// is about is <em>how much was stamped</em>, and a millisecond assertion
    /// measures the machine it ran on.
    /// </remarks>
    public static long ScratchPixels => System.Threading.Interlocked.Read(ref _scratchPixels);

    /// <summary>
    /// Extra pixels round a window, past the brush's own reach: room for the
    /// antialiased edge of a dab and for a rounding of the device rectangle.
    /// </summary>
    private const int WindowPad = 4;

    /// <summary>
    /// Whether stamping only a window of this stroke leaves the pixels inside
    /// the window exactly as a whole stamp would (B450).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Refusing is the safe direction</b>: a stroke that is not windowed is
    /// stamped whole, which is what always happened. So this admits only what
    /// is known to be local — dabs, which land where their own position puts
    /// them, and the passes that read a bounded neighbourhood — and refuses
    /// everything whose result depends on where the scratch begins or on the
    /// stroke as a whole.
    /// </para>
    /// <para>
    /// A medium is simulated over the scratch it is given. Granulation and a
    /// plain texture pass seed a repeating field from the scratch's corner
    /// (<c>StampPaint</c> says so where it sizes it). A mixing brush carries
    /// colour along the whole stroke. Each would come out differently from a
    /// smaller scratch — as would a stroke painted inside a selection, whose
    /// mask is drawn from the scratch's corner — and each is refused here
    /// rather than reasoned about;
    /// <c>RegionRepaintWindowTests</c> holds every built-in brush, and a brush
    /// for each option this admits, to the whole render pixel for pixel.
    /// </para>
    /// </remarks>
    private static bool WindowIsExact(Stroke stroke, List<MixDeposit>? deposits)
    {
        var brush = stroke.Brush;
        return deposits is null
            // A selection's mask is rasterised in the scratch, under a
            // translation by the scratch's corner. A cut scratch moves it, and
            // a slanted edge came out up to 33 levels different on 157 bytes
            // of one patch (the adversary's angle; the test that measured it
            // is APatchedDrawingOfStrokesInsideASelectionIsTheWholeRender).
            && stroke.ClipId is null
            && brush.Mixing is null
            && brush.Medium.Kind == MediumKind.None
            && brush.Granulation <= 0
            && !HasTexture(brush);
    }

    /// <summary>
    /// Stamp a stroke onto <paramref name="target"/>. Brush strokes composite
    /// SrcOver; eraser strokes composite DstOut (they remove layer content).
    /// <paramref name="targetPixels"/> gives effect brushes (smudge/blur)
    /// read access to the canvas; without it they degrade to paint.
    ///
    /// <paramref name="draft"/> is the LIVE-PREVIEW path: it stamps into a
    /// scratch surface bounded to the new dabs (not the whole canvas) and
    /// skips the stroke-global effects (wet edge, granulation, feathered
    /// clips), so per-pointer-event cost is proportional to the segment, not
    /// the document. The committed stroke is always re-rendered exactly
    /// through the non-draft path — draft never touches the record.
    /// </summary>
    /// <param name="info">
    /// The DOCUMENT size, always — stroke geometry and the bounds derived from
    /// it stay in document coordinates whatever <paramref name="outputScale"/>
    /// says.
    /// </param>
    /// <param name="outputScale">
    /// Pixels per document unit in the target. A render at 2 produces a
    /// sharper image of the same stroke, not a different one: the geometry is
    /// never multiplied, only the surfaces it is rasterised into. See
    /// <see cref="Hash01"/> — every dynamic is seeded from a dab's document
    /// position, and scaling coordinates would re-roll all of them.
    /// Ignored on the draft path, which is display-only and always 1.
    /// </param>
    /// <param name="backdrop">
    /// The composite of everything beneath this layer, for a stroke that asked
    /// to sample all of them. Null when there is nothing underneath or the
    /// caller cannot supply it, in which case an all-layers stroke falls back
    /// to its own layer — the same mark it would have made before the option
    /// existed, rather than nothing.
    /// </param>
    /// <param name="draftDabs">
    /// The whole stroke already walked, for a live-preview effect pass. Only the effect brushes read
    /// it, and only when <paramref name="draft"/> is set: they need the <em>commit's</em> dab
    /// positions, which a per-segment walk cannot produce (B54). Null walks the stroke here.
    /// </param>
    /// <param name="draftFromDab">
    /// The first dab in <paramref name="draftDabs"/> that is not settled yet. Dabs before it were
    /// stamped by an earlier pointer event and must not be drawn again — an antialiased rim redrawn
    /// with <c>Src</c> does not land where it did the first time.
    /// </param>
    /// <param name="origin">
    /// Where the paper's top-left corner sits in stroke coordinates —
    /// <see cref="Scene.Left"/> and <see cref="Scene.Top"/>. Zero for a document
    /// that has never been resized, which is why every existing caller can leave
    /// it alone. See the coordinate-space note on <see cref="ToSurface"/>: this
    /// is the only quantity that separates the two spaces, and getting it wrong
    /// moves the paper under the ink rather than failing loudly.
    /// </param>
    /// <param name="frameIndex">
    /// Which cel is being drawn. Only a group reads it, and only for an effect
    /// it carries, whose parameters can be keyed (Q265). Every caller that has
    /// no timeline position leaves it at zero, and the bounded paths refuse a
    /// drawing whose pixels depend on it.
    /// </param>
    public static void StampStroke(
        SKCanvas target, Stroke stroke, SKImageInfo info, SKBitmap? targetPixels = null,
        bool draft = false, double outputScale = 1.0, SKBitmap? backdrop = null,
        IReadOnlyList<Dab>? draftDabs = null, int draftFromDab = 0, SKPointI origin = default,
        SKRectI? window = null, int frameIndex = 0)
    {
        // A group has no points of its own: it is the strokes inside it, drawn
        // on a surface of their own and put onto this one (Q265).
        if (stroke.Group is { } group)
        {
            StrokeGroupRenderer.Stamp(
                target, stroke, group, info, targetPixels, draft ? 1.0 : outputScale, backdrop, origin, window,
                frameIndex);
            return;
        }

        if (stroke.Points.Count == 0) return;

        // All contours rather than paths, differing only in whether the region
        // lands over what is there or takes it away (B173). Set type is the
        // third: a glyph is an outline, and there is nothing about filling one
        // that a letter needs and a poured region does not.
        if (stroke.Tool.FillsAContour())
        {
            StampFill(target, stroke, info, outputScale, origin);
            return;
        }

        if (stroke.Tool == ToolKind.Gradient)
        {
            StampGradient(target, stroke, info, targetPixels, outputScale, origin);
            return;
        }

        switch (stroke.Brush.Kind)
        {
            case BrushKind.Smudge when targetPixels is not null && stroke.Tool != ToolKind.Eraser:
            {
                using var owned = SampledSource(stroke, targetPixels, backdrop, info);
                var read = owned ?? targetPixels;
                WithHardClip(
                    target, stroke, outputScale, origin,
                    () => StampSmudge(target, read, stroke, outputScale, origin));
                return;
            }

            case BrushKind.Blur when targetPixels is not null && stroke.Tool != ToolKind.Eraser:
            {
                using var owned = SampledSource(stroke, targetPixels, backdrop, info);
                var read = owned ?? targetPixels;
                if (stroke.Brush.Wet is not null)
                {
                    // A rewetting brush (Q255): the same reading of the layer as
                    // it was, and a result that is a function of it and of where
                    // the brush went - so a draft and a commit are one render.
                    WithHardClip(
                        target, stroke, draft ? 1.0 : outputScale, origin,
                        () => StampWet(target, read, stroke, draft ? 1.0 : outputScale, origin, draft ? draftDabs : null));
                    return;
                }
                if (draft)
                {
                    // Whole-stroke dabs, so densification and spacing are the commit's (B54). A
                    // caller with no range of its own stamps all of them, which is what a
                    // single-shot draft render means.
                    var walk = draftDabs ?? WalkDabs(stroke);
                    WithHardClip(
                        target, stroke, 1.0, origin,
                        () => StampBlurDraft(target, read, stroke, info, walk, draftFromDab, origin));
                }
                else
                {
                    WithHardClip(
                        target, stroke, outputScale, origin,
                        () => StampBlur(target, read, stroke, info, outputScale, origin));
                }
                return;
            }
        }

        // Symmetry, and only on the paint path — every tool above has already
        // returned. Fill reflects contours rather than dabs, and smudge and
        // blur READ pixels, which a canvas transform does not carry (see the
        // coordinate-space note on ToSurface): both need their own pass and
        // their own evidence, so an axis is deliberately ignored for them
        // rather than half-honoured. Q185 records that narrowing.
        //
        // One walk, N stamps. The placements come off the axis alone, so this
        // is a small array per render and nothing per dab; each copy then
        // computes its own bounded region inside StampPaint.
        // One entry, holding null, for every ordinary stroke — so this is the
        // same call it always was, through a loop that runs once.
        // A mixing brush's deposits are computed once, on the drawn mark, and
        // every copy lays the same colours: the copy is the mark, moved (Q232).
        var deposits = stroke.Brush.Mixing is null ? null : new List<MixDeposit>();
        foreach (var m in SymmetryCopies(stroke))
        {
            if (draft) StampPaintDraft(target, stroke, info, targetPixels, origin, m);
            else StampPaint(target, stroke, info, targetPixels, outputScale, origin, m, deposits, window);
        }
    }

    /// <summary>
    /// A document point in the pixels of a surface whose top-left is
    /// <paramref name="origin"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Two coordinate spaces run through this file, and the whole of the
    /// origin's cost is keeping them apart.</b>
    /// </para>
    /// <list type="bullet">
    /// <item><b>Document</b> — what a <c>Stroke</c> records and what every
    /// <c>Hash01</c> seed must receive. It does not change when the paper is
    /// resized, which is the entire point of <see cref="Scene.OriginX"/>: a dab
    /// keeps its scatter, size, flow, roundness, rotation and colour jitters
    /// because it keeps its coordinate.</item>
    /// <item><b>Surface</b> — a pixel in a layer bitmap or a scratch, where
    /// (0,0) is the document's top-left corner. Anything indexing pixels
    /// directly, extracting a subset, or reporting a region to repaint speaks
    /// this.</item>
    /// </list>
    /// <para>
    /// The canvas transform converts between them for everything that draws
    /// (<see cref="InDocumentSpace"/>). Raw pixel access has no transform to
    /// carry it, so it converts here — and the failure when it does not is
    /// silent: the mark keeps its shape and lands in the wrong place, or keeps
    /// its place and re-rolls its grain. <c>DocumentOriginTests</c> is the guard,
    /// and it is a byte comparison for exactly that reason.
    /// </para>
    /// </remarks>
    private static SKPoint ToSurface(SKPoint document, SKPointI origin) =>
        origin is { X: 0, Y: 0 }
            ? document
            : new SKPoint(document.X - origin.X, document.Y - origin.Y);

    /// <inheritdoc cref="ToSurface(SKPoint, SKPointI)"/>
    private static SKRectI ToSurface(SKRectI document, SKPointI origin) =>
        origin is { X: 0, Y: 0 }
            ? document
            : new SKRectI(
                document.Left - origin.X, document.Top - origin.Y,
                document.Right - origin.X, document.Bottom - origin.Y);

    /// <summary>
    /// What a smudge or blur actually reads, or null to read its own layer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The layer is composited <em>over</em> whatever is beneath rather than
    /// replacing it, because "sample all layers" means what you can see: the
    /// artist is smudging the picture, and the picture at that point is this
    /// layer's paint on top of everything below it. Reading the backdrop alone
    /// would smudge the background through the very strokes being blended into
    /// it.
    /// </para>
    /// <para>
    /// A baked stroke reads what it froze, which is why it needs neither the
    /// caller's backdrop nor an invalidation rule: it carries its own.
    /// </para>
    /// </remarks>
    private static SKBitmap? SampledSource(
        Stroke stroke, SKBitmap layer, SKBitmap? backdrop, SKImageInfo info)
    {
        // No ThisLayer fast path: neither branch below matches it, so an early
        // return would be a line no test could distinguish from its absence.
        var source = stroke.Brush.SampleSource;
        if (source == SampleSource.ThisLayer) return null;

        SKBitmap? beneath = null;
        var owned = false;
        if (source == SampleSource.AllLayersLive && backdrop is not null)
        {
            // A caller that can hand over the stack at render time wins.
            beneath = backdrop;
        }
        else if (stroke.Baked is { PngBase64.Length: > 0 } baked)
        {
            // Otherwise the stroke's own frozen sample, and that is the normal
            // path for BOTH modes. Live is kept current by re-freezing it
            // whenever a layer beneath changes rather than by re-reading the
            // stack on every render — one place that can be wrong instead of
            // one per render path. The difference between the two modes is
            // therefore when the sample is refreshed, not how it is read.
            beneath = BakedBackdrop(baked, layer.Width, layer.Height);
            owned = true;
        }
        if (beneath is null) return null;

        var merged = new SKBitmap(
            new SKImageInfo(layer.Width, layer.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(merged))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(beneath, 0, 0);
            canvas.DrawBitmap(layer, 0, 0);
            canvas.Flush();
        }
        if (owned) beneath.Dispose();
        return merged;
    }

    /// <summary>A baked sample expanded back to the layer's own frame.</summary>
    private static SKBitmap? BakedBackdrop(BakedSample baked, int width, int height)
    {
        SKBitmap? patch = null;
        try
        {
            patch = PngCodec.Decode(baked.PngBase64);
        }
        catch
        {
            // A corrupt sample falls back to reading the layer, which is the
            // mark this stroke would have made without the option. Losing the
            // blend is a smaller failure than refusing to open the document.
            return null;
        }
        var full = new SKBitmap(
            new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(full))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(patch, baked.X, baked.Y);
            canvas.Flush();
        }
        patch.Dispose();
        return full;
    }

    /// <summary>
    /// Freeze what a stroke sampled, cropped to the pixels it can reach.
    /// </summary>
    /// <remarks>
    /// Called once, when the stroke is committed. The crop is what keeps this
    /// affordable: a smudge reaches a few hundred pixels, and storing the whole
    /// canvas per stroke would put a megabyte in the record for a mark the size
    /// of a thumbnail.
    /// </remarks>
    public static BakedSample? BakeSample(Stroke stroke, SKBitmap backdrop, SKImageInfo info)
    {
        if (CommitBounds(stroke, info) is not { } rect) return null;
        rect.Intersect(new SKRectI(0, 0, backdrop.Width, backdrop.Height));
        if (rect.Width <= 0 || rect.Height <= 0) return null;

        using var patch = new SKBitmap(
            new SKImageInfo(rect.Width, rect.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(patch))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(backdrop, -rect.Left, -rect.Top);
            canvas.Flush();
        }
        return new BakedSample { PngBase64 = PngCodec.Encode(patch), X = rect.Left, Y = rect.Top };
    }

    /// <summary>
    /// Restrict a stroke to pixels the layer already had. The mask is the
    /// target's own alpha as it stands right now, which is exactly right:
    /// strokes are stamped in record order, so "now" is the content before
    /// this stroke. That means nothing has to be stored with the stroke
    /// beyond the flag, and a reload reconstructs the same mask for free.
    /// </summary>
    private static void ApplyAlphaLock(SKCanvas scratchCanvas, Stroke stroke, SKBitmap? targetPixels, SKRectI dev)
    {
        if (!stroke.AlphaLocked || targetPixels is null) return;
        using var pixels = targetPixels.PeekPixels();
        if (pixels is null) return;
        using var existing = SKImage.FromPixels(pixels);
        if (existing is null) return;

        // Keep only where the layer already has paint. The layer bitmap is at
        // the same resolution as the scratch (both come from the render's
        // output scale), so this is a straight offset by the scratch's origin.
        using var keep = new SKPaint { BlendMode = SKBlendMode.DstIn };
        scratchCanvas.DrawImage(existing, -dev.Left, -dev.Top, keep);
    }

    /// <summary>An even-odd path from closed contours (fill regions, selections).</summary>
    public static SKPath PathFromContours(IEnumerable<IReadOnlyList<StrokePoint>> contours)
    {
        var path = new SKPath { FillType = SKPathFillType.EvenOdd };
        foreach (var contour in contours)
        {
            if (contour.Count < 3) continue;
            path.MoveTo((float)contour[0].X, (float)contour[0].Y);
            for (var i = 1; i < contour.Count; i++)
            {
                path.LineTo((float)contour[i].X, (float)contour[i].Y);
            }
            path.Close();
        }
        return path;
    }

    /// <summary>A filled region stroke: outer contour + holes, even-odd, at stroke opacity.</summary>
    private static void StampFill(
        SKCanvas target, Stroke stroke, SKImageInfo info, double outputScale, SKPointI origin)
    {
        if (stroke.Points.Count < 3) return;
        // A fill is contours, so it rasterises sharp at any output scale.
        var dev = DeviceRect(new SKRectI(0, 0, info.Width, info.Height), outputScale);
        var local = new SKImageInfo(dev.Width, dev.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var scratch = SKSurface.Create(local);
        if (scratch is null) throw new InvalidOperationException("Could not create scratch surface.");
        var canvas = scratch.Canvas;
        canvas.Clear(SKColors.Transparent);

        InDocumentSpace(canvas, dev, outputScale, origin, () =>
        {
            var contours = new List<IReadOnlyList<StrokePoint>> { stroke.Points };
            if (stroke.Holes is not null) contours.AddRange(stroke.Holes);
            using var path = PathFromContours(contours);
            using var paint = new SKPaint { IsAntialias = stroke.Brush.AntiAlias, Color = StrokeColor(stroke) };
            canvas.DrawPath(path, paint);
        });
        ApplyClip(canvas, stroke, local, dev, outputScale, origin);

        using var snapshot = scratch.Snapshot();
        using var composite = new SKPaint
        {
            Color = SKColors.White.WithAlpha((byte)Math.Round(Math.Clamp(stroke.Brush.Opacity, 0, 1) * 255)),
            // B173. The one line that separates a region laid down from a
            // region taken away — everything above it, contour to clip to
            // anti-aliasing, is identical for both.
            BlendMode = stroke.Tool == ToolKind.ClearRegion
                ? SKBlendMode.DstOut
                : SKBlendMode.SrcOver,
        };
        target.DrawImage(snapshot, 0, 0, composite);
    }

    /// <summary>
    /// A gradient ramp across the whole layer, bounded by whatever the stroke
    /// was drawn under — its selection, its alpha lock, its opacity.
    ///
    /// The axis is the two points the artist dragged, in document
    /// coordinates, and the ramp is a pure function of that axis and the
    /// stops. No dabs, no dynamics, nothing seeded from position: a gradient
    /// is the one mark in the app with no stochastic element at all, so
    /// invariant 2 costs nothing here.
    ///
    /// A gradient with no selection covers the layer, which is what every
    /// other tool does with a gradient too — the selection IS the shape.
    /// </summary>
    private static void StampGradient(
        SKCanvas target, Stroke stroke, SKImageInfo info, SKBitmap? targetPixels, double outputScale,
        SKPointI origin)
    {
        if (stroke.Points.Count < 2) return;
        if (stroke.GradientId is null) return;
        if (PaletteRegistry.ResolveGradient(stroke.GradientId) is not { } gradient) return;

        var dev = DeviceRect(new SKRectI(0, 0, info.Width, info.Height), outputScale);
        var local = new SKImageInfo(dev.Width, dev.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var scratch = SKSurface.Create(local);
        if (scratch is null) return;
        var canvas = scratch.Canvas;
        canvas.Clear(SKColors.Transparent);

        // Both tracks. Building the shader from the colour stops alone drops
        // every opacity stop that sits between two of them — which is most of
        // them, since the whole reason opacity has its own track is that it
        // changes in different places.
        var marks = GradientOps.Ordered(gradient).Select(s => s.Position);
        if (gradient.AlphaStops is { } alphas) marks = marks.Concat(alphas.Select(s => s.Position));
        var stops = marks
            .Select(p => Math.Clamp(p, 0, 1))
            .Distinct()
            .OrderBy(p => p)
            .ToList();
        if (stops.Count == 0) return;

        var colors = new SKColor[stops.Count];
        var positions = new float[stops.Count];
        for (var i = 0; i < stops.Count; i++)
        {
            var (r, g, b, a) = GradientOps.Sample(gradient, stops[i]);
            colors[i] = new SKColor(r, g, b, a);
            positions[i] = (float)stops[i];
        }

        var tile = gradient.Spread switch
        {
            GradientSpread.Repeat => SKShaderTileMode.Repeat,
            GradientSpread.Mirror => SKShaderTileMode.Mirror,
            _ => SKShaderTileMode.Clamp,
        };

        var from = new SKPoint((float)stroke.Points[0].X, (float)stroke.Points[0].Y);
        var to = new SKPoint((float)stroke.Points[^1].X, (float)stroke.Points[^1].Y);

        InDocumentSpace(canvas, dev, outputScale, origin, () =>
        {
            using var shader = gradient.Kind == GradientKind.Radial
                // Radial: the drag is centre-to-edge, so its length is the
                // radius. A zero-length drag would make a degenerate shader.
                ? SKShader.CreateRadialGradient(
                    from, Math.Max(0.01f, Distance(from, to)), colors, positions, tile)
                : SKShader.CreateLinearGradient(from, to, colors, positions, tile);
            using var paint = new SKPaint { Shader = shader, IsAntialias = stroke.Brush.AntiAlias };
            canvas.DrawRect(new SKRect(0, 0, info.Width, info.Height), paint);
        });

        ApplyClip(canvas, stroke, local, dev, outputScale, origin);
        ApplyAlphaLock(canvas, stroke, targetPixels, dev);

        using var snapshot = scratch.Snapshot();
        using var composite = new SKPaint
        {
            Color = SKColors.White.WithAlpha((byte)Math.Round(Math.Clamp(stroke.Brush.Opacity, 0, 1) * 255)),
            BlendMode = SKBlendMode.SrcOver,
        };
        target.DrawImage(snapshot, dev.Left, dev.Top, composite);
    }

    /// <summary>
    /// The colour a stroke actually paints: its palette swatch if it has one
    /// and the swatch still exists, otherwise the literal it recorded.
    ///
    /// The fallback is not a nicety. A document can arrive with its palette
    /// removed, or referencing a swatch someone deleted, and the honest
    /// answer then is the colour the artist last saw — not black, and not a
    /// refusal to render.
    /// </summary>
    public static SKColor StrokeColor(Stroke stroke) =>
        stroke.SwatchId is { Length: > 0 } id
        && PaletteRegistry.ResolveSwatch(stroke.PaletteId, id) is { } swatch
            ? ParseColor(swatch.Color)
            : ParseColor(stroke.Color);

    private static float Distance(SKPoint a, SKPoint b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        return (float)Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>
    /// Apply the stroke's recorded selection (if any) to a scratch whose
    /// device origin is <paramref name="dev"/>. The selection is a path, so it
    /// rasterises sharp at whatever <paramref name="outputScale"/> asks for;
    /// its feather is a physical width and scales with it.
    /// </summary>
    internal static void ApplyClip(
        SKCanvas scratchCanvas, Stroke stroke, SKImageInfo local, SKRectI dev, double outputScale,
        SKPointI origin)
    {
        if (stroke.ClipId is null || ClipRegionRegistry.Resolve(stroke.ClipId) is not { } region) return;
        using var mask = SKSurface.Create(local);
        if (mask is null) return;
        mask.Canvas.Clear(SKColors.Transparent);
        InDocumentSpace(mask.Canvas, dev, outputScale, origin, () =>
        {
            using var path = PathFromContours(region.Contours);
            using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
            if (region.Feather > 0)
            {
                var sigma = (float)(region.Feather / 2);
                paint.ImageFilter = SKImageFilter.CreateBlur(sigma, sigma);
            }
            mask.Canvas.DrawPath(path, paint);
        });
        using var maskImage = mask.Snapshot();
        using var clipPaint = new SKPaint { BlendMode = SKBlendMode.DstIn };
        scratchCanvas.DrawImage(maskImage, 0, 0, clipPaint);
    }

    /// <summary>
    /// Smudge/blur mutate the target directly — clip them with a hard path
    /// clip. The contours are document coordinates and the target is at
    /// <paramref name="outputScale"/>, so the clip path is scaled while the
    /// stamps inside it position themselves.
    /// </summary>
    /// <summary>
    /// Draw through the stroke's selection, at document scale - the same clip a
    /// replay of it draws through, for a live path that renders a rectangle at
    /// a time (the Water brush).
    /// </summary>
    public static void WithStrokeClip(SKCanvas target, Stroke stroke, Action stamp) =>
        WithHardClip(target, stroke, 1.0, default, stamp);

    private static void WithHardClip(
        SKCanvas target, Stroke stroke, double outputScale, SKPointI origin, Action stamp)
    {
        if (stroke.ClipId is null || ClipRegionRegistry.Resolve(stroke.ClipId) is not { } region)
        {
            stamp();
            return;
        }
        target.Save();
        using (var path = PathFromContours(region.Contours))
        {
            // A clip region's contours are document coordinates and the canvas
            // being clipped is a surface, so the origin comes off before the
            // scale — the same document-then-surface order every conversion in
            // this file uses.
            if (origin.X != 0 || origin.Y != 0)
            {
                path.Transform(SKMatrix.CreateTranslation(-origin.X, -origin.Y));
            }
            if (outputScale != 1.0) path.Transform(SKMatrix.CreateScale((float)outputScale, (float)outputScale));
            target.ClipPath(path, antialias: true);
        }
        stamp();
        target.Restore();
    }

    // ---- paint (the default pipeline) ----------------------------------------

    /// <param name="symmetry">
    /// Where this copy lands, for a stroke painted under symmetry. The bounds
    /// below are the <em>transformed</em> mark's, so each copy gets a scratch
    /// and a composite of its own — N copies are N bounded regions rather than
    /// one rectangle enclosing them, which for a radial order would be very
    /// nearly the whole page (invariant 6, charter O3).
    /// </param>
    private static void StampPaint(
        SKCanvas target, Stroke stroke, SKImageInfo info, SKBitmap? targetPixels, double outputScale,
        SKPointI origin, SKMatrix? symmetry = null, List<MixDeposit>? deposits = null,
        SKRectI? window = null)
    {
        // The scratch covers only what the stroke can reach — dabs, effects
        // and feathered clips all happen inside it. This is what keeps a
        // stroke commit independent of the canvas size (a full-canvas
        // granulation pass alone used to cost most of a second).
        var brush = stroke.Brush;
        var margin = DabReach(brush);
        var region = stroke.ClipId is null ? null : ClipRegionRegistry.Resolve(stroke.ClipId);
        if (region is { Feather: > 0 }) margin += (float)(region.Feather * 2);
        if (SegmentBounds(stroke, info, margin, origin, symmetry) is not { } rect) return;

        // B450. The caller only wants a rectangle of this stroke — a region
        // repaint — so the scratch is that rectangle and not the stroke: the
        // scratch is most of what a stroke costs to replay, and stamping all
        // of it for the canvas clip to throw away made a small patch on a busy
        // drawing as dear as the drawing. Grown by as far as anything in this
        // path reads sideways, so every pixel inside the window is computed
        // from the same neighbours it had in the whole render.
        //
        // Only where the dabs go into the document's own plane — scale 1, no
        // origin, a document that fits one. Anywhere else the scratch sits
        // under a translation, and Skia's gradient arithmetic is not
        // translation-invariant: a smaller scratch moved the translation and
        // a few bytes came out a level different at 2x (the test that found
        // it is APatchAtTwiceTheResolutionIsTheWholeRender). Those renders are
        // stamped whole, as they always were.
        SKRect? keep = null;
        if (window is { } wanted
            && outputScale == 1.0 && origin.X == 0 && origin.Y == 0
            && ReplaysInDocumentSpace(info.Width, info.Height)
            && WindowIsExact(stroke, deposits))
        {
            var pad = (int)Math.Ceiling(margin) + CeilingReachPx(brush, 1.0) + WindowPad;
            var grown = new SKRectI(wanted.Left - pad, wanted.Top - pad, wanted.Right + pad, wanted.Bottom + pad);
            var cut = SKRectI.Intersect(rect, grown);
            if (cut.Width <= 0 || cut.Height <= 0) return;
            rect = cut;
            // And only the dabs that can reach it. The scratch was the smaller
            // half of the cost: on the owner-shaped fixture a 120-pixel patch
            // with the scratch cut and every dab still stamped took half the
            // whole render's time. Not under symmetry, where a dab's position
            // is the drawn copy's and this rectangle is the reflected one's.
            if (symmetry is null)
            {
                keep = SKRect.Create(cut.Left, cut.Top, cut.Width, cut.Height);
                keep = SKRect.Inflate(keep.Value, margin + 2, margin + 2);
            }
        }

        // Bigger surface, same geometry. The scratch is allocated at output
        // resolution but the dabs are stamped in unchanged document
        // coordinates under a canvas transform, so every Hash01 seeded from a
        // dab position receives the identical input at every scale. Scaling
        // the coordinates instead would re-roll all ten dynamics.
        //
        // `rect` is a DOCUMENT rect, because the granulation and texture passes
        // below seed a repeating field from its corner. The scratch it sizes is
        // a surface, so the origin comes off here and nowhere else — which is
        // what keeps the composite at the bottom unchanged.
        var dev = DeviceRect(ToSurface(rect, origin), outputScale);
        var local = new SKImageInfo(dev.Width, dev.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        System.Threading.Interlocked.Add(ref _scratchPixels, (long)dev.Width * dev.Height);

        // One mark, made once (docs/DESIGN-paint-path.md). The live path stamps
        // its dabs into a document-sized scratch under an identity matrix; this
        // used to stamp them into a stroke-sized one under a translation, and
        // Skia's gradient arithmetic is not translation-invariant — the two
        // marks differed by a level on a few dozen pixels, which is what kept
        // "live equals replay" a tolerance instead of a fact. When the render
        // is the document's own (scale 1, no origin), the dabs go into a pooled
        // document-sized plane through its own canvas, in document coordinates,
        // exactly as live, and the stroke's window of it is copied into the
        // scratch — a copy of whole pixels, which is exact.
        using var plane = DocPlane.Rent(info, dev, outputScale, origin, brush);
        using var scratch = SKSurface.Create(local);
        if (scratch is null) throw new InvalidOperationException("Could not create scratch surface.");
        var canvas = scratch.Canvas;
        canvas.Clear(SKColors.Transparent);
        // Where the dabs are drawn: the plane in document space, or the scratch
        // under the old translation when there is no plane to use. A plane's
        // canvas carries no offset, and is clipped to the window in device
        // space so a symmetry matrix cannot move the clip.
        var dabCanvas = plane?.InkCanvas ?? canvas;
        var dabSpace = plane is null ? dev : new SKRectI(0, 0, dev.Width, dev.Height);

        // Everything below works in DEVICE pixels on a scratch whose origin is
        // dev.Left/dev.Top; the passes that need document coordinates say so.
        // The footprint the dabs are allowed to reach, accumulated as a maximum
        // beside them. Opaque, because that is what makes Skia's Lighten a real
        // max — see StampFootprint.
        // The ceiling, at the resolution the brush asks for (CeilingScale) — in
        // the plane's own buffer of that size when there is a plane, so it is
        // the live path's buffer to the pixel, and in a stroke-sized one
        // otherwise.
        var needsCap = NeedsFootprintCap(brush);
        var ceilingScale = needsCap ? CeilingScale(brush) : 1.0;
        var reach = CeilingReachPx(brush, outputScale * ceilingScale);
        var capPlane = needsCap && plane is not null ? plane.CapAt(ceilingScale) : default;
        using var footprint = needsCap && plane is null
            ? SKSurface.Create(new SKImageInfo(
                Math.Max(1, (int)Math.Ceiling(dev.Width * ceilingScale) + 2),
                Math.Max(1, (int)Math.Ceiling(dev.Height * ceilingScale) + 2),
                SKColorType.Rgba8888, SKAlphaType.Opaque))
            : null;
        footprint?.Canvas.Clear(SKColors.Black);
        var capCanvas = !needsCap ? null : capPlane.Canvas ?? footprint!.Canvas;
        if (plane is not null)
        {
            // The window is cleared under a clip and the dabs are then drawn
            // WITHOUT one. A dab that follows the stroke is an oval under a
            // rotation, which Skia fills as a path, and its antialiased edge
            // is not the same arithmetic under a clip as without one - even a
            // clip the dab lies wholly inside. The live scratch has no clip,
            // so with one here Oil (flat) replayed a level away from the mark
            // the pen made on a handful of pixels (PenUpChangesNothingTests).
            // What a dab spills outside the window is never read: every use
            // clears its own window first and copies only that window out.
            dabCanvas.Save();
            dabCanvas.ClipRect(dev);
            dabCanvas.Clear(SKColors.Transparent);
            dabCanvas.Restore();
            dabCanvas.Save();
            if (capPlane.Bitmap is { } capBuffer)
            {
                // Everything the cap can read: the stroke's window at the
                // ceiling's scale, and the reach the swept ceiling looks across.
                var capRect = SKRectI.Intersect(
                    new SKRectI(
                        (int)Math.Floor(dev.Left * ceilingScale) - reach - 2,
                        (int)Math.Floor(dev.Top * ceilingScale) - reach - 2,
                        (int)Math.Ceiling(dev.Right * ceilingScale) + reach + 2,
                        (int)Math.Ceiling(dev.Bottom * ceilingScale) + reach + 2),
                    new SKRectI(0, 0, capBuffer.Width, capBuffer.Height));
                capCanvas!.Save();
                capCanvas.ClipRect(capRect);
                capCanvas.Clear(SKColors.Black);
                capCanvas.Restore();
                capCanvas.Save();
            }
        }

        InDocumentSpace(dabCanvas, dabSpace, outputScale, origin, () =>
        {
            // The dabs, mixed or plain. The drawn mark (no symmetry matrix)
            // samples the ground and records what each dab deposited; a copy
            // replays those deposits under its own transform.
            void Dabs(SKCanvas? fp)
            {
                if (deposits is not null && symmetry is null)
                {
                    // Flushed per dab inside; the pixmap is a view of the raster
                    // surface's own memory, so it sees every dab laid before.
                    //
                    // With a plane the dabs and the ground they read are in
                    // document coordinates, as they are while drawing: the
                    // stroke so far is the plane itself and the layer beneath
                    // lines up with it pixel for pixel. A mixing dab's colour
                    // depends on the pixels of every dab before it, so the two
                    // paths have to agree on each one exactly for the live
                    // mark to be the replay - under a translation they were a
                    // level apart on a scattering of pixels, and that was
                    // carried down the whole stroke.
                    using var scratchPixels = plane is null ? scratch.PeekPixels() : plane.Ink.PeekPixels();
                    using var beneathPixels = targetPixels?.PeekPixels();
                    var ground = new MixGround(
                        scratchPixels, beneathPixels,
                        plane is null ? new SKPointI(dev.Left, dev.Top) : default,
                        dabCanvas.TotalMatrix);
                    StampMixedDabRange(dabCanvas, stroke, WalkDabs(stroke), 0, int.MaxValue, ground, default, deposits, fp);
                }
                else
                {
                    var walked = WalkDabs(stroke);
                    foreach (var (from, to) in RunsReaching(walked, keep))
                    {
                        StampDabRange(dabCanvas, stroke, walked, from, to, fp, false, deposits);
                    }
                }
            }

            if (!needsCap && plane is not null && DrawsAsOneSilhouette(brush))
            {
                // The live path's own two steps, in the same space: coverage as
                // a running maximum into a document-sized buffer, then that
                // buffer turned to ink. StampSilhouette's layer does the same
                // sum at a layer's offset and through a different blit, and the
                // two marks disagreed by a level along every edge — most of a
                // fine ink line. A silhouette brush has no footprint, so the
                // ceiling's plane is free to be the coverage.
                var cover = plane.CapCanvas;
                var all = WalkDabs(stroke);
                cover.Save();
                cover.ClipRect(dev);
                cover.Clear(SKColors.Black);
                InDocumentSpace(
                    cover, dabSpace, outputScale, origin,
                    () =>
                    {
                        foreach (var (from, to) in RunsReaching(all, keep)) AccumulateCoverage(cover, brush, all, from, to);
                    },
                    symmetry);
                cover.Restore();
                cover.Flush();
                var held = dabCanvas.Save();
                dabCanvas.ResetMatrix();
                CoverageToInk(dabCanvas, plane.Cap, stroke, dev);
                dabCanvas.RestoreToCount(held);
            }
            else if (!needsCap)
            {
                Dabs(null);
            }
            else
            {
                // The footprint has to be laid down in the same space as the
                // dabs, so it takes the same transform rather than a rebuilt one.
                capCanvas!.Save();
                if (ceilingScale != 1.0) capCanvas.Scale((float)ceilingScale);
                InDocumentSpace(
                    capCanvas, dabSpace, outputScale, origin,
                    () => Dabs(capCanvas), symmetry);
                capCanvas.Restore();
                if (plane is not null)
                {
                    // The live path's own call, on the same two buffers in the
                    // same frame of reference: the cap in place, in document
                    // coordinates.
                    capCanvas.Flush();
                }
                else
                {
                    footprint!.Canvas.Flush();
                    using var capPix = footprint.PeekPixels();
                    if (capPix is not null)
                    {
                        CapToFootprint(
                            scratch, capPix, local, new FootprintSpace(ceilingScale, 0, 0), reach,
                            RimOf(brush, outputScale * ceilingScale));
                    }
                }
            }

            if (plane is not null && NeedsBandFinish(brush))
            {
                // The finish, by the live path's own call on the same buffers in
                // the same frame of reference: the ceiling and its rim, the
                // grain, the paper — in place, in document coordinates
                // (docs/DESIGN-paint-path.md, "Every effect is dab-final").
                dabCanvas.Flush();
                FinishBand(plane.Ink, needsCap ? capPlane.Bitmap : null, dev, brush, ceilingScale);
            }

            // The medium replaces the flat texture effects: wet edge and
            // granulation are the cheap stand-ins for what the simulation
            // actually computes, so running both would double the rim and the
            // grain.
            if (plane is null && brush.Medium.Kind == MediumKind.None && !HasTexture(brush) && brush.Granulation > 0)
            {
                // `rect` is THIS COPY's rectangle and the canvas still carries
                // the copy's transform, so handing it to a draw call transforms
                // it a SECOND time — the mask lands back over the drawn mark's
                // position, outside this copy's own scratch, and Skia clips it
                // away in silence. Every symmetry test set Granulation to 0, so
                // none of them caught it.
                //
                // The grain is anchored to the DOCUMENT rather than to the
                // stroke, which is what the repeating shader aligned to the
                // origin is for. So the mask must cover the copy's pixels while
                // the field is sampled at the copy's own document coordinates:
                // draw the AUTHORED rectangle, which the active matrix maps onto
                // the copy, and undo that matrix inside the shader. With no
                // symmetry both reduce to exactly what was here before.
                var grainRect = symmetry is null
                    ? rect
                    : SegmentBounds(stroke, info, margin, origin) ?? rect;
                ApplyGranulation(dabCanvas, brush, grainRect, symmetry);
            }
        }, symmetry);
        if (plane is not null)
        {
            // Under no transform: the copy is device pixels to device pixels.
            plane.CopyWindow(plane.Ink, dabCanvas, dev, canvas);
            dabCanvas.Restore();
            if (capPlane.Bitmap is not null) capCanvas!.Restore();
        }

        if (brush.Medium.Kind != MediumKind.None)
        {
            Media.MediumSimulator.Apply(scratch, targetPixels, StrokeColor(stroke), brush.Medium, dev);
        }
        else
        {
            // The wet edge is the ceiling's rim and a tooth is the ceiling
            // itself, both applied with the footprint above; an ungated paper
            // was laid by FinishBand when there was a plane.
            if (plane is null && HasPaperStencil(brush)) ApplyTexture(canvas, brush, rect, local);
        }
        ApplyClip(canvas, stroke, local, dev, outputScale, origin);
        ApplyAlphaLock(canvas, stroke, targetPixels, dev);

        using var snapshot = scratch.Snapshot();
        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha((byte)Math.Round(Math.Clamp(brush.Opacity, 0, 1) * 255)),
            BlendMode = BlendModes.ForStroke(stroke),
        };
        target.DrawImage(snapshot, dev.Left, dev.Top, paint);
    }

    /// <summary>
    /// Run the post-dab pipeline over dabs that have <em>already been
    /// stamped</em>, and write the result into <paramref name="destination"/>.
    ///
    /// This exists for the live preview. Medium, wet edge, texture and
    /// granulation are stroke-global — the rim comes from the whole
    /// silhouette, the fluid flows across the whole wet area — so the preview
    /// has to recompute them over the entire stroke each time, not per
    /// segment. Doing that through <see cref="StampStroke"/> re-stamped every
    /// dab on every pass, which is O(stroke length) work to reproduce pixels
    /// the preview already had sitting in its scratch. Here the dabs are
    /// copied in and only the effects run, so a pass costs what the effects
    /// cost and stops growing with the number of dabs.
    ///
    /// Deliberately does NOT apply the clip or the alpha lock: the compositor
    /// masks the live overlay itself, and applying a feathered selection twice
    /// would double its softness.
    /// </summary>
    /// <param name="dabs">
    /// Document-resolution bitmap holding the stroke's dabs without stroke
    /// opacity — exactly what the live scratch accumulates.
    /// </param>
    /// <param name="destination">
    /// Document-resolution bitmap the processed stroke is written into,
    /// replacing whatever was in the affected region.
    /// </param>
    /// <returns>The region written, or null when the stroke reaches nothing.</returns>
    public static SKRectI? PostProcessDabs(
        SKBitmap dabs, SKBitmap destination, Stroke stroke, SKImageInfo info, SKBitmap? targetPixels,
        SKPointI origin = default)
    {
        if (PostProcessBounds(stroke, info, origin) is not { } rect) return null;

        using var snapshot = PostProcessRegion(dabs, stroke, rect, targetPixels, origin);
        if (snapshot is null) return null;

        using var target = new SKCanvas(destination);
        using var replace = new SKPaint { BlendMode = SKBlendMode.Src };
        target.DrawImage(snapshot, rect.Left, rect.Top, replace);
        target.Flush();
        return rect;
    }

    /// <summary>
    /// The document region <see cref="PostProcessRegion"/> will write for this
    /// stroke — computed separately so a caller running the pass on another
    /// thread can crop its inputs on the thread that owns them first.
    /// </summary>
    public static SKRectI? PostProcessBounds(Stroke stroke, SKImageInfo info, SKPointI origin = default) =>
        SegmentBounds(stroke, info, DabReach(stroke.Brush), origin);

    /// <summary>
    /// The effects half of <see cref="PostProcessDabs"/>, returning the
    /// processed <paramref name="rect"/> as its own image instead of pasting
    /// it — so the expensive part can run on a worker over copies while the
    /// UI thread keeps the paste, which is the cheap part (B189).
    /// </summary>
    /// <param name="dabs">
    /// The stamped dabs. Indexed via <paramref name="origin"/>: where this
    /// bitmap's (0,0) sits in document space — the full live scratch at
    /// <c>default</c>, or a crop of exactly <paramref name="rect"/> with
    /// <c>origin = rect.Location</c>.
    /// </param>
    /// <param name="targetPixels">
    /// The layer beneath, for re-wetting and mixing. Indexed via
    /// <paramref name="beneathOrigin"/> the same way; a crop must cover
    /// <see cref="Media.MediumSimulator.ExistingRegionNeeded"/> or the rim
    /// samples stop matching the commit's.
    /// </param>
    /// <param name="footprintPixels">
    /// <b>B349: cropped to the rect plus the brush's reach</b>
    /// (<see cref="CeilingReachPx"/> in document pixels), not to the rect alone.
    /// The swept ceiling measures each pixel's distance to the edge of the
    /// stroke's support, and that edge can lie outside the rect; a crop without
    /// the reach still renders, but its ceiling degrades to the shape maximum
    /// near the crop's edge, which is where a band would then disagree with the
    /// whole mark. The stroke's accumulated footprint, cropped to exactly
    /// <paramref name="rect"/>, when the caller keeps one (B293). Null rebuilds
    /// it from every dab, which is what the commit and every export do and what
    /// the live path did until it hurt: stamping it cost <b>37-78 ms</b> a pass
    /// on an 800-event stroke at 4K against <b>2.8-3.1 ms</b> for the capping
    /// itself, so the rebuild was 94% of a pass that runs per pointer event.
    /// <para>
    /// A footprint is a running <em>maximum</em>, which is monotone: a cached
    /// prefix plus a fresh tail is exactly the whole. That is what makes
    /// carrying one sound, and it is the objection the comment inside this
    /// method used to raise - a max buffer could not be rolled back when the
    /// tail moved - answered by giving the live session the same settled cut
    /// and tail backup its dab scratch already had (B299).
    /// </para>
    /// </param>
    public static SKImage? PostProcessRegion(
        SKBitmap dabs, Stroke stroke, SKRectI rect, SKBitmap? targetPixels,
        SKPointI origin = default, SKPointI beneathOrigin = default,
        SKBitmap? footprintPixels = null, FootprintSpace? footprintSpace = null)
    {
        var brush = stroke.Brush;

        // `rect` is a document rect, because the granulation pass below seeds
        // its field from the corner; `surface` is the same region in the dab
        // bitmap's own indexing.
        var surface = ToSurface(rect, origin);
        var local = new SKImageInfo(rect.Width, rect.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var scratch = SKSurface.Create(local);
        if (scratch is null) return null;
        var canvas = scratch.Canvas;
        canvas.Clear(SKColors.Transparent);

        // The dabs, moved rather than re-made. Only the stroke's own region is
        // handed over: wrapping the whole canvas-sized bitmap made Skia set up
        // a 33 MB image on every pass at 4K, which cost more than the dabs it
        // was saving on a short stroke.
        using (var subset = new SKBitmap())
        {
            if (!dabs.ExtractSubset(subset, surface)) return null;
            using var pixels = subset.PeekPixels();
            using var view = pixels is null ? null : SKImage.FromPixels(pixels);
            if (view is null) return null;
            canvas.DrawImage(view, 0, 0);
        }

        // The footprint ceiling, before anything else touches the pixels —
        // StampPaint applies it in the same place, which is what keeps the live
        // mark and the commit the same.
        //
        // Carried by the caller when the caller has one, and rebuilt otherwise.
        // The comment that used to stand here said a second live buffer
        // accumulating a MAXIMUM could not be rolled back when the tail moves;
        // B299 built exactly that for the silhouette route, with a StableCount
        // cut and a tail backup, and the same discipline serves this. Rebuilding
        // was 94% of a pass that runs per pointer event.
        if (NeedsFootprintCap(brush))
        {
            if (footprintPixels is not null)
            {
                using var carried = footprintPixels.PeekPixels();
                if (carried is not null)
                {
                    var space = footprintSpace ?? FootprintSpace.Document;
                    CapToFootprint(
                        scratch, carried, local, space, CeilingReachPx(brush, space.Scale),
                        RimOf(brush, space.Scale));
                }
            }
            else
            {
                using var footprint = SKSurface.Create(
                    new SKImageInfo(rect.Width, rect.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
                if (footprint is not null)
                {
                    footprint.Canvas.Clear(SKColors.Black);
                    InDocumentSpace(footprint.Canvas, surface, 1.0, origin, () =>
                        StampFootprintPass(footprint.Canvas, stroke));
                    footprint.Canvas.Flush();
                    using var rebuilt = footprint.PeekPixels();
                    if (rebuilt is not null)
                    {
                        CapToFootprint(
                            scratch, rebuilt, local, FootprintSpace.Document, CeilingReachPx(brush, 1.0),
                            RimOf(brush, 1.0));
                    }
                }
            }
        }

        // Identical to StampPaint's post-dab half, at output scale 1 — the
        // live preview is display-only and never renders bigger.
        if (brush.Medium.Kind == MediumKind.None && !HasTexture(brush) && brush.Granulation > 0)
        {
            InDocumentSpace(canvas, surface, 1.0, origin, () => ApplyGranulation(canvas, brush, rect));
        }

        if (brush.Medium.Kind != MediumKind.None)
        {
            Media.MediumSimulator.Apply(
                scratch, targetPixels, StrokeColor(stroke), brush.Medium, rect, beneathOrigin);
        }
        else
        {
            if (HasPaperStencil(brush)) ApplyTexture(canvas, brush, rect, local);
        }

        return scratch.Snapshot();
    }

    /// <summary>
    /// A document rect in the pixels a render at <paramref name="scale"/>
    /// actually has. Outward-rounded so the scratch never clips ink the
    /// document rect included, and integral so the scratch composites back
    /// one-for-one instead of being resampled.
    /// </summary>
    private static SKRectI DeviceRect(SKRectI rect, double scale)
    {
        if (scale == 1.0) return rect;
        return new SKRectI(
            (int)Math.Floor(rect.Left * scale),
            (int)Math.Floor(rect.Top * scale),
            (int)Math.Ceiling(rect.Right * scale),
            (int)Math.Ceiling(rect.Bottom * scale));
    }

    /// <summary>
    /// Run <paramref name="draw"/> with the scratch canvas in document
    /// coordinates: a document point lands at (doc × scale − device origin).
    /// </summary>
    /// <param name="dev">
    /// The scratch's rectangle in <b>surface</b> device pixels — already shifted
    /// by the origin, which is why the translate below does not mention it.
    /// </param>
    /// <param name="origin">
    /// The document's top-left in stroke coordinates. The extra translate is
    /// what lets everything inside <paramref name="draw"/> keep speaking
    /// document coordinates, which is what every <c>Hash01</c> seed needs.
    /// </param>
    /// <param name="symmetry">
    /// Where this copy of the mark lands, for a stroke painted under symmetry.
    /// Concatenated <b>innermost</b>, which is the whole of why symmetry is
    /// cheap and correct here: everything inside <paramref name="draw"/> keeps
    /// speaking the coordinates the artist drew, so every <c>Hash01</c> seed
    /// receives its authored position and a reflected mark is a true mirror
    /// rather than a mark re-rolled at a mirrored place. Invariant 7's argument
    /// — <em>scale the surface, never the geometry</em> — generalises to
    /// reflection unchanged, and this is the line that does it.
    /// </param>
    /// <summary>
    /// Whether the mark the live path holds for this stroke is, by
    /// construction, the mark replaying its record produces — so pen-up may
    /// promote those pixels instead of stamping the stroke a second time
    /// (docs/DESIGN-paint-path.md, "One mark, made once").
    /// </summary>
    /// <remarks>
    /// The list is what has been proved byte-exact, not what might be: dabs, a
    /// silhouette, a ceiling (the soft edge, the pencil's tooth). Everything a
    /// deferred pass still finishes — a medium, a wet edge, a flat grain, an
    /// ungated paper — and everything laid by more than the drawn mark
    /// (symmetry copies, a selection's mask, an alpha lock) keeps the replay
    /// until it is moved under the pen too. <c>PenUpChangesNothingTests</c>
    /// holds every shipped preset on this list to zero differing pixels.
    /// </remarks>
    /// <summary>
    /// Whether a document of this size is replayed in document coordinates —
    /// through the pooled plane, the same arithmetic as drawing live. Above the
    /// plane's limit a replay stamps into a stroke-sized scratch under a
    /// translation, which is a level away from the live mark on a scattering of
    /// pixels, so a live mark there is not the replay and must not be kept.
    /// </summary>
    public static bool ReplaysInDocumentSpace(int width, int height) =>
        width > 0 && height > 0 && (long)width * height <= DocPlane.MaxPixels;

    public static bool PromotesAtPenUp(Stroke stroke)
    {
        var brush = stroke.Brush;
        // A rewetting brush (Q255) is kept too: what is on screen is the
        // layer's own pixels rendered from the layer as it was, by the same
        // function a replay calls, rectangle for rectangle (WetBleed). It reads
        // its own layer only - a composite of the layers beneath is handed over
        // differently by the live path and by a replay.
        //
        // And a smudge: the live path writes it into the same working copy of
        // the layer, dab range by dab range from the same carry a replay
        // starts from, and that copy at pen-up is the replay to the byte in
        // both its modes (PenUpChangesNothingTests.ASmudgeStrokeIsKept). Every
        // smudge stroke used to be rendered again at pen-up for nothing - 20
        // to 68 ms for the Damp brush at 60 to 300 px in the perf lab. A blur
        // too, since B475 (ABlurStrokeUnderThePenIsWhatIsKept).
        if (WritesTheLayerItself(stroke))
        {
            return brush.SampleSource == SampleSource.ThisLayer
                && stroke.ClipId is null
                && !stroke.AlphaLocked
                && stroke.Points.Count > 0
                && SymmetryCopies(stroke).Length <= 1;
        }
        // An eraser is the same mark taken out of the layer where a brush lays
        // it on: the dabs, the finish and the last draw are the brush's own,
        // with the other blend (BlendModes.ForStroke). It was left off this
        // list for no reason of its own, and every eraser stroke was rendered
        // again at pen-up - 111 to 177 ms for a towel at 60 to 300 px in the
        // perf lab (PenUpChangesNothingTests.AnEraserStrokeAcrossPaintIsKept).
        return stroke.Tool is ToolKind.Brush or ToolKind.Eraser
            && brush.Kind == BrushKind.Paint
            && brush.Medium.Kind == MediumKind.None
            // A mixing brush reads the ground under each dab. Its own layer is
            // the same pixels while drawing as on replay; a composite of the
            // layers beneath is handed over differently by the two, and is not
            // yet held to be.
            && (brush.Mixing is null || brush.SampleSource == SampleSource.ThisLayer)
            && stroke.ClipId is null
            && !stroke.AlphaLocked
            && stroke.Points.Count > 0
            && SymmetryCopies(stroke).Length <= 1;
    }

    /// <summary>
    /// Lay a live mark onto its layer: the same last draw <see cref="StampPaint"/>
    /// makes with its scratch, at the stroke's opacity and blend. The only way
    /// pixels reach a layer without <see cref="StampStroke"/>, and only for a
    /// stroke <see cref="PromotesAtPenUp"/> says is the replay to the byte —
    /// invariant 1 is kept by that equality, not waived.
    /// </summary>
    /// <summary>
    /// A stroke whose live result is the layer's own pixels, in a working copy
    /// of the layer, and not paint in a scratch to be laid over it: a
    /// rewetting brush, a smudge and a blur. Kept at pen-up by copying those
    /// pixels in place.
    /// </summary>
    /// <remarks>
    /// A plain blur joined in B475, once its live path stamped each dab once and
    /// in order, as a replay does - before that its draft took back under the
    /// tail what earlier dabs had done, and was hundreds of pixels off.
    /// </remarks>
    public static bool WritesTheLayerItself(Stroke stroke) =>
        stroke.Tool == ToolKind.Brush
        && stroke.Brush.Kind is BrushKind.Smudge or BrushKind.Blur;

    public static void PromoteMark(SKCanvas target, SKBitmap mark, SKRectI region, Stroke stroke)
    {
        using var pixels = mark.PeekPixels();
        using var image = pixels is null ? null : SKImage.FromPixels(pixels);
        if (image is null) return;
        if (WritesTheLayerItself(stroke))
        {
            // A rewetting or smudged mark is the layer's final pixels there, not paint to lay over them.
            using var replace = new SKPaint { BlendMode = SKBlendMode.Src };
            target.DrawImage(image, region.Left, region.Top, replace);
            return;
        }
        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha((byte)Math.Round(Math.Clamp(stroke.Brush.Opacity, 0, 1) * 255)),
            BlendMode = BlendModes.ForStroke(stroke),
        };
        target.DrawImage(image, region.Left, region.Top, paint);
    }

    /// <summary>
    /// A document-sized pair of planes — the ink and its ceiling — that a
    /// document-scale render stamps its dabs into in document coordinates, so
    /// the replay of a stroke is the same arithmetic as drawing it live.
    /// </summary>
    /// <remarks>
    /// Pooled rather than per thread: a parallel warm renders on as many
    /// threads as the pool gives it, and a plane each for ever would be a
    /// document of memory per thread. Two idle pairs are kept; a render that
    /// finds none makes one, because whether a mark is exact must never depend
    /// on whether a buffer happened to be free. Nothing is cleared on return:
    /// every use clears its own window before it draws and draws clipped to it.
    /// </remarks>
    private sealed class DocPlane : IDisposable
    {
        internal const long MaxPixels = 64L * 1024 * 1024;
        private const int KeptIdle = 2;
        private static readonly System.Collections.Concurrent.ConcurrentBag<DocPlane> Idle = new();

        private readonly Dictionary<(int Width, int Height), (SKBitmap Bitmap, SKCanvas Canvas)> _caps = [];

        private DocPlane(int width, int height)
        {
            Ink = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
            InkCanvas = new SKCanvas(Ink);
        }

        public SKBitmap Ink { get; }
        public SKCanvas InkCanvas { get; }

        /// <summary>
        /// The ceiling's buffer at a scale: the size the live path's own
        /// coverage buffer has at that scale, made the first time a brush asks.
        /// Most brushes have no cap, and those that do share a handful of
        /// scales.
        /// </summary>
        public (SKBitmap? Bitmap, SKCanvas? Canvas) CapAt(double scale)
        {
            var size = FootprintSpace.BufferSize(Ink.Width, Ink.Height, scale);
            if (!_caps.TryGetValue(size, out var cap))
            {
                var bitmap = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
                cap = (bitmap, new SKCanvas(bitmap));
                _caps[size] = cap;
            }
            return cap;
        }

        /// <summary>The document-scale buffer: a silhouette's coverage.</summary>
        public SKBitmap Cap => CapAt(1.0).Bitmap!;

        public SKCanvas CapCanvas => CapAt(1.0).Canvas!;

        /// <summary>
        /// A plane for this render, or null when the render is not the
        /// document's own: another scale, a tile's origin, a document too large.
        /// </summary>
        public static DocPlane? Rent(SKImageInfo info, SKRectI dev, double scale, SKPointI origin, BrushSettings brush)
        {
            if (scale != 1.0 || origin.X != 0 || origin.Y != 0) return null;
            if (!ReplaysInDocumentSpace(info.Width, info.Height)) return null;
            if (dev.Width <= 0 || dev.Height <= 0
                || dev.Left < 0 || dev.Top < 0 || dev.Right > info.Width || dev.Bottom > info.Height)
            {
                return null;
            }

            DocPlane? other = null;
            while (Idle.TryTake(out var plane))
            {
                if (plane.Ink.Width == info.Width && plane.Ink.Height == info.Height)
                {
                    if (other is not null) Idle.Add(other);
                    return plane;
                }
                // A plane of another document's size: keep one aside, drop the rest.
                if (other is null) other = plane; else plane.Free();
            }
            other?.Free();
            return new DocPlane(info.Width, info.Height);
        }

        /// <summary>
        /// Copy the stroke's window of a plane onto a stroke-sized canvas,
        /// pixel for pixel. A view of the plane's own memory, not a copy of the
        /// document: wrapping the whole bitmap would duplicate it.
        /// </summary>
        public void CopyWindow(SKBitmap plane, SKCanvas planeCanvas, SKRectI dev, SKCanvas into)
        {
            planeCanvas.Flush();
            using var window = new SKBitmap();
            if (!plane.ExtractSubset(window, dev)) return;
            using var pixels = window.PeekPixels();
            using var view = pixels is null ? null : SKImage.FromPixels(pixels);
            if (view is null) return;
            using var src = new SKPaint { BlendMode = SKBlendMode.Src };
            var saved = into.Save();
            into.ResetMatrix();
            into.DrawImage(view, 0, 0, src);
            into.RestoreToCount(saved);
            into.Flush();
        }

        /// <summary>The scratch's pixels back into the ink plane's window, for a pass that goes on drawing there.</summary>
        public void CopyBack(SKSurface scratch, SKRectI dev)
        {
            scratch.Canvas.Flush();
            using var pixels = scratch.PeekPixels();
            using var view = pixels is null ? null : SKImage.FromPixels(pixels);
            if (view is null) return;
            using var src = new SKPaint { BlendMode = SKBlendMode.Src };
            var saved = InkCanvas.Save();
            InkCanvas.ResetMatrix();
            InkCanvas.DrawImage(view, dev.Left, dev.Top, src);
            InkCanvas.RestoreToCount(saved);
            InkCanvas.Flush();
        }

        public void Dispose()
        {
            if (Idle.Count < KeptIdle) Idle.Add(this); else Free();
        }

        private void Free()
        {
            InkCanvas.Dispose();
            Ink.Dispose();
            foreach (var (bitmap, canvas) in _caps.Values)
            {
                canvas.Dispose();
                bitmap.Dispose();
            }
            _caps.Clear();
        }
    }

    private static void InDocumentSpace(
        SKCanvas canvas, SKRectI dev, double scale, SKPointI origin, Action draw,
        SKMatrix? symmetry = null)
    {
        canvas.Save();
        canvas.Translate(-dev.Left, -dev.Top);
        if (scale != 1.0) canvas.Scale((float)scale);
        if (origin.X != 0 || origin.Y != 0) canvas.Translate(-origin.X, -origin.Y);
        if (symmetry is { } m) canvas.Concat(m);
        draw();
        canvas.Restore();
    }

    // ---- symmetry -----------------------------------------------------------

    /// <summary>
    /// The transform one <see cref="SymmetryPlacement"/> asks for, about its
    /// axis centre.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Null for the identity placement, and that is not an optimisation — it is
    /// what keeps the mark the artist drew byte-identical to the same mark
    /// painted with no symmetry at all. A matrix that is arithmetically the
    /// identity still sends coordinates through Skia's transform path, and an
    /// antialiased edge that moves by one ULP changes pixels. The render
    /// fingerprint in <c>DrawingCostBaselineTests</c> is what would notice.
    /// </para>
    /// <para>
    /// <c>rotate ∘ flip</c>, both about the centre, so a reflection across a
    /// line at angle β is <c>rotate(2β) ∘ flipY</c> — see
    /// <see cref="SymmetryAxis.Placements"/>, which decides the angles.
    /// </para>
    /// </remarks>
    private static SKMatrix? SymmetryMatrix(SymmetryAxis axis, SymmetryPlacement placement)
    {
        if (placement.IsIdentity) return null;
        var cx = (float)axis.CenterX;
        var cy = (float)axis.CenterY;
        var m = SKMatrix.CreateRotationDegrees((float)placement.RotationDeg, cx, cy);
        return placement.Mirrored ? m.PreConcat(SKMatrix.CreateScale(1, -1, cx, cy)) : m;
    }

    /// <summary>
    /// Every transform a stroke's symmetry asks for, the mark as drawn first and
    /// always as <c>null</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one place anything asks "how many copies, and where" — the live
    /// preview walks this to stamp and to publish, and
    /// <see cref="StampStroke"/> walks it to render. Two answers to that
    /// question is charter O5's bug report waiting to happen, and this one would
    /// show up as the preview disagreeing with the commit.
    /// </para>
    /// <para>
    /// A stroke with no axis gets a single <c>null</c>, so every caller is a
    /// loop over one thing that does nothing rather than a branch — and the
    /// <c>null</c> is what keeps the drawn mark off Skia's transform path
    /// entirely. See <see cref="SymmetryMatrix"/> for why that matters.
    /// </para>
    /// </remarks>
    public static SKMatrix?[] SymmetryCopies(Stroke stroke)
    {
        var axis = stroke.Symmetry is { IsIdentity: false } a ? a : null;
        var wrap = stroke.Wrap is { IsIdentity: false } w ? w : null;
        if (axis is null && wrap is null) return NoSymmetry;

        // The symmetry copies alone — the identity first, as null.
        SKMatrix?[] mirrored;
        if (axis is null)
        {
            mirrored = NoSymmetry;
        }
        else
        {
            var placements = axis.Placements();
            mirrored = new SKMatrix?[placements.Length];
            for (var i = 0; i < placements.Length; i++) mirrored[i] = SymmetryMatrix(axis, placements[i]);
        }
        if (wrap is null) return mirrored;

        // Wrap × symmetry (Q192): every symmetry copy, in the tile and in each
        // of its eight neighbours. Translating the canvas keeps Hash01's input
        // the authored coordinates, exactly as reflecting it does — so the
        // copy that comes in on the far edge IS the mark, moved. The null
        // identity stays first and stays null; a translated identity is a
        // real matrix, so it goes through Skia's transform path like any copy.
        var offsets = wrap.OffsetsFor(stroke.Points);
        var copies = new SKMatrix?[mirrored.Length * (offsets.Length + 1)];
        var n = 0;
        foreach (var m in mirrored) copies[n++] = m;
        foreach (var (dx, dy) in offsets)
        {
            var t = SKMatrix.CreateTranslation((float)dx, (float)dy);
            foreach (var m in mirrored) copies[n++] = m is { } s ? t.PreConcat(s) : t;
        }
        return copies;
    }

    /// <summary>The single do-nothing copy every ordinary stroke gets.</summary>
    /// <remarks>
    /// Shared and never mutated, so the overwhelmingly common case allocates
    /// nothing at all — this is walked once per pointer event per stroke.
    /// </remarks>
    private static readonly SKMatrix?[] NoSymmetry = [null];

    /// <summary>
    /// One dab, with every stroke-global quantity already resolved.
    /// </summary>
    /// <remarks>
    /// The walk carries a spacing phase, a travelled distance and a heading, so working
    /// out where dab <em>n</em> goes means walking dabs 0..n. Recording the result lets the
    /// live preview walk once per pointer event instead of once per question it wants to
    /// ask — which was measured: four walks an event made a 600-event stroke cost 3.2×
    /// more per event at the end than at the start, and invariant 6 does not allow that.
    /// </remarks>
    public readonly record struct Dab(SKPoint Pos, double Pressure, double Heading, double Load)
    {
        /// <summary>
        /// The bind-pose position every dynamic hashes from, when the stroke
        /// has been posed — null on the ordinary dab, whose <see cref="Pos"/>
        /// is its own seed. A property rather than a fifth positional field
        /// so the four-element deconstructions all over this file keep
        /// meaning what they say.
        /// </summary>
        public SKPoint? Seed { get; init; }

        /// <summary>
        /// How many dabs the walk split this dab's spacing interval into, so
        /// <see cref="StampDab"/> can thin it to match — see
        /// <see cref="SubdividesForFidelity"/>. Zero and one both mean one dab
        /// per interval: a <c>default</c> struct has to mean "not subdivided",
        /// and every construction site that predates subdivision leaves it so.
        /// </summary>
        public int Fidelity { get; init; }
    }

    /// <summary>Every dab of a stroke, in order.</summary>
    /// <param name="densify">
    /// A per-stroke densify cache, for the live preview. Null re-densifies from scratch, which is
    /// what every committed render wants — it walks a stroke once. Passing one is B46: the walk has
    /// to cover the whole stroke on every pointer event (BR1), and densifying it again each time
    /// was 0.84 ms of a 1.15 ms walk at 600 points, all but a fraction of it recomputation. The
    /// output is value-identical either way, which is what lets the live path use the cache and the
    /// commit not.
    /// </param>
    public static List<Dab> WalkDabs(Stroke stroke, IncrementalDensify? densify = null)
    {
        // A posed stroke walks its bind-pose path and stamps on its posed one
        // (docs/DESIGN-bones.md): the walk below this branch never sees it.
        // Note for the live rigged preview when it lands: this branch ignores
        // `densify` — the posed walk needs none, PoseStroke pre-densified —
        // but that also means the incremental cache does nothing for a posed
        // stroke, so a per-pointer-event pose preview must budget a full walk
        // per event or grow a posed equivalent of the cache (B46's cost).
        if (stroke.RestPoints is { Count: > 1 } rest && rest.Count == stroke.Points.Count)
            return WalkPosedDabs(stroke, rest);

        var brush = stroke.Brush;
        var dabs = new List<Dab>();

        // Direction comes from consecutive dab centres rather than from the
        // source points, so it follows the path the dabs actually took —
        // spacing and smoothing have already had their say by then.
        SKPoint? previous = null;
        var heading = double.NaN;
        // Distance along the stroke, for PaintLoad. Measured between dab
        // centres rather than between recorded points, so it is the path the
        // paint actually took after spacing and smoothing have had their say.
        double travelled = 0;

        foreach (var (pos, pressure, fidelity) in SampledDabPositions(stroke, densify))
        {
            if (previous is { } from)
            {
                float dx = pos.X - from.X, dy = pos.Y - from.Y;
                var step = Math.Sqrt(dx * dx + dy * dy);
                travelled += step;
                // A stationary dab keeps the last heading; recomputing from a
                // zero-length step would snap the tip to zero degrees.
                if (CarriesAHeading(brush) && step > 0.01) heading = Math.Atan2(dy, dx) * 180 / Math.PI;
            }
            dabs.Add(new Dab(pos, pressure, heading, LoadAt(travelled, brush)) { Fidelity = fidelity });
            previous = pos;
        }
        return dabs;
    }

    /// <summary>
    /// The dab walk for a posed stroke: spacing, pressure and seeds come from
    /// the <b>rest</b> path, and each dab is placed at the corresponding spot
    /// on the posed one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the trap rule made mechanism — <em>dynamics seed from the
    /// bind-pose coordinates; the transform moves only placement</em>. The
    /// dab set is generated in bind space, so two poses of the same stroke
    /// lay down the same dabs with the same scatter, jitter and grain, moved.
    /// A walk over the posed path instead would re-roll everything wherever a
    /// joint stretched the path, and the character would boil exactly there.
    /// </para>
    /// <para>
    /// No densify on either list: <c>Skinning.PoseStroke</c> densified the
    /// rest path before posing, precisely so the 1:1 correspondence walked
    /// here exists. Heading and travelled distance follow the <b>posed</b>
    /// chain — direction-following tips and paint depletion belong to the
    /// mark the artist sees, and both vary smoothly with the pose rather
    /// than hashing from it.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Whether a brush's dabs record which way the stroke is running: a tip
    /// that turns with it, or a tip with hairs - which run with the stroke
    /// whatever the tip itself does, round and unturned included.
    /// </summary>
    internal static bool CarriesAHeading(BrushSettings brush) =>
        brush.AngleFollowsDirection || (brush.Bristles ?? 0) > 0;

    private static List<Dab> WalkPosedDabs(Stroke stroke, List<StrokePoint> rest)
    {
        var brush = stroke.Brush;
        var dabs = new List<Dab>();
        SKPoint? previous = null;
        var heading = double.NaN;
        double travelled = 0;

        foreach (var (seed, pos, pressure, fidelity) in PosedDabPositions(rest, stroke.Points, brush))
        {
            if (previous is { } from)
            {
                float dx = pos.X - from.X, dy = pos.Y - from.Y;
                var step = Math.Sqrt(dx * dx + dy * dy);
                travelled += step;
                if (CarriesAHeading(brush) && step > 0.01) heading = Math.Atan2(dy, dx) * 180 / Math.PI;
            }
            dabs.Add(new Dab(pos, pressure, heading, LoadAt(travelled, brush))
            {
                Seed = seed,
                Fidelity = fidelity,
            });
            previous = pos;
        }
        return dabs;
    }

    /// <summary>
    /// <see cref="DabPositions"/>' walk run over the rest path, yielding each
    /// dab's seed (on the rest path) and its stamped position (the same
    /// parametric spot on the posed path). The two lists correspond 1:1.
    /// </summary>
    private static IEnumerable<(SKPoint Seed, SKPoint Pos, double Pressure, int Fidelity)> PosedDabPositions(
        IReadOnlyList<StrokePoint> rest, IReadOnlyList<StrokePoint> posed, BrushSettings brush)
    {
        static SKPoint At(StrokePoint p) => new((float)p.X, (float)p.Y);

        var subdivides = SubdividesForFidelity(brush);
        var first = rest[0];
        var firstPressure = Math.Max(first.Pressure, MinPressure);
        var (step, fidelity) = StepFor(brush, firstPressure, subdivides);
        yield return (At(first), At(posed[0]), firstPressure, fidelity);

        double acc = 0;
        var prev = first;
        var prevPosed = posed[0];
        for (var i = 1; i < rest.Count; i++)
        {
            var cur = rest[i];
            var curPosed = posed[i];
            var d = GeometryOps.Dist(prev, cur);
            while (d > 0 && acc + d >= step)
            {
                var t = (step - acc) / d;
                var np = GeometryOps.LerpPoint(prev, cur, t);
                // The posed position is the same chained lerp, with the same
                // t, on the posed segment — not a fresh parameter against the
                // segment's ends. Chaining keeps the arithmetic path
                // identical to the rest walk's, so an identity pose lands on
                // the very same doubles and renders the very same pixels.
                var npPosed = GeometryOps.LerpPoint(prevPosed, curPosed, t);
                var pressure = Math.Max(np.Pressure, MinPressure);
                d -= step - acc;
                acc = 0;
                prev = np;
                prevPosed = npPosed;
                (step, fidelity) = StepFor(brush, pressure, subdivides);
                yield return (At(np), At(npPosed), pressure, fidelity);
            }
            acc += d;
            prev = cur;
            prevPosed = curPosed;
        }
    }

    /// <summary>
    /// How many leading dabs two walks of the same growing stroke agree on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A dab's position is not settled the moment it is generated, and that was the
    /// second half of B45.</b> <see cref="GeometryOps.Densify"/> interpolates a span using
    /// its neighbours' control points, so the newest span is drawn straighter than it will
    /// be once the next point arrives. Dabs in it move — usually by a fraction of a pixel,
    /// but every dab dynamic is seeded from the dab's position, so with scatter at 0.35 on
    /// a 30 px brush a sub-pixel move throws the dab up to ten pixels somewhere else.
    /// Measured: identical renders at 0.85 px spans, a worst-case pixel 206/255 out at
    /// 8.7 px spans.
    /// </para>
    /// <para>
    /// <b>Determined by observation rather than by encoding Densify's rule.</b> Densify
    /// looks one point ahead, so a dab that survived the last point arriving will survive
    /// the next one too. Deriving it this way means a future change to smoothing or
    /// densification cannot silently invalidate the assumption — the comparison simply
    /// reports a shorter stable prefix.
    /// </para>
    /// <para>
    /// At least one whenever there is a dab at all: the first sits on the first recorded
    /// point, which nothing later can move, so a tap inks immediately.
    /// </para>
    /// </remarks>
    public static int StableCount(IReadOnlyList<Dab> now, IReadOnlyList<Dab>? before) =>
        StableCount(now, before, 0);

    /// <summary>
    /// How many of the newest points are taken away to find the dabs that do
    /// not depend on them, beyond the smoothing's own reach.
    /// </summary>
    /// <remarks>
    /// One, and the number is a cost. Every dab past the settled prefix is
    /// stamped again on each pointer event, so a longer horizon is a longer
    /// tail: at three, the perf lab had gouache and the soft round 20 to 80%
    /// dearer per event at a fast pen and the mark visibly behind it. One is
    /// the least that
    /// <c>SettledDabsStaySettledTests.WhatIsCalledSettledNeverChanges</c>
    /// accepts, and it accepts it because the comparison is itself the test of
    /// dependence - a dab on a span that reaches past the removed point is not
    /// in the shorter walk at all. If it is ever wrong the live mark is drawn
    /// and not kept (the stroke is rendered from its record at pen-up), so the
    /// price of too short a horizon is a stall, never a wrong pixel.
    /// </remarks>
    public const int SettleHorizonPoints = 1;

    /// <summary>
    /// How many leading dabs are final: the same dabs whether or not the last
    /// few points of the stroke exist, and so beyond the reach of any point
    /// still to come.
    /// </summary>
    /// <param name="now">The stroke so far, walked.</param>
    /// <param name="walkWithout">The same stroke walked without its last <c>n</c> points.</param>
    /// <param name="smoothingHorizon">How many points back a new sample can move a smoothed point.</param>
    /// <remarks>
    /// <para>
    /// <b>Structure, not observation.</b> The rules before this asked whether
    /// two consecutive walks agreed on a dab (<see cref="StableCount(IReadOnlyList{Dab}, IReadOnlyList{Dab})"/>,
    /// <see cref="SettledCount"/>). On an even, straight, steady run they
    /// agree about everything — including the dabs at the tip, which the next
    /// sample is still free to move. Those were stamped for good, the first
    /// bend or change of pressure moved them, and the mark on screen stopped
    /// being the record's: one stroke in eight on the flats in the perf lab,
    /// each rendered again at pen-up (SettledDabsStaySettledTests).
    /// </para>
    /// <para>
    /// A dab is walked from the points around it and from nothing further
    /// ahead than the horizon. So a dab that comes out the same with the last
    /// horizon's worth of points removed cannot depend on them — nor on any
    /// that arrive later, which are further away still. The comparison is
    /// between two walks of the stroke as it is now, so it cannot be fooled by
    /// a stretch where nothing happens to be changing.
    /// </para>
    /// </remarks>
    public static int SettledPrefix(
        IReadOnlyList<Dab> now, Func<int, IReadOnlyList<Dab>> walkWithout, int smoothingHorizon)
    {
        if (now.Count == 0) return 0;
        return SettledPrefix(now, walkWithout(SettleHorizonPoints + Math.Max(0, smoothingHorizon)), 0, out _);
    }

    /// <inheritdoc cref="SettledPrefix(IReadOnlyList{Dab}, Func{int, IReadOnlyList{Dab}}, int)"/>
    /// <param name="without">The same stroke walked without its newest points.</param>
    /// <param name="knownAgreed">
    /// Leading dabs already known to agree, so the comparison starts there and
    /// not at the first dab: the smallest of what agreed last time and what
    /// each walk has kept since (<see cref="LiveDabWalk.Kept"/>). Zero
    /// compares everything.
    /// </param>
    /// <param name="agreed">How many leading dabs the two walks share - the next call's <paramref name="knownAgreed"/>.</param>
    /// <remarks>
    /// Comparing from the first dab every pointer event was work proportional
    /// to the mark on a per-event path (invariant 6), and part of why a long
    /// stroke stopped keeping up with the pen.
    /// </remarks>
    public static int SettledPrefix(
        IReadOnlyList<Dab> now, IReadOnlyList<Dab> without, int knownAgreed, out int agreed)
    {
        agreed = 0;
        if (now.Count == 0) return 0;
        var shared = Math.Min(now.Count, without.Count);
        agreed = Math.Clamp(knownAgreed, 0, shared);
        while (agreed < shared && now[agreed].Equals(without[agreed])) agreed++;
        // The truncated walk ends on a dab of its own - its last point - which
        // the full walk also has when the spacing happens to land there; it is
        // an end, not a settled dab, until a later truncation walks past it.
        return agreed == without.Count && agreed > 0 ? agreed - 1 : agreed;
    }

    /// <summary>
    /// <see cref="StableCount(IReadOnlyList{Dab}, IReadOnlyList{Dab})"/> - the
    /// position rule, which is the one the effect draft settles by
    /// (LiveBlurFidelityTests) - asked of a <see cref="LiveDabWalk"/>: the list
    /// before was the first <paramref name="kept"/> dabs of this one followed
    /// by <paramref name="replaced"/>, so only what follows them is compared.
    /// </summary>
    public static int StablePositions(IReadOnlyList<Dab> now, int kept, IReadOnlyList<Dab> replaced)
    {
        if (now.Count == 0) return 0;
        kept = Math.Clamp(kept, 0, now.Count);
        var shared = Math.Min(now.Count, kept + replaced.Count);
        var agreed = kept;
        while (agreed < shared && now[agreed].Pos == replaced[agreed - kept].Pos) agreed++;
        return Math.Max(1, agreed);
    }

    /// <summary>
    /// <see cref="StableCount(IReadOnlyList{Dab}, IReadOnlyList{Dab}, double, out int)"/>
    /// and, for a brush with no tolerance, <see cref="SettledCount"/>, asked of
    /// a <see cref="LiveDabWalk"/>: the list before was the first
    /// <paramref name="kept"/> dabs of this one followed by
    /// <paramref name="replaced"/>, so only what follows them is compared.
    /// </summary>
    /// <remarks>
    /// The same answers as the two it stands in for, by construction - the kept
    /// dabs are the same dabs, so every rule agrees about them - and
    /// <c>LiveDabWalkTests</c> checks it against them on every event of a
    /// stroke. What it saves is comparing the whole mark with itself on every
    /// pointer event.
    /// </remarks>
    public static int StableCount(
        IReadOnlyList<Dab> now, int kept, IReadOnlyList<Dab> replaced, double tolerance, out int exact)
    {
        exact = 0;
        if (now.Count == 0) return 0;
        kept = Math.Clamp(kept, 0, now.Count);
        var shared = Math.Min(now.Count, kept + replaced.Count);
        var agreed = kept;
        if (tolerance <= 0)
        {
            // Position first and then the whole dab, as StableCount and
            // SettledCount did between them: the smaller of the two is where
            // the whole dab stops agreeing.
            while (agreed < shared && now[agreed].Equals(replaced[agreed - kept])) agreed++;
            exact = Math.Max(1, agreed);
            return exact;
        }

        var stillExact = true;
        var limit = tolerance * tolerance;
        while (agreed < shared)
        {
            var a = now[agreed];
            var b = replaced[agreed - kept];
            if (!a.Pressure.Equals(b.Pressure) || !a.Heading.Equals(b.Heading) || !a.Load.Equals(b.Load)) break;
            double dx = a.Pos.X - b.Pos.X, dy = a.Pos.Y - b.Pos.Y;
            if ((dx * dx) + (dy * dy) > limit) break;
            if (stillExact && a.Pos != b.Pos)
            {
                stillExact = false;
                exact = Math.Max(1, agreed);
            }
            agreed++;
        }

        if (stillExact) exact = Math.Max(1, agreed);
        return Math.Max(1, agreed);
    }

    /// <summary>
    /// How many leading dabs are the same dab as last time — place, pressure,
    /// heading and load — and so can be stamped once and kept.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="StableCount(IReadOnlyList{Dab}, IReadOnlyList{Dab})"/> asks
    /// about position alone, which is the right question for a mark whose dabs
    /// are discs. A tip that follows the stroke takes its heading from the
    /// points around it, and with smoothing on a dab keeps its place while it
    /// turns: settled on position, the live mark kept every such dab at the
    /// angle it had when it landed and the record replayed it at the one it
    /// ended with — 7,500 pixels and 28 levels on a zigzag of Oil (flat),
    /// promoted into the frame
    /// (PenUpChangesNothingTests.AStrokeThatMeetsItselfIsStillTheReplay).
    /// </para>
    /// <para>
    /// Not folded into the position rule, because the blur tool's draft
    /// re-stamps what is unsettled without taking it back first and a stricter
    /// rule there blurs the tail twice (LiveBlurFidelityTests). Equals, so the
    /// NaN that means "no heading" matches itself.
    /// </para>
    /// </remarks>
    public static int SettledCount(IReadOnlyList<Dab> now, IReadOnlyList<Dab>? before)
    {
        if (now.Count == 0) return 0;
        if (before is null) return 1;
        var agreed = 0;
        var shared = Math.Min(now.Count, before.Count);
        while (agreed < shared && now[agreed].Equals(before[agreed])) agreed++;
        return Math.Max(1, agreed);
    }

    /// <inheritdoc cref="StableCount(IReadOnlyList{Dab}, IReadOnlyList{Dab})"/>
    /// <param name="tolerance">
    /// How far a dab may drift and still count as settled, in document pixels.
    /// <b>Zero unless <see cref="SettleTolerance"/> says otherwise</b> — see
    /// there for which brushes may have a non-zero one and why most may not.
    /// </param>
    public static int StableCount(
        IReadOnlyList<Dab> now, IReadOnlyList<Dab>? before, double tolerance) =>
        StableCount(now, before, tolerance, out _);

    /// <inheritdoc cref="StableCount(IReadOnlyList{Dab}, IReadOnlyList{Dab}, double)"/>
    /// <param name="exact">
    /// What the answer would have been with no tolerance at all — the
    /// difference between the two is what settling on a near miss bought this
    /// event.
    /// </param>
    /// <remarks>
    /// <b>An out-parameter rather than a second call, and that is a cost
    /// decision.</b> This runs per pointer event on the path B189 exists to make
    /// cheaper, and asking the question twice would walk the settled prefix
    /// twice — adding work proportional to the mark to a per-event path, which
    /// is the shape invariant 6 forbids and the shape a previous attempt in this
    /// entry was reverted for. Tracked inside the loop that already runs, it
    /// costs one comparison per dab it was already looking at.
    /// </remarks>
    public static int StableCount(
        IReadOnlyList<Dab> now, IReadOnlyList<Dab>? before, double tolerance, out int exact)
    {
        exact = 0;
        if (now.Count == 0) return 0;
        if (before is null)
        {
            exact = 1;
            return 1;
        }

        var agreed = 0;
        var shared = Math.Min(now.Count, before.Count);
        if (tolerance <= 0)
        {
            while (agreed < shared && now[agreed].Pos == before[agreed].Pos) agreed++;
            exact = Math.Max(1, agreed);
            return exact;
        }

        var stillExact = true;

        // Squared, so the loop does no square roots — this runs per pointer
        // event over a growing list.
        var limit = tolerance * tolerance;
        while (agreed < shared)
        {
            var a = now[agreed];
            var b = before[agreed];

            // **Position tolerates; everything else does not.** Pressure decides
            // radius and alpha, heading decides rotation when the tip follows
            // direction, and load feeds the medium — none of them is a
            // sub-pixel quantity that a reader would fail to notice, and none
            // of them is what this exists to forgive.
            //
            // **Equals, not ==, and that is not a style choice.** `heading` is
            // `double.NaN` for every brush that does not follow direction — the
            // deliberate "no heading" value, checked with `double.IsNaN` where
            // it is used — and `NaN != NaN` is true, so `!=` broke the loop at
            // the first dab of every ordinary stroke. It made the settled
            // prefix SHORTER than the exact rule it was meant to lengthen, and
            // it presented as the tolerance being useless rather than as a
            // comparison bug. `double.Equals` treats NaN as equal to itself.
            if (!a.Pressure.Equals(b.Pressure)
                || !a.Heading.Equals(b.Heading)
                || !a.Load.Equals(b.Load))
            {
                break;
            }

            double dx = a.Pos.X - b.Pos.X, dy = a.Pos.Y - b.Pos.Y;
            if ((dx * dx) + (dy * dy) > limit) break;

            // Where the exact rule would have stopped, tracked as the tolerant
            // loop passes the same dab — see the remarks for why this is not a
            // second walk.
            if (stillExact && a.Pos != b.Pos)
            {
                stillExact = false;
                exact = Math.Max(1, agreed);
            }

            agreed++;
        }

        if (stillExact) exact = Math.Max(1, agreed);
        return Math.Max(1, agreed);
    }

    /// <summary>
    /// How far a dab of this brush may drift and still be treated as settled by
    /// the live preview (B189).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Zero for any brush with a dynamic seeded from the dab's own
    /// position</b>, which is what <see cref="StableCount"/>'s exact comparison
    /// exists for and is not being relaxed. B45 measured it: with scatter at
    /// 0.35 on a 30 px brush a sub-pixel move throws the dab up to ten pixels
    /// somewhere else, because <see cref="Hash01"/> re-rolls from the IEEE-754
    /// bits of the new position. Scatter, size, flow, rotation, roundness and
    /// all three colour jitters are seeded that way, so any of them makes the
    /// answer zero.
    /// </para>
    /// <para>
    /// <b>For a brush with none of them, a sub-pixel move is a sub-pixel
    /// move</b> — the dab is the same circle a fraction of a pixel over, and
    /// re-stamping buys a change to antialiasing at the rim and nothing else.
    /// Measured on a curving stroke at 60 px an event, the worst any re-stamped
    /// dab moved was <b>0.099 px</b>, while an event at size 500 re-stamps as
    /// many dabs as it adds — so <b>half</b> of the most expensive thing an
    /// event does is redrawing dabs that went a tenth of a pixel, at 1245 us
    /// each (<c>HowOftenABigDabIsDrawnAgainTests</c>,
    /// <c>WhatOneEventCostsAtEachBrushSizeTests</c>).
    /// </para>
    /// <para>
    /// <b>A quarter of a pixel, and flat rather than a fraction of the
    /// brush.</b> What the artist can see is a displacement on screen, not a
    /// proportion of the mark: a quarter pixel is a quarter pixel at 100% zoom
    /// and less at every zoom below it, whether the brush is 2 px or 500. A
    /// tolerance scaled to brush size would licence a 12 px error on a big
    /// brush to save time on a small one, which is backwards — the small brush
    /// is the cheap case.
    /// </para>
    /// <para>
    /// <b>It moves the preview and not the art.</b> The error does not
    /// accumulate: each dab settles wherever it was when it settled, at most
    /// one tolerance from where the record will put it, and the commit
    /// re-renders every dab from the record through <c>StampStroke</c>. So the
    /// finished stroke is exactly what it always was, and the live one is at
    /// worst a quarter pixel ahead of itself for as long as the pen is down.
    /// </para>
    /// </remarks>
    public static double SettleTolerance(BrushSettings brush) =>
        // A mixing dab's colour is sampled at its position, so a drift that
        // would be invisible on a plain dab moves what it picked up.
        HasPositionSeededDynamics(brush) || brush.Mixing is not null ? 0 : 0.25;

    /// <summary>
    /// Whether anything about how this brush's dabs are drawn is seeded from
    /// the dab's own position.
    /// </summary>
    /// <remarks>
    /// The list is every <see cref="Hash01"/> seed in the dab path, and it is
    /// deliberately conservative: <c>ColorJitter</c> only bites when a secondary
    /// colour is set, and is counted anyway. A new dynamic added without a line
    /// here would silently make <see cref="SettleTolerance"/> wrong, which is
    /// the failure mode to watch for — <c>EveryPositionSeededDynamicIsListed</c>
    /// fails when a jitter field is added to the model and not to this.
    /// </remarks>
    public static bool HasPositionSeededDynamics(BrushSettings brush) =>
        brush.Scatter > 0
        || brush.SizeJitter > 0
        || brush.FlowJitter > 0
        || brush.RotationJitter > 0
        || brush.RoundnessJitter > 0
        || brush.ColorJitter > 0
        || brush.HueJitter > 0
        || brush.SaturationJitter > 0
        || brush.BrightnessJitter > 0;

    /// <summary>Every pixel the dabs from <paramref name="from"/> onward can touch.</summary>
    /// <remarks>
    /// Computed from the dabs rather than from the source points, because that is what the
    /// live preview has to be able to take back — and scatter can throw a dab well off the
    /// polyline the points describe. Null when the range is empty or off-canvas.
    /// </remarks>
    /// <param name="origin">
    /// The document's top-left in stroke coordinates. The returned rect is in
    /// <b>surface</b> coordinates — its consumers extract bitmap subsets with
    /// it — while the dabs it measures are in document ones, so the clamp is to
    /// the document rectangle and the result is shifted back by the origin.
    /// </param>
    public static SKRectI? RangeBounds(
        IReadOnlyList<Dab> dabs, int from, BrushSettings brush, SKImageInfo info,
        SKPointI origin = default) =>
        RangeBounds(dabs, from, dabs.Count, brush, info, null, origin);

    /// <summary>
    /// The same, for a half-open range of dabs and optionally one symmetry copy
    /// of them.
    /// </summary>
    /// <param name="to">One past the last dab to bound.</param>
    /// <param name="symmetry">
    /// Which copy to bound, from <see cref="SymmetryCopies"/> — null for the
    /// mark as drawn.
    /// </param>
    /// <remarks>
    /// The dab positions are transformed and then inflated, rather than the
    /// finished rectangle being mapped: a placement is a rigid motion, so the
    /// reach is direction-independent and this is exact where mapping the box
    /// would grow it by up to √2 in each direction. <see cref="RawBounds"/>
    /// carries the same argument for a stroke's points.
    /// </remarks>
    public static SKRectI? RangeBounds(
        IReadOnlyList<Dab> dabs, int from, int to, BrushSettings brush, SKImageInfo info,
        SKMatrix? symmetry = null, SKPointI origin = default)
    {
        var last = Math.Min(to, dabs.Count);
        if (from >= last) return null;
        var reach = DabReach(brush);

        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        for (var i = Math.Max(0, from); i < last; i++)
        {
            var pos = symmetry is { } m ? m.MapPoint(dabs[i].Pos) : dabs[i].Pos;
            if (pos.X < minX) minX = pos.X;
            if (pos.Y < minY) minY = pos.Y;
            if (pos.X > maxX) maxX = pos.X;
            if (pos.Y > maxY) maxY = pos.Y;
        }

        var rect = new SKRectI(
            (int)Math.Floor(minX - reach), (int)Math.Floor(minY - reach),
            (int)Math.Ceiling(maxX + reach), (int)Math.Ceiling(maxY + reach));
        var document = new SKRectI(
            origin.X, origin.Y, origin.X + info.Width, origin.Y + info.Height);
        var clipped = SKRectI.Intersect(rect, document);
        return clipped.Width <= 0 || clipped.Height <= 0 ? null : ToSurface(clipped, origin);
    }

    /// <summary>
    /// Whether this brush's whole mark can be drawn as <em>one</em> silhouette
    /// — and therefore whether <see cref="StampSilhouette"/> may replace the
    /// per-dab loop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Overlapping antialiased dabs destroy antialiasing, and that is the
    /// whole reason this exists.</b> A dab's rim pixel carries partial
    /// coverage; composited <c>SrcOver</c> against the previous dab's rim at
    /// the same pixel it comes out at <c>1-(1-a)^n</c>. At the Ink brush's
    /// spacing — 0.1 x size 5, a dab every half pixel — a stroke's <em>side</em>
    /// receives the same partial coverage from a dozen dabs in a row and
    /// saturates to opaque. The mark loses its rim and gains a stair.
    /// </para>
    /// <para>
    /// Measured on a vertical size-5 Ink stroke, sweeping its sub-pixel
    /// position across one pixel and integrating the alpha across the mark —
    /// the exact answer is 5.000 at every position:
    /// </para>
    /// <list type="bullet">
    /// <item>per-dab <c>SrcOver</c> — 4.996 to 5.886, <b>17.7% worst error</b>,
    /// and biased one way: the mark is never thinner than asked, only fatter.
    /// Three sub-pixel positions an eighth of a pixel apart rendered
    /// <em>identical</em> pixels, which is the staggering: a shallow diagonal
    /// holds a column for several rows and then jumps.</item>
    /// <item>one silhouette — 4.996 to 5.004, <b>0.08% worst error</b>.</item>
    /// </list>
    /// <para>
    /// <b>The trade is not all one way and the numbers say which way each part
    /// goes.</b> Rendering a whole mark is <b>1.8x faster</b> — one path and one
    /// coverage calculation instead of several thousand draw calls — measured on
    /// a 2000 px arc at 2000x800: <b>14.8 ms against 26.4 ms</b> at size 5, and
    /// 10.3 against 22.7 at size 24. That is the commit, the reload, the export
    /// and every inbetween.
    /// </para>
    /// <para>
    /// The <em>live preview</em> pays instead, because it re-presents the mark on
    /// every pointer event and the outline is rebuilt from the whole dab list
    /// each time: on the same arc at 400 events, <b>3.19 ms per event against
    /// 1.50 ms</b> at size 5, and 2.02 against 0.60 at size 24. Bounded work
    /// still — the fill is clipped to the band the new dabs can reach, and the
    /// walk is the same order as <c>WalkDabs</c>, which BR1 already runs per
    /// event — but a real cost on a long stroke with a small hard brush, which is
    /// exactly inking. <b>B292</b> holds the fix, which is to cache the settled
    /// prefix rather than re-derive it; it needs state this static path does not
    /// have, so it is its own objective.
    /// </para>
    /// <para>
    /// <b>The conditions are what make the shorter path equivalent, and every
    /// one of them is load-bearing.</b> The silhouette is a union of plain
    /// circles filled with a single colour at a single alpha, so anything that
    /// varies colour, alpha or shape <em>between</em> dabs must fall back:
    /// </para>
    /// <list type="bullet">
    /// <item><b>Hardness below 1</b> gives each dab a radial gradient, which a
    /// union cannot represent — the falloff belongs to the dab, not to the
    /// silhouette. Soft brushes have the same saturation and need coverage
    /// accumulated with <c>max</c> instead; that is its own mechanism and its
    /// own branch.</item>
    /// <item><b>Flow or colour jitter, and a pressure-driven flow</b> make the
    /// dabs differently transparent, so they must composite against each other
    /// to read correctly.</item>
    /// <item><b>Size jitter, scatter, squash and a bitmap tip</b> put geometry
    /// in the dab that <c>(position, radius)</c> does not carry. Excluded
    /// rather than reproduced: the dynamics chain in <see cref="StampDab"/>
    /// mutates its own hash seed as it goes (scatter shifts the seed the later
    /// salts read), and a second copy of that ordering is exactly the kind of
    /// duplicate that comes to disagree. These brushes keep the per-dab path
    /// until the chain itself is extracted.</item>
    /// <item><b>A paint load below 1</b> fades alpha along the stroke.</item>
    /// <item><b>Antialiasing off</b> is left alone on purpose, so a deliberately
    /// aliased brush renders byte-for-byte what it always did.</item>
    /// </list>
    /// <para>
    /// What survives all that is the hard round family — Ink, hard round, the
    /// eraser, and any preset an artist builds from them — which is the line
    /// art the defect was reported against.
    /// </para>
    /// </remarks>
    public static bool DrawsAsOneSilhouette(BrushSettings brush) =>
        brush.AntiAlias
        && brush.TipId is null
        && Math.Clamp(brush.Hardness, 0, 1) >= 0.999
        && !PressureResponse.IsDriven(brush, BrushDynamic.Hardness)
        && !PressureResponse.IsDriven(brush, BrushDynamic.Flow)
        && !PressureResponse.IsDriven(brush, BrushDynamic.Roundness)
        && brush.FlowJitter <= 0
        && brush.SizeJitter <= 0
        && brush.Scatter <= 0
        && brush.RoundnessJitter <= 0
        && Math.Clamp(brush.Roundness, 0.05, 1) >= 0.999
        && brush.ColorJitter <= 0
        && brush.HueJitter <= 0
        && brush.SaturationJitter <= 0
        && brush.BrightnessJitter <= 0
        && brush.Mixing is null
        // A wet edge is measured from the footprint of the dabs, which a
        // silhouette never lays; and a grain or a paper is laid by the band
        // finish, which the silhouette's own route does not pass through.
        && !(brush.Medium.Kind == MediumKind.None
             && (brush.WetEdge > 0 || HasGrain(brush) || HasPaperStencil(brush)))
        && Math.Clamp(brush.Medium.PaintLoad, 0, 1) >= 1;

    /// <summary>
    /// The widest spacing at which a stroke is still meant to read as a solid
    /// line rather than a row of marks, as a fraction of dab diameter.
    /// </summary>
    /// <remarks>
    /// Above this the artist is asking for separated dabs — a dotted trail, a
    /// stamped texture — and <see cref="SubdividesForFidelity"/> leaves the
    /// walk alone so they get them. 0.25 is Photoshop's default spacing, so
    /// everything up to what an artist would call ordinary is covered.
    /// </remarks>
    private const double SmoothSpacing = 0.25;

    /// <summary>
    /// The coarsest step that still renders as a line, as a fraction of dab
    /// diameter — the target the walk subdivides down to, and equally the
    /// point below which it does nothing at all.
    /// </summary>
    /// <remarks>
    /// Measured on straight strokes over hardness 0.2–0.9 at flow 1, 0.5 and
    /// 0.3, as the peak-to-peak alpha wobble along the mark, which is what
    /// reads as stepping: spacing 0.25 → 81/255; 0.20 → 51/255; 0.15 → 28/255;
    /// 0.10 → 13/255; <b>0.09 → ≤9/255</b>; 0.05 → 4/255. 0.09 is where it
    /// stops being visible, and it is deliberately not lower: every shipped
    /// preset already sits at or under it, so they keep the walk they had and
    /// pay nothing. Halving it again would double every one of their dab counts
    /// to buy 5/255 nobody can see.
    /// </remarks>
    private const double FidelityStep = 0.09;

    /// <summary>
    /// The most sub-dabs one spacing interval may become.
    /// </summary>
    /// <remarks>
    /// Only a nearly-hard dab asks for more than three, because its soft band
    /// is what sets the target below — and at hardness 0.999 that band is gone
    /// and <see cref="DrawsAsOneSilhouette"/> has taken the stroke anyway. The
    /// cap is what keeps the sliver between "nearly hard" and "hard" from
    /// asking for an unbounded walk, which invariant 6 does not allow.
    /// </remarks>
    private const int MaxFidelity = 8;

    /// <summary>
    /// Whether the walk may lay extra dabs inside one spacing interval to
    /// resolve the dab's own falloff.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Spacing sets the texture; it was also setting the fidelity, and that
    /// is the bug.</b> A dab's soft band is <c>(1-hardness)·radius</c> wide, and
    /// the walk stepped <c>Spacing·diameter</c> regardless — so at hardness 0.8
    /// and spacing 0.15 the step is 18 px across a 12 px band, sampling a
    /// feature at less than one sample per feature. The mark comes out
    /// corrugated at exactly the dab pitch: 15/255 peak-to-peak on a straight
    /// stroke, 2–3× that round a bend, which is what "a line should be a line"
    /// was reported against. Stepping finer and thinning each dab to match
    /// converges on the mark the brush would leave if it were swept
    /// continuously, which is the mark the artist asked for.
    /// </para>
    /// <para>
    /// <b>Excluded, and each exclusion is the same argument:</b> where the dab
    /// pattern <em>is</em> the texture, resolving it away destroys it. Scatter
    /// and every jitter seed from the dab position (invariant 2), so more dabs
    /// is a denser spray rather than the same spray drawn better. A bitmap tip
    /// carries its own alpha and may be a texture rather than a shape — that
    /// one wants the same treatment by a different route and is not decided
    /// here. A simulated medium feeds the fluid solver from dab density, and
    /// B27's measured wash spread is not a thing to perturb in passing.
    /// <see cref="DrawsAsOneSilhouette"/> already computes coverage once and
    /// exactly, so there is nothing left to resolve.
    /// </para>
    /// </remarks>
    public static bool SubdividesForFidelity(BrushSettings brush) =>
        brush.AntiAlias
        && brush.TipId is null
        && brush.Medium.Kind == MediumKind.None
        && brush.Spacing <= SmoothSpacing
        && !DrawsAsOneSilhouette(brush)
        && brush.Scatter <= 0
        && brush.SizeJitter <= 0
        && brush.FlowJitter <= 0
        && brush.RotationJitter <= 0
        && brush.RoundnessJitter <= 0
        && brush.ColorJitter <= 0
        && brush.HueJitter <= 0
        && brush.SaturationJitter <= 0
        && brush.BrightnessJitter <= 0;

    /// <summary>
    /// One spacing interval's step and how many dabs it is split into.
    /// </summary>
    /// <remarks>
    /// The split is derived from the step rather than clamped alongside it, so
    /// <c>step × fidelity</c> is exactly the nominal interval and the thinning
    /// in <see cref="StampDab"/> always matches the dabs actually laid.
    /// </remarks>
    internal static (double Step, int Fidelity) StepFor(
        BrushSettings brush, double pressure, bool subdivides)
    {
        var diameter = RadiusAt(brush, pressure) * 2;
        var nominal = Math.Max(diameter * brush.Spacing, MinStepPx);
        if (!subdivides) return (nominal, 1);

        // The feature being sampled is the dab's soft band — (1-hardness) of
        // its radius, so (1-hardness)/2 of its diameter. A wide band tolerates
        // a coarse step and a narrow one does not, which is why the target is
        // the band rather than a flat fraction: at hardness 0.5 the band is a
        // quarter of the diameter and FidelityStep binds, while at 0.9 it is a
        // twentieth and the band binds. Getting this wrong the other way was
        // measured — a flat 0.05 subdivided a size-200 hardness-0.5 brush whose
        // mark already wobbled 3/255, doubling its cost to buy nothing.
        var band = (1 - Math.Clamp(HardnessAt(brush, pressure), 0, 1)) / 2;
        var finest = Math.Max(diameter * Math.Min(FidelityStep, band), MinStepPx);
        if (nominal <= finest) return (nominal, 1);

        var fidelity = Math.Min(MaxFidelity, (int)Math.Ceiling(nominal / finest));
        return (nominal / fidelity, fidelity);
    }

    /// <summary>
    /// Whether this brush's mark has to be held down to its own footprint —
    /// the soft-edged counterpart of <see cref="DrawsAsOneSilhouette"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A soft brush's hardness control lies by about a factor of two, for the
    /// same reason a hard one's edge staggered.</b> Overlapping dabs composite
    /// <c>SrcOver</c>, so the falloff saturates from the inside out and the soft
    /// band is squeezed into the outermost pixels. Measured on a size-30 stroke
    /// at flow 1, taking the edge as the distance over which alpha falls from
    /// 0.9 to 0.1, against the same brush's <em>single dab</em> — which is what
    /// the artist actually set:
    /// </para>
    /// <list type="bullet">
    /// <item>hardness 0.10 — one dab 11 px, stroke <b>6 px</b></item>
    /// <item>hardness 0.35 — one dab 8 px, stroke <b>4 px</b></item>
    /// <item>hardness 0.60 — one dab 4 px, stroke 3 px</item>
    /// <item>hardness 0.90 — one dab 1 px, stroke 1 px</item>
    /// </list>
    /// <para>
    /// The softest settings lose the most, which is the wrong way round: the
    /// control does least where it is asked for most.
    /// </para>
    /// <para>
    /// <b>The fix is a ceiling, not a different accumulation (Q157).</b> Paint
    /// still builds up dab over dab — that is what flow means, and an airbrush
    /// worked back and forth must still darken — but no pixel may end up more
    /// opaque than the brush's own footprint allows at that point. At flow 1 the
    /// ceiling binds everywhere off-centre and the mark recovers the dab's exact
    /// falloff; at flow 0.1 it does not bind at all until the artist has built
    /// up that far, so an airbrush is untouched until it converges on a mark
    /// carrying the brush's own soft profile — which is where it should
    /// converge, rather than on a hard-edged blob.
    /// </para>
    /// <para>
    /// Excluded: a <b>bitmap tip</b>, whose footprint is the tip's own alpha and
    /// wants the same treatment by a different route; and anything already
    /// taking <see cref="DrawsAsOneSilhouette"/>, where coverage is computed once
    /// and there is nothing left to cap. Antialiasing off is left alone for the
    /// reason it is left alone there.
    /// </para>
    /// <para>
    /// <b>A simulated medium is excluded, and that one is not tidiness — it was
    /// measured.</b> Capping the dabs takes density out of the soft fringe, and
    /// the fringe is exactly the paint the fluid solver needs above its
    /// capillary entry pressure: a fully wet wash's spread fell from comfortably
    /// past B27's 1.4x threshold to 1.40x on the nose, which is that whole fix
    /// being quietly undone. It is also the case where hardness is <em>not</em>
    /// the control being misrepresented — under a medium the edge an artist sees
    /// comes from the fluid rim, and the dab falloff is one input to a
    /// simulation rather than the shape of the mark.
    /// </para>
    /// </remarks>
    public static bool NeedsFootprintCap(BrushSettings brush) =>
        NeedsToothCeiling(brush)
        || NeedsRim(brush)
        || (brush.AntiAlias
            && brush.TipId is null
            && brush.Medium.Kind == MediumKind.None
            && Math.Clamp(brush.Hardness, 0, 1) < 0.999
            && CanOutrunItsFootprint(brush)
            && !DrawsAsOneSilhouette(brush));

    /// <summary>
    /// Does this brush's paper texture answer the pen's pressure — the pencil's
    /// tooth? Then the tooth is a <em>ceiling</em>: each dab stamps the paper's
    /// keep value at that dab's pressure into the footprint, as a running
    /// maximum, and the cap the engine already applies in place per event
    /// (<see cref="CapToFootprintBand"/>) is the texture. No pass runs later and
    /// nothing changes at pen-lift: what the pen lays down is the mark (B437,
    /// the owner's rule — no drawing program changes the stroke after the pen
    /// lifts). The first version was a pass over the whole mark that ran after
    /// the dabs and published late; at 300 px it put the mark on screen 2.9 s
    /// behind the pen.
    /// </summary>
    /// <summary>
    /// Does this brush darken its own edge — the wet edge? Then it keeps a
    /// footprint whatever its tip or hardness, because the rim is measured from
    /// the edge of everything its dabs reached, and the cap that already runs
    /// under the pen lays it (<see cref="Rim"/>). It used to be a pass over the
    /// whole mark, blurred and subtracted from itself, that ran behind the pen
    /// and again at pen-lift.
    /// </summary>
    public static bool NeedsRim(BrushSettings brush) =>
        brush.Medium.Kind == MediumKind.None && brush.WetEdge > 0 && !NeedsToothCeiling(brush);

    /// <summary>
    /// Whether a mark of this brush has something laid over its dabs before it
    /// is the mark: a ceiling or its rim, a flat grain, an ungated paper. All of
    /// it is a function of the pixel and of the footprint, so all of it is
    /// applied in place on the band a pointer event changed
    /// (<see cref="FinishBand"/>) — under the pen, by the same call a replay
    /// makes. A medium is the one finish that is not, and is not here.
    /// </summary>
    public static bool NeedsBandFinish(BrushSettings brush) =>
        brush.Medium.Kind == MediumKind.None
        && (NeedsFootprintCap(brush) || HasGrain(brush) || HasPaperStencil(brush));

    private static bool HasGrain(BrushSettings brush) => !HasTexture(brush) && brush.Granulation > 0;

    private static bool HasUngatedPaper(BrushSettings brush) =>
        HasTexture(brush) && brush.TextureDepth > 0 && !NeedsToothCeiling(brush);

    /// <summary>Does thin paint settle into this brush's sheet (<see cref="BrushSettings.TextureSettle"/>)?</summary>
    private static bool Settles(BrushSettings brush) => HasTexture(brush) && (brush.TextureSettle ?? 0) > 0;

    /// <summary>
    /// Whether the sheet is laid over this brush's mark as a stencil: an
    /// ungated paper, which takes paint from the valleys, or paint that
    /// settles, which takes it from the peaks - or both. A tooth is not a
    /// stencil (it is a ceiling), but paint can settle on a brush that has one.
    /// </summary>
    private static bool HasPaperStencil(BrushSettings brush) => HasUngatedPaper(brush) || Settles(brush);

    /// <summary>
    /// Finish a band of a mark in place: cap it to its footprint and lay the
    /// rim, then the grain, then the paper. The one call both the live path and
    /// a replay make, on document-sized buffers in document coordinates, which
    /// is what makes the live mark the replay to the byte.
    /// </summary>
    /// <param name="mark">The dabs, document-sized, premultiplied; finished in place.</param>
    /// <param name="footprint">The brush's footprint buffer at <paramref name="ceilingScale"/>, or null when it keeps none.</param>
    /// <param name="origin">
    /// Where <paramref name="mark"/>'s (0,0) sits in document space (B422). The
    /// band is in the mark's pixels; its grain and paper are the document's.
    /// </param>
    public static void FinishBand(
        SKBitmap mark, SKBitmap? footprint, SKRectI band, BrushSettings brush, double ceilingScale,
        SKPointI origin = default)
    {
        band = SKRectI.Intersect(band, new SKRectI(0, 0, mark.Width, mark.Height));
        if (band.Width <= 0 || band.Height <= 0) return;

        if (footprint is not null && NeedsFootprintCap(brush))
        {
            CapToFootprintBand(
                mark, footprint, band, new FootprintSpace(ceilingScale, 0, 0),
                CeilingReachPx(brush, ceilingScale), RimOf(brush, ceilingScale));
        }

        var grain = brush.Medium.Kind == MediumKind.None && HasGrain(brush);
        var paper = brush.Medium.Kind == MediumKind.None && HasPaperStencil(brush);
        if (!grain && !paper) return;

        using var canvas = new SKCanvas(mark);
        canvas.ClipRect(band);
        // Seeded from the band in document coordinates, drawn at it in the mark's.
        var seededAt = new SKRectI(band.Left + origin.X, band.Top + origin.Y, band.Right + origin.X, band.Bottom + origin.Y);
        if (grain)
        {
            canvas.Save();
            canvas.Translate(-origin.X, -origin.Y);
            ApplyGranulation(canvas, brush, seededAt);
            canvas.Restore();
        }
        if (paper)
        {
            canvas.Translate(band.Left, band.Top);
            ApplyTexture(
                canvas, brush, seededAt,
                new SKImageInfo(band.Width, band.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        }
        canvas.Flush();
    }

    public static bool NeedsToothCeiling(BrushSettings brush) =>
        brush.Medium.Kind == MediumKind.None
        && HasTexture(brush) && brush.TextureDepth > 0 && (brush.TexturePressure ?? 0) > 0;

    /// <summary>
    /// How far outside a band the live post-process has to look for the pixels
    /// inside it to come out right (B313).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Every effect in this pass is pointwise except one.</b> Granulation is
    /// a repeat shader under a document-space transform and the paper field
    /// indexes <c>mod tile</c> from the rect's document corner, so both give the
    /// same value for a pixel whatever rect it is asked about — measured at
    /// <b>0/255</b> over a 180 px band against the whole 1182 px mark. The
    /// footprint ceiling is pointwise too <em>provided the caller carries it</em>:
    /// rebuilding it inside each rect re-renders the tip's gradients at a
    /// different device offset and moves a handful of pixels by 2-3/255, which
    /// the canvas-anchored buffer B293 already carries does not.
    /// </para>
    /// <para>
    /// <b>The wet edge is the exception, and it is a blur.</b> Its rim is the
    /// silhouette minus a blurred copy of itself, so a band that simply stops
    /// mid-mark shows the blur a cut edge and invents a rim along it: 25/255 on
    /// Watercolor (flat), 7/255 on Gouache. Give the pass a skirt it computes
    /// and then throws away and the rim is derived from real neighbours —
    /// <b>0/255 from a halo of 4 px</b> on both.
    /// </para>
    /// <para>
    /// The figure is three sigmas of that blur, which is where a Gaussian's
    /// support has effectively ended, plus a pixel for the rounding. Sigma is
    /// read from <see cref="ApplyWetEdge"/>'s own rim width rather than
    /// restated, so a change to one cannot silently outgrow the other.
    /// </para>
    /// </remarks>
    public static int LivePassHalo(BrushSettings brush)
    {
        if (brush.WetEdge <= 0) return 0;
        var sigma = RimWidth(brush) * 0.7;
        return (int)Math.Ceiling(sigma * 3.0) + 1;
    }

    /// <summary>
    /// The wet edge's rim, in document pixels. Capped because past a few dozen
    /// pixels it stops reading as a wet edge at all.
    /// </summary>
    private static double RimWidth(BrushSettings brush) =>
        Math.Clamp(brush.Size * 0.12, 1.0, 48.0);

    /// <summary>
    /// Whether this brush can lay down more paint than its own footprint allows
    /// — and so whether the ceiling has anything to do.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Overlap is what makes the ceiling bind, and a thin enough brush never
    /// overlaps itself enough to reach its own shape.</b> At a pixel where one
    /// dab's shape is <c>s</c>, <c>n</c> overlapping dabs at flow <c>f</c>
    /// accumulate to <c>1-(1-f·s)^n</c>, and the ceiling is <c>s</c>. For small
    /// <c>f·s</c> that is <c>n·f·s</c>, so the ceiling binds only when
    /// <c>n·f > 1</c>.
    /// </para>
    /// <para>
    /// <b><c>n</c> is at most <c>1/spacing</c></b>, and that bound is what makes
    /// this safe rather than approximate. A pixel at perpendicular distance
    /// <c>d</c> from the centreline is covered by the dabs within
    /// <c>√(R²-d²)</c> of it along the line, which is at most <c>2R</c> of
    /// travel — one diameter — and the step is <c>spacing</c> of a diameter, so
    /// a diameter holds <c>1/spacing</c> dabs. Hence <c>n·f ≤ f/spacing</c>, and
    /// <c>f ≤ spacing</c> is a <em>sufficient</em> condition for the ceiling
    /// never to bind. The linearisation only errs the safe way too: the true
    /// accumulation is concave, so it is below <c>n·f·s</c> wherever that is not
    /// small.
    /// </para>
    /// <para>
    /// <b>Four things that could break that bound, and why they do not.</b>
    /// <em>Size jitter</em> and <em>roundness</em> only ever shrink a dab
    /// (<c>RoundnessAt</c> clamps to 1 and squashes; the jitter scale is at most
    /// 1), so neither extends a dab's reach past <c>R</c>. <em>Light pressure</em>
    /// shrinks the dab and the step together — the walker spaces by the current
    /// diameter — so the ratio is unchanged, and the 0.5 px step floor only ever
    /// makes the step longer. <em>Flow jitter</em> multiplies by
    /// <c>1 - h·jitter</c> and a pressure curve by a value
    /// <c>ResponseCurve.Evaluate</c> clamps into 0..1, so <c>brush.Flow</c> is
    /// the maximum a dab can carry rather than a sample of it.
    /// </para>
    /// <para>
    /// <b>Scatter is the one that does break it, so it is excluded.</b> A
    /// scattered dab is thrown up to <c>scatter × Size</c> off the centreline,
    /// which widens the stretch of travel that can reach a pixel to
    /// <c>2R(1 + 2·scatter)</c> and multiplies <c>n</c> by the same factor —
    /// tripling it at scatter 1. Worse, the throw is measured in the brush's
    /// nominal size while the step follows the <em>pressure-scaled</em> one, so
    /// a light touch shrinks the step without shrinking the throw and no fixed
    /// factor bounds it. Excluding scatter costs nothing real: a scattered brush
    /// is not the dialled-down airbrush this is for.
    /// </para>
    /// <para>
    /// It also covers the case where the dabs do not overlap at all: at spacing
    /// 1 or more each dab stands alone, <c>n</c> is 1, and no flow can exceed
    /// the footprint. Flow is never above 1, so the same comparison catches it.
    /// </para>
    /// <para>
    /// <b>Measured, not only derived</b>
    /// (<c>FootprintCapTests.SkippingTheCeilingWhereItCannotBindChangesNoPixel</c>).
    /// Size 30 at spacing 0.15, capped against uncapped: <b>byte-identical at
    /// flow 0.02, 0.05, 0.10 and 0.25</b>, first diverging at 0.5. So the real
    /// margin is about 3.3× the line this draws, and the test keeps the ceiling
    /// through all of it — which is the direction to be wrong in.
    /// </para>
    /// </remarks>
    private static bool CanOutrunItsFootprint(BrushSettings brush) =>
        brush.Scatter > 0
        || Math.Clamp(brush.Flow, 0, 1) > Math.Max(brush.Spacing, 0.0001);

    /// <summary>
    /// Hold every pixel of a stamped mark down to the footprint recorded beside
    /// it: <c>alpha = min(alpha, footprint)</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A span pass over <c>PeekPixels</c>, for the reason the smudge loop
    /// gives:</b> <c>GetPixel</c>/<c>SetPixel</c> are a P/Invoke each and cost
    /// seconds on a 4K stroke. An SkSL runtime effect was not considered for
    /// long — <c>EffectRegistry</c> already measured Skia's CPU interpreter at
    /// ~300 ms per half-megapixel, three hundred times a native pass.
    /// </para>
    /// <para>
    /// <b>The scratch is premultiplied, so the colour channels scale with the
    /// alpha.</b> Clamping alpha alone would leave a premultiplied colour above
    /// its own alpha, which is not a colour — the mark would come out wrong in
    /// hue exactly where the cap bit. Scaling all four by the same ratio keeps
    /// the unpremultiplied colour whatever the dab chose, which matters because
    /// colour jitter means that is not one value per stroke.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Cap one band of a mark to a footprint, both held as document-sized
    /// bitmaps (B293).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>For the brushes whose only post-process is this.</b> Soft round and
    /// Airbrush carry no granulation, wet edge, texture or medium, so the entire
    /// worker round-trip - three rect-sized copies, a surface, an image back and
    /// a paste - exists to run a capping that costs under three milliseconds.
    /// This is that capping, done where the buffers already are.
    /// </para>
    /// <para>
    /// <b>Band-local is sound for the reason the incremental footprint is.</b>
    /// A footprint is a running maximum, and a pixel outside the reach of every
    /// dab that can still move has a final one - so a band capped once stays
    /// right, and only the band that changed needs doing again. Capping is
    /// <em>not</em> idempotent across a growing footprint, though:
    /// <c>min(min(m, f1), f2)</c> is not <c>min(m, f2)</c> when f2 &gt; f1, which
    /// is why the mark is re-copied from the uncapped scratch each time rather
    /// than capped in place twice.
    /// </para>
    /// <para>
    /// Both bitmaps are the document's size and share its origin, so there is no
    /// offset arithmetic here and no way for the two to disagree about where a
    /// pixel is - which is the failure the surface-and-rect version has to guard
    /// against with a size check.
    /// </para>
    /// </remarks>
    public static void CapToFootprintBand(SKBitmap mark, SKBitmap footprint, SKRectI band) =>
        CapToFootprintBand(mark, footprint, band, FootprintSpace.Document);

    /// <inheritdoc cref="CapToFootprintBand(SKBitmap, SKBitmap, SKRectI, FootprintSpace, int)"/>
    public static void CapToFootprintBand(
        SKBitmap mark, SKBitmap footprint, SKRectI band, FootprintSpace space) =>
        CapToFootprintBand(mark, footprint, band, space, 0);

    /// <inheritdoc cref="CapToFootprintBand(SKBitmap, SKBitmap, SKRectI)"/>
    /// <param name="space">
    /// Where a mark pixel finds its ceiling, when the footprint is not the
    /// mark's size (B189). <see cref="FootprintSpace.Document"/> is the two
    /// buffers agreeing and takes the original index-for-index path.
    /// </param>
    /// <param name="reachPx">
    /// <see cref="CeilingReachPx"/> for the brush, or zero for the shape
    /// maximum alone. With a reach, the ceiling is the greater of the shape
    /// maximum and the swept-mark ceiling — the falloff applied to each pixel's
    /// distance inside the edge of the stroke's reach — which is never lower
    /// than the shape maximum and is flat where the maximum dips between
    /// passes (B349, docs/DESIGN-swept-ceiling.md).
    /// </param>
    public static void CapToFootprintBand(
        SKBitmap mark, SKBitmap footprint, SKRectI band, FootprintSpace space, int reachPx) =>
        CapToFootprintBand(mark, footprint, band, space, reachPx, default);

    /// <inheritdoc cref="CapToFootprintBand(SKBitmap, SKBitmap, SKRectI, FootprintSpace, int)"/>
    public static void CapToFootprintBand(
        SKBitmap mark, SKBitmap footprint, SKRectI band, FootprintSpace space, int reachPx, Rim rim)
    {
        band = SKRectI.Intersect(band, new SKRectI(0, 0, mark.Width, mark.Height));
        // Only when the two index the same pixels. A scaled footprint is
        // smaller than the mark by construction, so intersecting the band with
        // its bounds would clip the mark to the top-left corner of itself.
        if (space.IsDocument)
        {
            band = SKRectI.Intersect(band, new SKRectI(0, 0, footprint.Width, footprint.Height));
        }

        if (band.Width <= 0 || band.Height <= 0) return;

        using var markPix = mark.PeekPixels();
        using var capPix = footprint.PeekPixels();
        if (markPix is null || capPix is null) return;

        // A large band is capped in horizontal strips, side by side. The cap of
        // a pixel is a function of that pixel and of the footprint around it,
        // so a strip gives the bytes the whole band would (it is the property
        // the tiles above rest on, and the tests that hold a band to a whole
        // stroke hold this too) - and this is the largest single cost of a
        // pointer event on a broad textured brush: 3 to 5 ms at 300 px, which
        // at 120 events a second left the screen no time to be told.
        var strips = CapStrips(band, reachPx);
        if (strips <= 1)
        {
            CapCore(
                markPix.GetPixelSpan<byte>(), markPix.RowBytes, band,
                capPix.GetPixelSpan<byte>(), capPix.RowBytes, capPix.Width, capPix.Height,
                space, reachPx, rim);
            return;
        }

        // One window for all of them. Each strip used to build its own, halo
        // and all, and the distance transform under it is the dearest thing
        // here: on a 300 px wash four strips measured 244,000 cells an event
        // where one window over the band is 170,000 - the strips made the
        // slowest part slower. Built once on this thread, read by every strip.
        var chunk = Math.Max(CapChunk, reachPx * 4);
        CapWindow? shared = null;
        if (reachPx > 0 && band.Width <= chunk && band.Height <= chunk)
        {
            var win = CapWindowOf(band, space, reachPx, capPix.Width, capPix.Height);
            if (win.Width > 0 && win.Height > 0)
            {
                var ceiling = SweptCeilingOver(
                    capPix.GetPixelSpan<byte>(), capPix.RowBytes, win, reachPx, rim.WidthPx, out var rimWindow, pooled: true);
                shared = new CapWindow(win, ceiling, rimWindow);
            }
        }

        try
        {
            var rows = (band.Height + strips - 1) / strips;
            Parallel.For(0, strips, new ParallelOptions { MaxDegreeOfParallelism = strips }, i =>
            {
                var top = band.Top + (i * rows);
                var strip = new SKRectI(band.Left, top, band.Right, Math.Min(band.Bottom, top + rows));
                if (strip.Height <= 0) return;
                // Spans are made here, per strip: one cannot cross into a lambda.
                // The strips write disjoint rows of the mark and only read the
                // footprint and the shared window.
                CapCore(
                    markPix.GetPixelSpan<byte>(), markPix.RowBytes, strip,
                    capPix.GetPixelSpan<byte>(), capPix.RowBytes, capPix.Width, capPix.Height,
                    space, reachPx, rim, shared);
            });
        }
        finally
        {
            if (shared is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(shared.Ceiling);
                if (shared.Rim is not null) System.Buffers.ArrayPool<byte>.Shared.Return(shared.Rim);
            }
        }
    }

    /// <summary>
    /// How many strips a band is capped in. One for a small band, where the
    /// hand-off costs more than it saves; never so many that a strip is thinner
    /// than the halo it has to carry, and never more than half the cores, so a
    /// stroke does not take the machine from the render thread.
    /// </summary>
    public static int CapStrips(SKRectI band, int reachPx)
    {
        const int WorthSplitting = 48_000;
        if ((long)band.Width * band.Height < WorthSplitting) return 1;
        var byRows = band.Height / 32;
        var byCores = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        return Math.Clamp(Math.Min(byRows, byCores), 1, 4);
    }

    /// <summary>
    /// The wet edge, as the cap applies it: how dark, and how far in from the
    /// mark's edge, in the footprint buffer's own pixels.
    /// </summary>
    /// <param name="Strength">0..1: the brush's wet edge - how far the paint is gathered to the rim.</param>
    /// <param name="WidthPx">How far inside the edge the darkening reaches. Zero is no rim.</param>
    public readonly record struct Rim(float Strength, float WidthPx);

    /// <summary>The rim a brush asks for, in a footprint buffer at this scale; default when it asks for none.</summary>
    public static Rim RimOf(BrushSettings brush, double bufferScale) =>
        NeedsRim(brush)
            ? new Rim(
                (float)Math.Clamp(brush.WetEdge, 0, 1),
                (float)Math.Max(0.5, RimWidth(brush) * bufferScale))
            : default;

    /// <summary>
    /// The side of a square the cap works through at a time when it has to look
    /// across a reach. Bounded, so the distance transform under it is over a
    /// bounded window whatever the band — which is what lets it be exact at
    /// every pixel instead of coarser on a larger band, and therefore the same
    /// answer for a band a pointer event changed as for a whole stroke replayed.
    /// </summary>
    private const int CapChunk = 384;

    /// <summary>
    /// The cap itself: every ink pixel in <paramref name="band"/> held down to
    /// its ceiling, read either index-for-index or through the scaled lookup.
    /// </summary>
    /// <summary>How much of the middle of a mark a full wet edge carries away.</summary>
    private const float RimThinsTheMiddle = 0.35f;

    /// <summary>How much denser than laid the paint is at the rim of a full wet edge.</summary>
    private const float RimGathersAtTheEdge = 0.9f;

    /// <summary>How much darker the gathered paint is, on top of there being more of it.</summary>
    private const float RimDarkens = 0.25f;

    public static void CapCore(
        Span<byte> ink, int inkRow, SKRectI band,
        ReadOnlySpan<byte> cap, int capRow, int capW, int capH,
        FootprintSpace space, int reachPx, Rim rim = default) =>
        CapCore(ink, inkRow, band, cap, capRow, capW, capH, space, reachPx, rim, null);

    /// <summary>The ceiling and rim over one window of the footprint, built once and read by several strips.</summary>
    private sealed record CapWindow(SKRectI Win, byte[] Ceiling, byte[]? Rim);

    /// <summary>The window of the footprint buffer the cap of a band reads: the band there, and the reach around it.</summary>
    private static SKRectI CapWindowOf(SKRectI band, FootprintSpace space, int reachPx, int capW, int capH)
    {
        var win = space.IsDocument
            ? band
            : new SKRectI(
                (int)Math.Floor((band.Left * space.Scale) + space.OffsetX) - 1,
                (int)Math.Floor((band.Top * space.Scale) + space.OffsetY) - 1,
                (int)Math.Ceiling((band.Right * space.Scale) + space.OffsetX) + 1,
                (int)Math.Ceiling((band.Bottom * space.Scale) + space.OffsetY) + 1);
        win.Inflate(reachPx, reachPx);
        return SKRectI.Intersect(win, new SKRectI(0, 0, capW, capH));
    }

    private static void CapCore(
        Span<byte> ink, int inkRow, SKRectI band,
        ReadOnlySpan<byte> cap, int capRow, int capW, int capH,
        FootprintSpace space, int reachPx, Rim rim, CapWindow? shared)
    {
        // A tile carries a halo of the reach on every side, so a tile much
        // smaller than the reach is mostly halo: at four reaches a side the
        // halo is a little over half the work, where a fixed 384 under a
        // 250 px reach made it eight parts in nine.
        var chunk = Math.Max(CapChunk, reachPx * 4);
        if (shared is null && reachPx > 0 && (band.Width > chunk || band.Height > chunk))
        {
            for (var top = band.Top; top < band.Bottom; top += chunk)
            {
                for (var left = band.Left; left < band.Right; left += chunk)
                {
                    var tile = new SKRectI(
                        left, top, Math.Min(band.Right, left + chunk), Math.Min(band.Bottom, top + chunk));
                    CapCore(ink, inkRow, tile, cap, capRow, capW, capH, space, reachPx, rim);
                }
            }
            return;
        }

        var direct = space.IsDocument;
        byte[]? rimWindow = null;

        // With a reach, the ceiling over the band's footprint window is built
        // once — shape maximum and distance term together — and read from
        // there. Without one, the shape maximum is read straight off the
        // buffer, exactly as before B349.
        byte[]? window = null;
        var win = default(SKRectI);
        if (shared is not null)
        {
            win = shared.Win;
            window = shared.Ceiling;
            rimWindow = shared.Rim;
        }
        else if (reachPx > 0)
        {
            win = CapWindowOf(band, space, reachPx, capW, capH);
            if (win.Width > 0 && win.Height > 0)
            {
                window = SweptCeilingOver(cap, capRow, win, reachPx, rim.WidthPx, out rimWindow, pooled: true);
            }
        }

        // The bilinear read of a window at a fraction of the document's scale,
        // with everything that depends only on the column worked out once per
        // band: FootprintSpace.CeilingAt does a floor and four clamps per call,
        // and a band calls it twice a pixel - ceiling and rim. The arithmetic
        // is CeilingAt's own, term for term, so the bytes are the same.
        var sampled = window is not null && !direct;
        int[]? colA = null, colB = null;
        double[]? colT = null;
        var ints = System.Buffers.ArrayPool<int>.Shared;
        var doubles = System.Buffers.ArrayPool<double>.Shared;
        if (sampled)
        {
            var n = Math.Max(1, band.Width);
            colA = ints.Rent(n);
            colB = ints.Rent(n);
            colT = doubles.Rent(n);
            for (var x = band.Left; x < band.Right; x++)
            {
                var u = ((x + 0.5) * space.Scale) + space.OffsetX - 0.5 - win.Left;
                var x0 = (int)Math.Floor(u);
                colA[x - band.Left] = Math.Clamp(x0, 0, win.Width - 1);
                colB[x - band.Left] = Math.Clamp(x0 + 1, 0, win.Width - 1);
                colT[x - band.Left] = u - x0;
            }
        }

        try
        {
        for (var y = band.Top; y < band.Bottom; y++)
        {
            var iRow = y * inkRow;
            var cRow = y * capRow;
            int rowA = 0, rowB = 0;
            var ty = 0.0;
            if (sampled)
            {
                var v = ((y + 0.5) * space.Scale) + space.OffsetY - 0.5 - win.Top;
                var y0 = (int)Math.Floor(v);
                rowA = Math.Clamp(y0, 0, win.Height - 1) * win.Width;
                rowB = Math.Clamp(y0 + 1, 0, win.Height - 1) * win.Width;
                ty = v - y0;
            }
            for (var x = band.Left; x < band.Right; x++)
            {
                var i = iRow + x * 4;
                var alpha = ink[i + 3];
                if (alpha == 0) continue;

                // The footprint's red channel is the running maximum; see
                // StampFootprint for why the shape lives in a colour channel.
                byte ceiling;
                if (window is null)
                {
                    ceiling = direct
                        ? cap[cRow + x * 4]
                        : space.CeilingAt(cap, capRow, capW, capH, x, y);
                }
                else if (direct)
                {
                    ceiling = window[((y - win.Top) * win.Width) + (x - win.Left)];
                }
                else
                {
                    int xa = colA![x - band.Left], xb = colB![x - band.Left];
                    var tx = colT![x - band.Left];
                    double c00 = window[rowA + xa], c10 = window[rowA + xb];
                    double c01 = window[rowB + xa], c11 = window[rowB + xb];
                    var top = c00 + ((c10 - c00) * tx);
                    var bottom = c01 + ((c11 - c01) * tx);
                    ceiling = (byte)Math.Clamp(top + ((bottom - top) * ty) + 0.5, 0, 255);
                }
                if (alpha > ceiling)
                {
                    var scale = ceiling / (float)alpha;
                    ink[i] = (byte)(ink[i] * scale);
                    ink[i + 1] = (byte)(ink[i + 1] * scale);
                    ink[i + 2] = (byte)(ink[i + 2] * scale);
                    ink[i + 3] = ceiling;
                    alpha = ceiling;
                }

                // The wet edge: pigment carried to where the wash stops. The
                // middle of the mark is thinned, its rim is denser and a little
                // darker - more paint there and less behind it, which is what a
                // drying wash does and what makes one read as water rather
                // than as a soft brush (Q244). It was a darkening of the colour
                // alone, on the argument that the paint only moved; on a pale
                // wash that could not be seen at all.
                if (rimWindow is null || alpha == 0) continue;
                byte edge;
                if (direct)
                {
                    edge = rimWindow[((y - win.Top) * win.Width) + (x - win.Left)];
                }
                else
                {
                    int xa = colA![x - band.Left], xb = colB![x - band.Left];
                    var tx = colT![x - band.Left];
                    double c00 = rimWindow[rowA + xa], c10 = rimWindow[rowA + xb];
                    double c01 = rimWindow[rowB + xa], c11 = rimWindow[rowB + xb];
                    var top = c00 + ((c10 - c00) * tx);
                    var bottom = c01 + ((c11 - c01) * tx);
                    edge = (byte)Math.Clamp(top + ((bottom - top) * ty) + 0.5, 0, 255);
                }
                var e = edge / 255f;
                var inside = 1f - (RimThinsTheMiddle * rim.Strength);
                var atRim = 1f + (RimGathersAtTheEdge * rim.Strength);
                var pooled = MathF.Min(255f, alpha * (inside + ((atRim - inside) * e)));
                var gain = (pooled / alpha) * (1f - (RimDarkens * rim.Strength * e));
                // Premultiplied: a colour channel can never pass the alpha.
                ink[i] = (byte)MathF.Min(pooled, (ink[i] * gain) + 0.5f);
                ink[i + 1] = (byte)MathF.Min(pooled, (ink[i + 1] * gain) + 0.5f);
                ink[i + 2] = (byte)MathF.Min(pooled, (ink[i + 2] * gain) + 0.5f);
                ink[i + 3] = (byte)(pooled + 0.5f);
            }
        }
        }
        finally
        {
            // Rented, because this runs per pointer event and a window of a
            // large brush is hundreds of kilobytes - the large-object heap, per
            // event, which is the expensive kind of garbage.
            // A shared window is its builder's to return, once every strip is done.
            if (shared is null && window is not null) System.Buffers.ArrayPool<byte>.Shared.Return(window);
            if (shared is null && rimWindow is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rimWindow);
            if (colA is not null) ints.Return(colA);
            if (colB is not null) ints.Return(colB);
            if (colT is not null) doubles.Return(colT);
        }
    }

    /// <summary>
    /// The ceiling of a swept mark over one window of the footprint buffer:
    /// per cell, the greater of the shape maximum (red) and the falloff
    /// applied to the cell's distance inside the edge of the stroke's support
    /// (green), over the falloff width (blue). B349.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Never below the shape maximum, by construction twice over.</b> The
    /// distance term is provably at least the shape maximum (the nearest dab's
    /// whole disc lies inside the union), and it is then taken as a
    /// <c>max</c> with the red channel anyway, so a pressure ramp or a
    /// rasterised edge can only ever relax the ceiling relative to what it
    /// was — never tighten it. A lone dab and the cross-profile of a straight
    /// stroke therefore read exactly as they did (Q157's guard), and the
    /// interior of a sweep reads flat.
    /// </para>
    /// <para>
    /// <b>The distance is biased a pixel low on purpose.</b> The support is a
    /// rasterised mask, so its edge is known to half a pixel; taking a pixel
    /// off the measured distance means the term can only undershoot the true
    /// ceiling near an edge, where the red channel then wins, and can never
    /// overshoot it. Deep inside, where the term is what flattens the ridge,
    /// a pixel off a distance already past the falloff width changes nothing.
    /// </para>
    /// <para>
    /// <b>Bounded work.</b> Exact Euclidean distances by Felzenszwalb and
    /// Huttenlocher's two separable passes, <c>O(cells)</c> with no allocation
    /// beyond pooled lines, and a window the caller has already clipped to the
    /// band plus its reach. A window past <see cref="CoarseEdtAbove"/> cells
    /// is measured on a coarser grid — a distance field is smooth wherever it
    /// is not already saturated — with the bias widened to the coarse step, so
    /// a commit across a large canvas costs a few milliseconds rather than a
    /// hitch on pen-up. Deterministic throughout (invariant 2): a pure function
    /// of the mask, the same cells for the same dabs.
    /// </para>
    /// </remarks>
    internal static byte[] SweptCeilingOver(ReadOnlySpan<byte> cap, int capRow, SKRectI win, int reachPx) =>
        SweptCeilingOver(cap, capRow, win, reachPx, 0f, out _);

    /// <summary>
    /// The same, and with it the wet edge's rim: for each pixel inside the
    /// mark, how strongly it counts as edge — full at the edge, none a rim's
    /// width in. Null when no rim was asked for or the window is too small to
    /// measure one in.
    /// </summary>
    /// <remarks>
    /// Measured from a quarter of the way up the brush's own falloff rather
    /// than from the outermost pixel a dab can reach, because that is where the
    /// eye puts the edge of a soft mark: the pass this replaces found its edge
    /// by saturating the mark's alpha fourfold, which is the same line.
    /// </remarks>
    /// <param name="pooled">
    /// Rent the two arrays instead of allocating them: they are then at least
    /// the window's size rather than exactly it, and the caller returns them.
    /// </param>
    internal static byte[] SweptCeilingOver(
        ReadOnlySpan<byte> cap, int capRow, SKRectI win, int reachPx, float rimWidth, out byte[]? rim,
        bool pooled = false)
    {
        rim = null;
        int w = win.Width, h = win.Height;
        var bytes = System.Buffers.ArrayPool<byte>.Shared;
        var ceiling = pooled ? bytes.Rent(w * h) : new byte[w * h];

        // The coarse step: 1 for anything a live band produces, larger only
        // for a whole-canvas commit window.
        var step = 1;
        // Always the exact transform. It used to coarsen itself on a window
        // over CoarseEdtAbove cells, which made the answer depend on how big a
        // band it was asked about; the cap works through bounded chunks now
        // (CapChunk), so the window is bounded and a band reads the same
        // ceiling a whole mark does.

        // A step past a quarter of the reach would put the coarse bias past
        // the brush's own falloff, and the term would never bind. That is a
        // small brush swept across a very large canvas, where the ridge is a
        // few percent over a few pixels and cannot be seen; the shape maximum
        // alone is the honest answer there, and it is free.
        if (step * 4 > Math.Max(1, reachPx))
        {
            for (var y = 0; y < h; y++)
            {
                var row = (win.Top + y) * capRow;
                for (var x = 0; x < w; x++) ceiling[(y * w) + x] = cap[row + ((win.Left + x) * 4)];
            }
            return ceiling;
        }

        int cw = (w + step - 1) / step, ch = (h + step - 1) / step;

        // The grid carries a one-cell ring of "outside" around the window.
        // What lies beyond the window is unknown, and unknown has to read as
        // near rather than far: a caller that hands over a crop without its
        // reach then gets the shape maximum near the crop's edge instead of a
        // ceiling raised to the core by an edge it could not see. With the
        // reach the ring sits past the falloff width and changes nothing.
        int gw = cw + 2, gh = ch + 2;
        var pool = System.Buffers.ArrayPool<float>.Shared;
        var f = pool.Rent(gw * gh);
        try
        {
            const float Inf = 1e12f;
            Array.Fill(f, 0f, 0, gw * gh);
            for (var cy = 0; cy < ch; cy++)
            {
                var sy = Math.Min(h - 1, (cy * step) + (step / 2));
                var row = (win.Top + sy) * capRow;
                for (var cx = 0; cx < cw; cx++)
                {
                    var sx = Math.Min(w - 1, (cx * step) + (step / 2));
                    var inside = cap[row + ((win.Left + sx) * 4) + 1] >= 128;
                    f[((cy + 1) * gw) + cx + 1] = inside ? Inf : 0f;
                }
            }

            ExactSquaredDistances(f, gw, gh);

            // A pixel off for the rasterised edge, and the whole coarse step
            // on top when the field was measured coarsely.
            var bias = step == 1 ? 1f : step * 1.5f;
            if (rimWidth > 0f)
            {
                rim = pooled ? bytes.Rent(w * h) : new byte[w * h];
                // Only cells inside the support are written below.
                if (pooled) Array.Clear(rim, 0, w * h);
            }
            for (var y = 0; y < h; y++)
            {
                var row = (win.Top + y) * capRow;
                var cy = Math.Min(ch - 1, y / step) + 1;
                for (var x = 0; x < w; x++)
                {
                    var o = row + ((win.Left + x) * 4);
                    var red = cap[o];
                    var width = cap[o + 2];
                    var term = 0;
                    if (width > 0 || rim is not null)
                    {
                        var d2 = f[(cy * gw) + Math.Min(cw - 1, x / step) + 1];
                        if (d2 > 0f)
                        {
                            var d = (MathF.Sqrt(d2) * step) - bias;
                            if (width > 0 && d > 0f) term = (int)MathF.Min(255f, (255f * d) / width);
                            if (rim is not null)
                            {
                                var t = Math.Clamp((MathF.Max(d, 0f) - (0.25f * width)) / rimWidth, 0f, 1f);
                                var eased = t * t * (3f - (2f * t));
                                rim[(y * w) + x] = (byte)(((1f - eased) * 255f) + 0.5f);
                            }
                        }
                    }
                    ceiling[(y * w) + x] = (byte)Math.Max(red, term);
                }
            }
        }
        finally
        {
            pool.Return(f);
        }
        return ceiling;
    }

    /// <summary>Cells above which the swept ceiling measures its distances on a coarser grid.</summary>
    internal const long CoarseEdtAbove = 400_000;

    /// <summary>
    /// In place: <paramref name="f"/> holds 0 for outside cells and a large
    /// value for inside ones, and comes back holding each cell's squared
    /// Euclidean distance to the nearest outside cell.
    /// </summary>
    private static void ExactSquaredDistances(float[] f, int w, int h)
    {
        var n = Math.Max(w, h);
        var pool = System.Buffers.ArrayPool<float>.Shared;
        var t = pool.Rent(w * h);
        var outp = pool.Rent(n);
        var z = pool.Rent(n + 1);
        var vPool = System.Buffers.ArrayPool<int>.Shared;
        var v = vPool.Rent(n);
        try
        {
            // Columns first, on a transposed copy, so each one-dimensional pass
            // reads and writes a contiguous run — a strided column walk over a
            // window this size is mostly cache misses.
            for (var y = 0; y < h; y++)
            {
                var row = y * w;
                for (var x = 0; x < w; x++) t[(x * h) + y] = f[row + x];
            }
            // Every column, then every row, is its own one-dimensional problem,
            // so a large grid is worked through side by side: the same sums in
            // the same order within each line, and so the same floats. This is
            // the dearest single thing a pointer event does on a broad brush
            // with a ceiling at the document's scale - 170,000 cells and 3 ms
            // an event on a 300 px wash, one thread.
            if ((long)w * h >= ParallelEdtAbove)
            {
                Lines(t, w, h);
                for (var x = 0; x < w; x++)
                {
                    var col = x * h;
                    for (var y = 0; y < h; y++) f[(y * w) + x] = t[col + y];
                }
                Lines(f, h, w);
                return;
            }

            for (var x = 0; x < w; x++)
            {
                var col = x * h;
                LowerEnvelope(t.AsSpan(col, h), h, outp, v, z);
                outp.AsSpan(0, h).CopyTo(t.AsSpan(col, h));
            }
            for (var x = 0; x < w; x++)
            {
                var col = x * h;
                for (var y = 0; y < h; y++) f[(y * w) + x] = t[col + y];
            }
            for (var y = 0; y < h; y++)
            {
                var row = y * w;
                LowerEnvelope(f.AsSpan(row, w), w, outp, v, z);
                outp.AsSpan(0, w).CopyTo(f.AsSpan(row, w));
            }
        }
        finally
        {
            pool.Return(t);
            pool.Return(outp);
            pool.Return(z);
            vPool.Return(v);
        }
    }

    /// <summary>Cells above which the distance transform's lines are worked through in parallel.</summary>
    private const long ParallelEdtAbove = 40_000;

    /// <summary>
    /// The one-dimensional pass over <paramref name="count"/> lines of
    /// <paramref name="length"/> cells laid end to end in <paramref name="data"/>,
    /// in parallel. Each worker has its own scratch; lines do not overlap.
    /// </summary>
    private static void Lines(float[] data, int count, int length)
    {
        var workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        Parallel.For(
            0, count, new ParallelOptions { MaxDegreeOfParallelism = workers },
            () => (Out: new float[length], V: new int[length], Z: new float[length + 1]),
            (line, _, scratch) =>
            {
                var at = line * length;
                LowerEnvelope(data.AsSpan(at, length), length, scratch.Out, scratch.V, scratch.Z);
                scratch.Out.AsSpan(0, length).CopyTo(data.AsSpan(at, length));
                return scratch;
            },
            _ => { });
    }

    /// <summary>Felzenszwalb and Huttenlocher's one-dimensional squared-distance pass.</summary>
    private static void LowerEnvelope(ReadOnlySpan<float> f, int n, float[] d, int[] v, float[] z)
    {
        var k = 0;
        v[0] = 0;
        z[0] = float.NegativeInfinity;
        z[1] = float.PositiveInfinity;
        for (var q = 1; q < n; q++)
        {
            float s;
            while (true)
            {
                var p = v[k];
                s = ((f[q] + (q * (float)q)) - (f[p] + (p * (float)p))) / ((2f * q) - (2f * p));
                if (s <= z[k]) { k--; continue; }
                break;
            }
            k++;
            v[k] = q;
            z[k] = s;
            z[k + 1] = float.PositiveInfinity;
        }
        k = 0;
        for (var q = 0; q < n; q++)
        {
            while (z[k + 1] < q) k++;
            var p = v[k];
            d[q] = ((q - p) * (float)(q - p)) + f[p];
        }
    }

    internal static void CapToFootprint(
        SKSurface scratch, SKSurface footprint, SKImageInfo local, int reachPx = 0)
    {
        footprint.Canvas.Flush();
        using var capPix = footprint.PeekPixels();
        if (capPix is not null) CapToFootprint(scratch, capPix, local, FootprintSpace.Document, reachPx);
    }

    /// <summary>
    /// The same, against a footprint the caller already holds as pixels.
    /// </summary>
    /// <remarks>
    /// <b>B293.</b> The live path accumulates the footprint once across the
    /// stroke rather than rebuilding it per pass, so what it has to offer is a
    /// crop of its own buffer, not a surface made here. Taking a pixmap means
    /// that crop is read where it lies: a rect-sized copy to hand it over would
    /// give back a slice of what removing the rebuild just saved.
    /// </remarks>
    internal static void CapToFootprint(SKSurface scratch, SKPixmap capPix, SKImageInfo local) =>
        CapToFootprint(scratch, capPix, local, FootprintSpace.Document);

    /// <inheritdoc cref="CapToFootprint(SKSurface, SKPixmap, SKImageInfo)"/>
    internal static void CapToFootprint(
        SKSurface scratch, SKPixmap capPix, SKImageInfo local, FootprintSpace space, int reachPx = 0,
        Rim rim = default)
    {
        scratch.Canvas.Flush();

        using var markPix = scratch.PeekPixels();
        if (markPix is null) return;

        // Both surfaces are made together by every caller, so this never fires —
        // and a span loop is the wrong place to find that out. A footprint one
        // row short would read off the end of its buffer rather than fail.
        // A scaled footprint is asked for the extent it has to cover rather
        // than for the mark's size, which it is smaller than on purpose.
        var needW = (int)Math.Ceiling((local.Width * space.Scale) + space.OffsetX);
        var needH = (int)Math.Ceiling((local.Height * space.Scale) + space.OffsetY);
        if (capPix.Width < needW || capPix.Height < needH
            || markPix.Width < local.Width || markPix.Height < local.Height)
        {
            return;
        }

        CapCore(
            markPix.GetPixelSpan<byte>(), markPix.RowBytes,
            new SKRectI(0, 0, local.Width, local.Height),
            capPix.GetPixelSpan<byte>(), capPix.RowBytes, capPix.Width, capPix.Height,
            space, reachPx, rim);
    }

    /// <summary>
    /// The whole mark as one path, so Skia computes coverage once for the
    /// union instead of once per dab. See <see cref="DrawsAsOneSilhouette"/>
    /// for why, and for what disqualifies a brush from taking this route.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Winding fill is what makes overlapping circles a union.</b> Every
    /// contour <c>AddCircle</c> adds runs the same direction, so the winding
    /// number is non-zero across the whole silhouette and Skia antialiases its
    /// outline — the shared interior edges never become edges.
    /// </para>
    /// <para>
    /// The radius is still per dab, so pressure still thins and fattens the
    /// mark. It is only the <em>coverage</em> that is computed once.
    /// </para>
    /// </remarks>
    private static void StampSilhouette(
        SKCanvas canvas, Stroke stroke, IReadOnlyList<Dab> dabs, int from, int to)
    {
        var brush = stroke.Brush;
        to = Math.Min(to, dabs.Count);
        from = Math.Max(0, from);
        if (to <= 0) return;

        // Constant by construction: DrawsAsOneSilhouette excludes every
        // dynamic that could vary it, so any dab's pressure answers for all.
        var alpha = DabAlpha(brush, 1);
        if (alpha <= 0) return;

        // Where this range is allowed to put pixels: everything its own dabs can
        // reach. Computed for EVERY range, including one starting at zero —
        // `from == 0` is the live preview's ordinary case as well as the commit's
        // (see MainViewModel.StampLiveDabs), so there is no branch here that can
        // assume a fresh surface.
        if (RangeReach(dabs, from, to, brush) is not { } band) return;

        // <b>Coverage is accumulated as a running MAXIMUM, not unioned as a
        // path.</b> That is B311's fix and B299's, and they were one defect.
        //
        // The path version broke because its run simplifier tested the wrong
        // point: it closed a run when `pending` — the dab immediately before the
        // current one — strayed 0.05 px from the chord, and on a smooth curve
        // the last dab hugs the chord however far the middle of the run has
        // bulged away. Runs grew long, capsules cut corners, and the mark landed
        // 6–21 px from its own dabs on an arc of 3,800 px radius. A tolerance
        // checked at the wrong point reads as tight and is not.
        //
        // Max has no run, no chord and no anchor: coverage at a pixel is the
        // largest any one dab puts there, so the answer is a property of each
        // dab alone. It is also order-independent and idempotent, which is what
        // lets a live stroke stamp only what is new — a cached prefix plus a
        // fresh tail is exactly the whole (B299).
        //
        // The whole dab list, still, and for one of the two old reasons: the
        // band can hold coverage from dabs outside [from, to) where a stroke
        // crosses itself. `to` bounds where pixels may land, never what is
        // measured.
        // <b>A layer, not a bitmap of my own, and invariant 7 is why.</b> The
        // first draft rasterised the footprint into an SKBitmap sized from the
        // band — which is in stroke coordinates — and drew that image back. That
        // renders the mark at document resolution and then scales it, so a 2x
        // output scale resolved no more detail than a 1x one and
        // OutputScaleTests failed exactly as it was written to. A layer inherits
        // the canvas's transform and device resolution, so the dabs rasterise at
        // whatever scale the surface is really at and the geometry is never
        // touched.
        //
        // Cleared to opaque black because that is the whole trick, and
        // StampFootprint records why: Skia has no blend mode that maxes alpha —
        // every separable mode composites it the Porter-Duff way, so Lighten on
        // an alpha gradient gives 1-(1-a)(1-b), the very saturation this exists
        // to undo. With both alphas at 1, Lighten is exactly max per colour
        // channel. The black backdrop costs nothing on the way out: coverage
        // zero becomes alpha zero through the colour filter below.
        using var paint = new SKPaint
        {
            BlendMode = SKBlendMode.Src,
            ColorFilter = InkFrom(StrokeColor(stroke), alpha),
        };

        // Replace rather than composite, exactly as the path version did and for
        // the same reason: any pixel in this band belongs to this stroke, and a
        // draw that composited would rebuild the rim saturation. Src is also
        // what makes the draw idempotent, so a band may be redrawn per event.
        //
        // Safe because a dab canvas is always private: StampPaint and
        // StampPaintDraft each stamp into their own scratch and composite the
        // result, and the live preview's scratch holds one stroke.
        canvas.Save();
        canvas.ClipRect(band, SKClipOperation.Intersect, antialias: false);
        // <b>The ramp is half a DEVICE pixel, expressed in stroke units.</b>
        // Invariant 7 again, and the second way to get it wrong: a ramp fixed at
        // half a stroke unit is half a pixel at 1x and two pixels at 4x, so the
        // edge stays proportionally as soft however far the surface is scaled
        // and a higher output scale resolves no more detail. Read from the
        // canvas rather than passed in, because this is the only place that
        // needs it and the transform is the authority on what a pixel is worth.
        // At scale 1 it is 0.5 and the arithmetic is unchanged, which is why the
        // hard-aa fingerprint does not move again for this.
        canvas.SaveLayer(paint);
        canvas.Clear(SKColors.Black);
        AccumulateCoverage(canvas, brush, dabs, 0, dabs.Count);
        canvas.Restore();
        canvas.Restore();
    }

    /// <summary>
    /// Max one range of dabs' coverage into an <b>opaque</b> canvas (B299).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The caller owns the surface, and that is what makes a live stroke
    /// incremental.</b> Max is order-independent and idempotent, so a dab
    /// accumulated once never has to be looked at again: the live path keeps one
    /// coverage buffer for the stroke and hands this only the dabs that are new,
    /// where the commit hands it the lot. Both reach the same pixels, which is
    /// the property a path union could not offer - its outline is not a prefix
    /// of itself.
    /// </para>
    /// <para>
    /// <b>The canvas must be opaque and cleared to black.</b> Skia has no blend
    /// mode that maxes alpha - every separable mode composites it the
    /// Porter-Duff way, so <c>Lighten</c> on an alpha gradient gives
    /// 1-(1-a)(1-b), the saturation this exists to undo. With both alphas at 1,
    /// <c>Lighten</c> is exactly <c>max</c> per colour channel, and black is
    /// coverage zero.
    /// </para>
    /// <para>
    /// <b>One shader for a run of equal radii, and the canvas moved under it.</b>
    /// A gradient built per dab is correct and ruinous: it took a 12,050-dab
    /// mark from 12.46 ms to 59.80 ms, because
    /// <see cref="SKShader.CreateRadialGradient"/> is not a thing to do twelve
    /// thousand times. Centred on the origin it depends only on the radius, and
    /// <see cref="DrawsAsOneSilhouette"/> already forbids every dynamic that
    /// could vary that except pressure on size - so a constant-pressure stroke
    /// builds exactly one.
    /// </para>
    /// <para>
    /// <b>Each dab is drawn aliased and oversized.</b> An antialiased edge
    /// arrives as source <em>alpha</em>, and alpha composites Porter-Duff
    /// however the colour channels blend, so an antialiased circle would put the
    /// saturation straight back. Drawing a ramp's width past the rim, with the
    /// gradient already at black there, means every touched pixel carries source
    /// alpha 1 and the ring beyond the mark contributes max(0, dst) = dst.
    /// </para>
    /// <para>
    /// <b>The ramp is half a DEVICE pixel</b>, read from the canvas rather than
    /// passed in. Invariant 7: a ramp fixed in stroke units is half a pixel at
    /// 1x and two at 4x, so the edge would stay proportionally as soft however
    /// far the surface is scaled and a higher output scale would resolve no more
    /// detail - which <c>OutputScaleTests</c> caught.
    /// </para>
    /// </remarks>
    public static void AccumulateCoverage(
        SKCanvas coverage, BrushSettings brush, IReadOnlyList<Dab> dabs, int from, int to)
    {
        to = Math.Min(to, dabs.Count);
        from = Math.Max(0, from);
        if (from >= to) return;
        System.Threading.Interlocked.Add(ref _dabsStamped, to - from);

        var m = coverage.TotalMatrix;
        var deviceScale = (float)Math.Sqrt(m.ScaleX * m.ScaleX + m.SkewY * m.SkewY);
        var ramp = deviceScale > 0.0001f ? 0.5f / deviceScale : 0.5f;

        using var paint = new SKPaint { IsAntialias = false, BlendMode = SKBlendMode.Lighten };
        var builtFor = float.NaN;
        var outer = 0f;
        for (var i = from; i < to; i++)
        {
            var radius = (float)RadiusAt(brush, dabs[i].Pressure);
            if (radius <= 0) continue;

            // Snapped to a sixty-fourth of a pixel, far below what the
            // rasteriser can show, so a pressure ramp rebuilds the shader a
            // handful of times down a stroke rather than once a dab — and
            // snapped rather than compared with the last radius built, because
            // that made a dab's drawn radius depend on where the call began.
            // The live path calls this once per pointer event and the replay
            // once per stroke; "within a hundredth of whatever was built last"
            // gave the two different radii for the same dab, a level or three
            // on most pixels of a fine ink line.
            radius = MathF.Max(MathF.Round(radius * 64f) / 64f, 1f / 64f);
            if (radius != builtFor)
            {
                paint.Shader?.Dispose();
                outer = radius + 2f * ramp;
                paint.Shader = SKShader.CreateRadialGradient(
                    SKPoint.Empty,
                    outer,
                    [SKColors.White, SKColors.White, SKColors.Black, SKColors.Black],
                    [0f, Math.Max(0f, (radius - ramp) / outer), (radius + ramp) / outer, 1f],
                    SKShaderTileMode.Clamp);
                builtFor = radius;
            }

            coverage.Save();
            coverage.Translate(dabs[i].Pos.X, dabs[i].Pos.Y);
            coverage.DrawCircle(0, 0, outer, paint);
            coverage.Restore();
        }

        paint.Shader?.Dispose();
        paint.Shader = null;
    }

    /// <summary>
    /// Read accumulated coverage back out as this stroke's ink, over one band.
    /// </summary>
    /// <remarks>
    /// <b>Src, not SrcOver</b>, for the reason the whole mechanism exists: any
    /// pixel in the band belongs to this stroke, and compositing would rebuild
    /// the rim saturation. Replacing also makes the draw idempotent, which is
    /// what lets the live path redraw a band on every event.
    /// </remarks>
    public static void CoverageToInk(
        SKCanvas target, SKBitmap coverage, Stroke stroke, SKRectI band)
    {
        if (band.Width <= 0 || band.Height <= 0) return;
        var alpha = DabAlpha(stroke.Brush, 1);
        if (alpha <= 0) return;

        // The subset FIRST, and only then wrapped. SKImage.FromBitmap on the
        // whole buffer sets up a 33 MB image at 4K to read back a region a few
        // hundred pixels across, every pointer event - the same trap
        // PostProcessDabs and the live tail backup both record, and measured
        // here as 5.94 ms an event against 0.36 ms once the subset is taken.
        // Clamped to the buffer, not trusted to be inside it. ExtractSubset
        // answers false for a rect that overhangs by a pixel, and an early
        // return there is a band that silently never reaches the scratch - the
        // mark then stops wherever the stroke first ran off the document.
        band = SKRectI.Intersect(band, new SKRectI(0, 0, coverage.Width, coverage.Height));
        if (band.Width <= 0 || band.Height <= 0) return;

        using var region = new SKBitmap();
        if (!coverage.ExtractSubset(region, band)) return;
        using var pixels = region.PeekPixels();
        using var image = pixels is null ? null : SKImage.FromPixels(pixels);
        if (image is null) return;

        using var paint = new SKPaint
        {
            BlendMode = SKBlendMode.Src,
            ColorFilter = InkFrom(StrokeColor(stroke), alpha),
        };
        var rect = SKRect.Create(band.Left, band.Top, band.Width, band.Height);
        target.Save();
        target.ClipRect(rect, SKClipOperation.Intersect, antialias: false);
        target.DrawImage(image, rect, paint);
        target.Restore();
    }

    /// <summary>
    /// Read a footprint's coverage out of its red channel and back into ink:
    /// the stroke's colour everywhere, alpha scaled by the coverage.
    /// </summary>
    /// <remarks>
    /// A colour matrix rather than a pixel loop, so the whole band is one draw.
    /// Skia's matrices act on <em>unpremultiplied</em> colour, and the footprint
    /// is opaque, so the red channel arrives untouched and the alpha row is the
    /// only one reading it.
    /// </remarks>
    private static SKColorFilter InkFrom(SKColor color, double alpha) =>
        SKColorFilter.CreateColorMatrix([
            0, 0, 0, 0, color.Red / 255f,
            0, 0, 0, 0, color.Green / 255f,
            0, 0, 0, 0, color.Blue / 255f,
            (float)alpha, 0, 0, 0, 0,
        ]);

    /// <summary>
    /// Everything dabs <paramref name="from"/>..<paramref name="to"/> can reach,
    /// as a pixel-aligned rectangle. Unclamped — a clip needs no document
    /// bounds, and <see cref="SegmentBounds"/> is the one that does.
    /// </summary>
    private static SKRect? RangeReach(
        IReadOnlyList<Dab> dabs, int from, int to, BrushSettings brush)
    {
        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        for (var i = from; i < to; i++)
        {
            var p = dabs[i].Pos;
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        if (minX > maxX) return null;

        var reach = DabReach(brush);
        return new SKRect(
            MathF.Floor(minX - reach), MathF.Floor(minY - reach),
            MathF.Ceiling(maxX + reach), MathF.Ceiling(maxY + reach));
    }

    /// <summary>Stamp dabs <paramref name="from"/> (inclusive) to <paramref name="to"/> (exclusive).</summary>
    /// <remarks>
    /// <para>
    /// <b>A silhouette brush ignores <paramref name="from"/> when building its
    /// path and honours it only as a clip.</b> The coverage has to come from the
    /// whole mark: a union drawn for part of a stroke and composited over the
    /// union of the part before it saturates their shared side exactly as the
    /// per-dab path does — one nick per range instead of one per dab, which is
    /// better and still wrong.
    /// </para>
    /// <para>
    /// So the range says <em>where to rasterise</em>, not what to draw, and the
    /// band it names is written with <c>Src</c>. That keeps the incremental
    /// contract this method has always had — stamping a stroke a range at a time
    /// lands the same pixels as stamping it once, which is what
    /// <c>IncrementalDabWalkTests</c> and <c>LiveMatchesCommittedTests</c> pin —
    /// without a whole-mark fill on every pointer event.
    /// </para>
    /// </remarks>
    /// <param name="paperOrigin">
    /// Where the canvas's (0,0) sits in document space, for a canvas that is not
    /// itself moved there: the live scratch on grown paper, whose dabs arrive in
    /// surface pixels (B422). The paper a tooth bites is fixed to the document,
    /// so it is laid that far over. Zero for every canvas already in document space.
    /// </param>
    public static void StampDabRange(
        SKCanvas canvas, Stroke stroke, IReadOnlyList<Dab> dabs, int from, int to,
        SKCanvas? footprint = null, bool footprintOnly = false, IReadOnlyList<MixDeposit>? replay = null,
        SKPointI paperOrigin = default)
    {
        // The silhouette is the colour draw; a pass that only records the
        // footprint or the press map walks the dabs like any other brush.
        if (DrawsAsOneSilhouette(stroke.Brush) && !footprintOnly)
        {
            StampSilhouette(canvas, stroke, dabs, from, to);
            return;
        }

        var brush = stroke.Brush;
        var color = StrokeColor(stroke);
        var tip = brush.TipId is null ? null : BrushTipRegistry.Resolve(brush.TipId);
        var tipImage = brush.TipId is null ? null : BrushTipRegistry.ResolveImage(brush.TipId);

        System.Threading.Interlocked.Add(
            ref _dabsStamped, Math.Max(0, Math.Min(to, dabs.Count) - Math.Max(0, from)));
        for (var i = Math.Max(0, from); i < Math.Min(to, dabs.Count); i++)
        {
            var dab = dabs[i];
            // A symmetry copy of a mixing stroke lays the colours the drawn mark
            // deposited, dab for dab, rather than sampling its own ground.
            MixDeposit? mix = replay is not null && i < replay.Count ? replay[i] : null;
            StampDab(
                canvas, dab.Pos, dab.Pressure, brush, color, tip, dab.Heading, tipImage, dab.Load,
                dab.Seed, footprint, footprintOnly, dab.Fidelity, mix, paperOrigin);
        }
    }

    // ---- colour mixing (Q232) ----------------------------------------------------

    /// <summary>What a mixing brush is carrying between dabs.</summary>
    /// <param name="Colour">The pickup, with its alpha: how much there is of it.</param>
    /// <param name="Started">Whether a first dab has sampled yet.</param>
    public readonly record struct MixCarry(SKColor Colour, bool Started);

    /// <summary>
    /// What one dab deposits toward: the colour it is carrying and how far the
    /// brush's own paint is mixed to it. Recorded per dab on the drawn mark so
    /// symmetry copies, and the live path's copies, lay the same colours.
    /// </summary>
    public readonly record struct MixDeposit(SKColor Carried, float Weight);

    /// <summary>
    /// Where a mixing dab reads the ground: the stroke's own scratch so far,
    /// composited over the layer beneath. Both in device pixels; the matrix
    /// takes a document point to the scratch's pixels, and the offset takes a
    /// scratch pixel to the layer's.
    /// </summary>
    public readonly struct MixGround
    {
        public MixGround(SKPixmap? scratch, SKPixmap? beneath, SKPointI beneathOffset, SKMatrix toScratch)
        {
            Scratch = scratch;
            Beneath = beneath;
            BeneathOffset = beneathOffset;
            ToScratch = toScratch;
        }

        public SKPixmap? Scratch { get; }
        /// <summary>The layer beneath, as a view of its pixels: one read route for both surfaces.</summary>
        public SKPixmap? Beneath { get; }
        public SKPointI BeneathOffset { get; }
        public SKMatrix ToScratch { get; }
    }

    /// <summary>
    /// Stamp a range of a mixing brush's dabs: each samples the ground under
    /// it, advances what the brush carries, and lays its paint mixed toward
    /// that. Returns the carry after the last dab, for the caller to checkpoint
    /// — the live path resumes a settled boundary from it exactly as it does
    /// for a smudge (B69/B89).
    /// </summary>
    /// <param name="deposits">
    /// Filled at each dab's index with what it deposited toward, so a symmetry
    /// copy can replay it through <see cref="StampDabRange"/>.
    /// </param>
    public static MixCarry StampMixedDabRange(
        SKCanvas canvas, Stroke stroke, IReadOnlyList<Dab> dabs, int from, int to,
        in MixGround ground, MixCarry carry, List<MixDeposit>? deposits, SKCanvas? footprint = null,
        SKPointI paperOrigin = default)
    {
        var brush = stroke.Brush;
        if (brush.Mixing is not { } mixing)
        {
            StampDabRange(canvas, stroke, dabs, from, to, footprint);
            return carry;
        }

        var color = StrokeColor(stroke);
        var tip = brush.TipId is null ? null : BrushTipRegistry.Resolve(brush.TipId);
        var tipImage = brush.TipId is null ? null : BrushTipRegistry.ResolveImage(brush.TipId);
        var baseAmount = (float)Math.Clamp(mixing.Amount, 0, 1);
        var stretch = (float)Math.Clamp(mixing.Length, 0, 1);
        var reach = (float)Math.Clamp(mixing.Reach, 0, 1);

        for (var i = Math.Max(0, from); i < Math.Min(to, dabs.Count); i++)
        {
            var dab = dabs[i];
            var radius = (float)RadiusAt(brush, dab.Pressure);

            // The walk carries a heading only for a brush that follows its
            // direction; every other brush gets one here from the path, so the
            // ring's leading point leads whatever the tip does.
            var heading = dab.Heading;
            if (double.IsNaN(heading) && i > 0)
            {
                var prev = dabs[i - 1].Pos;
                if (prev.X != dab.Pos.X || prev.Y != dab.Pos.Y)
                {
                    heading = Math.Atan2(dab.Pos.Y - prev.Y, dab.Pos.X - prev.X) * 180.0 / Math.PI;
                }
            }

            // What is under the dab now, before it is laid: the dabs so far
            // over the layer beneath. Flushed so the scratch view is current.
            canvas.Flush();
            var sample = SampleGround(ground, dab.Pos, Math.Max(1f, radius * reach), heading);

            // The pickup: the first dab takes what is under it; later dabs keep
            // what they carried by Length and take the rest from the ground.
            var pickup = carry.Started ? BlendCarried(sample, carry.Colour, stretch) : sample;
            carry = new MixCarry(pickup, true);

            // How far this dab's paint goes toward the pickup: the share that is
            // not its own paint, scaled by how much there is to pick up. On a
            // blank canvas that is nothing, and the dab is exactly its own.
            var weight = (1f - baseAmount) * (pickup.Alpha / 255f);
            var deposit = new MixDeposit(pickup, weight);
            if (deposits is not null)
            {
                while (deposits.Count <= i) deposits.Add(default);
                deposits[i] = deposit;
            }

            StampDab(
                canvas, dab.Pos, dab.Pressure, brush, color, tip, dab.Heading, tipImage, dab.Load,
                dab.Seed, footprint, false, dab.Fidelity, deposit, paperOrigin);
        }
        return carry;
    }

    /// <summary>
    /// The ground under a document point: a five-point average of the scratch
    /// so far, composited over the same average of the layer beneath. The
    /// dulling smudge's sampler, read through two surfaces.
    /// </summary>
    private static SKColor SampleGround(in MixGround ground, SKPoint doc, float spread, double headingDeg)
    {
        var at = ground.ToScratch.MapPoint(doc);
        // The ring is in DEVICE pixels, so its radius takes the matrix's scale:
        // at 2x the same document reach is twice as many pixels, and a ring left
        // in document units would read half as far out and drift toward the
        // stroke's own trail sooner than at 1x — invariant 7 (the adversary).
        var m = ground.ToScratch;
        spread *= MathF.Sqrt(m.ScaleX * m.ScaleX + m.SkewY * m.SkewY);
        // The ring is turned to the stroke: one point straight ahead of the dab,
        // where the ground is still untouched, one behind in the stroke's own
        // trail, one each side. Sampling only around the centre read the
        // previous dab's deposit every time at ordinary spacing, and a yellow
        // stroke across a blue field went yellow within ten dabs — real paint
        // keeps picking up blue at its leading edge. Heading-less (the first
        // dab, or a brush whose walk carries no heading) falls back to the axes.
        var rad = double.IsNaN(headingDeg) ? 0.0 : headingDeg * Math.PI / 180.0;
        var fx = (float)Math.Cos(rad);
        var fy = (float)Math.Sin(rad);
        Span<SKPoint> ring =
        [
            new(0, 0),
            new(fx, fy), new(-fx, -fy),
            new(-fy, fx), new(fy, -fx),
        ];
        var over = ground.Scratch is { } scratch ? Average(scratch, at, spread, ring) : SKColors.Transparent;
        var under = ground.Beneath is { } beneath
            ? Average(beneath, new SKPoint(at.X + ground.BeneathOffset.X, at.Y + ground.BeneathOffset.Y), spread, ring)
            : SKColors.Transparent;
        return OverUnpremul(over, under);
    }

    // A plain loop rather than one with a reader delegate: a delegate is an
    // allocation, and this runs twice per dab (leak-hunter's shape). Both
    // surfaces are read as pixmap views, so one loop serves.
    private static SKColor Average(SKPixmap pixels, SKPoint pos, float spread, ReadOnlySpan<SKPoint> ring)
    {
        int a = 0, r = 0, g = 0, b = 0, n = 0;
        foreach (var offset in ring)
        {
            var x = (int)MathF.Floor(pos.X + offset.X * spread);
            var y = (int)MathF.Floor(pos.Y + offset.Y * spread);
            n++;
            // Off the surface is transparent, and it still counts.
            if (x < 0 || y < 0 || x >= pixels.Width || y >= pixels.Height) continue;
            var c = pixels.GetPixelColor(x, y);
            // Alpha-weighted, so a transparent neighbour dilutes rather than
            // dragging the colour toward black.
            a += c.Alpha;
            r += c.Red * c.Alpha;
            g += c.Green * c.Alpha;
            b += c.Blue * c.Alpha;
        }
        return a == 0 ? SKColors.Transparent : new SKColor((byte)(r / a), (byte)(g / a), (byte)(b / a), (byte)(a / n));
    }

    /// <summary>Source-over of two unpremultiplied colours, alpha included.</summary>
    private static SKColor OverUnpremul(SKColor over, SKColor under)
    {
        var ao = over.Alpha / 255f;
        var au = under.Alpha / 255f;
        var a = ao + au * (1f - ao);
        if (a <= 0f) return SKColors.Transparent;
        byte Ch(byte o, byte u) => (byte)Math.Clamp((o * ao + u * au * (1f - ao)) / a + 0.5f, 0, 255);
        return new SKColor(Ch(over.Red, under.Red), Ch(over.Green, under.Green), Ch(over.Blue, under.Blue),
            (byte)Math.Clamp(a * 255f + 0.5f, 0, 255));
    }

    /// <summary>
    /// What the brush carries into the next dab: the ground now, kept toward
    /// what it carried by <paramref name="stretch"/>. Alpha lerps; colour mixes
    /// as pigment where both have any.
    /// </summary>
    private static SKColor BlendCarried(SKColor ground, SKColor carried, float stretch)
    {
        var alpha = ground.Alpha + (carried.Alpha - ground.Alpha) * stretch;
        if (alpha < 0.5f) return SKColors.Transparent;
        if (ground.Alpha == 0) return carried.WithAlpha((byte)(alpha + 0.5f));
        if (carried.Alpha == 0) return ground.WithAlpha((byte)(alpha + 0.5f));
        // Weighted by how much of each there is, as paint of two quantities mixes.
        var t = carried.Alpha * stretch / (ground.Alpha * (1f - stretch) + carried.Alpha * stretch);
        return MixPaint(ground, carried, t).WithAlpha((byte)(alpha + 0.5f));
    }

    /// <summary>
    /// <paramref name="paint"/> mixed <paramref name="weight"/> of the way toward
    /// <paramref name="carried"/>, as pigment: Kubelka–Munk on K and S, so
    /// yellow into blue goes green where a lerp would go grey. The paint's
    /// alpha is kept; only the colour goes through the model.
    /// </summary>
    private static SKColor MixPaint(SKColor paint, SKColor carried, float weight)
    {
        if (weight <= 0f) return paint;
        // A colour mixed with itself is itself. Said outright because the model's
        // round trip (sRGB to K and S and back) can land a level off, and on a
        // blank canvas every pickup is the stroke's own paint — that case must
        // stay byte-identical to the same brush without mixing. "Itself" is
        // within two levels: the scratch stores premultiplied pixels, and the
        // paint read back off an antialiased edge is the same paint rounded.
        if (Math.Abs(carried.Red - paint.Red) <= 2
            && Math.Abs(carried.Green - paint.Green) <= 2
            && Math.Abs(carried.Blue - paint.Blue) <= 2)
        {
            return paint;
        }
        var mixed = Media.Pigment.Mix(
            Media.Pigment.FromColor(paint, 1.0), Media.Pigment.FromColor(carried, 1.0), weight);
        // The mass tone: a fully hiding layer over anything is its own colour.
        return mixed.Over(SKColors.White, 1.0).WithAlpha(paint.Alpha);
    }

    /// <summary>
    /// Stamp one range of dabs' footprints into a caller-owned buffer (B293).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The live path's half of <see cref="StampFootprintPass"/>: same geometry,
    /// same call, a range instead of the whole stroke. A footprint accumulates
    /// as a maximum, so stamping only the dabs that are new reaches the same
    /// pixels as stamping the lot - which is what lets a pointer event stop
    /// paying for the whole mark.
    /// </para>
    /// <para>
    /// The canvas is passed twice on purpose, exactly as
    /// <c>StampFootprintPass</c> does: <c>footprintOnly</c> suppresses the
    /// colour draw, so the first argument is only there to satisfy the shared
    /// dab walk and never receives a mark.
    /// </para>
    /// </remarks>
    public static void AccumulateFootprint(
        SKCanvas footprint, Stroke stroke, IReadOnlyList<Dab> dabs, int from, int to,
        SKPointI paperOrigin = default) =>
        StampDabRange(footprint, stroke, dabs, from, to, footprint, footprintOnly: true, paperOrigin: paperOrigin);

    /// <summary>
    /// The same, into a buffer smaller than the document by
    /// <paramref name="scale"/> (B189).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Invariant 7's cheap side, not a breach of it.</b> The dab list arrives
    /// already walked, so every position, scatter offset, rotation and jitter
    /// was seeded by <c>Hash01</c> from document coordinates before this is
    /// called. All that changes is the surface the same gradient is rasterised
    /// onto — the footprint is the same shape at a smaller size, never a
    /// re-rolled one.
    /// </para>
    /// <para>
    /// Saved and restored rather than left on the canvas, because the same
    /// canvas takes the tail rollback, which works in the buffer's own pixels
    /// and must not be scaled twice.
    /// </para>
    /// </remarks>
    public static void AccumulateFootprint(
        SKCanvas footprint, Stroke stroke, IReadOnlyList<Dab> dabs, int from, int to, double scale,
        SKPointI paperOrigin = default)
    {
        if (scale >= 1.0)
        {
            AccumulateFootprint(footprint, stroke, dabs, from, to, paperOrigin);
            return;
        }

        var saved = footprint.Save();
        try
        {
            footprint.Scale((float)scale);
            StampDabRange(footprint, stroke, dabs, from, to, footprint, footprintOnly: true, paperOrigin: paperOrigin);
        }
        finally
        {
            footprint.RestoreToCount(saved);
        }
    }

    private static void StampDabs(
        SKCanvas canvas, Stroke stroke, SKCanvas? footprint = null, bool footprintOnly = false) =>
        StampDabRange(canvas, stroke, WalkDabs(stroke), 0, int.MaxValue, footprint, footprintOnly);

    /// <summary>
    /// Lay down only the footprint, for a caller that already holds the dabs —
    /// the live post-process, which is handed the accumulated scratch rather
    /// than re-stamping it (B189's whole point).
    /// </summary>
    /// <remarks>
    /// The same walk and the same geometry as a full stamp, with the colour
    /// draw skipped. Deliberately not a second implementation: the footprint has
    /// to land exactly where the dab did, and the dynamics chain that decides
    /// where that is mutates its own hash seed as it goes.
    /// </remarks>
    private static void StampFootprintPass(SKCanvas footprint, Stroke stroke) =>
        StampDabs(footprint, stroke, footprint, footprintOnly: true);



    /// <summary>Everything a dab can reach beyond its center: radius, scatter offset, soft edge.</summary>
    /// <summary>
    /// How far from the stroke's centreline a dab can put ink. This bounds
    /// every scratch surface and every repaint region, so it must never be
    /// short (clipped ink would change the render) and should not be
    /// generous either — the region's area drives the cost of painting on a
    /// large canvas.
    ///
    /// Worst case: the dab radius (half the size at full pressure), the
    /// scatter offset (up to Scatter × size), and — when a bitmap tip is
    /// rotated — its half-diagonal, which for a tip scaled to fit the dab is
    /// at most √2 × radius. A couple of pixels cover antialiasing.
    /// </summary>
    private static float DabReach(BrushSettings brush)
    {
        var radiusFactor = brush.TipId is null ? 0.5 : 0.75; // 0.5 × √2, rounded up
        return (float)(brush.Size * (radiusFactor + Math.Max(0, brush.Scatter)) + 4) + BleedReach(brush);
    }

    /// <summary>
    /// How far beyond its own disc a dab can change the finished mark, in
    /// document pixels: zero for a brush with no ceiling.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A ceiling and a wet edge are functions of how far a pixel sits inside
    /// the edge of everything the stroke has covered. A dab moves that edge
    /// only within its own disc, but a pixel up to a falloff's width behind the
    /// edge reads it — so the second leg of a U-turn, laid a hair under one
    /// brush width from the first, swallows the first leg's facing edge and
    /// changes pixels its dabs never reach. The live path re-finishes the band
    /// its new dabs can reach, grown by this (it is not part of a dab's own
    /// reach: no ink lands there, so no scratch or commit region needs it);
    /// without it the screen kept a
    /// rim and a soft edge the record did not have, and pen-up wrote them into
    /// the frame (PenUpChangesNothingTests.AStrokeThatMeetsItselfIsStillTheReplay,
    /// found by review: 1,300 pixels and 104 levels on a soft round zigzag).
    /// </para>
    /// <para>
    /// The distance term saturates one falloff width in; the rim is spent a
    /// quarter of a falloff plus its own width in. A cell of the ceiling's
    /// buffer each side for its bilinear read, and a pixel for the rasterised
    /// edge. Where pressure drives hardness the falloff can be the whole
    /// radius, and is taken as that.
    /// </para>
    /// </remarks>
    public static int FinishReachPx(BrushSettings brush)
    {
        if (!NeedsFootprintCap(brush) || NeedsToothCeiling(brush)) return 0;
        var radius = RadiusAt(brush, 1);
        var softest = PressureResponse.IsDriven(brush, BrushDynamic.Hardness)
            ? 1.0
            : 1 - Math.Clamp(brush.Hardness, 0, 1);
        var width = softest * radius;
        var rim = NeedsRim(brush) ? (0.25 * width) + RimWidth(brush) : 0;
        return (int)Math.Ceiling(Math.Max(width, rim) + (2 / CeilingScale(brush))) + 3;
    }

    /// <summary>
    /// How far from a stroke point this brush can put paint — scatter, tip
    /// rotation and medium bleed included. The bound every region-limited
    /// repaint of a finished stroke must respect; half the brush size is the
    /// geometry of the points, not of the mark.
    /// </summary>
    public static float ReachOf(BrushSettings brush) => DabReach(brush);

    /// <summary>
    /// How far past the dabs a simulated medium can carry paint.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This was B27, and the cause was not the fluid model.</b> The wash
    /// bled 20% however wet it was and however long it ran, and the suspicion
    /// was the lattice's capillary entry pressure pinning the front. Measured
    /// directly, the lattice spreads fine — a disc of radius 12 reaches 19 at
    /// water depth 1 and 26 at depth 4. What it could not do was spread past
    /// the region it was given, and that region came from
    /// <see cref="DabReach"/>: the geometry of the <em>stamps</em>, which knows
    /// nothing about fluid. The lattice edge was a wall two pixels outside the
    /// mark, and everything downstream faithfully simulated a wash in a box.
    /// </para>
    /// <para>
    /// So the region has to be told. Scaled by wetness and by how long the
    /// solver runs, because those are exactly what decide how far paint
    /// travels, and capped — a margin is area, area is the cost of painting,
    /// and invariant 6 says painting is bounded work. A generous wash on a big
    /// brush is allowed to be expensive; it is not allowed to be unbounded.
    /// </para>
    /// <para>
    /// Zero without a medium, so a plain brush's region is exactly what it
    /// always was and nothing about ordinary drawing pays for this.
    /// </para>
    /// </remarks>
    private static float BleedReach(BrushSettings brush)
    {
        var medium = brush.Medium;
        if (medium.Kind == MediumKind.None) return 0;

        var wetness = Math.Clamp(medium.Wetness, 0, 1);
        var steps = Math.Clamp(medium.FlowSteps, 0, 32);
        if (wetness <= 0 || steps <= 0) return 0;

        // Roughly a lattice cell a step at full wetness — the CFL bound the
        // transport step already obeys — and never more than the brush is wide.
        var reach = wetness * steps * 0.75;
        return (float)Math.Min(reach, brush.Size);
    }

    /// <summary>The stroke's points inflated by the dab reach, unclamped; null for an empty stroke.</summary>
    /// <param name="symmetry">
    /// Where this copy of the mark lands, for a stroke painted under symmetry —
    /// null for the mark as drawn, which is every ordinary stroke.
    /// </param>
    /// <remarks>
    /// <b>The points are transformed, not the finished rectangle.</b> Mapping an
    /// axis-aligned box through a rotation and re-taking its bounds grows it by
    /// up to √2 in each direction, which is a region an artist pays to repaint
    /// for nothing. A placement is a rigid motion — rotation and reflection, no
    /// scale — so the dab reach is direction-independent and inflating after the
    /// transform is exact rather than merely safe.
    /// </remarks>
    private static SKRectI? RawBounds(Stroke stroke, float margin, SKMatrix? symmetry = null)
    {
        if (stroke.Points.Count == 0) return null;
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var p in stroke.Points)
        {
            var at = symmetry is { } m
                ? m.MapPoint(new SKPoint((float)p.X, (float)p.Y))
                : new SKPoint((float)p.X, (float)p.Y);
            minX = Math.Min(minX, at.X);
            maxX = Math.Max(maxX, at.X);
            minY = Math.Min(minY, at.Y);
            maxY = Math.Max(maxY, at.Y);
        }
        return new SKRectI(
            (int)Math.Floor(minX - margin),
            (int)Math.Floor(minY - margin),
            (int)Math.Ceiling(maxX + margin),
            (int)Math.Ceiling(maxY + margin));
    }

    /// <summary>
    /// The stroke's points inflated by the dab reach, clamped to the document
    /// rectangle; null when the stroke lies entirely off the paper.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Returns DOCUMENT coordinates, and the clamp is to
    /// <c>[Left, Right) × [Top, Bottom)</c> rather than to
    /// <c>(0, 0, W, H)</c>.</b> Clamping to the surface instead is the bug that
    /// would ship green: it discards precisely the half of a stroke sitting in
    /// paper the canvas has just gained, which no comparison of the region the
    /// two documents share can see.
    /// </para>
    /// <para>
    /// Document rather than surface because the callers that consume this rect
    /// seed a repeating field from it — <see cref="ApplyGranulation"/> anchors a
    /// tiled noise shader to it and <see cref="ApplyTexture"/> passes its corner
    /// straight into <c>PaperField.Fill</c>. Handing those a surface rect leaves
    /// the mark where it was and slides the paper underneath it, which is
    /// invariant 2 broken in the one way that looks like nothing.
    /// </para>
    /// </remarks>
    private static SKRectI? SegmentBounds(
        Stroke stroke, SKImageInfo info, float margin, SKPointI origin, SKMatrix? symmetry = null)
    {
        if (RawBounds(stroke, margin, symmetry) is not { } raw) return null;
        var left = Math.Clamp(raw.Left, origin.X, origin.X + info.Width);
        var top = Math.Clamp(raw.Top, origin.Y, origin.Y + info.Height);
        var right = Math.Clamp(raw.Right, origin.X, origin.X + info.Width);
        var bottom = Math.Clamp(raw.Bottom, origin.Y, origin.Y + info.Height);
        if (right <= left || bottom <= top) return null;
        return new SKRectI(left, top, right, bottom);
    }

    /// <summary>
    /// Live-preview paint: the scratch surface covers only the new segment,
    /// wet edge and granulation wait for the commit, and a feathered
    /// selection clips hard. Cost tracks the segment, not the canvas.
    /// </summary>
    /// <summary>
    /// Live-preview building blocks for the whole-stroke scratch model: dabs
    /// accumulate in a stroke-local scratch WITHOUT stroke opacity, and the
    /// scratch is composed over the pristine layer once per event, bounded to
    /// the new segment — identical semantics to the exact render, so what the
    /// artist sees while drawing is what commits.
    /// </summary>
    /// <param name="stroke">
    /// The <b>whole</b> stroke so far, never a tail of it.
    /// </param>
    /// <param name="alreadyStamped">
    /// How many of this stroke's dabs are already in the scratch — the return value of
    /// the previous call.
    /// </param>
    /// <returns>The new total, to hand back next time.</returns>
    /// <remarks>
    /// <b>Taking the whole stroke and a count is the point, not a convenience.</b>
    /// Passing a tail here is what made a live mark differ from its own commit (B45):
    /// the dab walk is a fold with four pieces of carried state, and a tail restarts all
    /// four. The signature no longer lets a caller do that.
    /// </remarks>

    /// <summary>Pixels a live segment can reach (dab size + scatter margin); null when off-canvas.</summary>
    /// <remarks>
    /// <b>Surface coordinates</b>, unlike the <see cref="SegmentBounds"/> it
    /// wraps: every caller uses this to repaint a region of a layer bitmap, and
    /// a bitmap's (0,0) is the document's top-left corner whatever that corner
    /// is called in stroke coordinates.
    /// </remarks>
    /// <param name="symmetry">
    /// Which copy to bound, for a stroke painted under symmetry — from
    /// <see cref="SymmetryCopies"/>. Null, the default, is the mark as drawn,
    /// which is what every caller that predates symmetry wants and gets.
    /// </param>
    public static SKRectI? DraftSegmentBounds(
        Stroke tail, SKImageInfo info, SKPointI origin = default, SKMatrix? symmetry = null) =>
        SegmentBounds(tail, info, DabReach(tail.Brush), origin, symmetry) is { } rect
            ? ToSurface(rect, origin)
            : null;


    /// <summary>
    /// Every pixel the FINAL render of a stroke can touch — the same margin
    /// the exact stamping path uses, widened for blur and for the feather of
    /// its clip region. Callers use it to repaint only what changed.
    /// </summary>
    /// <remarks>
    /// <inheritdoc cref="DraftSegmentBounds" path="/remarks"/>
    /// </remarks>
    public static SKRectI? CommitBounds(Stroke stroke, SKImageInfo info, SKPointI origin = default) =>
        SegmentBounds(stroke, info, CommitMargin(stroke), origin) is { } rect
            ? ToSurface(rect, origin)
            : null;

    /// <summary>
    /// Every pixel a <em>commit</em> can touch: <see cref="CommitBounds"/> for
    /// the authored mark, the same reach under every symmetry and wrap copy
    /// the render draws, and the whole surface for a gradient — which fills
    /// the layer whatever its two points say. What a tile store or a publish
    /// takes after a pen-up.
    /// </summary>
    /// <remarks>
    /// <see cref="CommitBounds"/> is built from the authored points alone and
    /// never knew about <see cref="SymmetryCopies"/>: a mirrored stroke's copy,
    /// a wrapped stroke's far-edge copy and a gradient's fill all landed in the
    /// frame bitmap outside the rectangle the commit said it changed. On screen
    /// that was masked because the live layer had already shown them; in a
    /// tile store, which takes exactly the region it is told, the copies were
    /// missing (found by the adversary on B424, present on main before it).
    /// Mapped from the unclamped reach, not the clamped bounds: a mark that
    /// runs off the left edge has a copy that comes back onto the surface from
    /// beyond the mirror of that edge.
    /// </remarks>
    public static SKRectI? CommitRegion(Stroke stroke, SKImageInfo info, SKPointI origin = default)
    {
        if (stroke.Group is { } group) return StrokeGroupRenderer.Reach(group, info, origin);
        var surface = SKRectI.Create(0, 0, info.Width, info.Height);
        if (stroke.Tool == ToolKind.Gradient) return surface;
        if (ReachBounds(stroke) is not { } reach) return null;

        var union = reach;
        foreach (var copy in SymmetryCopies(stroke))
        {
            if (copy is not { } m) continue;
            var mapped = m.MapRect(SKRect.Create(reach.Left, reach.Top, reach.Width, reach.Height));
            var boxed = new SKRectI(
                (int)Math.Floor(mapped.Left), (int)Math.Floor(mapped.Top),
                (int)Math.Ceiling(mapped.Right), (int)Math.Ceiling(mapped.Bottom));
            union = SKRectI.Union(union, boxed);
        }
        var clamped = SKRectI.Intersect(ToSurface(union, origin), surface);
        return clamped.Width > 0 && clamped.Height > 0 ? clamped : null;
    }

    /// <summary>
    /// The same reach, unclamped — bounds as <em>where the stroke is</em> rather
    /// than <em>what to repaint</em>. <see cref="CommitBounds"/> clamps to the
    /// surface because nothing off the surface needs repainting; the stroke
    /// index and the picker ask a different question, and a stroke lying
    /// entirely outside the document still has to answer it (B134). Null only
    /// for a stroke with no points.
    /// </summary>
    public static SKRectI? ReachBounds(Stroke stroke) =>
        stroke.Group is { } group
            ? StrokeGroupRenderer.ReachBounds(group)
            : RawBounds(stroke, CommitMargin(stroke));

    /// <summary>The margin around a stroke's points that its final render can reach.</summary>
    private static float CommitMargin(Stroke stroke)
    {
        var margin = DabReach(stroke.Brush);
        if (stroke.Brush.Kind == BrushKind.Blur)
        {
            margin += (float)(Math.Max(0.5, stroke.Brush.Size * 0.25) * 4);
        }
        if (stroke.ClipId is not null
            && ClipRegionRegistry.Resolve(stroke.ClipId) is { Feather: > 0 } region)
        {
            margin += (float)(region.Feather * 2);
        }
        return margin;
    }

    /// <summary>
    /// Rebuild one region of the live composite: reset it to the committed
    /// layer, then lay the whole-stroke scratch over it with the stroke's
    /// opacity (eraser = DstOut) and clip — opacity applied once, like the
    /// exact render, so self-crossings don't darken.
    /// </summary>
    public static void ComposeDraftRegion(SKCanvas composite, SKBitmap layerBase, SKBitmap scratch, SKRectI rect, Stroke stroke)
    {
        var region = SKRect.Create(rect.Left, rect.Top, rect.Width, rect.Height);
        composite.Save();
        composite.ClipRect(region);
        using (var reset = new SKPaint { BlendMode = SKBlendMode.Src })
        {
            composite.DrawBitmap(layerBase, region, region, reset);
        }
        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha((byte)Math.Round(Math.Clamp(stroke.Brush.Opacity, 0, 1) * 255)),
            BlendMode = BlendModes.ForStroke(stroke),
        };
        var clip = stroke.ClipId is null ? null : ClipRegionRegistry.Resolve(stroke.ClipId);
        if (clip is not null)
        {
            using var path = PathFromContours(clip.Contours);
            composite.ClipPath(path, antialias: true);
        }
        composite.DrawBitmap(scratch, region, region, paint);
        composite.Restore();
    }

    /// <param name="symmetry">Where this copy lands — see <see cref="StampPaint"/>.</param>
    private static void StampPaintDraft(
        SKCanvas target, Stroke stroke, SKImageInfo info, SKBitmap? targetPixels = null,
        SKPointI origin = default, SKMatrix? symmetry = null)
    {
        var brush = stroke.Brush;
        if (SegmentBounds(stroke, info, DabReach(brush), origin, symmetry) is not { } rect) return;
        // Document rect for the dabs, surface rect for the two bitmaps and the
        // composite — the scratch translate below stays document because that
        // is the space StampDabs draws in.
        var surface = ToSurface(rect, origin);

        var boundsInfo = new SKImageInfo(rect.Width, rect.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var scratch = SKSurface.Create(boundsInfo);
        if (scratch is null) return;
        var canvas = scratch.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-rect.Left, -rect.Top);
        // Innermost, after the translate, for the reason InDocumentSpace gives:
        // StampDabs then still draws at the coordinates the artist drew and
        // every Hash01 seed is the authored one.
        if (symmetry is { } sm) canvas.Concat(sm);
        if (NeedsFootprintCap(brush))
        {
            using var footprint = SKSurface.Create(
                new SKImageInfo(rect.Width, rect.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            if (footprint is not null)
            {
                footprint.Canvas.Clear(SKColors.Black);
                footprint.Canvas.Translate(-rect.Left, -rect.Top);
                if (symmetry is { } fm) footprint.Canvas.Concat(fm);
                StampDabs(canvas, stroke, footprint.Canvas);
                CapToFootprint(scratch, footprint, boundsInfo);
            }
            else
            {
                StampDabs(canvas, stroke);
            }
        }
        else
        {
            StampDabs(canvas, stroke);
        }
        ApplyAlphaLock(canvas, stroke, targetPixels, surface);

        using var snapshot = scratch.Snapshot();
        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha((byte)Math.Round(Math.Clamp(brush.Opacity, 0, 1) * 255)),
            BlendMode = BlendModes.ForStroke(stroke),
        };
        var region = stroke.ClipId is null ? null : ClipRegionRegistry.Resolve(stroke.ClipId);
        if (region is not null)
        {
            target.Save();
            using var path = PathFromContours(region.Contours);
            if (origin.X != 0 || origin.Y != 0)
            {
                path.Transform(SKMatrix.CreateTranslation(-origin.X, -origin.Y));
            }
            target.ClipPath(path, antialias: true);
        }
        target.DrawImage(snapshot, surface.Left, surface.Top, paint);
        if (region is not null) target.Restore();
    }

    /// <summary>How a bitmap tip is resampled. See the note in <see cref="StampDab"/>.</summary>
    private static readonly SKSamplingOptions TipSampling =
        new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private static void StampDab(
        SKCanvas canvas, SKPoint pos, double pressure, BrushSettings brush, SKColor color,
        SKBitmap? tip, double directionDeg = double.NaN, SKImage? tipImage = null,
        double load = 1, SKPoint? seed = null, SKCanvas? footprint = null,
        bool footprintOnly = false, int fidelity = 1, MixDeposit? mix = null,
        SKPointI paperOrigin = default)
    {
        var radius = (float)(RadiusAt(brush, pressure));
        if (radius <= 0) return;

        var alpha = Thinned(DabAlpha(brush, pressure) * load, fidelity);
        if (alpha <= 0) return;

        // Every dynamic below is seeded from the dab's own position, never
        // from an index or a clock. Two consequences that matter here: a
        // re-render is identical, and — because neighbouring frames put dabs
        // in nearly the same places — a sequence does not boil at 12 fps.
        //
        // A POSED stroke's dab hashes from `s` — its bind-pose position —
        // instead, so a pose moves the mark without re-rolling it
        // (docs/DESIGN-bones.md). The scatter block shifts `s` by the same
        // offset it shifts `pos`, because the sites after it have always
        // hashed the SCATTERED position: mirroring the shift is what keeps an
        // unposed dab byte-identical to what it always was, and a posed dab's
        // seed chain anchored entirely in bind space.
        var s = seed ?? pos;
        if (brush.SizeJitter > 0)
        {
            var floor = Math.Clamp(brush.MinimumDiameter, 0, 1);
            var scale = floor + (1 - floor) * (1 - Hash01(s.X, s.Y, 11) * brush.SizeJitter);
            radius = (float)(radius * scale);
            if (radius <= 0) return;
        }

        if (brush.FlowJitter > 0)
        {
            alpha *= 1 - Hash01(s.X, s.Y, 12) * Math.Clamp(brush.FlowJitter, 0, 1);
            if (alpha <= 0) return;
        }

        color = JitterColor(color, s, brush);
        // After the jitter: the brush's own paint, as it varies, is what mixes
        // with what it picked up (Q232).
        if (mix is { Weight: > 0f } m) color = MixPaint(color, m.Carried, m.Weight);

        // Position-seeded scatter keeps re-renders identical. Pressure scales
        // how far it throws, not whether it throws — the direction stays the
        // hash's, so a harder press spreads the same pattern rather than
        // reshuffling it, and the mark does not boil between frames.
        var scatter = brush.Scatter * PressureResponse.Factor(brush, BrushDynamic.Scatter, pressure);
        if (scatter > 0)
        {
            var amount = Hash01(s.X, s.Y, 1) * scatter * brush.Size;
            var angle = Hash01(s.X, s.Y, 2) * Math.PI * 2;
            var (ox, oy) = ((float)(Math.Cos(angle) * amount), (float)(Math.Sin(angle) * amount));
            pos = new SKPoint(pos.X + ox, pos.Y + oy);
            s = new SKPoint(s.X + ox, s.Y + oy);
        }

        var dabColor = color.WithAlpha((byte)Math.Round(alpha * 255));

        // Roundness squashes the dab across its own axis. Combined with a
        // direction-following angle, that is what turns a round tip into a
        // chisel and a custom tip into bristles.
        // Pressure fattens the dab toward circular rather than thinning it:
        // a flat brush pressed down spreads, and a curve that squashed instead
        // would make a hard press narrower than a light one.
        var roundness = RoundnessAt(brush, s, pressure);

        if (tip is not null)
        {
            var rotation = brush.TipRotationDeg;
            if (brush.AngleFollowsDirection && !double.IsNaN(directionDeg)) rotation += directionDeg;
            if (brush.RotationJitter > 0)
            {
                rotation += (Hash01(s.X, s.Y, 3) - 0.5) * 360 * brush.RotationJitter;
            }
            canvas.Save();
            canvas.Translate(pos.X, pos.Y);
            canvas.RotateDegrees((float)rotation);
            var scale = radius * 2 / Math.Max(tip.Width, tip.Height);
            canvas.Scale(scale, (float)(scale * roundness));
            using var tint = SKColorFilter.CreateBlendMode(dabColor, SKBlendMode.SrcIn);
            var paint = DabPaint(ref t_tipPaint, brush.AntiAlias);
            paint.ColorFilter = tint;
            // DrawBitmap with no sampling options is nearest-neighbour, and
            // IsAntialias does not change that — it smooths the edge of the
            // drawn shape, not the resampling of what is inside it. So an
            // imported tip came out blocky enlarged and gritty reduced, which
            // is most of what a 512px .abr tip stamped at 20px ever is.
            //
            // Mipmaps are the half that matters at small brush sizes, and what
            // they fix is ink density rather than aliasing. Linear samples four
            // texels; on a sparse tip — spatter, stipple, a dry-brush scan —
            // minifying 256 to 12 means those four texels are nowhere near a
            // fair sample of the 21x21 region they stand for, and a window that
            // clips one dot reports a quarter of full alpha for it. Measured on
            // a tip with 1.6% coverage, that came out 2.3x too dark: the brush
            // was heavier at small sizes than at large ones, which is the
            // opposite of what the artist asked for. The chain is built once
            // because the image is held by the registry rather than wrapped per
            // dab.
            if (!footprintOnly)
            {
                // A press-only pass records where the tip landed, never its
                // colour: the draw would land in the channel the gate reads.
                if (tipImage is not null)
                {
                    canvas.DrawImage(tipImage, -tip.Width / 2f, -tip.Height / 2f, TipSampling, paint);
                }
                else
                {
                    canvas.DrawBitmap(tip, -tip.Width / 2f, -tip.Height / 2f, paint);
                }
            }
            paint.ColorFilter = null;
            canvas.Restore();
            if (footprint is not null && NeedsToothCeiling(brush))
            {
                // The tip's bounding disc, under the tip's own transform: close
                // enough for a gate whose grain is the paper's, not the tip's.
                StampTooth(footprint, pos, radius, HardnessAt(brush, pressure), (float)rotation, (float)roundness, brush, ToothPress(brush, pressure, load), directionDeg, paperOrigin);
            }
            else if (footprint is not null)
            {
                // A tip's own picture is its edge: the footprint is its bounding
                // disc, hard, so the cap leaves the tip alone and the rim has a
                // support to measure from.
                footprint.Save();
                footprint.Translate(pos.X, pos.Y);
                footprint.RotateDegrees((float)rotation);
                footprint.Scale(1f, (float)roundness);
                StampFootprint(footprint, SKPoint.Empty, radius, 1f, brush.AntiAlias);
                footprint.Restore();
            }
            return;
        }

        var round = DabPaint(ref t_roundPaint, brush.AntiAlias);
        var hardness = HardnessAt(brush, pressure);

        // Only a squashed dab needs the transform. Rotating a circle is a
        // no-op mathematically but not in the rasteriser — pixels shift under
        // the matrix — so taking that path for a round dab would make
        // direction-following visibly change a brush it cannot affect.
        //
        // The transform is required rather than convenient: the gradient
        // shader is built in the space it is painted in, so squashing the
        // circle afterwards would squash its falloff too and the dab would
        // stop matching its own hardness.
        var oriented = roundness < 0.999;

        if (oriented)
        {
            var rotation = brush.TipRotationDeg;
            if (brush.AngleFollowsDirection && !double.IsNaN(directionDeg)) rotation += directionDeg;
            canvas.Save();
            canvas.Translate(pos.X, pos.Y);
            canvas.RotateDegrees((float)rotation);
            canvas.Scale(1f, (float)roundness);
            if (!footprintOnly)
            {
                var shader = SetRoundPaint(round, SKPoint.Empty, radius, hardness, dabColor);
                canvas.DrawCircle(SKPoint.Empty, radius, round);
                ReleaseShader(round, shader);
            }
            canvas.Restore();
            if (footprint is not null)
            {
                if (NeedsToothCeiling(brush))
                {
                    StampTooth(footprint, pos, radius, hardness, (float)rotation, (float)roundness, brush, ToothPress(brush, pressure, load), directionDeg, paperOrigin);
                }
                else
                {
                    footprint.Save();
                    footprint.Translate(pos.X, pos.Y);
                    footprint.RotateDegrees((float)rotation);
                    footprint.Scale(1f, (float)roundness);
                    StampFootprint(footprint, SKPoint.Empty, radius, hardness, brush.AntiAlias);
                    footprint.Restore();
                }
            }
            return;
        }

        if (!footprintOnly)
        {
            var shader = SetRoundPaint(round, pos, radius, hardness, dabColor);
            canvas.DrawCircle(pos, radius, round);
            ReleaseShader(round, shader);
        }
        if (footprint is not null)
        {
            if (NeedsToothCeiling(brush)) StampTooth(footprint, pos, radius, hardness, 0f, 1f, brush, ToothPress(brush, pressure, load), directionDeg, paperOrigin);
            else StampFootprint(footprint, pos, radius, hardness, brush.AntiAlias);
        }
    }

    /// <summary>
    /// The pressure the tooth answers: the pen's, unless the brush's pen-pressure
    /// master is off, in which case it is fully pressed — the same rule
    /// <c>PressureResponse.Factor</c> applies to every other dynamic.
    /// </summary>
    private static double PressFor(BrushSettings brush, double pressure) =>
        brush.PressureEnabled ? pressure : 1.0;

    /// <summary>
    /// How hard the paint is pressed into the sheet at this dab: the pen's
    /// pressure, and for a brush whose paint has body
    /// (<see cref="BrushSettings.TextureFill"/>) also how much paint is left
    /// on it - a brush running dry skims however hard it is pressed, which is
    /// the ragged, canvas-showing end of a real stroke - scaled so that the
    /// brush's fill pressure is full.
    /// </summary>
    private static double ToothPress(BrushSettings brush, double pressure, double load)
    {
        var press = PressFor(brush, pressure);
        if (brush.TextureFill is not { } fill) return press;
        // Not clamped to one: a loaded brush pressed past its fill point has
        // pressure to spare, and that is what keeps its thinner hairs on the
        // surface until the paint runs down.
        return Math.Clamp(press * load / Math.Max(0.05, fill), 0, MaxToothPress);
    }

    /// <summary>The most pressure-to-spare a brush is credited with; past this every hair is down.</summary>
    private const double MaxToothPress = 4;

    /// <summary>
    /// Record this dab's tooth: the paper's keep value at this dab's pressure,
    /// bounded by the dab's own falloff, as a running maximum in the
    /// footprint's red channel. The cap then holds the mark to it, so a light
    /// touch keeps only the paper's peaks and a hard press reaches the valleys
    /// — applied in place as the pen moves, never as a pass.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One Skia draw per dab: the paper tile as a repeating image shader in
    /// document space (the grain is the paper's and must not move with the
    /// dab), run through a 256-entry colour table that is the gate for this
    /// pressure, modulated by the dab's radial falloff, under <c>Lighten</c> on
    /// the opaque footprint — <see cref="StampFootprint"/>'s trick. The table
    /// is <c>smoothstep(t − s, t + s, height)</c> with <c>t = depth · (1 −
    /// gate · press^½)</c>, the same curve the pass had (its reasons are on
    /// <see cref="ToothSoftness"/> and <see cref="ToothPressureGamma"/>),
    /// cached per pressure byte so a stroke builds at most 256 of them.
    /// </para>
    /// <para>
    /// A ceiling rather than a multiplier: where the paper keeps 0.3, the mark
    /// can reach 0.3 of full however many dabs cross it, which is what keeps the
    /// tooth through the dozen dabs that overlap every pixel — the same
    /// saturation that erased the bristle tip's grooves (B437).
    /// </para>
    /// </remarks>
    private static void StampTooth(
        SKCanvas footprint, SKPoint pos, float radius, float hardness, float rotation, float roundness,
        BrushSettings brush, double pressure, double headingDeg = double.NaN, SKPointI paperOrigin = default)
    {
        var tile = ToothTile(brush);
        if (tile is null) return;
        var table = ToothTable(brush, pressure);

        // The dab's transform, so an oriented dab keeps its oval while the
        // paper stays where it is: the image shader's local matrix undoes it.
        var dab = SKMatrix.CreateTranslation(pos.X, pos.Y);
        if (rotation != 0f) dab = dab.PreConcat(SKMatrix.CreateRotationDegrees(rotation));
        if (roundness != 1f) dab = dab.PreConcat(SKMatrix.CreateScale(1f, roundness));
        if (!dab.TryInvert(out var toPaper)) toPaper = SKMatrix.Identity;
        // The tile is in document pixels: a canvas point c bites the paper at
        // c + paperOrigin (B422), which is c itself on a canvas in document space.
        if (paperOrigin.X != 0 || paperOrigin.Y != 0)
        {
            toPaper = toPaper.PreConcat(SKMatrix.CreateTranslation(-paperOrigin.X, -paperOrigin.Y));
        }

        using var paper = SKShader.CreateImage(tile, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, toPaper);
        using var gated = paper.WithColorFilter(table);
        var falloff = TwoStopRadial(SKPoint.Empty, radius, new SKColor(255, 255, 255), new SKColor(0, 0, 0), hardness);
        // A brush with hairs presses each of them into the sheet by its own
        // amount, so the paper is gated hair by hair (HairContact); one
        // without is gated by the one table for this pressure.
        //
        // Each step named and disposed: the two in the middle were temporaries
        // in one expression, and so two native shaders leaked per dab of every
        // bristle brush until a finalizer got to them (leak-hunter).
        var contact = HairContact(brush, pressure);
        // The hairs run with the stroke, not with the tip: the dab is drawn
        // under the tip's own rotation and squash, so the stripes are turned
        // back out of that and into the stroke's heading. Without this a round
        // tip, which is never turned, kept its hairs level whichever way the
        // stroke ran, and a tip with a little rotation jitter shook them from
        // dab to dab - and overlapping dabs laid at different angles fill
        // each other's streaks in (adversary). Until the stroke has a
        // direction - its first dab - they sit as the tip does.
        //
        // Never asked for with nothing to turn: Skia answers an identity
        // local matrix with the shader itself, and disposing that answer
        // destroyed the cached gradient under every later dab - an access
        // violation in the next call, found by the suite the first time a
        // round, level stroke was drawn with hairs.
        var turn = contact is null || double.IsNaN(headingDeg)
            ? SKMatrix.Identity
            : SKMatrix.CreateScale(1f, 1f / Math.Max(0.05f, roundness))
                .PreConcat(SKMatrix.CreateRotationDegrees((float)headingDeg - rotation));
        var made = contact is null || turn.IsIdentity ? null : contact.WithLocalMatrix(turn);
        using var turned = ReferenceEquals(made, contact) ? null : made;
        using var hairPaper = contact is null ? null : paper.WithColorFilter(PaperForHairs);
        using var hairSum = contact is null ? null : SKShader.CreateCompose(hairPaper!, turned ?? contact, SKBlendMode.Plus);
        using var haired = hairSum?.WithColorFilter(HairGate());
        using var tooth = SKShader.CreateCompose(falloff, haired ?? gated, SKBlendMode.Modulate);

        var paint = DabPaint(ref t_toothPaint, brush.AntiAlias);
        paint.BlendMode = SKBlendMode.Lighten;
        paint.Shader = tooth;
        footprint.Save();
        footprint.Concat(dab);
        footprint.DrawCircle(SKPoint.Empty, radius, paint);
        footprint.Restore();
        paint.Shader = null;
        falloff.Dispose();
    }

    /// <summary>Document pixels one hair is wide.</summary>
    private const float HairWidthPx = 3f;

    /// <summary>Never more hairs than this across a brush, whatever its size.</summary>
    private const int MaxHairs = 64;

    /// <summary>
    /// The paper's height and a hair's contact are added in one byte before the
    /// gate reads them, each scaled by this so the sum cannot pass one.
    /// </summary>
    private const float HairSumScale = 2.5f;

    [ThreadStatic] private static SKShader?[]? t_hairShaders;
    [ThreadStatic] private static (double Size, double Drag, double Depth, double Gate, bool Fills) t_hairKey;
    [ThreadStatic] private static SKColorFilter? t_hairGate;

    /// <summary>The paper's height scaled into the lower part of the byte, leaving room for a hair's contact to be added.</summary>
    private static readonly SKColorFilter PaperForHairs = SKColorFilter.CreateColorMatrix(
    [
        1f / HairSumScale, 0, 0, 0, 0,
        0, 1f / HairSumScale, 0, 0, 0,
        0, 0, 1f / HairSumScale, 0, 0,
        0, 0, 0, 1, 0,
    ]);

    /// <summary>
    /// How hard each of the brush's hairs is pressed into the sheet at this
    /// dab, as stripes across the dab, or null for a brush with no hairs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A hair is a contact, not a shade.</b> The first version made each
    /// hair a level - a thin hair let 60% of the paint through - and the mark
    /// came out as a ribbon with faint stripes in it, while the dry end of the
    /// stroke broke up into the weave's own dots. What a brush leaves when it
    /// lifts or empties is streaks: its thin hairs stop reaching the surface
    /// while the thick ones still lay paint. So each hair gets its own share
    /// of the dab's pressure, and the paper is gated by that - where a hair is
    /// barely down the sheet shows through along its whole length, and where
    /// it is down the valleys fill.
    /// </para>
    /// <para>
    /// The hairs are the brush's: a weight per hair hashed from its index
    /// (invariant 2), laid out across the brush at its full size so a dab made
    /// narrower by pressure shows the middle ones and does not shuffle them,
    /// and in the dab's own frame so every dab on a run lays hair seven on the
    /// same pixels. That is what survives the dozen dabs that overlap every
    /// pixel, and what a textured tip cannot do (docs/DESIGN-oil-hairs.md).
    /// </para>
    /// <para>
    /// The value is <c>(1 - threshold) / HairSumScale</c> for the hair, so that
    /// added to the scaled paper height one fixed table (<see cref="HairGate"/>)
    /// is the gate for every hair and every pressure. One gradient per pressure
    /// step, kept per thread, rebuilt when the brush changes.
    /// </para>
    /// </remarks>
    private static SKShader? HairContact(BrushSettings brush, double pressure)
    {
        var drag = Math.Clamp(brush.Bristles ?? 0, 0, 1);
        if (drag <= 0) return null;
        var size = Math.Max(1, brush.Size);
        var depth = Math.Clamp(brush.TextureDepth, 0, 1);
        var gate = Math.Clamp(brush.TexturePressure ?? 0, 0, 1);
        var fills = brush.TextureFill is not null;
        var key = (size, drag, depth, gate, fills);
        if (t_hairShaders is null || t_hairKey != key)
        {
            if (t_hairShaders is not null) foreach (var old in t_hairShaders) old?.Dispose();
            t_hairShaders = new SKShader?[HairPressSteps + 1];
            t_hairKey = key;
        }
        var step = (int)Math.Round(Math.Clamp(pressure, 0, MaxToothPress) / MaxToothPress * HairPressSteps);
        if (t_hairShaders[step] is { } cached) return cached;

        var press = (float)(step * MaxToothPress / HairPressSteps);
        var radius = (float)(size * 0.5);
        var count = Math.Clamp((int)MathF.Round(radius * 2f / HairWidthPx), 4, MaxHairs);
        var colors = new SKColor[count * 2];
        var positions = new float[count * 2];
        for (var i = 0; i < count; i++)
        {
            // An even spread from the thinnest hair to the fullest. Skewed
            // toward full - mostly hairs that are down, a few that lift early -
            // was the first try, and the streaks only showed at the strongest
            // setting; chosen from a sheet (Q246).
            var weight = (float)Hash01(i * 7.31f, 13.7f, 200u);
            var share = 1f - ((float)drag * (1f - weight));
            var down = MathF.Pow(Math.Clamp(press * share, 0f, 1f), ToothPressureGamma);
            var threshold = fills
                ? (float)depth + ((-ToothSoftness - (float)depth) * down)
                : (float)depth * (1f - ((float)gate * down));
            var v = (byte)Math.Clamp((int)MathF.Round((1f - threshold) / HairSumScale * 255f), 0, 255);
            var colour = new SKColor(v, v, v);
            colors[i * 2] = colour;
            colors[(i * 2) + 1] = colour;
            positions[i * 2] = i / (float)count;
            positions[(i * 2) + 1] = (i + 1) / (float)count;
        }
        var shader = SKShader.CreateLinearGradient(
            new SKPoint(0, -radius), new SKPoint(0, radius), colors, positions, SKShaderTileMode.Clamp);
        t_hairShaders[step] = shader;
        return shader;
    }

    /// <summary>How finely a hair brush's pressure is stepped: one cached gradient each.</summary>
    private const int HairPressSteps = 256;

    /// <summary>
    /// The gate for a hair brush: the sum of the scaled paper height and the
    /// hair's contact, turned into what the paper keeps there. The same curve
    /// as <see cref="ToothTable"/>, read off the sum instead of off the height.
    /// </summary>
    private static SKColorFilter HairGate()
    {
        if (t_hairGate is { } made) return made;
        var r = new byte[256];
        var g = new byte[256];
        var b = new byte[256];
        var a = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            // sum = (height + 1 - threshold) / scale, so height - threshold is:
            var over = ((i / 255f) * HairSumScale) - 1f;
            var e = Math.Clamp((over + ToothSoftness) / (2f * ToothSoftness), 0f, 1f);
            var keep = e * e * (3f - (2f * e));
            r[i] = (byte)Math.Round(keep * 255f);
            g[i] = 255;
            b[i] = 0;
            a[i] = 255;
        }
        return t_hairGate = SKColorFilter.CreateTable(a, r, g, b);
    }

    /// <summary>The paper as an image in document pixels, one texel per pixel at the brush's grain size.</summary>
    private static SKImage? ToothTile(BrushSettings brush)
    {
        var imported = TextureRegistry.Resolve(brush.TextureId);
        return imported is not null
            ? ToothTileOf(imported, brush.TextureScale)
            : brush.TextureSurface is { } kind
                ? Media.PaperField.TileImage(kind, brush.TextureScale)
                : null;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(TextureRegistry.Field, int), SKImage> ImportedToothTiles = new();

    /// <summary>
    /// An imported paper as a repeating tile, sampled the way <see cref="FillFromImage"/>
    /// samples it, so the ceiling and the pass agree about where the grain is.
    /// </summary>
    private static SKImage ToothTileOf(TextureRegistry.Field field, double scale)
    {
        var key = (field, (int)Math.Round(Math.Clamp(scale, 1, 128) * 16));
        if (ImportedToothTiles.TryGetValue(key, out var hit)) return hit;
        if (ImportedToothTiles.Count >= 8) ImportedToothTiles.Clear();
        return ImportedToothTiles.GetOrAdd(key, static k =>
        {
            var (f, sk) = k;
            var scale = sk / 16.0;
            var step = 1.0 / Math.Max(0.25, scale / 8.0);
            // One tile period in document pixels: the field's width over the step.
            var period = Math.Max(1, (int)Math.Round(f.Width / step));
            var periodY = Math.Max(1, (int)Math.Round(f.Height / step));
            var bmp = new SKBitmap(new SKImageInfo(period, periodY, SKColorType.Gray8, SKAlphaType.Opaque));
            var px = bmp.GetPixelSpan();
            for (var y = 0; y < periodY; y++)
            {
                var v = (int)Math.Floor(y * step);
                for (var x = 0; x < period; x++)
                {
                    var u = (int)Math.Floor(x * step);
                    px[y * period + x] = (byte)Math.Clamp((int)MathF.Round(f.At(u, v) * 255f), 0, 255);
                }
            }
            var image = SKImage.FromBitmap(bmp);
            bmp.Dispose();
            return image;
        });
    }

    [ThreadStatic] private static SKColorFilter?[]? t_toothTables;
    [ThreadStatic] private static double t_toothTableDepth, t_toothTableGate;

    /// <summary>
    /// The gate for one pressure as a colour table: red is the keep value for
    /// each paper height, green full (the support), blue zero. Cached per
    /// pressure byte and rebuilt when the brush's depth or gate changes.
    /// </summary>
    private static SKColorFilter ToothTable(BrushSettings brush, double pressure)
    {
        var depth = Math.Clamp(brush.TextureDepth, 0, 1);
        var gate = Math.Clamp(brush.TexturePressure ?? 0, 0, 1);
        // A brush that fills is a different curve: keyed apart from any gate.
        var fills = brush.TextureFill is not null;
        if (fills) gate = -1;
        if (t_toothTables is null || t_toothTableDepth != depth || t_toothTableGate != gate)
        {
            if (t_toothTables is not null) foreach (var f in t_toothTables) f?.Dispose();
            t_toothTables = new SKColorFilter?[256];
            t_toothTableDepth = depth;
            t_toothTableGate = gate;
        }
        var pressByte = (int)Math.Round(Math.Clamp(pressure, 0, 1) * 255);
        if (t_toothTables[pressByte] is { } cached) return cached;

        var press = MathF.Pow(pressByte / 255f, ToothPressureGamma);
        // With a fill pressure the threshold runs all the way down past the
        // deepest valley, so a full press keeps every height whole; without
        // one it stops where the gate leaves it and the valleys stay lighter.
        var threshold = fills
            ? (float)depth + ((-ToothSoftness - (float)depth) * press)
            : (float)depth * (1f - (float)gate * press);
        var r = new byte[256];
        var g = new byte[256];
        var b = new byte[256];
        var a = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            var e = Math.Clamp((i / 255f - threshold + ToothSoftness) / (2f * ToothSoftness), 0f, 1f);
            var keep = e * e * (3f - 2f * e);
            r[i] = (byte)Math.Round(keep * 255f);
            g[i] = 255;
            b[i] = 0;
            a[i] = 255;
        }
        var table = SKColorFilter.CreateTable(a, r, g, b);
        t_toothTables[pressByte] = table;
        return table;
    }


    // ---- the dab's paints, one per thread (playback phase 2a, step 2) --------
    //
    // A new SKPaint per dab, and a gradient built from two new arrays, was most
    // of what a stroke render left for the garbage collector: 350-1050 bytes a
    // dab on the shipped presets, and SkiaSharp tracks every SKObject it makes in
    // a shared table, so the renders of a parallel warm stood in line for it.
    // The calls into Skia are unchanged, argument for argument: Reset() returns
    // the paint to exactly what `new SKPaint()` makes, and the arrays are copied
    // into the shader when it is built. `brushalloc --check` holds every shipped
    // preset to the bytes it drew before. Per thread, because renders run on the
    // prewarmer's worker as well as the UI thread.

    [ThreadStatic] private static SKPaint? t_roundPaint;
    [ThreadStatic] private static SKPaint? t_tipPaint;
    [ThreadStatic] private static SKPaint? t_footprintPaint;
    [ThreadStatic] private static SKPaint? t_toothPaint;
    [ThreadStatic] private static SKColor[]? t_stopColors;
    [ThreadStatic] private static float[]? t_stopPositions;

    private static SKPaint DabPaint(ref SKPaint? slot, bool antiAlias)
    {
        var paint = slot ??= new SKPaint();
        paint.Reset();
        paint.IsAntialias = antiAlias;
        return paint;
    }

    /// <summary>Dispose the dab's gradient now rather than leave it to a finalizer.</summary>
    /// <remarks>
    /// Handed the shader it made rather than reading <c>paint.Shader</c> back: the
    /// getter builds a managed wrapper per call, which is the per-dab garbage this
    /// exists to remove (the adversarial review's note).
    /// </remarks>
    private static void ReleaseShader(SKPaint paint, SKShader? shader)
    {
        if (shader is null) return;
        paint.Shader = null;
        shader.Dispose();
    }

    private static SKShader TwoStopRadial(SKPoint centre, float radius, SKColor inner, SKColor outer, float innerStop)
    {
        var colors = t_stopColors ??= new SKColor[2];
        var positions = t_stopPositions ??= new float[2];
        colors[0] = inner;
        colors[1] = outer;
        positions[0] = innerStop;
        positions[1] = 1f;
        return SKShader.CreateRadialGradient(centre, radius, colors, positions, SKShaderTileMode.Clamp);
    }

    /// <summary>
    /// Record one dab's <em>shape</em> — its footprint, ignoring how much paint
    /// it carries — into the running maximum <see cref="CapToFootprint"/> reads.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The shape goes in a colour channel, not in alpha, and that is the
    /// whole trick.</b> The footprint has to accumulate as a <em>maximum</em>,
    /// and Skia has no blend mode that maxes alpha: every separable mode still
    /// composites alpha the Porter-Duff way, so <c>Lighten</c> on an alpha
    /// gradient gives <c>1-(1-a)(1-b)</c> — the very saturation this exists to
    /// undo. On an <b>opaque</b> surface both alphas are 1, and then
    /// <c>Lighten</c> is exactly <c>max</c> per colour channel. So the falloff
    /// is drawn as opaque white fading to opaque black, and the red channel
    /// carries the running maximum.
    /// </para>
    /// <para>
    /// The gradient is built at the same centre and radius as the dab itself and
    /// under the same canvas transform, so a squashed or rotated dab records the
    /// squashed, rotated footprint. Same geometry, same call — there is no
    /// second copy of the dynamics chain to drift.
    /// </para>
    /// </remarks>
    private static void StampFootprint(
        SKCanvas footprint, SKPoint centre, float radius, float hardness, bool antiAlias)
    {
        // Three facts in one draw, one per channel, each a running maximum
        // under Lighten (B349, docs/DESIGN-swept-ceiling.md):
        //   red    the dab's shape — today's ceiling, kept exactly as it was;
        //   green  the dab's SUPPORT, a hard disc — whose union is what the
        //          distance transform measures the edge of;
        //   blue   the falloff width, in buffer pixels — the ramp's length, so
        //          a distance inside the union's edge can be turned back into
        //          the shape's value.
        // The width is in the buffer's own unit, read off the canvas the way
        // AccumulateCoverage reads its device scale, because the distances it
        // will be divided into are measured in that unit.
        var m = footprint.TotalMatrix;
        var deviceScale = MathF.Sqrt(m.ScaleX * m.ScaleX + m.SkewY * m.SkewY);
        if (deviceScale <= 0.0001f) deviceScale = 1f;
        var width = (1f - Math.Clamp(hardness, 0f, 1f)) * radius * deviceScale;
        var widthByte = (byte)Math.Clamp((int)MathF.Round(width), 0, 255);
        var core = new SKColor(255, 255, widthByte);
        var rim = new SKColor(0, 255, widthByte);
        var paint = DabPaint(ref t_footprintPaint, antiAlias);
        paint.BlendMode = SKBlendMode.Lighten;
        var shader = TwoStopRadial(centre, radius, core, rim, hardness);
        paint.Shader = shader;
        footprint.DrawCircle(centre, radius, paint);
        ReleaseShader(paint, shader);
    }

    /// <summary>
    /// How far, in buffer pixels, the ceiling of a swept mark has to look
    /// beyond a band to be exact inside it (B349).
    /// </summary>
    /// <remarks>
    /// A pixel's distance to the edge of the stroke's reach only matters up to
    /// the falloff width, which is at most the dab radius — beyond that the
    /// ceiling is simply the core. So a band's ceiling is exact once the
    /// support is known that far outside it, and this is that far, in the
    /// footprint buffer's own pixels. Zero disables the distance term and
    /// leaves the ceiling as the shape maximum alone, which is what every
    /// caller got before B349 and what the tests that measure the old ceiling
    /// still ask for.
    /// </remarks>
    /// <summary>How many samples of the ceiling a soft edge is given across its width.</summary>
    private const double CeilingSamplesAcrossTheEdge = 16;

    /// <summary>
    /// The resolution a brush's ceiling is kept at, as a fraction of the
    /// document's: enough for sixteen samples across the brush's soft edge, and
    /// never finer than the document.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A property of the brush, so that it is the same number while drawing
    /// and on replay.</b> The live path used to keep the ceiling at whatever
    /// scale the view was composed at (B189) and the replay at the document's,
    /// which made the capped mark a different one when the pen lifted; kept at
    /// the document's in both, a 300 px soft brush paid for a swept ceiling
    /// over a 600 px window on every pointer event — 3.1 to 7.0 ms an event in
    /// the perf lab, and pen-to-screen spikes past a second. A soft edge is a
    /// ramp a hundred pixels wide on that brush; sampled bilinearly, sixteen
    /// points across it reproduce it, and the swept ceiling's window shrinks by
    /// the square of the scale.
    /// </para>
    /// <para>
    /// A whole reciprocal, so a document pixel maps to a buffer pixel without
    /// a rounding rule of its own. A tooth ceiling is grain and stays at 1.
    /// </para>
    /// </remarks>
    public static double CeilingScale(BrushSettings brush)
    {
        if (NeedsToothCeiling(brush)) return 1.0;
        var edge = (1 - Math.Clamp(brush.Hardness, 0, 1)) * RadiusAt(brush, 1);
        var coarser = (int)Math.Floor(edge / CeilingSamplesAcrossTheEdge);
        // A wet edge's rim is narrower than the soft edge on most brushes, and
        // wants six samples across it; a hard brush has no soft edge at all and
        // the rim alone decides.
        if (NeedsRim(brush))
        {
            var rim = (int)Math.Floor(RimWidth(brush) / 6.0);
            coarser = edge <= 0 ? rim : Math.Min(coarser, rim);
        }
        return 1.0 / Math.Clamp(coarser, 1, 8);
    }

    public static int CeilingReachPx(BrushSettings brush, double bufferScale) =>
        // A tooth ceiling is read as it was laid; the swept ceiling (B349)
        // rebuilds a soft dab's falloff from the support's edge and would fill
        // the tooth in.
        // As far as the ceiling and the rim read: the distance term saturates
        // one falloff width inside the edge and the rim is spent a quarter of
        // one plus its own width in, so a window that sees that far gives the
        // answer a window of the whole radius gave (which this used to be -
        // most of a hard-edged brush's distance transform measured distances
        // nothing reads). Never under four cells, below which the swept
        // ceiling stands down to the shape maximum.
        NeedsToothCeiling(brush)
            ? 0
            : Math.Max(4, (int)Math.Ceiling(FinishReachPx(brush) * Math.Max(bufferScale, 0.0001)) + 2);

    /// <returns>The gradient it installed, for the caller to release; null for a hard dab.</returns>
    private static SKShader? SetRoundPaint(SKPaint paint, SKPoint centre, float radius, float hardness, SKColor color)
    {
        if (hardness >= 0.999f)
        {
            paint.Color = color;
            return null;
        }
        var shader = TwoStopRadial(centre, radius, color, color.WithAlpha(0), hardness);
        paint.Shader = shader;
        return shader;
    }

    /// <summary>
    /// Per-dab colour variation. Natural media drifts between two colours the
    /// artist chose rather than randomly around one, which is why the drift
    /// toward a secondary colour is separate from the hue/saturation/value
    /// wobble — the first reads as paint, the second alone reads as noise.
    /// </summary>
    private static SKColor JitterColor(SKColor color, SKPoint pos, BrushSettings brush)
    {
        if (brush.ColorJitter > 0 && brush.SecondaryColor is { } secondary)
        {
            var t = Hash01(pos.X, pos.Y, 21) * Math.Clamp(brush.ColorJitter, 0, 1);
            color = Mix(color, ParseColor(secondary), t);
        }

        var hueJitter = Math.Clamp(brush.HueJitter, 0, 1);
        var satJitter = Math.Clamp(brush.SaturationJitter, 0, 1);
        var valJitter = Math.Clamp(brush.BrightnessJitter, 0, 1);
        if (hueJitter <= 0 && satJitter <= 0 && valJitter <= 0) return color;

        color.ToHsv(out var h, out var sat, out var val);
        if (hueJitter > 0) h = (float)((h + (Hash01(pos.X, pos.Y, 22) - 0.5) * 60 * hueJitter + 360) % 360);
        if (satJitter > 0) sat = (float)Math.Clamp(sat * (1 + (Hash01(pos.X, pos.Y, 23) - 0.5) * 2 * satJitter), 0, 100);
        if (valJitter > 0) val = (float)Math.Clamp(val * (1 + (Hash01(pos.X, pos.Y, 24) - 0.5) * 2 * valJitter), 0, 100);
        return SKColor.FromHsv(h, sat, val, color.Alpha);
    }

    /// <summary>
    /// Paper-grain noise multiplied into the stroke's alpha (fixed seed →
    /// deterministic). Drawn in document coordinates, so the grain field is
    /// anchored to the canvas regardless of the scratch's bounds.
    /// </summary>
    private const int GrainTileSize = 1024;

    private static SKBitmap? _grainTile;

    /// <summary>
    /// One deterministic tile of paper grain, generated once and repeated.
    /// Evaluating three octaves of Perlin per pixel over a whole stroke costs
    /// ~0.9 s at 4K; the tile costs that once per process and then nothing.
    /// Repetition is anchored to document coordinates, so a re-render lands
    /// the grain in exactly the same place.
    /// </summary>
    private static SKBitmap GrainTile()
    {
        if (_grainTile is not null) return _grainTile;
        var tile = new SKBitmap(new SKImageInfo(
            GrainTileSize, GrainTileSize, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var surface = SKSurface.Create(tile.Info))
        {
            if (surface is null) return tile;
            using var noise = SKShader.CreatePerlinNoiseFractalNoise(0.09f, 0.09f, 3, 7f);
            using var paint = new SKPaint { Shader = noise };
            surface.Canvas.DrawRect(new SKRect(0, 0, GrainTileSize, GrainTileSize), paint);
            surface.Canvas.Flush();
            using var image = surface.Snapshot();
            image.ReadPixels(tile.Info, tile.GetPixels(), tile.RowBytes, 0, 0);
        }
        // Immutable, so a shader made over it shares its pixels. A shader over
        // a mutable bitmap copies it - four megabytes, on every band of every
        // pointer event now that the grain is laid under the pen: 0.9 ms of a
        // 1.0 ms grain at 60 px was that copy.
        tile.SetImmutable();
        return _grainTile = tile;
    }

    /// <summary>
    /// Build the grain tile now. It is three octaves of noise over a megapixel
    /// and used to be built by the first worker pass that wanted it, off the
    /// UI thread; with the grain laid under the pen the first pointer event of
    /// the first grained stroke would pay for it instead - a 400 ms stall in
    /// the perf lab, at every brush size. Called once at startup, in the
    /// background.
    /// </summary>
    public static void WarmGrain() => GrainTile();

    /// <summary>
    /// Photoshop's Texture, which is granulation with the surface, its scale
    /// and its depth made settable. Applied to the stroke rather than per dab:
    /// the grain belongs to the paper, so it must not move when a dab lands on
    /// it, and doing it once is far cheaper than doing it hundreds of times.
    /// </summary>
    /// <summary>
    /// Photoshop's Texture. The grain is generated at document resolution and
    /// magnified when the render scale goes up, rather than resampled finer:
    /// <see cref="Media.PaperField"/> hashes lattice coordinates, so asking it
    /// for more samples would produce a different pattern, not a sharper one —
    /// the same trap that makes the dabs stay in document coordinates. A
    /// bigger render therefore gets the same paper, softer. That is honest for
    /// a texture with a fixed physical scale, and it keeps a 1x and a 2x
    /// render of the same stroke the same image.
    /// </summary>
    /// <summary>Does this brush have a paper to bite into — imported or built in?</summary>
    private static bool HasTexture(BrushSettings brush) =>
        brush.TextureSurface is not null || TextureRegistry.Resolve(brush.TextureId) is not null;

    /// <summary>
    /// Whether this brush's live post-process changes the mark by more than a
    /// raw tip could stand in for (B322, Q168).
    /// </summary>
    /// <remarks>
    /// <b>Measured, not reasoned.</b> A raw tip is by construction a difference
    /// from the processed commit, and the line it must not cross is
    /// <c>LiveMediumPixelTests</c>' one part in 255, averaged. Granulation and
    /// the wet edge stay inside it; a simulated medium came out at 1.87 and a
    /// paper texture breaches it too, because an untextured tip over a textured
    /// body is exactly what that test looks for. Those two keep the old
    /// behaviour and B322 stays open for them — the owner's call of 2026-08-27,
    /// over a recommendation to show the tip everywhere and have those tests
    /// compare after the pass had landed.
    /// </remarks>
    public static bool LiveTipWouldDivergeTooFar(BrushSettings brush) =>
        // Only a medium still has a pass behind the pen. Every other finish —
        // the ceiling, its rim, the grain, the paper — is applied in place per
        // event (FinishBand), so the live mark is the mark and there is no raw
        // tip to diverge.
        brush.Medium.Kind != MediumKind.None;

    /// <summary>
    /// An imported texture, tiled in <em>document</em> coordinates.
    /// </summary>
    /// <remarks>
    /// Document coordinates, not region coordinates, and that is the whole of
    /// what makes it usable: the grain stays put as the artist draws over it,
    /// so two strokes crossing the same patch of paper sit on the same tooth.
    /// Sampling from the region's own origin instead would give every stroke
    /// its own paper, aligned to wherever the stroke happened to start — which
    /// looks correct in a single mark and obviously wrong the moment there are
    /// two.
    ///
    /// <c>TextureScale</c> is the size of one texel in document pixels, so it
    /// means the same thing it does for the procedural papers.
    /// </remarks>
    private static void FillFromImage(
        Span<float> dest, int width, int height, int originX, int originY,
        TextureRegistry.Field field, double scale)
    {
        var step = 1.0 / Math.Max(0.25, scale / 8.0);
        for (var y = 0; y < height; y++)
        {
            var v = (int)Math.Floor((originY + y) * step);
            for (var x = 0; x < width; x++)
            {
                var u = (int)Math.Floor((originX + x) * step);
                dest[y * width + x] = field.At(u, v);
            }
        }
    }

    /// <summary>
    /// Half the width, in paper height, of the ramp between "the tooth keeps
    /// this" and "the graphite reaches this" when the texture is gated by
    /// pressure. The procedural papers pack their heights between about 0.3
    /// and 0.7, so a narrow ramp (0.12 was the first try) turned every stretch
    /// of a line fully on or off and a medium press read as dashes; this wide
    /// the valleys read as lighter graphite inside a continuous line, which is
    /// what a pencil does.
    /// </summary>
    private const float ToothSoftness = 0.25f;

    /// <summary>
    /// Pressure enters the gate as this power of itself. Below 1 because the
    /// paper's heights sit around the middle of the range: a linear gate spends
    /// the first half of the pen's travel above every peak (nothing marks) and
    /// the second half below every valley (everything does). The square root
    /// puts a light touch on the peaks and a medium press into the valleys.
    /// </summary>
    private const float ToothPressureGamma = 0.5f;

    /// <remarks>
    /// The ungated texture only: a gated one (<see cref="NeedsToothCeiling"/>)
    /// is a ceiling stamped per dab, never a pass.
    /// </remarks>
    private static void ApplyTexture(SKCanvas canvas, BrushSettings brush, SKRectI rect, SKImageInfo local)
    {
        var imported = TextureRegistry.Resolve(brush.TextureId);
        if (imported is null && brush.TextureSurface is null) return;

        // Two things a sheet does to paint laid over it, in one mask: an
        // ungated paper takes paint out of the valleys, by Depth; thin paint
        // that settles is thinner on the peaks, by TextureSettle. A tooth is
        // neither - it is a ceiling, laid with the footprint - so a brush with
        // one has no depth here and may still settle.
        var depth = NeedsToothCeiling(brush) ? 0f : (float)Math.Clamp(brush.TextureDepth, 0, 1);
        var settle = (float)Math.Clamp(brush.TextureSettle ?? 0, 0, 1);
        if (depth <= 0 && settle <= 0) return;

        var w = Math.Max(1, rect.Width);
        var h = Math.Max(1, rect.Height);
        // Stroke-sized, so over the large-object threshold for any real mark:
        // rented rather than allocated, because a large-object allocation is
        // collected only by the most expensive GCs (playback phase 2a). Both
        // fills write every element of the span they are given.
        var rented = System.Buffers.ArrayPool<float>.Shared.Rent(w * h);
        try
        {
            var height = rented.AsSpan(0, w * h);
            if (imported is not null) FillFromImage(height, w, h, rect.Left, rect.Top, imported, brush.TextureScale);
            else Media.PaperField.Fill(height, w, h, rect.Left, rect.Top, brush.TextureSurface!.Value, brush.TextureScale);

            var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var mask = new SKBitmap(info);

            // Written straight into the mask's own pixels. SetPixel per pixel
            // bounds-checks and repacks an SKColor each time; a managed copy of
            // the bytes was a second stroke-sized array, then a copy.
            var rgba = mask.GetPixelSpan();
            for (var i = 0; i < height.Length; i++)
            {
                // A' = 1 - depth * (1 - height): the tooth keeps paint, the
                // valleys let it through, and depth decides how deep the bite.
                var keep = 1f - depth * (1f - height[i]);
                if (settle > 0f) keep *= 1f - (settle * height[i]);
                var o = i * 4;
                rgba[o] = 255;
                rgba[o + 1] = 255;
                rgba[o + 2] = 255;
                rgba[o + 3] = (byte)Math.Round(Math.Clamp(keep, 0, 1) * 255);
            }

            // A view of the mask, not a copy of it: FromBitmap duplicates a
            // mutable bitmap, and this runs on the band of every pointer event.
            using var maskPixels = mask.PeekPixels();
            using var image = maskPixels is null ? null : SKImage.FromPixels(maskPixels);
            if (image is null) return;
            using var paint = new SKPaint { BlendMode = SKBlendMode.DstIn };
            canvas.DrawImage(
                image,
                new SKRect(0, 0, local.Width, local.Height),
                new SKSamplingOptions(SKFilterMode.Linear),
                paint);
        }
        finally
        {
            System.Buffers.ArrayPool<float>.Shared.Return(rented);
        }
    }

    /// <param name="symmetry">
    /// The copy's transform when this is a symmetry copy, so the grain is
    /// sampled at the copy's own document position instead of being carried
    /// along by the reflection. Null for the mark as drawn.
    /// </param>
    private static void ApplyGranulation(
        SKCanvas canvas, BrushSettings brush, SKRectI rect, SKMatrix? symmetry = null)
    {
        var g = (float)Math.Clamp(brush.Granulation, 0, 1);
        // Aligned to the document origin, not the scratch, so the grain field
        // stays anchored to the canvas wherever the stroke happens to be — and
        // for a symmetry copy, anchored to where the COPY is rather than
        // reflected along with it. Real paper is not mirrored; this is the
        // roadmap's "the paper is anchored to the document rather than to the
        // stroke" one feature along.
        var undo = symmetry is { } m && m.TryInvert(out var inverse) ? inverse : (SKMatrix?)null;
        using var noise = undo is { } localMatrix
            ? SKShader.CreateBitmap(
                GrainTile(), SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, localMatrix)
            : SKShader.CreateBitmap(
                GrainTile(), SKShaderTileMode.Repeat, SKShaderTileMode.Repeat);
        // A' = g·R + (1−g): noise carves alpha away by up to its full depth at
        // g=1. (SkiaSharp color-matrix offsets are in 0..1 scale.)
        var matrix = new float[]
        {
            0, 0, 0, 0, 0,
            0, 0, 0, 0, 0,
            0, 0, 0, 0, 0,
            g, 0, 0, 0, 1 - g,
        };
        using var filter = SKColorFilter.CreateColorMatrix(matrix);
        using var paint = new SKPaint
        {
            Shader = noise,
            ColorFilter = filter,
            BlendMode = SKBlendMode.DstIn,
        };
        canvas.DrawRect(new SKRect(rect.Left, rect.Top, rect.Right, rect.Bottom), paint);
    }

    // ---- smudge ---------------------------------------------------------------

    /// <summary>
    /// Drag canvas color along the stroke: each dab samples under the previous
    /// position and deposits the carried color ahead. Flow is the smudge
    /// strength. Replayed in stroke order this is fully deterministic.
    /// </summary>
    /// <param name="outputScale">
    /// Unlike the other stamp paths, this one never puts the factor on the
    /// canvas transform. <see cref="LerpDab"/> writes through raw pixel spans
    /// on both <paramref name="target"/> and <paramref name="pixels"/> — a
    /// device-pixel patch, indexed by device-pixel bounds from
    /// <c>GetDeviceClipBounds</c> — so <em>every</em> coordinate, read or
    /// write, is converted to device pixels by hand before it touches memory.
    /// Scaling the canvas as well (B56) made a dab land at outputScale²
    /// instead of outputScale — invisible at 1x, where the two coincide, and
    /// invisible today because nothing in the app renders an effect brush at
    /// any other scale. Found while eliminating causes for B39, which it is
    /// not: B39 reproduces at outputScale 1.
    /// </param>
    private static void StampSmudge(
        SKCanvas target, SKBitmap pixels, Stroke stroke, double outputScale, SKPointI origin)
    {
        var brush = stroke.Brush;
        var strength = Math.Clamp(brush.Flow, 0, 1);
        if (strength <= 0) return;

        // The commit drops the carry, so it need not be copied out (B92).
        StampSmudgeDabs(
            target, pixels, stroke, outputScale, strength, WalkDabs(stroke), 0, int.MaxValue, default,
            origin, checkpoint: false);
    }

    /// <summary>
    /// What a smudge is carrying at a point in the stroke — the whole of its sequential state.
    /// </summary>
    /// <remarks>
    /// A smudge is not replayable from an index the way a blur is, and this is why. A blur dab reads
    /// the pre-stroke pixels, so dab <i>n</i> depends on nothing but its own position; a smudge dab
    /// depends on the colour the previous dabs handed it <em>and</em> on the pixels they wrote. The
    /// second half is the caller's problem (restore what the unsettled tail wrote, then re-stamp);
    /// this is the first half, small enough to checkpoint every pointer event.
    /// </remarks>
    public readonly record struct SmudgeCarry(SKColor Colour, bool Started, SmudgePatch? Patch = null);

    /// <summary>
    /// What a <em>smearing</em> smudge is carrying: the pixels that were under the previous dab,
    /// in the dab's own frame, so laying them under the next dab is what moves them (B92).
    /// </summary>
    /// <remarks>
    /// Immutable once handed out, and that is load-bearing rather than tidy. The live path
    /// checkpoints one of these at the settled boundary and re-stamps the provisional tail from
    /// it every pointer event; a patch the tail mutated in place would corrupt the checkpoint
    /// it resumes from, and the commit would then disagree with the preview — B69's bug in a
    /// new coat. <see cref="StampSmearDabs"/> works in pooled buffers and copies out once.
    /// </remarks>
    public sealed class SmudgePatch
    {
        internal SmudgePatch(int side, byte[] pixels)
        {
            Side = side;
            Pixels = pixels;
        }

        /// <summary>Width and height, in surface pixels — the largest dab the brush can lay, plus a ring.</summary>
        public int Side { get; }

        /// <summary>
        /// <em>Unpremultiplied</em> RGBA, <see cref="Side"/>² of it, row-major.
        /// </summary>
        /// <remarks>
        /// Unpremultiplied on purpose, where everything else in this engine is premultiplied.
        /// A trail fades dab over dab, and a premultiplied byte of a faded pixel has almost no
        /// bits left for its hue — red 40 at alpha 41 is a 6 — so forty rounds of mixing there
        /// walk the colour off. Unpremultiplied bytes keep a channel's precision whatever the
        /// alpha, which is why the old colour-carrying path kept hue (B91) and this must too.
        /// </remarks>
        internal byte[] Pixels { get; }
    }

    /// <summary>
    /// Stamp dabs <paramref name="from"/> (inclusive) to <paramref name="to"/> (exclusive) of a
    /// smudge, resuming from <paramref name="carry"/> and reporting where it ends up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B69/B89.</b> The live preview used to hand the engine the newest <em>segment</em>, which
    /// restarted four things every pointer event: the dab walk's spacing phase, the carried colour,
    /// the heading, and — because the segment overlaps one point and a smudge is not idempotent —
    /// it re-smeared the join. All four changed the moment the pen lifted and the whole stroke was
    /// re-rendered from the record in one pass.
    /// </para>
    /// <para>
    /// This is the same treatment blur got in B54, plus the piece blur does not need. The caller
    /// walks the <b>whole</b> stroke so densification and spacing are the commit's, stamps only the
    /// range that is not settled, and carries <see cref="SmudgeCarry"/> across events so the
    /// resumed range sees exactly what a single pass would have handed it.
    /// </para>
    /// </remarks>
    /// <param name="origin">
    /// The document's top-left in stroke coordinates; zero for a document that has
    /// never been resized, which is every caller until one says otherwise.
    /// </param>
    /// <param name="checkpoint">
    /// Whether the returned carry must be usable to resume from. A smearing carry is a copy of
    /// the patch (B92), so a caller that is going to drop the result — the provisional tail,
    /// which is re-stamped from the settled checkpoint every event — says so and saves the copy.
    /// </param>
    public static SmudgeCarry StampSmudgeRange(
        SKCanvas target, SKBitmap read, Stroke stroke, IReadOnlyList<Dab> dabs, int from, int to,
        SmudgeCarry carry, SKPointI origin = default, bool checkpoint = true)
    {
        var strength = Math.Clamp(stroke.Brush.Flow, 0, 1);
        if (strength <= 0) return carry;
        return StampSmudgeDabs(target, read, stroke, 1.0, strength, dabs, from, to, carry, origin, checkpoint);
    }

    /// <summary>
    /// Stamp blur dabs <paramref name="from"/> to <paramref name="to"/> of a walked stroke onto
    /// <paramref name="target"/>, each once, reading <paramref name="read"/> - the layer as it was
    /// before the stroke. Nothing under them is taken back first (B475).
    /// </summary>
    /// <remarks>
    /// The live path's half of making a blur preview the commit. A replay stamps every dab once, in
    /// order, onto the layer; the live path does the same by stamping the settled dabs for good and
    /// lending the tail out over a copy it takes back next event, as a smudge does. The draft entry
    /// in <see cref="StampStroke"/> instead restores under the dabs it draws, which takes back what
    /// earlier dabs did where they overlap.
    /// </remarks>
    public static void StampBlurRange(
        SKCanvas target, SKBitmap read, Stroke stroke, SKImageInfo info, IReadOnlyList<Dab> dabs, int from, int to)
    {
        using var owned = SampledSource(stroke, read, null, info);
        var source = owned ?? read;
        WithHardClip(
            target, stroke, 1.0, default,
            () => StampBlurDraft(target, source, stroke, info, dabs, from, default, to, restore: false));
    }

    /// <summary>
    /// The shape of one dab, sampled per pixel: a tip's own alpha when the brush has one, and the
    /// radial hardness falloff when it does not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B70.</b> A tip changed a paint dab and was silently ignored by smudge, blur and the
    /// blender — <c>StampSmudge</c> built its dab from <c>RadiusAt</c> and a falloff, and neither
    /// consulted <c>BrushTipRegistry</c>. So a chisel or a bristle did nothing on exactly the
    /// brushes whose whole job is to push existing paint around, and said nothing about it.
    /// </para>
    /// <para>
    /// Sampled rather than drawn, because these paths composite per pixel: the smudge deposit is a
    /// weighted move toward a colour, so what a tip contributes is a <em>weight</em>, not a shape to
    /// blit. Nearest-neighbour on purpose — the weight is multiplied into a lerp that is already
    /// smooth, and a bilinear fetch here would cost four reads per pixel to soften an edge the
    /// falloff has already softened.
    /// </para>
    /// <para>
    /// Rotation follows the same three rules a paint dab uses, in the same order, so a tip behaves
    /// the same whichever brush picks it up: the brush's own <c>TipRotationDeg</c>, the stroke's
    /// heading when <c>AngleFollowsDirection</c> is set, and jitter seeded from the dab's position
    /// through <c>Hash01</c> — never from an index or a clock, so invariant 2 holds and a re-render
    /// puts every bristle back where it was.
    /// </para>
    /// </remarks>
    private readonly struct DabShape
    {
        private readonly SKBitmap? _tip;
        private readonly float _cx, _cy, _cos, _sin, _invX, _invY, _hardness;

        /// <param name="seed">
        /// The dab's <b>document</b> position, and the only thing rotation jitter is
        /// allowed to hash. <paramref name="deviceCentre"/> is a surface coordinate:
        /// it moves when the paper is resized and it moves again with the output
        /// scale, so seeding from it would re-roll the bristles of every effect dab
        /// on a canvas resize and on a 2x render alike.
        /// </param>
        internal DabShape(
            BrushSettings brush, SKPoint deviceCentre, float deviceRadius, float roundness,
            double headingDeg, SKPoint seed)
        {
            _tip = brush.TipId is null ? null : BrushTipRegistry.Resolve(brush.TipId);
            _cx = deviceCentre.X;
            _cy = deviceCentre.Y;
            _hardness = (float)Math.Clamp(brush.Hardness, 0, 1);

            var rotation = brush.TipRotationDeg;
            if (brush.AngleFollowsDirection && !double.IsNaN(headingDeg)) rotation += headingDeg;
            if (brush.RotationJitter > 0)
            {
                rotation += (Hash01(seed.X, seed.Y, 3) - 0.5) * 360 * brush.RotationJitter;
            }
            var radians = rotation * Math.PI / 180;
            _cos = (float)Math.Cos(radians);
            _sin = (float)Math.Sin(radians);

            // The same scale StampDab applies: the tip is fitted to the dab's diameter on its longer
            // side, then squashed by roundness. Inverted here, since this maps pixels back to texels.
            var fitted = _tip is null ? 1f : deviceRadius * 2 / Math.Max(_tip.Width, _tip.Height);
            _invX = fitted <= 0 ? 0 : 1 / fitted;
            _invY = fitted <= 0 || roundness <= 0 ? 0 : 1 / (fitted * roundness);
        }

        /// <summary>Whether this dab is masked by a tip rather than by a falloff.</summary>
        internal bool HasTip => _tip is not null;

        /// <summary>
        /// Coverage at a device pixel, 0..1. <paramref name="falloff"/> is the radial weight the
        /// caller already computed, returned unchanged when there is no tip.
        /// </summary>
        internal float At(int x, int y, float falloff)
        {
            if (_tip is null) return falloff;

            // Into the dab's own frame, then out of its rotation and scale.
            var dx = x + 0.5f - _cx;
            var dy = y + 0.5f - _cy;
            var lx = (dx * _cos + dy * _sin) * _invX;
            var ly = (-dx * _sin + dy * _cos) * _invY;

            var tx = (int)MathF.Round(lx + _tip.Width / 2f);
            var ty = (int)MathF.Round(ly + _tip.Height / 2f);
            if (tx < 0 || ty < 0 || tx >= _tip.Width || ty >= _tip.Height) return 0;

            // A tip is a grayscale coverage map: its alpha is the shape. Multiplied by the falloff
            // rather than replacing it, so Hardness still softens a tipped effect dab the way it
            // softens a tipped paint dab.
            return _tip.GetPixel(tx, ty).Alpha / 255f * falloff;
        }
    }

    private static SmudgeCarry StampSmudgeDabs(
        SKCanvas target, SKBitmap pixels, Stroke stroke, double outputScale, double strength,
        IReadOnlyList<Dab> dabs, int from, int to, SmudgeCarry carry, SKPointI origin, bool checkpoint = true)
    {
        var brush = stroke.Brush;

        // Krita's two Color Smudge algorithms, and they differ in WHAT is laid
        // down, not just in how it is mixed. Smearing copies the pixels that
        // were under the previous dab onto this one, so edges and texture
        // streak (B92, StampSmearDabs). Dulling takes one colour from under
        // the dab and lays it down flat, so detail dissolves instead — that is
        // what a blender brush wants, and it is why a blender built out of
        // Smearing never quite behaves. This method is the dulling path.
        if (brush.SmudgeMode != SmudgeMode.Dulling)
        {
            return StampSmearDabs(
                target, pixels, stroke, outputScale, strength, dabs, from, to, carry, origin, checkpoint);
        }
        var baseCarry = Math.Clamp(brush.SmudgeLength, 0, 1);
        var spread = (float)Math.Clamp(brush.SmudgeRadius, 0.05, 1);
        var baseRate = Math.Clamp(brush.ColorRate, 0, 1);
        var ownColor = StrokeColor(stroke);

        var carried = carry.Colour;
        var hasColor = carry.Started;

        // Heading comes from the walk now rather than being tracked here. It has to: a resumed
        // range has no previous dab of its own, so recomputing locally would snap a direction-
        // following tip to zero degrees at every pointer-event boundary — visible on a chisel or a
        // bristle smudge (B70) and invisible on a round one, which is the worst kind of bug.
        for (var i = Math.Max(0, from); i < Math.Min(to, dabs.Count); i++)
        {
            var (pos, pressure, heading, _) = dabs[i];
            var radius = (float)RadiusAt(brush, pressure);
            if (radius <= 0) continue;

            var s = (float)outputScale;
            // The sample indexes the layer bitmap directly, so it is the one
            // place in this loop that speaks surface pixels; `pos` stays a
            // document coordinate for everything seeded from it.
            var surface = ToSurface(pos, origin);
            var sample = SampleAverage(
                pixels, new SKPoint(surface.X * s, surface.Y * s), Math.Max(1f, radius * spread * s));
            if (!hasColor)
            {
                // The first dab picks up what is under it and lays it straight
                // back down, so a tap softens a boundary and does nothing at
                // all on flat colour. Returning early here instead would make
                // the brush appear dead until the pointer moved.
                carried = sample;
                hasColor = true;
            }

            // Both of these are per dab, because pressure is: pressing harder
            // mid-stroke has to drag further and add more of the brush's own
            // colour from that point on, not from the beginning.
            var carryOver =
                (float)(baseCarry * PressureResponse.Factor(brush, BrushDynamic.SmudgeLength, pressure));
            var colorRate = baseRate * PressureResponse.Factor(brush, BrushDynamic.ColorRate, pressure);

            // Dulling deposits the colour under the dab, half-mixed with what
            // it has been carrying, rather than the carried pixels themselves.
            var deposit = MixPigment(sample, carried, carryOver * 0.5);
            if (colorRate > 0) deposit = MixPigment(deposit, ownColor, colorRate);

            if (deposit.Alpha > 0)
            {
                LerpDab(
                    target, pixels, pos, radius, brush, deposit, strength, outputScale, heading, pressure,
                    origin, dabs[i].Seed);
            }

            // How much of the carried colour survives into the next dab. At 0
            // the sample is replaced every dab and colour barely travels; at 1
            // it is dragged the length of the stroke.
            carried = MixPigment(sample, carried, carryOver);
        }

        return new SmudgeCarry(carried, hasColor);
    }

    /// <summary>
    /// Smearing: lay the pixels that were under the previous dab under this one (B92).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The patch is kept in the dab's own frame, so moving it costs nothing.</b> Pixel
    /// <c>(u, v)</c> of the patch was read at <c>(u, v)</c> of the previous dab's box and is laid
    /// down at <c>(u, v)</c> of this dab's box; the translation is the distance the pen moved,
    /// and it never has to be computed. Everything else is the colour path's arithmetic done
    /// per pixel rather than once: read what is under the dab before anything is deposited,
    /// deposit toward the carried patch at the dab's own weight, then mix the carried patch
    /// toward what was read by <c>1 − Length</c>. On flat colour the patch is flat and the two
    /// paths agree. Where there is an edge or a texture the patch has it, and the deposit lays
    /// it down one step further along — which is what a streak is, and what a scalar colour
    /// could never produce.
    /// </para>
    /// <para>
    /// <b>Dab centres are rounded to whole surface pixels and the patch moves by whole
    /// pixels</b>, so what it carries is copied, never resampled. A bilinear move would soften
    /// the patch a little on every dab, and there are some forty dabs over a pixel at ordinary
    /// spacing — that is exactly the dissolve this replaces. Rounding the centres rather than
    /// the steps keeps a slow drag honest: steps of 0.4 px would round to nothing forever,
    /// positions do not.
    /// </para>
    /// <para>
    /// The patch is sized from the brush, not from the range — the largest dab it can lay plus
    /// a ring — so two pointer events hand each other the same frame. Bounded work, as
    /// invariant 6 requires: one patch read, one dab box and one patch mix per dab, all of the
    /// dab's own order.
    /// </para>
    /// </remarks>
    private static SmudgeCarry StampSmearDabs(
        SKCanvas target, SKBitmap pixels, Stroke stroke, double outputScale, double strength,
        IReadOnlyList<Dab> dabs, int from, int to, SmudgeCarry carry, SKPointI origin, bool checkpoint)
    {
        var brush = stroke.Brush;
        var s = (float)outputScale;
        var baseCarry = Math.Clamp(brush.SmudgeLength, 0, 1);
        var baseRate = Math.Clamp(brush.ColorRate, 0, 1);
        var ownColor = StrokeColor(stroke);
        var w0 = (float)Math.Clamp(strength, 0, 1);
        if (w0 <= 0) return carry;

        var half = (int)Math.Ceiling(DabReach(brush) * s) + 1;
        var side = 2 * half + 1;
        var length = side * side * 4;

        var pool = System.Buffers.ArrayPool<byte>.Shared;
        var patch = pool.Rent(length);
        var pre = pool.Rent(length);
        try
        {
            var started = carry.Started && carry.Patch is { } prior && prior.Side == side;
            if (started) carry.Patch!.Pixels.AsSpan(0, length).CopyTo(patch);
            var stamped = false;

            for (var i = Math.Max(0, from); i < Math.Min(to, dabs.Count); i++)
            {
                var (pos, pressure, heading, _) = dabs[i];
                var radius = (float)RadiusAt(brush, pressure);
                if (radius <= 0) continue;

                var surface = ToSurface(pos, origin);
                var cx = surface.X * s;
                var cy = surface.Y * s;
                var icx = (int)MathF.Floor(cx + 0.5f);
                var icy = (int)MathF.Floor(cy + 0.5f);

                // 1. What is under the dab now, before anything is deposited — the
                //    sample the colour path takes first, one per pixel.
                ReadPatch(pixels, icx - half, icy - half, side, pre);
                if (!started)
                {
                    // The first dab carries what is under it and so lays down nothing
                    // that was not already there: a tap moves nothing, which is what a
                    // smear that has not moved should do. Softening an edge in place
                    // is dulling's job, and the blender is the brush for it.
                    Unpremultiply(pre, patch, length);
                    started = true;
                }
                stamped = true;

                // Both per dab, because pressure is — see the dulling path.
                var carryOver = (float)(baseCarry * PressureResponse.Factor(brush, BrushDynamic.SmudgeLength, pressure));
                var colorRate = (float)(baseRate * PressureResponse.Factor(brush, BrushDynamic.ColorRate, pressure));

                // 2. Lay the carried patch under this dab.
                SmearDab(
                    target, pixels, patch, side, half, icx, icy, new SKPoint(cx, cy), radius * s, brush, w0,
                    ownColor, colorRate, heading, pressure, pos, dabs[i].Seed);

                // 3. How much of the carried patch survives into the next dab — MixPigment's
                //    arithmetic per pixel: lerp premultiplied, store unpremultiplied. At 0
                //    the patch is replaced every dab and nothing travels; at 1 it is dragged
                //    the length of the stroke.
                for (var k = 0; k < length; k += 4)
                {
                    float preA = pre[k + 3];
                    float ptA = patch[k + 3];
                    // Nothing under the dab and nothing carried: most of the patch,
                    // most of the time, and the divide below is the loop's cost.
                    if (preA == 0f && ptA == 0f) continue;
                    var ptScale = ptA / 255f;
                    var a = preA + ((ptA - preA) * carryOver);
                    if (a < 0.5f)
                    {
                        patch[k] = patch[k + 1] = patch[k + 2] = patch[k + 3] = 0;
                        continue;
                    }
                    var r = pre[k] + (((patch[k] * ptScale) - pre[k]) * carryOver);
                    var g = pre[k + 1] + (((patch[k + 1] * ptScale) - pre[k + 1]) * carryOver);
                    var b = pre[k + 2] + (((patch[k + 2] * ptScale) - pre[k + 2]) * carryOver);
                    var un = 255f / a;
                    patch[k] = (byte)Math.Min(255f, (r * un) + 0.5f);
                    patch[k + 1] = (byte)Math.Min(255f, (g * un) + 0.5f);
                    patch[k + 2] = (byte)Math.Min(255f, (b * un) + 0.5f);
                    patch[k + 3] = (byte)(a + 0.5f);
                }
            }

            if (!stamped || !checkpoint) return carry;
            // The checkpoint is a copy the caller may hold across events; the working
            // buffers go back to the pool.
            var kept = new byte[length];
            patch.AsSpan(0, length).CopyTo(kept);
            return new SmudgeCarry(default, true, new SmudgePatch(side, kept));
        }
        finally
        {
            pool.Return(patch);
            pool.Return(pre);
        }
    }

    /// <summary>Premultiplied RGBA in, unpremultiplied RGBA out, <paramref name="length"/> bytes of each.</summary>
    private static void Unpremultiply(byte[] premul, byte[] into, int length)
    {
        for (var k = 0; k < length; k += 4)
        {
            float a = premul[k + 3];
            if (a <= 0f)
            {
                into[k] = into[k + 1] = into[k + 2] = into[k + 3] = 0;
                continue;
            }
            var un = 255f / a;
            into[k] = (byte)Math.Min(255f, (premul[k] * un) + 0.5f);
            into[k + 1] = (byte)Math.Min(255f, (premul[k + 1] * un) + 0.5f);
            into[k + 2] = (byte)Math.Min(255f, (premul[k + 2] * un) + 0.5f);
            into[k + 3] = premul[k + 3];
        }
    }

    /// <summary>
    /// Copy a <paramref name="side"/>-square block of premultiplied pixels whose top-left is
    /// (<paramref name="left"/>, <paramref name="top"/>), transparent wherever it leaves the bitmap.
    /// </summary>
    private static void ReadPatch(SKBitmap pixels, int left, int top, int side, byte[] into)
    {
        var stride = side * 4;
        using var pix = pixels.PeekPixels();
        if (pix is null)
        {
            Array.Clear(into, 0, side * stride);
            return;
        }
        var src = pix.GetPixelSpan();
        var rowBytes = pix.RowBytes;
        int w = pixels.Width, h = pixels.Height;
        var x0 = Math.Max(0, left);
        var x1 = Math.Min(w, left + side);
        for (var v = 0; v < side; v++)
        {
            var y = top + v;
            var row = into.AsSpan(v * stride, stride);
            if (y < 0 || y >= h || x1 <= x0)
            {
                row.Clear();
                continue;
            }
            var lead = (x0 - left) * 4;
            var span = (x1 - x0) * 4;
            if (lead > 0) row[..lead].Clear();
            src.Slice((y * rowBytes) + (x0 * 4), span).CopyTo(row.Slice(lead, span));
            if (lead + span < stride) row[(lead + span)..].Clear();
        }
    }

    /// <summary>
    /// One smearing dab: <c>dst = lerp(dst, patch, w)</c> over the dab's box, the patch first
    /// mixed toward the brush's own colour by the colour rate.
    /// </summary>
    /// <remarks>
    /// <see cref="LerpDab"/> with the deposit read from the patch per pixel instead of held in
    /// one colour; the weight, the rounding and the write-through-<c>Src</c> are its, and the
    /// reasons are recorded there. The box is also clipped to the patch's extent, which a dab
    /// within <see cref="DabReach"/> never reaches — but a box that could read past the patch
    /// would be a fault that only showed as garbage at one brush size.
    /// </remarks>
    private static void SmearDab(
        SKCanvas target, SKBitmap read, byte[] patch, int side, int half, int icx, int icy, SKPoint centre,
        float r, BrushSettings brush, float w0, SKColor own, float colorRate, double headingDeg,
        double pressure, SKPoint pos, SKPoint? seed)
    {
        target.Flush();
        if (!target.GetDeviceClipBounds(out var clip) || clip.IsEmpty) return;
        if (r <= 0) return;

        var cx = centre.X;
        var cy = centre.Y;
        var hardness = (float)Math.Clamp(brush.Hardness, 0, 1);
        var shape = new DabShape(
            brush, new SKPoint(cx, cy), r, (float)RoundnessAt(brush, seed ?? pos, pressure), headingDeg,
            seed ?? pos);

        var left = Math.Max(Math.Max(clip.Left, (int)MathF.Floor(cx - r)), icx - half);
        var top = Math.Max(Math.Max(clip.Top, (int)MathF.Floor(cy - r)), icy - half);
        var right = Math.Min(Math.Min(clip.Right, (int)MathF.Ceiling(cx + r) + 1), icx + half + 1);
        var bottom = Math.Min(Math.Min(clip.Bottom, (int)MathF.Ceiling(cy + r) + 1), icy + half + 1);
        if (right <= left || bottom <= top) return;

        using var readPix = read.PeekPixels();
        if (readPix is null) return;
        var srcRow = readPix.RowBytes;
        var src = readPix.GetPixelSpan();

        var info = new SKImageInfo(right - left, bottom - top, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var dab = new SKBitmap(info);
        using var dabPix = dab.PeekPixels();
        if (dabPix is null) return;
        var dstRow = dabPix.RowBytes;
        var dst = dabPix.GetPixelSpan<byte>();
        var patchRow = side * 4;

        // The brush's own colour, premultiplied, for the colour rate.
        var oa = own.Alpha / 255f;
        var oR = own.Red * oa;
        var oG = own.Green * oa;
        var oB = own.Blue * oa;
        var oA = (float)own.Alpha;

        for (var y = top; y < bottom; y++)
        {
            var sRow = y * srcRow;
            var pRow = (y - top) * dstRow;
            var qRow = (y - icy + half) * patchRow;
            for (var x = left; x < right; x++)
            {
                var si = sRow + (x * 4);
                var pi = pRow + ((x - left) * 4);
                var qi = qRow + ((x - icx + half) * 4);

                var dx = x + 0.5f - cx;
                var dy = y + 0.5f - cy;
                var d = MathF.Sqrt((dx * dx) + (dy * dy)) / r;

                float w;
                if (d > 1f)
                {
                    w = 0f;
                }
                else
                {
                    var falloff = hardness >= 0.999f || d <= hardness
                        ? 1f
                        : 1f - ((d - hardness) / (1f - hardness));
                    w = w0 * Math.Clamp(falloff, 0f, 1f);
                }
                w = shape.At(x, y, w);

                if (w <= 0f)
                {
                    dst[pi] = src[si];
                    dst[pi + 1] = src[si + 1];
                    dst[pi + 2] = src[si + 2];
                    dst[pi + 3] = src[si + 3];
                    continue;
                }

                // The patch is unpremultiplied; the lattice is not.
                float dAl = patch[qi + 3];
                var pScale = dAl / 255f;
                float dr = patch[qi] * pScale, dg = patch[qi + 1] * pScale, db = patch[qi + 2] * pScale;
                if (colorRate > 0f)
                {
                    dr += (oR - dr) * colorRate;
                    dg += (oG - dg) * colorRate;
                    db += (oB - db) * colorRate;
                    dAl += (oA - dAl) * colorRate;
                }

                dst[pi] = (byte)(src[si] + ((dr - src[si]) * w) + 0.5f);
                dst[pi + 1] = (byte)(src[si + 1] + ((dg - src[si + 1]) * w) + 0.5f);
                dst[pi + 2] = (byte)(src[si + 2] + ((db - src[si + 2]) * w) + 0.5f);
                dst[pi + 3] = (byte)(src[si + 3] + ((dAl - src[si + 3]) * w) + 0.5f);
            }
        }

        using var image = SKImage.FromBitmap(dab);
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        target.DrawImage(image, left, top, paint);
        target.Flush(); // the next patch read must see this deposit
    }

    /// <summary>
    /// The colour under a dab: a coverage-weighted mean of five taps.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B91, and it is the whole of why a smudge used to darken what it touched.</b>
    /// This averaged <em>unpremultiplied</em> RGB and alpha as four independent
    /// channels. A transparent pixel has no colour — Skia hands back
    /// <c>rgb(0,0,0)</c> for one — so every tap that landed off the edge of a mark
    /// dragged the sampled colour toward <b>black</b> in proportion to how much bare
    /// canvas the dab overlapped. Measured on a solid block with a dab centred on its
    /// edge, four taps of five off the paint: a <b>white</b> block sampled
    /// <c>rgb(50,50,50)</c> and a red one <c>rgb(40,5,5)</c>. Smudging outward did not
    /// carry the colour out, it carried a darkened ghost of it.
    /// </para>
    /// <para>
    /// Weighting each tap by its own coverage is the fix, and it is the same
    /// arithmetic <see cref="LerpDab"/> is careful about two functions down — "lerping
    /// premultiplied colour is the right operation as well as the fast one". The
    /// sampler simply never got the same treatment.
    /// </para>
    /// <para>
    /// Alpha is still the plain mean, and has to be: it is <em>how much</em> is under
    /// the dab, which is exactly the unweighted average. Only the colour is a question
    /// about the pixels that actually have one.
    /// </para>
    /// </remarks>
    private static SKColor SampleAverage(SKBitmap pixels, SKPoint pos, float spread)
    {
        Span<(int dx, int dy)> offsets = [(0, 0), (1, 0), (-1, 0), (0, 1), (0, -1)];
        int a = 0, r = 0, g = 0, b = 0, n = 0;
        foreach (var (dx, dy) in offsets)
        {
            var x = Math.Clamp((int)(pos.X + dx * spread), 0, pixels.Width - 1);
            var y = Math.Clamp((int)(pos.Y + dy * spread), 0, pixels.Height - 1);
            var c = pixels.GetPixel(x, y);
            a += c.Alpha;
            r += c.Red * c.Alpha;
            g += c.Green * c.Alpha;
            b += c.Blue * c.Alpha;
            n++;
        }
        // Nothing with any coverage under the dab: no colour to report, and
        // dividing by the summed alpha would be a divide by zero.
        if (a == 0) return default;
        return new SKColor((byte)(r / a), (byte)(g / a), (byte)(b / a), (byte)(a / n));
    }

    /// <summary>
    /// Blend two colours by coverage, rather than as four independent channels.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B91's second half.</b> <see cref="Mix"/> lerps unpremultiplied RGB and alpha
    /// separately, which is right for a gradient — its one other caller, where both
    /// stops are colours an artist chose — and wrong for pigment, where a nearly
    /// transparent entry should contribute nearly nothing to the hue. Carried through a
    /// smudge dab over dab it crushed the channels: a red mark
    /// <c>rgb(220,40,40)</c> arrived down the stroke as <c>rgb(205,6,6)</c>.
    /// </para>
    /// <para>
    /// Kept separate from <see cref="Mix"/> rather than replacing it, so the gradient
    /// path cannot be collateral damage from a smudge fix.
    /// </para>
    /// </remarks>
    private static SKColor MixPigment(SKColor x, SKColor y, double t)
    {
        double xa = x.Alpha / 255.0, ya = y.Alpha / 255.0;
        var a = xa + (ya - xa) * t;
        if (a <= 0) return default;

        byte Channel(byte xc, byte yc)
        {
            var premul = xc * xa + (yc * ya - xc * xa) * t;
            return (byte)Math.Clamp(Math.Round(premul / a), 0, 255);
        }

        return new SKColor(
            Channel(x.Red, y.Red),
            Channel(x.Green, y.Green),
            Channel(x.Blue, y.Blue),
            (byte)Math.Clamp(Math.Round(a * 255), 0, 255));
    }

    /// <summary>
    /// Lay one smudge dab down as a weighted move toward the sampled colour.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is B38, and it is a pixel loop because Skia has no blend mode for
    /// what a smudge deposit means. What is wanted is
    /// <c>dst = lerp(dst, deposit, w)</c> with <c>w</c> the dab's falloff.
    /// <c>SrcOver</c> gets the <em>colour</em> right — it is already a lerp
    /// toward the source — and gets the <em>alpha</em> wrong, because it adds
    /// instead of interpolating. That is the whole bug: the deposit's alpha came
    /// from the sample, raising the canvas alpha, which raised the next sample,
    /// which raised the deposit. On a wash of alpha 60 ten overlapping dabs
    /// reached opaque black.
    /// </para>
    /// <para>
    /// <c>SrcATop</c> was tried and is worse: it holds the destination alpha,
    /// which is right, but paints nothing where the destination is transparent —
    /// so it breaks smudging onto bare canvas and breaks all-layers sampling
    /// outright, where the colour comes from the backdrop and the destination
    /// layer is empty by definition. Nine tests named that.
    /// </para>
    /// <para>
    /// Interpolating alpha as an ordinary channel is what makes both work: a
    /// dab over a wash converges on the wash's own opacity rather than climbing
    /// past it, and a dab reaching off the edge of a mark can still carry
    /// pigment out into bare canvas, because zero is a value to move away from
    /// rather than a place that cannot be painted.
    /// </para>
    /// <para>
    /// Bounded work, as invariant 6 requires: the loop covers one dab's
    /// bounding box, not the canvas. That is the same order as the draw it
    /// replaces.
    /// </para>
    /// </remarks>
    /// <param name="pos">
    /// The dab's <b>document</b> position. It is both the <c>Hash01</c> seed for
    /// roundness and rotation and — once the origin comes off — the centre of the
    /// pixel span written below. Those two uses are why this method is the awkward
    /// one: conflating them re-grains every smudge on a resized canvas while
    /// leaving the mark in the right place, which looks like nothing.
    /// </param>
    private static void LerpDab(
        SKCanvas target, SKBitmap read, SKPoint pos, float radius, BrushSettings brush,
        SKColor deposit, double strength, double outputScale, double headingDeg = double.NaN,
        double pressure = 1, SKPointI origin = default, SKPoint? seed = null)
    {
        // The target is written through its own bitmap rather than the canvas,
        // so flush anything the canvas still holds first.
        target.Flush();
        if (!target.GetDeviceClipBounds(out var clip) || clip.IsEmpty) return;

        var s = (float)outputScale;
        var surface = ToSurface(pos, origin);
        var cx = surface.X * s;
        var cy = surface.Y * s;
        var r = radius * s;
        if (r <= 0) return;

        var hardness = (float)Math.Clamp(brush.Hardness, 0, 1);
        var w0 = (float)Math.Clamp(strength, 0, 1);
        if (w0 <= 0) return;

        // B70: the dab's shape, which is the tip's alpha when the brush has one. Built once per dab
        // — the transform is per dab, only the sampling is per pixel.
        var shape = new DabShape(
            brush, new SKPoint(cx, cy), r, (float)RoundnessAt(brush, seed ?? pos, pressure), headingDeg,
            seed ?? pos);

        var left = Math.Max(clip.Left, (int)MathF.Floor(cx - r));
        var top = Math.Max(clip.Top, (int)MathF.Floor(cy - r));
        var right = Math.Min(clip.Right, (int)MathF.Ceiling(cx + r) + 1);
        var bottom = Math.Min(clip.Bottom, (int)MathF.Ceiling(cy + r) + 1);
        if (right <= left || bottom <= top) return;

        // Spans over PeekPixels, not GetPixel/SetPixel. Those are a P/Invoke
        // each, and the first cut of this cost 10.8 s for one 4K smudge stroke
        // against a 400 ms budget — the same lesson DESIGN-performance.md
        // already records from the first time this engine did it.
        using var readPix = read.PeekPixels();
        if (readPix is null) return;
        var srcRow = readPix.RowBytes;
        var src = readPix.GetPixelSpan();

        var info = new SKImageInfo(right - left, bottom - top, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var patch = new SKBitmap(info);
        using var patchPix = patch.PeekPixels();
        if (patchPix is null) return;
        var dstRow = patchPix.RowBytes;
        var dst = patchPix.GetPixelSpan<byte>();

        // The lattice is premultiplied, and lerping premultiplied colour is the
        // right operation as well as the fast one: no unpremultiply/repremultiply
        // per pixel, and no divide-by-zero where alpha is nil.
        var da = deposit.Alpha / 255f;
        var dr = deposit.Red * da;
        var dg = deposit.Green * da;
        var db = deposit.Blue * da;
        var dAl = deposit.Alpha;

        for (var y = top; y < bottom; y++)
        {
            var sRow = y * srcRow;
            var pRow = (y - top) * dstRow;
            for (var x = left; x < right; x++)
            {
                var si = sRow + x * 4;
                var pi = pRow + (x - left) * 4;

                var dx = x + 0.5f - cx;
                var dy = y + 0.5f - cy;
                var d = MathF.Sqrt(dx * dx + dy * dy) / r;

                float w;
                if (d > 1f)
                {
                    w = 0f;
                }
                else
                {
                    // Flat to the hardness radius, then a linear ramp to
                    // nothing — the profile the radial-gradient paint drew.
                    var falloff = hardness >= 0.999f || d <= hardness
                        ? 1f
                        : 1f - (d - hardness) / (1f - hardness);
                    w = w0 * Math.Clamp(falloff, 0f, 1f);
                }

                w = shape.At(x, y, w);

                if (w <= 0f)
                {
                    dst[pi] = src[si];
                    dst[pi + 1] = src[si + 1];
                    dst[pi + 2] = src[si + 2];
                    dst[pi + 3] = src[si + 3];
                    continue;
                }

                // Rounded, not truncated, and that is B91's third finding. A cast to
                // byte truncates, so every dab lost up to a whole level on every
                // channel — a bias that only ever points one way and compounds across
                // the ~40 dabs that overlap a pixel at ordinary spacing. It hurt small
                // channel values hardest, because losing 1 from a premultiplied green
                // of 6 is 17% and losing it from a red of 35 is 3%: a red mark
                // rgb(220,40,40) desaturated to rgb(211,12,12) down the stroke while
                // the red channel barely moved. Alpha truncates the same way, which is
                // erosion the brush was never asked for.
                dst[pi] = (byte)(src[si] + (dr - src[si]) * w + 0.5f);
                dst[pi + 1] = (byte)(src[si + 1] + (dg - src[si + 1]) * w + 0.5f);
                dst[pi + 2] = (byte)(src[si + 2] + (db - src[si + 2]) * w + 0.5f);
                dst[pi + 3] = (byte)(src[si + 3] + (dAl - src[si + 3]) * w + 0.5f);
            }
        }

        using var image = SKImage.FromBitmap(patch);
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        target.DrawImage(image, left, top, paint);
        target.Flush(); // the next sample must see this deposit
    }

    private static SKColor Mix(SKColor x, SKColor y, double t) => new(
        (byte)(x.Red + (y.Red - x.Red) * t),
        (byte)(x.Green + (y.Green - x.Green) * t),
        (byte)(x.Blue + (y.Blue - x.Blue) * t),
        (byte)(x.Alpha + (y.Alpha - x.Alpha) * t));

    // ---- blur -----------------------------------------------------------------

    /// <summary>
    /// Soften the canvas along the stroke: dabs re-draw the PRE-STROKE content
    /// through a gaussian blur, clipped to the dab. Flow is the blur strength.
    /// </summary>
    private static void StampBlur(
        SKCanvas target, SKBitmap pixels, Stroke stroke, SKImageInfo info, double outputScale,
        SKPointI origin)
    {
        var brush = stroke.Brush;
        var sigma = (float)(Math.Clamp(brush.Flow, 0, 1) * Math.Max(1, brush.Size) / 4);
        if (sigma <= 0) return;

        using var snapshot = SKImage.FromBitmap(pixels); // immutable copy of pre-stroke pixels
        if (snapshot is null) return;
        // Sigma is a document width; the canvas transform carries it into
        // device pixels, so the blur stays the same physical softness.
        // Src, not the default SrcOver: a blur REPLACES the dab's pixels with
        // the softened version. Drawing a semi-transparent blurred snapshot
        // over itself once per dab stacked its alpha, which is why a pale
        // stroke went black and why bare canvas beside it picked up a solid
        // surround from the blur's own spread (B37).
        using var blurPaint = new SKPaint
        {
            ImageFilter = SKImageFilter.CreateBlur(sigma, sigma),
            BlendMode = SKBlendMode.Src,
        };

        // The snapshot is already at output resolution, so its destination is
        // the whole document — one for one in device pixels, not a resample.
        // Expressed in DOCUMENT coordinates, because the canvas below is
        // translated into that space so every dab position stays the one the
        // stroke recorded.
        var whole = new SKRect(
            origin.X, origin.Y, origin.X + info.Width, origin.Y + info.Height);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear);

        var tip = brush.TipId is null ? null : BrushTipRegistry.ResolveImage(brush.TipId);
        var tipBitmap = brush.TipId is null ? null : BrushTipRegistry.Resolve(brush.TipId);

        target.Save();
        if (outputScale != 1.0) target.Scale((float)outputScale);
        if (origin.X != 0 || origin.Y != 0) target.Translate(-origin.X, -origin.Y);
        // WalkDabs rather than DabPositions so a posed stroke's dabs arrive
        // with their bind-pose seeds - and with the walk's heading, which is
        // the one the live path turns a dab by (B481). This path used to work
        // the heading out again and skipped a dab of no size before doing so,
        // so after pressure took the pen to nothing the next dab was turned
        // by the step from the last dab DRAWN, while live it was turned by the
        // step from the dab just before: a reload drew a tipped blur up to 7
        // levels off what had been on screen.
        foreach (var walked in WalkDabs(stroke))
        {
            var (pos, pressure, heading) = (walked.Pos, walked.Pressure, walked.Heading);
            var radius = (float)RadiusAt(brush, pressure);
            if (radius <= 0) continue;

            if (tip is not null && tipBitmap is not null)
            {
                // B70: through the tip's own shape rather than a circle. A layer is needed because
                // the mask has to *subtract* — DstIn against the target itself would erase whatever
                // the tip does not cover, which is the layer the artist is blurring. The layer is
                // the dab's own bounds, so the cost tracks the dab and not the canvas (invariant 6).
                DrawBlurredThroughTip(
                    target, snapshot, whole, sampling, blurPaint, tip, tipBitmap, brush,
                    pos, radius, pressure, heading, walked.Seed);
                continue;
            }

            target.Save();
            using (var clip = new SKPath())
            {
                clip.AddCircle(pos.X, pos.Y, radius);
                target.ClipPath(clip, antialias: true);
            }
            target.DrawImage(snapshot, whole, sampling, blurPaint);
            target.Restore();
        }
        target.Restore();
    }

    /// <summary>
    /// Live-preview blur: identical per-dab work, but the pre-stroke snapshot
    /// copies only the segment's reachable region instead of the full canvas.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B54, and its filed cause was wrong.</b> The entry blamed the cropped snapshot — a dab near
    /// the crop's edge sampling the boundary rather than the real neighbourhood — and quoted 88 px
    /// of over-coverage. Measured, the crop is innocent: hand this method a whole stroke in one call
    /// and it reproduces the committed render <em>to the pixel</em>.
    /// </para>
    /// <para>
    /// What was wrong is that it used to be handed <b>the newest segment</b> and walk it from
    /// scratch. Two consequences, both measured on a checkered bar at a 147 px brush against the
    /// commit: <c>GeometryOps.Densify</c> saw a two-point list and returned it unchanged, and the
    /// spacing phase restarted at that segment's first point — so the dabs landed elsewhere, giving
    /// <b>1148 px the preview blurred that the commit did not</b> and 610 the other way. And every
    /// dab was re-drawn on every event through an <em>antialiased</em> clip with
    /// <c>SKBlendMode.Src</c>, which is not idempotent at partial coverage α
    /// (<c>α·blurred + (1-α)·what is already there</c>), so rims crept to 223 of 255.
    /// </para>
    /// <para>
    /// This is BR1 — "the dab walk restarts every pointer event" — which was fixed for paint and
    /// left true for effects. The fix is the same shape: the caller walks the <b>whole</b> stroke,
    /// so densification and spacing are the commit's, and passes the range that is not settled yet.
    /// Backward context was tried instead and does not work: 2, 3, 4 and 5 points of overlap give
    /// 1579 / 1105 / 2518 / 1728 differing pixels — it wobbles rather than converging, because a
    /// walk's <em>phase</em> is what is wrong and no amount of lookbehind repairs a phase.
    /// </para>
    /// </remarks>
    private static void StampBlurDraft(
        SKCanvas target, SKBitmap pixels, Stroke stroke, SKImageInfo info,
        IReadOnlyList<Dab> dabs, int from, SKPointI origin, int to = int.MaxValue, bool restore = true)
    {
        var brush = stroke.Brush;
        var sigma = (float)(Math.Clamp(brush.Flow, 0, 1) * Math.Max(1, brush.Size) / 4);
        if (sigma <= 0) return;
        from = Math.Max(0, from);
        to = Math.Min(to, dabs.Count);
        if (from >= to) return;

        // **Only the unsettled dabs, and that is a measured trade rather than a preference.**
        // Replaying every dab of the stroke each event makes the preview *pixel-identical* to the
        // commit — 0 px, all four cases — and costs 194 ms an event by the 300th point of a 147 px
        // blur, against 20.8 ms for this range. Twelve frames of a 60 Hz budget is not a preview, so
        // exactness loses to invariant 6 here and the residue is written down instead: coverage is
        // exact, and the rim of the mark can sit up to 127 of 255 from the commit over a few hundred
        // pixels, because a pixel the commit reached with three overlapping dabs is reached here by
        // one and reads `α·blurred + (1-α)·pre-stroke`.
        //
        // B475 removed that residue without paying the 194 ms: the live path calls this through
        // StampBlurRange with `restore` off and lends the tail over a backup, so every dab is
        // stamped once - and the draft entry below keeps the old behaviour only for a caller that
        // stamps a whole stroke in one go, where the two are the same.
        //
        // The region those dabs can reach, plus the blur's own spread so a dab at its edge still
        // sees real neighbours rather than the crop.
        if (RangeBounds(dabs, from, to, brush, info, null, origin) is not { } dabReach) return;
        var rect = SKRectI.Intersect(
            SKRectI.Inflate(dabReach, (int)Math.Ceiling(sigma * 4), (int)Math.Ceiling(sigma * 4)),
            new SKRectI(0, 0, info.Width, info.Height));
        if (rect.Width <= 0 || rect.Height <= 0) return;

        // `rect` is a surface rect, because it crops the bitmap. Every draw
        // below happens with the canvas translated into document space, so the
        // snapshot's destination is the same region named the other way.
        var docRect = new SKRectI(
            rect.Left + origin.X, rect.Top + origin.Y, rect.Right + origin.X, rect.Bottom + origin.Y);

        using var subset = new SKBitmap();
        if (!pixels.ExtractSubset(subset, rect)) return;
        // A copy of only the subset - except for a range stamp (restore off), whose source is the
        // layer as it was before the stroke and is never the bitmap being drawn into, so a view of
        // its pixels reads the same and saves copying the crop twice an event (B475 review: at
        // 300 px and full flow the crop is about 900 px square).
        using var view = restore ? null : subset.PeekPixels();
        using var snapshot = view is not null ? SKImage.FromPixels(view) : SKImage.FromBitmap(subset);
        if (snapshot is null) return;
        // Src for the same reason as the committed path — see StampBlur.
        using var blurPaint = new SKPaint
        {
            ImageFilter = SKImageFilter.CreateBlur(sigma, sigma),
            BlendMode = SKBlendMode.Src,
        };

        target.Save();
        if (origin.X != 0 || origin.Y != 0) target.Translate(-origin.X, -origin.Y);

        // Under the dabs about to be drawn, back to the pre-stroke pixels: they are the only ones
        // ever drawn twice, since the settled ones behind them are never revisited, so this is the
        // whole of what stops a rim creeping across a drag.
        //
        // **Clipped to the dabs and not to `rect`.** Restoring the padded rectangle reverts ground
        // earlier dabs blurred correctly and this call does not re-stamp it, which is a worse bug
        // than the one being fixed — 20,710 px of gap trailing the brush at a 147 px size. Widening
        // the range back to every dab overlapping the rectangle instead reaches 10,738 px out by
        // 255. Aliased on purpose: a partially restored rim would then be blended a second time by
        // the dab drawn over it.
        //
        // **B475: and it is what kept the preview off the commit.** The restore also takes back
        // what the settled dabs behind did where they overlap the tail, so a rim pixel three dabs
        // reach in a replay is reached here by one. The live path no longer asks for it - it takes
        // the tail it lent back itself and stamps each dab once, in order (StampBlurRange).
        if (restore)
        {
            using var covered = new SKPath();
            for (var i = from; i < to; i++)
            {
                var r = (float)RadiusAt(brush, dabs[i].Pressure);
                if (r > 0) covered.AddCircle(dabs[i].Pos.X, dabs[i].Pos.Y, r);
            }
            if (!covered.IsEmpty)
            {
                target.Save();
                target.ClipPath(covered, antialias: false);
                using var put = new SKPaint { BlendMode = SKBlendMode.Src };
                target.DrawImage(snapshot, docRect.Left, docRect.Top, put);
                target.Restore();
            }
        }

        var tip = brush.TipId is null ? null : BrushTipRegistry.ResolveImage(brush.TipId);
        var tipBitmap = brush.TipId is null ? null : BrushTipRegistry.Resolve(brush.TipId);
        var whole = new SKRect(
            docRect.Left, docRect.Top, docRect.Left + rect.Width, docRect.Top + rect.Height);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear);

        for (var i = from; i < to; i++)
        {
            var radius = (float)RadiusAt(brush, dabs[i].Pressure);
            if (radius <= 0) continue;

            if (tip is not null && tipBitmap is not null)
            {
                // B70, and through the same helper as the commit — a preview that masked a dab
                // differently from the render would be B54 again in a new place.
                DrawBlurredThroughTip(
                    target, snapshot, whole, sampling, blurPaint, tip, tipBitmap, brush,
                    dabs[i].Pos, radius, dabs[i].Pressure, dabs[i].Heading, dabs[i].Seed);
                continue;
            }

            target.Save();
            using (var clip = new SKPath())
            {
                clip.AddCircle(dabs[i].Pos.X, dabs[i].Pos.Y, radius);
                target.ClipPath(clip, antialias: true);
            }
            target.DrawImage(snapshot, docRect.Left, docRect.Top, blurPaint);
            target.Restore();
        }

        target.Restore();
    }

    /// <summary>
    /// One blur dab shaped by the brush's tip: the blurred snapshot, kept only where the tip covers.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A layer, and it cannot be avoided.</b> What is wanted is
    /// <c>dst = lerp(dst, blurred, tipAlpha)</c>, and Skia has no blend mode for that against an
    /// existing surface. Drawing the tip with <c>DstIn</c> straight onto the target would erase
    /// everything the tip does not cover — which is the artist's painting. So the blurred content is
    /// built in a layer the size of the dab, masked there, and composited over.
    /// </para>
    /// <para>
    /// The layer is the dab's own bounds rather than the canvas or the stroke, so the cost tracks
    /// the mark and invariant 6 holds. It is also only taken when the brush <em>has</em> a tip: a
    /// round blur still goes through the cheap circle clip, so nothing that works today pays for
    /// this.
    /// </para>
    /// </remarks>
    private static void DrawBlurredThroughTip(
        SKCanvas target, SKImage snapshot, SKRect whole, SKSamplingOptions sampling, SKPaint blurPaint,
        SKImage tip, SKBitmap tipBitmap, BrushSettings brush,
        SKPoint pos, float radius, double pressure, double heading, SKPoint? seed = null)
    {
        var s = seed ?? pos;
        var roundness = (float)RoundnessAt(brush, s, pressure);
        var rotation = brush.TipRotationDeg;
        if (brush.AngleFollowsDirection && !double.IsNaN(heading)) rotation += heading;
        if (brush.RotationJitter > 0)
        {
            rotation += (Hash01(s.X, s.Y, 3) - 0.5) * 360 * brush.RotationJitter;
        }

        // Generous enough for a rotated tip's corner: the half-diagonal, not the radius.
        var reach = radius * 1.5f + 2;
        var bounds = new SKRect(pos.X - reach, pos.Y - reach, pos.X + reach, pos.Y + reach);

        target.Save();
        target.ClipRect(bounds);
        target.SaveLayer();

        // The blurred pixels, then the tip taking away everything it does not cover.
        target.DrawImage(snapshot, whole, sampling, blurPaint);

        // **A shader over the whole bounds, not the tip drawn at its own size.** Drawing the tip
        // image with DstIn only masks the pixels that image covers, so the ring between the tip's
        // rect and the dab's bounds kept its blur — measured at 19,646 px touched against the round
        // dab's 9,823, which is the opposite of the fix. As a shader with Decal tiling the tip reads
        // as transparent outside itself, so one DrawRect masks the whole layer.
        var scale = radius * 2 / Math.Max(tipBitmap.Width, tipBitmap.Height);
        var local = SKMatrix.CreateTranslation(-tipBitmap.Width / 2f, -tipBitmap.Height / 2f)
            .PostConcat(SKMatrix.CreateScale(scale, scale * roundness))
            .PostConcat(SKMatrix.CreateRotationDegrees((float)rotation))
            .PostConcat(SKMatrix.CreateTranslation(pos.X, pos.Y));
        using (var shader = SKShader.CreateImage(
            tip, SKShaderTileMode.Decal, SKShaderTileMode.Decal, TipSampling, local))
        using (var mask = new SKPaint
        {
            BlendMode = SKBlendMode.DstIn,
            Shader = shader,
            IsAntialias = brush.AntiAlias,
        })
        {
            target.DrawRect(bounds, mask);
        }

        target.Restore();   // composites the masked layer over the target
        target.Restore();
    }

    // ---- shared ---------------------------------------------------------------

    /// <summary>
    /// Dab radius the engine will actually use. Public because the brush
    /// cursor has to draw the same number — a ring that disagrees with the
    /// stroke is worse than no ring, and duplicating the curve here is how
    /// that disagreement starts.
    /// </summary>
    public static double RadiusAt(BrushSettings brush, double pressure) =>
        brush.Size * PressureResponse.Factor(brush, BrushDynamic.Size, pressure) / 2;

    /// <summary>
    /// How squashed this dab is, 0.05..1 — the other half of the dab's shape.
    /// </summary>
    /// <remarks>
    /// One implementation, because two paths need it and they must agree: a paint dab draws it as a
    /// canvas scale and an effect dab samples it per pixel (B70). Pressure fattens the dab toward
    /// circular rather than thinning it — a flat brush pressed down spreads, and a curve that
    /// squashed instead would make a hard press narrower than a light one. Jitter is seeded from the
    /// dab's position through <c>Hash01</c>, so invariant 2 holds.
    /// </remarks>
    private static double RoundnessAt(BrushSettings brush, SKPoint pos, double pressure)
    {
        var roundness = Math.Clamp(brush.Roundness, 0.05, 1);
        if (PressureResponse.IsDriven(brush, BrushDynamic.Roundness))
        {
            var open = PressureResponse.Factor(brush, BrushDynamic.Roundness, pressure);
            roundness = Math.Clamp(roundness + (1 - roundness) * open, 0.05, 1);
        }
        if (brush.RoundnessJitter > 0)
        {
            roundness *= 1 - Hash01(pos.X, pos.Y, 13) * Math.Clamp(brush.RoundnessJitter, 0, 1);
            roundness = Math.Clamp(roundness, 0.05, 1);
        }
        return roundness;
    }

    // The base is clamped before the response, not after. Clamping the product
    // instead would let an out-of-range Flow of 2 come back as 1 at half
    // pressure, which reads as pressure doing nothing on exactly the brushes
    // where somebody has already got a value wrong.
    private static double DabAlpha(BrushSettings brush, double pressure) =>
        Math.Clamp(
            Math.Clamp(brush.Flow, 0, 1) * PressureResponse.Factor(brush, BrushDynamic.Flow, pressure), 0, 1);

    /// <summary>
    /// One dab's paint, thinned for the <paramref name="fidelity"/> dabs the
    /// walk split its spacing interval into.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Subdividing without this would darken every mark it touched.</b> Dabs
    /// composite <c>SrcOver</c>, so <c>n</c> of them at <c>a</c> leave
    /// <c>1-(1-a)^n</c> — three dabs of 0.3 come out at 0.657, not 0.3. Laying
    /// three where there was one and changing nothing else would repaint every
    /// existing drawing heavier, which is a worse defect than the corrugation
    /// being fixed.
    /// </para>
    /// <para>
    /// <c>1-(1-a)^(1/k)</c> is the inverse: <c>k</c> thinned dabs leave exactly
    /// what one full dab left. Exact wherever the dab is at full strength — its
    /// flat core, and the whole of it for a hard brush — and second-order in
    /// <c>a</c> out in the falloff, where the two differ only by the amount the
    /// coarse walk was misrepresenting anyway. What it converges on is the mark
    /// a continuously swept brush would leave, which is the one being asked for.
    /// </para>
    /// </remarks>
    public static double Thinned(double alpha, int fidelity) =>
        fidelity <= 1 || alpha <= 0 || alpha >= 1
            ? alpha
            : 1 - Math.Pow(1 - alpha, 1.0 / fidelity);

    /// <summary>
    /// A rewetting stroke, whole: the rectangle its dabs cover, rendered by
    /// <see cref="WetBleed"/> from the layer as it was and laid in its place.
    /// </summary>
    private static void StampWet(
        SKCanvas target, SKBitmap pixels, Stroke stroke, double outputScale, SKPointI origin, IReadOnlyList<Dab>? dabs)
    {
        var walk = dabs ?? WalkDabs(stroke);
        var region = WetBleed.Bounds(walk, 0, walk.Count, stroke.Brush, pixels.Width, pixels.Height, outputScale, origin);
        if (region.Width <= 0 || region.Height <= 0) return;
        using var result = new SKBitmap(new SKImageInfo(region.Width, region.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        WetBleed.Render(
            pixels.GetPixelSpan(), pixels.Width, pixels.Height, pixels.RowBytes, walk, stroke.Brush, region,
            result.GetPixelSpan(), outputScale, origin);
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        target.DrawBitmap(result, region.Left, region.Top, paint);
    }

    /// <summary>Hardness after the pressure response, for <see cref="WetBleed"/>.</summary>
    internal static float HardnessOf(BrushSettings brush, double pressure) => HardnessAt(brush, pressure);

    /// <summary>How much of its flow a touch at this pressure has: what makes a rewetting brush wetter when pressed.</summary>
    internal static double WetnessOfPressure(BrushSettings brush, double pressure) =>
        PressureResponse.Factor(brush, BrushDynamic.Flow, pressure);

    /// <summary>Dab-edge hardness after the pressure response (light pressure = softer edge).</summary>
    private static float HardnessAt(BrushSettings brush, double pressure) =>
        (float)Math.Clamp(
            Math.Clamp(brush.Hardness, 0, 1) * PressureResponse.Factor(brush, BrushDynamic.Hardness, pressure), 0, 1);

    /// <summary>
    /// Deterministic 0..1 hash of a dab position (never an RNG). The
    /// implementation moved to <see cref="DeterministicHash"/> when the fluid
    /// solver needed the same primitive; this stays as the name every dab
    /// dynamic here already calls, and forwards unchanged.
    /// </summary>
    private static double Hash01(float x, float y, uint salt) =>
        DeterministicHash.Unit(x, y, salt);

    /// <summary>
    /// Dab centers and pressures along the stroke, spaced by
    /// <c>Brush.Spacing × the CURRENT dab diameter</c> of arc length
    /// (floor 0.5 px), or a whole fraction of that where
    /// <see cref="SubdividesForFidelity"/> says the interval is too coarse to
    /// resolve the dab's own falloff. Spacing must follow the pressure-scaled
    /// size: light pen pressure shrinks dabs, so the step shrinks with them —
    /// otherwise a light stroke degenerates into a dotted trail of stamps.
    /// Positions and pressures are interpolated between input points, so
    /// fast strokes with sparse events still produce continuous lines.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The subdivision only ever adds dabs between the ones already there.</b>
    /// The nominal grid is still walked — the step is <c>nominal/k</c> for a
    /// whole <c>k</c> — so every dab the coarse walk placed is still placed, at
    /// the same coordinates, and nothing seeded from a dab position moves
    /// because of it. A caller that wants the paint each dab carries has to read
    /// <see cref="Dab.Fidelity"/>, which is why <see cref="WalkDabs"/> exists
    /// and this returns positions alone.
    /// </para>
    /// <para>
    /// The walk runs over <see cref="GeometryOps.Densify"/>d points rather than
    /// the raw record. A pen samples at a fixed rate, so a fast stroke arrives
    /// as widely spaced points, and walking the chords between them puts the
    /// dabs inside the curve the artist drew — the flat facet that results is
    /// wider than a thick brush and reads as the tops of individual stamps
    /// showing through the outside of a bend. The curve passes through every
    /// recorded point and breaks at deliberate corners, so a drawn rectangle
    /// keeps its corners and the record still says where the pen was.
    /// </para>
    /// </remarks>
    /// <param name="densify">
    /// A per-stroke cache for the live preview; null densifies from scratch. See
    /// <see cref="WalkDabs(Stroke, IncrementalDensify?)"/>.
    /// </param>
    public static IEnumerable<(SKPoint Pos, double Pressure)> DabPositions(
        Stroke stroke, IncrementalDensify? densify = null)
    {
        foreach (var (pos, pressure, _) in SampledDabPositions(stroke, densify))
        {
            yield return (pos, pressure);
        }
    }

    /// <summary>
    /// <see cref="DabPositions"/>, plus how many dabs each spacing interval was
    /// split into (see <see cref="SubdividesForFidelity"/>). The public
    /// overload drops that, because a caller asking where the dabs are does not
    /// care why there are more of them.
    /// </summary>
    private static IEnumerable<(SKPoint Pos, double Pressure, int Fidelity)> SampledDabPositions(
        Stroke stroke, IncrementalDensify? densify)
    {
        var pts = densify is null ? GeometryOps.Densify(stroke.Points) : densify.Of(stroke.Points);
        var brush = stroke.Brush;
        var subdivides = SubdividesForFidelity(brush);
        var first = pts[0];
        var firstPressure = Math.Max(first.Pressure, MinPressure);
        var (step, fidelity) = StepFor(brush, firstPressure, subdivides);
        yield return (new SKPoint((float)first.X, (float)first.Y), firstPressure, fidelity);
        if (pts.Count == 1) yield break;

        double acc = 0;
        var prev = first;
        for (var i = 1; i < pts.Count; i++)
        {
            var cur = pts[i];
            var d = GeometryOps.Dist(prev, cur);
            while (d > 0 && acc + d >= step)
            {
                var t = (step - acc) / d;
                var np = GeometryOps.LerpPoint(prev, cur, t);
                var pressure = Math.Max(np.Pressure, MinPressure);
                // The fidelity reported with a dab is the one the NEXT interval
                // will be walked at, exactly as the pressure-scaled step always
                // was: both are read off the dab that has just been placed.
                d -= step - acc;
                acc = 0;
                prev = np;
                (step, fidelity) = StepFor(brush, pressure, subdivides);
                yield return (new SKPoint((float)np.X, (float)np.Y), pressure, fidelity);
            }
            acc += d;
            prev = cur;
        }
    }

    /// <summary>
    /// How much paint the brush still has, this far along the stroke.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>PaintLoad said one thing and did another.</b> It is documented as
    /// "paint on the brush at the start of a stroke — below 1 the brush runs
    /// out as the stroke lengthens, which is what dry-brush is", and it was
    /// implemented as a flat multiplier on pigment, which made an oil stroke
    /// evenly forty per cent transparent from the first dab to the last. That
    /// is a transparency slider wearing a dry-brush label (B26).
    /// </para>
    /// <para>
    /// Depletion needs distance, and distance lives here rather than in
    /// <c>MediumSimulator</c> — which works off the scratch surface's coverage
    /// on purpose and never learns how the stroke was drawn. Putting it in the
    /// dab walk also means it works for a brush with no medium at all, which
    /// is what a real dry-brush is.
    /// </para>
    /// <para>
    /// Exponential, not linear: a brush does not run out at a steady rate and
    /// then stop, it gives up most of its paint early and trails off. The
    /// length scale is in brush diameters, so a big brush carries further —
    /// which is also true, and it means an artist who resizes a brush does not
    /// have to re-tune the load.
    /// </para>
    /// <para>
    /// A load of 1 returns exactly 1 at every distance, so the default is a
    /// byte-for-byte no-op and no existing drawing moves.
    /// </para>
    /// </remarks>
    internal static double LoadAt(double travelled, BrushSettings brush)
    {
        var load = Math.Clamp(brush.Medium.PaintLoad, 0, 1);
        if (load >= 1) return 1;
        if (load <= 0) return travelled > 0 ? 0 : 1;

        // Diameters of stroke the paint lasts at a load of one half.
        //
        // Small, and the reason is dab overlap. At the usual spacing a dozen
        // dabs land on any given pixel, so the mark's alpha is
        // 1-(1-a)^12 and it saturates: cutting per-dab alpha by 15% moves the
        // visible mark by under 1%. Measured — at Reach 50 a load of 0.35
        // faded from 1.000 to 0.858 over seven hundred pixels, which is not a
        // brush running out, it is a brush thinking about it. The per-dab
        // curve has to fall much further than the mark does.
        //
        // The reach is load / (1 - load) times that, not load times it (Q236).
        // Linear in the load, the slider was a cliff: at exactly 1 the brush
        // never ran out and at 0.99 it was spent inside twenty diameters, so a
        // long gentle wash was not reachable at any setting. This keeps a half
        // load where it was, lets 0.9 last nine times as long, and goes to
        // "never" continuously as the load goes to 1.
        const double Reach = 6;
        var scale = Math.Max(brush.Size, 1) * Reach * load / (1 - load);
        return Math.Exp(-travelled / scale);
    }

    public static SKColor ParseColor(string hex)
    {
        var (r, g, b) = ColorOps.HexToRgb(hex);
        return new SKColor(r, g, b);
    }
}
