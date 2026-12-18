using Lightbox.Core.Documents;
using SkiaSharp;

namespace Lightbox.App.ViewModels;

/// <summary>
/// The transform being dragged: which frames are in scope, which strokes it moves,
/// the composite-time matrix showing the drag, and the moving/staying pixel split
/// cached for the length of the gesture.
/// </summary>
/// <remarks>
/// <para>
/// Extracted from <c>MainViewModel</c> under Q78's follow-up, and it is the same
/// shape as <see cref="LivePaintSession"/>: a gesture whose state has to be raised
/// together and dropped together. Four fields spread across four partials
/// (<c>Tools.cs</c> began the session, <c>Transform.cs</c> ran it, <c>Rendering.cs</c>
/// read the preview, and the declarations sat in the hub) become one field with one
/// reset.
/// </para>
/// <para>
/// <b>The disposal contract is why this is worth a class.</b> <see cref="Parts.Owned"/>
/// separates the bitmaps this session rasterised — which it must free — from the
/// frame cache's own bitmap, borrowed when the whole frame moves and freed by the
/// cache. Getting that backwards either leaks a full-canvas bitmap per frame per
/// gesture or hands the compositor a disposed one. It was correct in the view model
/// and it was correct in exactly one place with nothing asserting it; here it is one
/// method with a test on it.
/// </para>
/// <para>
/// Building a split is deliberately <i>not</i> here. It needs the frame cache, the
/// scene size and the rasteriser, which is view-model work; this owns the storage and
/// the lifetime, which is the part that goes wrong.
/// </para>
/// </remarks>
sealed class TransformSession
{
    /// <summary>
    /// A frame's pixels split into the part the transform moves and the part it
    /// leaves behind. With no selection everything moves and <see cref="Static"/> is
    /// null, which is the ordinary case and costs no extra render at all —
    /// <see cref="Moving"/> is the frame's own cached bitmap, borrowed rather than
    /// copied, and <see cref="Owned"/> is false so it is not freed here.
    /// </summary>
    internal sealed record Parts(SKBitmap Moving, SKBitmap? Static, bool Owned);

    private readonly Dictionary<string, Parts> _parts = [];

    /// <summary>The frames the transform applies to, in scope order.</summary>
    internal List<Frame> Frames { get; } = [];

    /// <summary>
    /// The ids of <see cref="Frames"/>, built once per session: the onion asks
    /// "is this ghost's drawing moving?" per ghost per publish (Q216), and a
    /// scan of a whole layer's drawings for each one is a cost per pointer event.
    /// </summary>
    internal HashSet<string> FrameIds { get; } = [];

    /// <summary>
    /// Which strokes move, or null when everything does. Null is not merely the
    /// default — it is the fast path, and <see cref="Parts"/> borrows rather than
    /// renders when it holds.
    /// </summary>
    internal Func<Stroke, bool>? Filter { get; private set; }

    /// <summary>
    /// The gizmo's current shape, in document space, or null when nothing is being
    /// previewed.
    /// </summary>
    /// <remarks>
    /// A transform used to show only its outline: the drawing sat still under a
    /// moving box, and the artist did not see the result until they pressed Enter.
    /// Judging a rotation from a rectangle is guesswork, and the same argument the
    /// live-stroke preview settled applies here — what you are making has to be
    /// visible while you make it.
    ///
    /// This is a <b>composite-time</b> matrix and nothing else. The stroke record is
    /// mapped once, on apply, by <c>CommitTransformCore</c>. Re-mapping N frames of
    /// geometry on every pointer event would be both slow and destructive of undo;
    /// moving finished pixels for one frame is neither.
    /// <para>
    /// <b>In surface pixels (B516)</b>, the space the moving bitmaps and the
    /// ants are in: the gizmo hands over a stroke-space matrix and
    /// <c>PreviewTransform</c> converts it on the way in. On paper grown left
    /// or up the two differ by the page's corner, and a stroke-space matrix
    /// repainted the wrong region, so the drag showed nothing until release.
    /// </para>
    /// </remarks>
    internal SKMatrix? Preview { get; set; }

