using CommunityToolkit.Mvvm.Input;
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
        // Flat, or so small a short stroke would be millions of pixels on the
        // layer: the dab walk is linear in arc length (sensitivity, on review).
        if (!placement.TryInverse(0, 0, out _, out _)
            || Math.Abs(placement.ScaleX * placement.ScaleY) < LayerMotionOps.MinScale * LayerMotionOps.MinScale)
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
        var cover = Rendering.ParallaxTransform.CoverPlane(rect, placed);
        // A large keyed scale would widen a dab's rect far past the paper;
        // nothing is drawn there, so the repaint stops at it (leak-hunter).
        var page = new SkiaSharp.SKRectI(Scene.Left, Scene.Top, Scene.Left + Scene.Width, Scene.Top + Scene.Height);
        return cover.IntersectsWith(page) ? SkiaSharp.SKRectI.Intersect(cover, page) : rect;
    }

    // ---- the Motion docker (Q305 answers 7 and 8) ----------------------------------

    private MotionPanelViewModel? _layerMotionPanel;

    /// <summary>The Motion docker's view model, made when first asked for.</summary>
    public MotionPanelViewModel LayerMotionPanel
    {
        get
        {
            if (_layerMotionPanel is not null) return _layerMotionPanel;
            _layerMotionPanel = new MotionPanelViewModel(this);
            // Shut, it is not refreshed on frame changes; opening it catches up.
            Workspace.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(WorkspaceViewModel.MotionDockerVisible) && Workspace.MotionDockerVisible)
                    NotifyLayerMotion();
            };
            return _layerMotionPanel;
        }
    }

    [RelayCommand]
    private void ToggleMotionDocker() =>
        Workspace.MotionDockerVisible = !Workspace.MotionDockerVisible;

    /// <summary>The layer the Motion docker shows, or null on a document with none.</summary>
    internal Layer? MotionLayer => Scene.Layers.Count == 0 ? null : ActiveLayer;

    private bool ActiveLayerHasMotion => Scene.Layers.Count > 0 && ActiveLayer.Motion is not null;

    /// <summary>The active layer's keyed frames, for the ruler's third mark.</summary>
    public IReadOnlySet<int> LayerMotionKeyedFrames =>
        Scene.Layers.Count == 0 ? new SortedSet<int>() : new SortedSet<int>(LayerMotionOps.KeyedFrames(ActiveLayer));

    /// <summary>
    /// One edit to a layer's keys, as one undo step. The drawings are not
    /// touched — only where and how strongly they are drawn — so no frame's
    /// content is invalidated; the pass specs carry the new placement.
    /// </summary>
    /// <returns>False when the layer refuses edits (locked, or another reason <c>CanEdit</c> gives).</returns>
    internal bool EditLayerMotion(Layer layer, string label, Action<Layer> edit)
    {
        if (!CanEdit(layer, "key it")) return false;
        var id = layer.Id;
        _editor.Perform(doc =>
        {
            if (doc.Scene.Layers.Find(l => l.Id == id) is { } target) edit(target);
        }, label: label, frameContentUnchanged: true);
        NotifyLayerMotion();
        PublishSnapshot();
        return true;
    }

    /// <summary>
    /// Place a never-placed pivot before the first turn or scale key, on the
    /// centre of what the layer shows at that frame, or the canvas centre when
    /// it shows nothing. Called inside the keying edit, so it is part of the
    /// same undo step, and computed once and stored — never re-derived at render.
    /// </summary>
    internal void SeedPivot(Layer layer, LayerChannel channel, int frame)
    {
        if (!LayerMotionOps.NeedsPivot(layer, channel)) return;
        var page = new SkiaSharp.SKRect(Scene.Left, Scene.Top, Scene.Left + Scene.Width, Scene.Top + Scene.Height);
        var drawing = Lightbox.Core.Timeline.ExposureSheet.ExposedFrame(layer, frame);
        var box = drawing is null ? null : VisibleDrawingBounds.Of([drawing], null, page);
        var centre = box is { IsEmpty: false } b ? (b.MidX, b.MidY) : (page.MidX, page.MidY);
        var m = layer.Motion ??= new LayerMotion();
        m.PivotX ??= centre.Item1;
        m.PivotY ??= centre.Item2;
    }

    /// <summary>Key every channel of the active layer at the playhead, at the values it shows there.</summary>
    [RelayCommand]
    private void KeyLayerMotionHere()
    {
        if (Scene.Layers.Count == 0) return;
        var frame = CurrentFrameIndex;
        EditLayerMotion(ActiveLayer, "Key layer", layer =>
        {
            var at = LayerMotionOps.At(layer, frame);
            SeedPivot(layer, LayerChannel.Rotation, frame);
            LayerMotionOps.SetKey(layer, LayerChannel.Opacity, frame, at.Opacity, LayerMotionOps.DefaultEase(LayerChannel.Opacity));
            LayerMotionOps.SetKey(layer, LayerChannel.X, frame, at.X);
            LayerMotionOps.SetKey(layer, LayerChannel.Y, frame, at.Y);
            LayerMotionOps.SetKey(layer, LayerChannel.Rotation, frame, at.RotationDeg);
            LayerMotionOps.SetKey(layer, LayerChannel.ScaleX, frame, at.ScaleX);
            LayerMotionOps.SetKey(layer, LayerChannel.ScaleY, frame, at.ScaleY);
        });
        AiStatus = $"Keyed “{ActiveLayer.Name}” on frame {frame + 1}.";
    }

    /// <summary>Remove every key of the active layer at the playhead.</summary>
    [RelayCommand]
    private void ClearLayerMotionHere()
    {
        if (Scene.Layers.Count == 0) return;
        var frame = CurrentFrameIndex;
        if (!LayerMotionOps.KeyedFrames(ActiveLayer).Contains(frame))
        {
            AiStatus = $"“{ActiveLayer.Name}” has no key on frame {frame + 1}.";
            return;
        }
        EditLayerMotion(ActiveLayer, "Clear layer keys", layer =>
        {
            foreach (var channel in Enum.GetValues<LayerChannel>()) LayerMotionOps.ClearKey(layer, channel, frame);
        });
    }

    /// <summary>
    /// Re-read the Motion docker and the ruler's marks. Called from the
    /// document-changed funnel, the playhead and the layer switch, so neither
    /// holds anything that could go stale.
    /// </summary>
    internal void NotifyLayerMotion()
    {
        _layerMotionPanel?.Refresh();
        OnPropertyChanged(nameof(LayerMotionKeyedFrames));
        OnPropertyChanged(nameof(ActiveLayerOpacity));
    }

    /// <summary>
    /// The Layers docker's opacity slider on a layer whose opacity is keyed:
    /// the value is keyed at the playhead, live and without an undo step per
    /// tick, exactly as the slider sets an unkeyed layer's opacity.
    /// </summary>
    private bool SlideKeyedOpacity(double fraction)
    {
        if (ActiveLayer.Motion?.Opacity is not { IsAnimated: true }) return false;
        LayerMotionOps.SetKey(ActiveLayer, LayerChannel.Opacity, CurrentFrameIndex, fraction,
            LayerMotionOps.EaseAt(ActiveLayer, LayerChannel.Opacity, CurrentFrameIndex) ?? LayerMotionOps.DefaultEase(LayerChannel.Opacity));
        _layerMotionPanel?.Refresh();
        OnPropertyChanged(nameof(LayerMotionKeyedFrames));
        return true;
    }
}
