using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lightbox.Ai;
using Lightbox.App.Input;
using Lightbox.App.Rendering;
using Lightbox.App.Services;
using Lightbox.Core.Documents;
using Lightbox.Core.Geometry;
using Lightbox.Core.Inbetween;
using Lightbox.Core.Projects;
using Lightbox.Core.Serialization;
using Lightbox.Core.Timeline;
using Lightbox.Raster;
using SkiaSharp;

namespace Lightbox.App.ViewModels;

/// <summary>Part of MainViewModel — see MainViewModel.cs.</summary>
/// <remarks>
/// Split out of <c>MainViewModel.cs</c> under Q78, which was 13,628 lines across 61
/// sections. Every field this file uses is either declared here — meaning no other
/// section touches it — or in the shared-state block at the top of
/// <c>MainViewModel.cs</c>. See <c>docs/DESIGN-mainviewmodel-decomposition.md</c>.
/// </remarks>
public partial class MainViewModel
{
    // ---- fill tool -------------------------------------------------------------

    [ObservableProperty]
    private double _fillTolerance = 32;

    /// <summary>Openings up to this many pixels still count as closed ("connected").</summary>
    [ObservableProperty]
    private double _fillGapPx = 4;

    /// <summary>Overfill (+) or underfill (−) the region by pixels.</summary>
    [ObservableProperty]
    private double _fillGrowPx = 2;

    /// <summary>Sample every visible layer (fill what LOOKS empty) instead of only the active one.</summary>
    [ObservableProperty]
    private bool _smartFill = true;

    // Every one of these changes what a click would flood, so the ghost
    // outline under the pointer is wrong the instant it moves. Found while
    // measuring the preview: the trace was only ever forgotten on a document
    // change, so an artist who nudged the tolerance and watched the outline saw
    // it sit still — the one thing a preview must not do, since its whole claim
    // is that it shows what the click will take.
    partial void OnFillToleranceChanged(double value) => ForgetFillPreviewRegion();

    partial void OnFillGapPxChanged(double value) => ForgetFillPreviewRegion();

    partial void OnFillGrowPxChanged(double value) => ForgetFillPreviewRegion();

    partial void OnSmartFillChanged(bool value) => ForgetFillPreviewRegion();

    /// <summary>Insert the fill under the line work (tucks beneath the line); off = fill on top, preserving lines.</summary>
    [ObservableProperty]
    private bool _fillBelowLines = true;

    /// <summary>
    /// Where a "below line work" fill belongs in the stroke list.
    ///
    /// Index 0 was the obvious answer and the wrong one: it put the fill under
    /// EVERYTHING, so a second fill disappeared beneath the first, and a fill
    /// made after erasing was wiped by the eraser it had been slipped behind.
    /// Both read to the artist as "the fill did nothing".
    ///
    /// The rule that holds instead: go under the line work, but no further
    /// back than the last stroke that would swallow you. Only a brush stroke
    /// is line work to tuck beneath; a fill, a gradient or an eraser already
    /// on the layer is content this fill must sit on top of — an eraser
    /// especially, because it removed what was there when it ran, and putting
    /// later content underneath makes it delete something that never existed.
    /// </summary>
    internal static int UnderLineWorkIndex(IReadOnlyList<Stroke> strokes)
    {
        for (var i = strokes.Count - 1; i >= 0; i--)
        {
            if (strokes[i].Tool != ToolKind.Brush) return i + 1;
        }
        return 0;
    }

    /// <summary>Fill tool click: flood at a document position, record a fill stroke.</summary>
    /// <summary>
    /// A colour was dragged from the swatch onto the canvas. Fills there,
    /// choosing the sensible method rather than making the artist pick one:
    /// inside a selection the selection is the region, otherwise it is a
    /// flood fill from the dropped point. The colour becomes the current
    /// colour too — dragging it out is a statement of intent.
    /// </summary>
    public void DropColorAt(string hex, double x, double y)
    {
        if (IsPlaying) return;
        if (!CanEdit(ActiveLayer, "fill on it")) return;

        ColorHex = hex;

        // Inside a selection, the selection is obviously the region the
        // artist means — filling only the contiguous patch under the drop
        // point would be a strange reading of the gesture. Outside one, fall
        // back to a flood fill from where it landed.
        if (HasSelection && SelectionContainsPoint(x, y))
        {
            FillWholeSelection();
            return;
        }
        FillAtInternal(x, y);
    }