    /// <summary>
    /// The band grid being previewed: a source crop and where it goes (Q184).
    /// </summary>
    /// <remarks>
    /// A list rather than a matrix because a band scale is not one affine map —
    /// it is one per band, and that is the whole reason it can do something a
    /// scale cannot. Empty in every other mode, which is what the pass builder
    /// keys on. In surface pixels, like <see cref="Preview"/> (B516).
    /// </remarks>
    internal IReadOnlyList<(SKRectI Source, SKMatrix Matrix)> BandPasses { get; set; } = [];

    /// <summary>
    /// The cage warp being previewed, as the mesh the renderer draws (Q199).
    /// Null in every other mode and while the lattice is untouched.
    /// </summary>
    internal Lightbox.Raster.PassMesh? CageMesh { get; set; }

    /// <summary>
    /// <see cref="CageMesh"/> in surface pixels, for the renderer (B516).
    /// </summary>
    /// <remarks>
    /// Two copies rather than one, unlike the matrix, because the commit reads
    /// the mesh back against the lattice's box in stroke coordinates to
    /// resample imported pixels. The same object as <see cref="CageMesh"/>
    /// whenever the page's corner is zero.
    /// </remarks>
    internal Lightbox.Raster.PassMesh? CageMeshOnSurface { get; set; }

    /// <summary>
    /// Where the cage's last preview put pixels, so the next one can repaint
    /// where they were as well as where they now are. A cage may carry pixels
    /// outside the box, which the band preview's "the box bounds the change"
    /// cannot assume.
    /// </summary>
    internal SKRectI? CageDirty { get; set; }

    /// <summary>
    /// Doc-space bounds of everything the gesture moves, render reach included
    /// — or null when the moving pixels cannot be bounded from the stroke
    /// record (a raster baseline or a placement moves with the layer), in
    /// which case the preview repaints the whole canvas as it always did.
    /// </summary>
    /// <remarks>
    /// What makes the preview bounded work (invariant 6). The preview used to
    /// invalidate the whole canvas per pointer event, which on a large
    /// document is a full recomposite per event — paced to the present rate,
    /// so the drag read as a slideshow exactly where a brush stroke stays
    /// live. With the bounds known, each event repaints only where the moving
    /// pixels were and where they now are.
    /// </remarks>
    internal SKRect? MovingBounds { get; set; }

    /// <summary>
    /// The box the gizmo is drawn around — what a move snaps to the guides.
    /// </summary>
    /// <remarks>
    /// <b>B225, and deliberately not <see cref="MovingBounds"/>.</b> That one
    /// is a repaint-region optimisation and returns null whenever the moving
    /// content is not bounded by strokes alone — a frame with a baseline, or
    /// with placements on it — because then the whole layer bitmap moves and
    /// there is no smaller region to repaint. Snapping against it would have
    /// worked on a clean drawing and silently done nothing on a painted one,
    /// which is the worst shape a snap can have.
    ///
    /// <para>
    /// This is the rect the artist can actually see the handles around, which
    /// is the only box it makes sense to line up against a guide.
    /// </para>
    /// </remarks>
    internal SKRect? SnapBounds { get; set; }

    /// <summary>
    /// The id of the drawing this session is <em>borrowing</em> — set when the
    /// gesture opened on a held cel that a commit must key rather than write
    /// through. Null when the cel has a drawing of its own.
    /// </summary>
    /// <remarks>
    /// The record must not change until the commit. Keying when the session
    /// opened was the obvious place and the wrong one: Ctrl+T raises the gizmo
    /// before the artist has done anything, so it put a drawing on the
    /// timeline for a tool that was merely picked up, and Escape left it
    /// there. The preview is not an edit (invariant 1), so an abandoned
    /// transform has to leave the document exactly as it found it.
    /// </remarks>
    /// <remarks>
    /// One entry per layer: with several layers picked, each can be standing on
    /// a hold of its own, and each is keyed on its own row.
    /// </remarks>
    internal List<(string LayerId, string FrameId)> HeldToKey { get; } = [];

