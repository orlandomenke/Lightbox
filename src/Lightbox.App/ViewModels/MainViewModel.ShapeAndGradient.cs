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
    // ---- gradient tool ------------------------------------------------------


    /// <summary>The axis the canvas overlay draws while dragging (document coordinates).</summary>
    public event Action<(double X, double Y)?, (double X, double Y)?>? GradientAxisChanged;

    internal Stroke? LiveGradient => _liveGradient;

    internal Stroke? LiveGradientForTests => _liveGradient;

    internal Stroke? LiveShapeForTests => _liveShape;

    /// <summary>
    /// Whether anything being dragged right now would actually reach the
    /// screen.
    /// </summary>
    /// <remarks>
    /// The condition the compositor tests, named once so it can be asserted.
    /// A tool that renders a preview nothing composites looks correct at every
    /// call site and shows nothing, which is how the shape tool shipped.
    /// </remarks>
    internal bool LivePreviewIsVisible =>
        _live.Scratch is not null
        && (_liveShape is not null
            || _liveGradient is not null
            || TextSessionActive
            || _strokeBuilder.IsActive);

    public void BeginGradient(double x, double y)
    {
        if (RefusedOnMovedLayer("The gradient")) return;
        if (ActiveTool != ToolId.Gradient || IsPlaying) return;
        if (!CanEdit(ActiveLayer, "fill on it")) return;
        // A brand-new document has no gradients, and telling someone who just
        // picked the gradient tool to go and make one first is a dead end. A
        // fresh Gradient is already black to white, which is the ramp anyone
        // would have made by hand.
        if (GradientDocker.SelectedGradient is null) GradientDocker.AddGradientCommand.Execute(null);
        if (GradientDocker.SelectedGradient is not { } gradient)
        {
            AiStatus = "Could not create a gradient to paint with.";
            return;
        }
        CommitSwatchEdit();
        // Last of the steps the press can push, so a click with no drag can
        // hand the key back — DiscardStep only ever takes the newest step.
        if (PaintTargetOrKey() is null) return;

        // B216. The shape tool beside this one has snapped its corners since it
        // shipped and this never snapped anything, for no reason either tool
        // could name — the two are the same gesture, an anchor and a dragged
        // far end, and a ramp whose axis is meant to run along a guide is at
        // least as common as a rectangle whose corner is.
        (x, y) = SnappedPoint(x, y);

        _liveGradient = new Stroke
        {
            Tool = ToolKind.Gradient,
            GradientId = gradient.Id,
            Color = ColorHex,
            Brush = new BrushSettings { Opacity = GradientOpacity, AntiAlias = AntiAliasing },
            Points = [new StrokePoint(x, y, 1), new StrokePoint(x, y, 1)],
            // Stamped onto the stroke like a brush stroke's, so unlocking the
            // layer later cannot repaint what is already down.
            AlphaLocked = ActiveLayer.AlphaLocked,
            Label = "gradient",
        };
        if (PrepareClipForSelection() is { } clip) _liveGradient.ClipId = clip.Id;

        _live.EnsureScratch(Scene.Width, Scene.Height);
        RenderGradientPreview();
        PublishSnapshot();
    }

    /// <param name="snapAngle">
    /// Shift. A gradient's angle is the whole of it, and a ramp meant to be
    /// level almost never lands level by hand.
    /// </param>
    public void MoveGradient(double x, double y, bool snapAngle = false)
    {
        if (_liveGradient is not { } stroke) return;
        // The guides first, then Shift. Shift rotates the axis onto a fixed
        // angle and would otherwise be undone by a guide pulling the end back
        // off it; this order means the two compose the way they read — snap to
        // the guide, then straighten if asked.
        if (!snapAngle) (x, y) = SnappedPoint(x, y);
        stroke.Points[1] = GradientEnd(stroke, x, y, snapAngle);
        RenderGradientPreview();
        RequestSnapshot();
    }

    /// <summary>
    /// How far apart the snapped angles are, in degrees.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Fifteen, so the four squares and the four diagonals are all on it and
    /// there is still somewhere to put an angle between them. A gradient's
    /// angle is a continuous quantity being nudged onto a nice value, which is
    /// why it is finer than the forty-five a shape and a pen use — there, Shift
    /// means "level, upright or true diagonal", and offering eight more
    /// directions in between makes it miss.
    /// </para>
    /// <para>
    /// <b>B218 corrected what this used to claim.</b> It said "the same number
    /// the guide lock uses, for the same reason", and only the first half was
    /// true: <c>Snapper.LockDegrees</c> is also fifteen and is not a step at all
    /// — it is how far off a stroke's heading may be and still count as meant
    /// for a guide. A tolerance and a lattice are different things that happened
    /// to share a number, and a comment asserting a shared reason is how two
    /// constants come to be changed together by someone who believes it.
    /// </para>
    /// </remarks>
    public const double GradientSnapDegrees = 15;

    private static StrokePoint GradientEnd(Stroke stroke, double x, double y, bool snapAngle)
    {
        if (!snapAngle) return new StrokePoint(x, y, 1);
        // The arithmetic is Snapper.OnNearestAngle's (B218); the fifteen is this
        // tool's, and the constant above says why.
        var anchor = stroke.Points[0];
        var (sx, sy) = Snapper.OnNearestAngle(anchor.X, anchor.Y, x, y, GradientSnapDegrees);
        return new StrokePoint(sx, sy, 1);
    }

    public void EndGradient(double x, double y, bool snapAngle = false)
    {
        if (_liveGradient is not { } stroke) return;
        if (!snapAngle) (x, y) = SnappedPoint(x, y);
        stroke.Points[1] = GradientEnd(stroke, x, y, snapAngle);
        ClearLiveGradient(); // clears the preview; the record gets the stroke below

        if (PaintTarget() is not { } target) return;
        var dx = stroke.Points[1].X - stroke.Points[0].X;
        var dy = stroke.Points[1].Y - stroke.Points[0].Y;
        // A click with no drag has no axis. Committing it would paint a
        // degenerate shader over the whole layer, which is never the intent.
        if (dx * dx + dy * dy < 1.0)
        {
            TakeBackUnusedKey(); // the press may have keyed a hold for nothing
            AiStatus = "Drag to set the gradient's direction and length.";
            return;
        }

        var clip = PrepareClipForSelection();
        if (clip is not null) stroke.ClipId = clip.Value.Id;

        FreezeSampledBackdrop(stroke);
        RememberDocumentBrush();
        // B382: a rigged layer poses the ramp's axis too, so an axis dragged
        // on the posed picture is carried back to rest like a drawn stroke —
        // after the freeze, which reads where the mark is on screen.
        Skinning.UnposeDrawnStroke(stroke, Doc, target, CurrentFrameIndex, _cache.Rig);
        AppendToFrameRender(target, stroke);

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
                    StrokeListIn(doc, frameId)?.Add(inDocument);
                },
                revert: doc =>
                {
                    inDocument = RemoveStrokeById(doc, frameId, stroke.Id) ?? inDocument;
                    if (clip is { } c && addedClip) doc.ClipRegions.Remove(c.Id);
                },
                affectedFrameId: frameId,
                // B327, the same declaration the brush commit makes: the revert
                // removes one stroke, so the pixels that can move are the ones
                // that stroke could reach.
                repaintBounds: RepaintBoundsOf(stroke));
        }
        finally
        {
            _committingScopedEdit = false;
        }
        _dirtyThumbIds.Add(target.Id);
        _publish.InvalidateWholeCanvas();
        PublishSnapshot();
        RefreshThumbnails();
        AiStatus = $"Laid down “{GradientDocker.SelectedGradient?.Name}”.";
    }

    /// <summary>Abandon the drag — Escape, or capture lost.</summary>
}