    private bool SelectionContainsPoint(double x, double y)
    {
        if (_selectionContours.Count == 0) return false;
        // The contours are surface pixels and (x, y) is a stroke coordinate (B515).
        using var path = BrushEngine.PathFromContours(_selectionContours);
        return path.Contains((float)(x - Scene.Left), (float)(y - Scene.Top));
    }

    /// <summary>Fill every pixel of the current selection, as one undo step.</summary>
    private void FillWholeSelection() =>
        StrokeOverWholeSelection(ToolKind.Fill, ColorHex, ActiveSwatchId, "fill-selection");

    /// <summary>
    /// Lay one region-shaped stroke over the whole selection, as one undo step.
    /// </summary>
    /// <remarks>
    /// <b>B173.</b> The fill and the clear are the same operation with a
    /// different <see cref="ToolKind"/>, so they share a body rather than the
    /// clear being a copy that drifts. Both go through the record — invariant 1
    /// and invariant 3 — which is what makes undo free and what stops "delete"
    /// meaning something the reload cannot reproduce.
    /// </remarks>
    /// <param name="swatchId">
    /// Null for the eraser and for the background fill: a swatch reference
    /// exists so recolouring a palette entry moves the art with it, and neither
    /// of these is art in that sense — the eraser has no colour at all, and
    /// Backspace means "the background as it is now" rather than "follow this
    /// swatch forever".
    /// </param>
    /// <summary>
    /// A stroke whose outline is the selection, ready to be performed — or
    /// null when nothing is selected.
    /// </summary>
    /// <remarks>
    /// Split out of <see cref="StrokeOverWholeSelection"/> so a capture can
    /// build the same carve without performing it as its own undo step
    /// (Q173). One construction, so the shape a Delete leaves behind and the
    /// shape *Make symbol* leaves behind cannot drift apart.
    /// </remarks>
    private Stroke? StrokeShapedLikeTheSelection(
        ToolKind tool, string color, string? swatchId, string label)
    {
        if (_selectionContours.Count == 0) return null;
        // The contours are the mask's, in surface pixels; a stroke is written
        // in stroke coordinates. Copied as they were, a fill or a Delete on
        // paper grown left or up landed the grown distance from the
        // selection and was then clipped to it, leaving most of it undone (B515).
        var contours = ToDocument(_selectionContours);
        var stroke = new Stroke
        {
            Tool = tool,
            Color = color,
            SwatchId = swatchId,
            PaletteId = swatchId is null ? null : ActivePaletteId,
            Brush = new BrushSettings { Opacity = 1, AntiAlias = AntiAliasing },
            Points = [.. contours[0]],
            Holes = contours.Count > 1 ? contours.Skip(1).ToList() : null,
            Label = label,
        };
        if (PrepareClipForSelection() is { } clip) stroke.ClipId = clip.Id;
        return stroke;
    }