    /// <summary>Take the scope for a new gesture, replacing any previous one.</summary>
    internal void Begin(IEnumerable<Frame> frames, Func<Stroke, bool>? filter)
    {
        Frames.Clear();
        Frames.AddRange(frames);
        FrameIds.Clear();
        foreach (var f in Frames) FrameIds.Add(f.Id);
        Filter = filter;
        // Asked afresh with the scope: a hold recorded under "this cel" and
        // kept through a widening to the whole layer was keyed at the commit,
        // and the copy moved instead of the drawing the hold showed.
        HeldToKey.Clear();
    }

    /// <summary>Drop the whole session — scope, filter, preview and cached splits.</summary>
    internal void End()
    {
        Frames.Clear();
        FrameIds.Clear();
        Filter = null;
        MovingBounds = null;
        SnapBounds = null;
        HeldToKey.Clear();
        ClearPreview();
    }

    /// <summary>
    /// Drop the preview and every split cached for it, freeing the bitmaps this
    /// session rendered and leaving the borrowed ones alone.
    /// </summary>
    /// <summary>Drop the non-matrix previews: the band passes and the cage mesh.</summary>
    internal void ClearBands()
    {
        BandPasses = [];
        CageMesh = null;
        CageMeshOnSurface = null;
        CageDirty = null;
    }

    internal void ClearPreview()
    {
        Preview = null;
        foreach (var parts in _parts.Values)
        {
            if (!parts.Owned) continue;
            parts.Moving.Dispose();
            parts.Static?.Dispose();
        }
        _parts.Clear();
        foreach (var (_, sheet) in _ghostSheets.Values) sheet.Dispose();
        _ghostSheets.Clear();
        foreach (var sheet in _retiredSheets) sheet.Dispose();
        _retiredSheets.Clear();
    }

    /// <summary>
    /// One bitmap per layer holding every ghost that follows the drag,
    /// composited once, keyed by which ghosts went into it.
    /// </summary>
    /// <remarks>
    /// <b>Q216, and the perf-warden's measurement.</b> Ghosts that follow the
    /// drag all move by the same matrix, so drawing each through it resampled a
    /// whole-canvas bitmap per ghost per pointer event — about 2 ms each at
    /// 960×540 against 0.5 ms for the untransformed blit they had been. Composited
    /// first, they are one resample however deep the onion goes. A sheet whose
    /// key goes stale mid-session (the onion settings changed) is retired rather
    /// than disposed, because a publish may still be reading it; retired sheets
    /// go when the splits do.
    /// </remarks>
    private readonly Dictionary<string, (int Key, SKBitmap Sheet)> _ghostSheets = [];

    private readonly List<SKBitmap> _retiredSheets = [];

    internal SKBitmap? GhostSheet(string layerId, int key) =>
        _ghostSheets.TryGetValue(layerId, out var have) && have.Key == key ? have.Sheet : null;

    internal void RememberGhostSheet(string layerId, int key, SKBitmap sheet)
    {
        if (_ghostSheets.TryGetValue(layerId, out var old)) _retiredSheets.Add(old.Sheet);
        _ghostSheets[layerId] = (key, sheet);
    }

    /// <summary>The split already built for this frame during this gesture, if any.</summary>
    internal Parts? Cached(string frameId) => _parts.TryGetValue(frameId, out var parts) ? parts : null;

    /// <summary>Keep a split for the rest of the gesture, and take over freeing it.</summary>
    internal void Remember(string frameId, Parts parts) => _parts[frameId] = parts;
}