    private void StrokeOverWholeSelection(
        ToolKind tool, string color, string? swatchId, string label)
    {
        if (_selectionContours.Count == 0) return;
        // Filling the selection is a mark, so the hold setting decides (Q197).
        // Delete clearing the boxed region is an edit of what the hold shows —
        // the same gesture as cutting it — so it keys a copy to clear from.
        if (PaintTargetOrKey(editsWhatTheHoldShows: tool == ToolKind.ClearRegion) is not { } target) return;
        var scene = Scene;

        if (StrokeShapedLikeTheSelection(tool, color, swatchId, label) is not { } stroke)
        {
            TakeBackUnusedKey();
            return;
        }

        // B382: on a posed layer the selection was drawn over the posed
        // picture; the record keeps rest geometry.
        Skinning.UnposeDrawnStroke(stroke, Doc, target, CurrentFrameIndex, _cache.Rig);
        // B236, the area form: clearing a selection that held nothing is the
        // same act as rubbing out blank canvas, so it is recorded the same way
        // — which is to say not at all. A fill always adds paint and never asks.
        // Not on a posed drawing (B382): AppendToFrameRender rebuilds its
        // render instead of appending, which disposes the bitmap a probe
        // would hold; a clear there is recorded like any other mark.
        // With the paper's corner, as the picture was rendered: see CommitStroke.
        var erasure = IsErasure(stroke) && !_cache.Rig.IsPosed(target)
            ? StrokeChangeProbe.Open(stroke, _cache.Get(target, scene.Width, scene.Height), PaperCorner)
            : null;

        AppendToFrameRender(target, stroke);

        if (erasure?.ChangedNothing() == true)
        {
            DiscardErasureThatDidNothing(stroke);
            AiStatus = "There was nothing in the selection to clear.";
            return;
        }

        _committingScopedEdit = true;
        try
        {
            _editor.Perform(_ => StrokesOf(target).Add(stroke));
        }
        finally
        {
            _committingScopedEdit = false;
        }
        _dirtyThumbIds.Add(target.Id);
        _publish.InvalidateWholeCanvas();
        PublishSnapshot();
        RefreshThumbnails();
        AiStatus = tool == ToolKind.ClearRegion
            ? "Cleared the selection."
            : $"Filled the selection with {color}.";
    }

    /// <summary>
    /// Delete: clear what is inside the selection, leaving the outline up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B173, and the precedence is the decided part.</b> A live marquee wins
    /// and the selected lines are the fallback — Photoshop's rule, and the one
    /// an artist arrives with. It is worth writing down that this goes
    /// <em>against</em> the precedent next door: <see cref="NudgeSelection"/>
    /// asks the line selection first and says why. So the two keys disagree
    /// about which selection they mean, knowingly.
    /// </para>
    /// <para>
    /// The cost of that disagreement is real and is why <b>B171 had to land
    /// first</b>: Delete silently changes meaning while a stale marquee is up,
    /// and before B171 a marquee could be left up by a document the artist had
    /// already closed. With selections scoped to their document, a marquee
    /// being up is something the artist did to *this* drawing.
    /// </para>
    /// <para>
    /// The outline stays after the clear, because the next thing an artist does
    /// with an emptied region is usually put something else in it.
    /// </para>
    /// </remarks>
    [RelayCommand]
    private void DeleteSelectionContents()
    {
        if (IsPlaying) return;
        // The Bone tool first, ahead of both selections: with the armature in
        // hand, the thing on screen with selection chrome is a bone, and
        // Delete erasing the drawing underneath it instead would be the key
        // acting on something the artist cannot currently see is selected.
        // Same shape as B173 — the decision lives in the command, where the
        // Configure window can rebind it, not in a branch in the key handler.
        if (ArmatureEditMode && HasSelectedBone)
        {
            DeleteSelectedBone();
            return;
        }
        // A selected guide next, and ahead of the marquee for the bone's own
        // reason (B355): the thing on screen wearing selection chrome is the
        // guide, and Delete erasing the drawing underneath it instead would be
        // the key acting on something the artist cannot see is selected.
        //
        // Here rather than in the key handler, which is the whole of B173: a
        // branch on Key.Delete in the view is invisible to the Configure
        // window, so an artist who rebinds Delete would not have rebound this.
        // The command is what the registry points at, so the command decides.
        if (HasSelectedGuide)
        {
            RemoveSelectedGuideCommand.Execute(null);
            return;
        }
        if (HasSelection)
        {
            if (!CanEdit(ActiveLayer, "erase on it")) return;
            StrokeOverWholeSelection(ToolKind.ClearRegion, ColorHex, null, "clear-selection");
            return;
        }
        DeleteSelectedLinesCommand.Execute(null);
    }

    /// <summary>
    /// Backspace: flood the selection with the background colour.
    /// </summary>
    /// <remarks>
    /// <b>B173.</b> The counterpart to <see cref="DeleteSelectionContents"/>,
    /// and deliberately a *fill* rather than an erase — the two keys differ in
    /// what is left behind, which is the whole reason both exist. No fallback
    /// when nothing is selected: Backspace has never meant anything on the
    /// canvas, so there is no established behaviour to preserve, and inventing
    /// one here would be a second decision smuggled in beside the asked-for one.
    /// </remarks>
    [RelayCommand]
    private void FillSelectionWithBackground()
    {
        if (IsPlaying) return;
        if (!HasSelection) return;
        if (!CanEdit(ActiveLayer, "fill on it")) return;
        StrokeOverWholeSelection(
            ToolKind.Fill, BackgroundColorHex, null, "fill-selection-background");
    }

    /// <param name="invertSmart">
    /// Shift was held. Fill the other way from whatever the option currently
    /// says — a one-click override, not a setting change, so the option is
    /// still where it was for the next fill.
    /// </param>
    public void FillAt(double x, double y, bool invertSmart = false)
    {
        if (RefusedOnMovedLayer("The fill")) return;
        if (ActiveTool != ToolId.Fill) return;
        FillAtInternal(x, y, invertSmart);
    }

    /// <summary>
    /// The fill itself, without the tool check — a colour dropped on the
    /// canvas fills whatever tool happens to be selected.
    /// </summary>
    /// <summary>
    /// The region a fill at this point would flood — the one function behind
    /// the click and the hover preview, the pick ring's principle: a preview
    /// computed separately from the thing it previews breaks quietly in the
    /// case nobody tested.
    /// </summary>
    /// <param name="sampleTarget">
    /// The frame to sample when smart fill is off. The click passes the paint
    /// target (which may key a held cel); the preview passes the exposed frame
    /// read-only, because a hover must never edit the timeline.
    /// </param>
    private FloodFill.Result? FillRegion(double x, double y, bool invertSmart, Frame? sampleTarget)
    {
        var scene = Scene;
        SKBitmap? owned = null;
        try
        {
            var smart = SmartFill ^ invertSmart;
            SKBitmap sample;
            if (smart)
            {
                owned = CompositeVisibleLayers();
                sample = owned;
            }
            else if (sampleTarget is { } target)
            {
                // At the playhead's cel (B382): a posed drawing is a different
                // picture at every position, and the one the artist clicked
                // on is the one under the playhead, not cel 0's.
                sample = _cache.Get(target, scene.Width, scene.Height, celIndex: CurrentFrameIndex);
            }
            else
            {
                return null;
            }

            var (seedX, seedY) = ToSurface(x, y);
            return FloodFill.Fill(
                sample,
                seedX,
                seedY,
                new FloodFill.Options(FillTolerance, FillGapPx, FillGrowPx),
                SelectionMask(scene.Width, scene.Height));
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private void FillAtInternal(double x, double y, bool invertSmart = false)
    {
        if (IsPlaying) return;
        if (!CanEdit(ActiveLayer, "fill on it")) return;
        // Q197: the bucket is a mark that takes its boundaries from the drawing
        // it lands on. On a blank page there are no boundaries — a click inside
        // a held character's shirt would flood the whole frame — and filling
        // the held lines' shape onto a page without the lines leaves a
        // silhouette. Colouring held line art means the lines and the colour on
        // this frame, so the bucket starts from a copy whatever the setting.
        if (PaintTargetOrKey(editsWhatTheHoldShows: true) is not { } target) return;

        // Held Shift flips it for this click only. A line-art layer over a
        // painted background wants smart fill nine times out of ten and
        // the active layer alone on the tenth; going to the options bar
        // and back for that one is the interruption worth removing.
        var result = FillRegion(x, y, invertSmart, target);
        if (result is null)
        {
            TakeBackUnusedKey(); // a fill that filled nothing keeps no key
            AiStatus = "Nothing fillable at that spot.";
            return;
        }

        var stroke = new Stroke
        {
            Tool = ToolKind.Fill,
            Color = ColorHex,
            SwatchId = ActiveSwatchId,
            PaletteId = ActivePaletteId,
            Brush = new BrushSettings { Opacity = 1, AntiAlias = AntiAliasing },
            // Out of surface space: a fill is a stroke, and a stroke's
            // points are the record's coordinates (invariant 1).
            Points = ToDocument([result.Outer])[0],
            Holes = result.Holes.Count > 0 ? ToDocument(result.Holes) : null,
            Label = "fill",
        };
        var clip = PrepareClipForSelection();
        if (clip is not null) stroke.ClipId = clip.Value.Id;
        // B382: the region was traced on the posed picture; the record keeps
        // rest geometry, and the render re-poses it back onto the same pixels.
        Skinning.UnposeDrawnStroke(stroke, Doc, target, CurrentFrameIndex, _cache.Rig);
        var below = FillBelowLines;

        // Fill-above stamps incrementally onto the cached frame. Fill-below
        // cannot: the fill goes under the line work, and the cached bitmap is
        // already flattened, so drawing it underneath would put any earlier
        // fill or gradient on top of the new one. It repaints instead — see
        // after the edit, which is where it has to happen.
        if (!below) AppendToFrameRender(target, stroke);

        var frameId = target.Id;
        var addedClip = false;
        _committingScopedEdit = true;
        try
        {
            // B415: what undo takes out is what redo puts back — the stroke as it
            // is in the document, not as it was made, which can differ once a
            // structural undo has swapped the document for a copy.
            var inDocument = stroke;
            _editor.PerformDelta(
                apply: doc =>
                {
                    if (clip is { } c) addedClip = doc.ClipRegions.TryAdd(c.Id, c.Region);
                    var list = StrokeListIn(doc, frameId);
                    if (list is null) return;
                    if (below) list.Insert(UnderLineWorkIndex(list), inDocument);
                    else list.Add(inDocument);
                },
                revert: doc =>
                {
                    inDocument = RemoveStrokeById(doc, frameId, stroke.Id) ?? inDocument;
                    if (clip is { } c && addedClip) doc.ClipRegions.Remove(c.Id);
                },
                affectedFrameId: frameId,
                // B327. A fill's Points ARE its outer contour — out of surface
                // space, per invariant 1 — so its reach is its real extent, and
                // the holes are inside it by construction. True of the
                // fill-below path too: the insert goes under the line work, but
                // the revert still takes out one stroke.
                repaintBounds: RepaintBoundsOf(stroke));
        }
        finally
        {
            _committingScopedEdit = false;
        }

        // B343. The fill is in the record now, so the drawing can be rebuilt
        // over the rectangle it covers rather than thrown away and re-stamped
        // whole — the same patch B327 built for undo, which replays the strokes
        // that reach a region in record order and therefore puts the fill back
        // at the depth the insert gave it.
        //
        // <b>After the edit, and that is the whole of the fix.</b> This call
        // used to sit above, beside the append, where the record did not yet
        // contain the stroke: a region repaint there would have rebuilt the
        // rectangle from a drawing with no fill in it. Bounds could not be
        // passed until it moved, so it dropped the frame and the next publish
        // re-rasterized every stroke — 61.8 ms against 5.6 for the same fill
        // placed above the lines.
        //
        // The bounds are the ones the undo step already declares: a fill's
        // points ARE its outer contour, so its reach is its real extent.
        if (below) InvalidateFrameRender(frameId, RepaintBoundsOf(stroke));

        _dirtyThumbIds.Add(target.Id);
        PublishSnapshot();
        RefreshThumbnails();
    }

    /// <summary>
    /// Every visible layer composited over transparency at the playhead —
    /// "what the eye sees minus the paper". Caller owns the returned bitmap.
    /// </summary>
    private SKBitmap CompositeVisibleLayers()
    {
        var scene = Scene;
        // B392: held until the compose is done; see FrameBitmapCache.HoldFetches.
        using var hold = _cache.HoldFetches();
        using var image = SceneRenderer.Compose(
            scene.Width, scene.Height, VisiblePasses(), SkiaSharp.SKColors.Transparent);
        return SKBitmap.FromImage(image);
    }

    /// <summary>
    /// The visible layers at the playhead, in order, as compositing passes.
    /// </summary>
    /// <remarks>
    /// Separated from <see cref="CompositeVisibleLayers"/> so the eyedropper's
    /// one-pixel read can compose the same stack at a different size. Building
    /// the list twice would be two answers to "what is visible", and the pointer
    /// preview drifting from the click it predicts is precisely the failure that
    /// makes a preview worse than none.
    /// <para>
    /// <b>Call it inside <see cref="FrameBitmapCache.HoldFetches"/>.</b> The
    /// bitmaps in the list belong to the cache, and building the list can evict
    /// the ones fetched earlier in it (B392).
    /// </para>
    /// </remarks>
    private List<RenderPass> VisiblePasses()
    {
        var scene = Scene;
        var passes = new List<RenderPass>();
        for (var layerIndex = 0; layerIndex < scene.Layers.Count; layerIndex++)
        {
            var layer = scene.Layers[layerIndex];
            if (!scene.IsLayerVisible(layer)) continue;
            if (layer.IsAdjustment)
            {
                if (EffectPasses.AdjustmentPass(scene, layerIndex, CurrentFrameIndex, _cache) is { } adj)
                {
                    passes.Add(adj);
                }
                continue;
            }
            if (LayerPass(scene, layerIndex) is { } pass) passes.Add(pass);
        }
        if (EffectPasses.SceneStackPass(scene, CurrentFrameIndex) is { } grade) passes.Add(grade);
        return passes;
    }

    /// <summary>
    /// One drawn layer as the compositor sees it at the playhead, or null when it
    /// shows nothing there.
    /// </summary>
    /// <remarks>
    /// Its own method so the layer pick (<see cref="PickLayerAt"/>) asks "what does
    /// this layer show here" with the same answer the fill and the eyedropper get:
    /// the cel the hold shows, masks, clipping and effects included. Same rule as
    /// <see cref="VisiblePasses"/>: call it inside <c>HoldFetches</c>.
    /// </remarks>
    private RenderPass? LayerPass(Scene scene, int layerIndex)
    {
        var layer = scene.Layers[layerIndex];
        var frame = ExposureSheet.ExposedFrame(layer, CurrentFrameIndex);
        if (frame is null) return null;
        var shapes = LayerShapes.For(scene, layerIndex, CurrentFrameIndex);
        if (shapes is { Count: 0 }) return null;
        return new RenderPass(
            _cache.Get(frame, scene.Width, scene.Height, celIndex: CurrentFrameIndex), null, LayerMotionRender.Opacity(layer, CurrentFrameIndex),
            SceneRenderer.ToSkia(layer.BlendMode),
            Matrix: LayerMotionRender.Matrix(layer, CurrentFrameIndex),
            Shapes: LayerShapes.Resolve(shapes, _cache, scene.Width, scene.Height, CurrentFrameIndex),
            Effect: EffectPasses.SelfFilter(layer, CurrentFrameIndex),
            Style: EffectPasses.SelfStyle(layer, CurrentFrameIndex));
    }

    /// <summary>
    /// One pixel of the visible composite, composed into a 1×1 surface.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Invariant 6 is why this exists at all.</b> The obvious implementation
    /// is <see cref="CompositeVisibleLayers"/> and a <c>GetPixel</c>, and it is
    /// what the eyedropper's click does — affordable once per click and a full
    /// canvas composite per pointer event, which is the definition of the
    /// performance regression the invariant names. Composing into a 1×1 surface
    /// costs one clipped draw call per layer instead, so the work is
    /// proportional to the layer count and not to the canvas.
    /// </para>
    /// <para>
    /// <b>Composed rather than blended by hand.</b> Reading one pixel out of
    /// each layer and mixing them here would be a second implementation of
    /// layer opacity and blend modes, which would agree with the renderer until
    /// somebody added a mode. Moving the sample point into the transform keeps
    /// the real compositor as the only thing that knows how layers stack.
    /// </para>
    /// </remarks>
    private SKColor SampleVisibleComposite(int x, int y)
    {
        // B392: without this, playback's eviction freed each layer as the next
        // one was fetched, and the compose read the freed pixels.
        using var hold = _cache.HoldFetches();
        using var image = SceneRenderer.Compose(
            1, 1, VisiblePasses(), SkiaSharp.SKColors.Transparent,
            SKMatrix.CreateTranslation(-x, -y));
        using var pixel = SKBitmap.FromImage(image);
        return pixel.GetPixel(0, 0);
    }
}
