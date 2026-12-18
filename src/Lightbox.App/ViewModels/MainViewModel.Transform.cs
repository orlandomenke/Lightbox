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
    // ---- move tool ---------------------------------------------------------------

    /// <summary>
    /// A move in progress: where it started and how far it has come.
    /// </summary>
    /// <remarks>
    /// A move is a transform session with the handles left off. That is not a
    /// shortcut — it is the same operation, so it gets the same live preview
    /// (composite-time, one matrix, no geometry touched until the release),
    /// the same selection filter, the same scopes and the same single undo
    /// step. Re-implementing translation next to it would be a second way for
    /// the drawing to move, and the two would drift.
    /// </remarks>
    private (double X, double Y)? _moveAnchor;

    private (double X, double Y) _moveDelta;

    public bool MoveActive => _moveAnchor is not null;

    /// <summary>
    /// Pick the drawing up.
    /// </summary>
    /// <param name="wholeLayer">
    /// Move every drawing on the layer by the same amount, rather than the one
    /// under the playhead. Shifting a finished cycle sideways is a real job
    /// and doing it a frame at a time is not a job anybody finishes.
    /// </param>
    public bool BeginMove(double x, double y, bool wholeLayer)
    {
        // A placed symbol under the cursor wins, and only when the grab is on
        // the drawing rather than on the whole layer. Moving a placement is an
        // edit to two numbers on the placement; moving the drawing rewrites
        // stroke coordinates. They are different operations that happen to
        // share a gesture, and which one you get is decided by what you
        // grabbed — the same way it is in Photoshop.
        if (!wholeLayer && BeginPlacementMove(x, y)) return true;

        // B403: the gesture's scope, not the artist's setting — it ends with
        // the session (OnTransformActiveChanged) and the setting is untouched.
        SetGestureScope(wholeLayer ? TransformScope.ActiveLayerAllFrames : TransformScope.ActiveCel);
        if (!BeginTransform(gizmo: false))
        {
            SetGestureScope(null);
            return false;
        }
        _moveAnchor = (x, y);
        _moveDelta = default;
        if (wholeLayer) SayHowManyDrawingsMove("Moving");
        else AiStatus = "Moving this drawing — hold Ctrl to move the whole layer";
        return true;
    }

    /// <summary>
    /// Pick up the picked lines. Returns whether a session started.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B223, and it is the paragraph <c>MainViewModel.StrokeActions</c> has
    /// carried since the Arrow shipped.</b> That file says, in as many words,
    /// that the move "would get live preview and one-undo-step-per-drag from
    /// BeginTransform / PreviewTransform / CommitTransformAffine, and reusing
    /// that here looked obvious. It is not available yet: every TransformScope
    /// is a set of cels, and there is no scope meaning 'these strokes inside
    /// this cel'." The scope was never the obstacle — <c>TransformSession</c>
    /// has taken a stroke filter all along, and the marquee has used it. What
    /// was missing was a filter built from the line selection, which is one
    /// method.
    /// </para>
    /// <para>
    /// <b>The filter is passed explicitly rather than derived</b>, and that is
    /// the one place this departs from Q97's precedence. A menu command asks
    /// "what is selected"; a drag asks "what am I holding", and those differ
    /// when a marquee is up somewhere else. Letting the marquee outrank the
    /// line under the pointer would make a direct-manipulation drag move
    /// something the artist is not touching.
    /// </para>
    /// </remarks>
    public bool BeginLineMove(double x, double y)
    {
        if (StrokeSelectionFilter() is not { } lines) return false;

        // A line lives on one drawing, so the scope is that drawing —
        // ScopeIsPinnedToThisCel makes CollectTransformFrames agree without
        // this having to set the property and restart anything.
        if (!BeginTransform(gizmo: false, filter: lines)) return false;
        _moveAnchor = (x, y);
        _moveDelta = default;
        AiStatus = $"Moving {TransformSubject}";
        return true;
    }

    /// <summary>
    /// Take hold of what is inside the marquee, because Ctrl was held on it.
    /// Returns whether a session opened.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The same three lines as <see cref="BeginLineMove"/>, and that is the
    /// point (Q104).</b> A second way to drag artwork about would be a second
    /// set of bugs — its own undo step, its own snapping, its own idea of what
    /// Shift means. This opens the ordinary transform session with no gizmo and
    /// lets <see cref="UpdateMove"/> and <c>EndMove</c> do the rest, so the
    /// guides, the axis lock and the one undo entry all arrive for free.
    /// </para>
    /// <para>
    /// <b>The filter is derived rather than passed.</b>
    /// <c>DerivedTransformFilter</c> already answers "the strokes this marquee
    /// contains" when there is a selection — it is what a gizmo transform uses
    /// — so asking for it by name would be a second implementation of the
    /// precedence that method exists to own.
    /// </para>
    /// <para>
    /// Both refusals are here rather than in the canvas, so a test can put the
    /// pointer outside the marquee with no window attached: the canvas asks and
    /// acts on the answer, which is the division every other gesture on it uses.
    /// </para>
    /// </remarks>
    public bool BeginSelectionMove(double x, double y)
    {
        if (!HasSelection || !InsideSelection(x, y)) return false;
        if (!BeginTransform(gizmo: false)) return false;
        _moveAnchor = (x, y);
        _moveDelta = default;
        AiStatus = $"Moving {TransformSubject}";
        return true;
    }

    /// <param name="axisLock">
    /// Shift: hold the move to one axis, whichever it has gone furthest along.
    /// The same thing Shift means on every other tool here.
    /// </param>
    public void UpdateMove(double x, double y, bool axisLock)
    {
        if (PlacementMoveActive)
        {
            UpdatePlacementMove(x, y, axisLock);
            return;
        }
        if (_moveAnchor is not { } anchor) return;
        var dx = x - anchor.X;
        var dy = y - anchor.Y;
        if (axisLock)
        {
            if (Math.Abs(dx) >= Math.Abs(dy)) dy = 0;
            else dx = 0;
        }
        // B225. The guides after the axis lock, so a constrained move still
        // snaps along the axis it was held to rather than being pulled off it.
        // Same order the gradient uses for Shift, and for the same reason: the
        // constraint the artist asked for out loud wins.
        (dx, dy) = SnappedMove(dx, dy);
        _moveDelta = (dx, dy);
        PreviewTransform(SKMatrix.CreateTranslation((float)dx, (float)dy));
    }

    /// <summary>
    /// Correct a move so the moving artwork lands on a guide, if one is near.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B225: the <em>bounds</em> snap, not the grab point.</b> Photoshop's
    /// Move tool does it this way and the reflex transfers, but the reason is
    /// independent of that: "line this up with the guide" is a claim about the
    /// edge of the artwork, and snapping where you happened to take hold would
    /// mean grabbing exactly the edge to align it. The grab point is the
    /// version that is simpler to build and harder to use.
    /// </para>
    /// <para>
    /// <b>Five candidates — four corners and the centre.</b> Corners are what
    /// an artist lines up against a ruler; the centre is what they line up
    /// against a vanishing point or the middle of a grid cell. Edge midpoints
    /// were left out because a corner already covers each edge on one axis, and
    /// nine candidates competing for one drag is how a snap starts feeling
    /// like it is arguing with you.
    /// </para>
    /// <para>
    /// <b>The smallest correction wins.</b> Every candidate is offered to
    /// <c>SnappedPoint</c> — B216's shared helper, so this obeys the same
    /// guides, the same tolerance and the same on/off switch as everything
    /// else, rather than inventing a second kind of snapping. The one that
    /// moves least is the one the hand was closest to meaning.
    /// </para>
    /// <para>
    /// <b>Bounded.</b> <see cref="TransformSession.SnapBounds"/> is computed
    /// once when the session opens, so a pointer move costs five point-snaps
    /// against the guide list and no geometry — not work proportional to the
    /// drawing, which is what invariant 6 forbids in a per-event path.
    /// </para>
    /// </remarks>
    private (double X, double Y) SnappedMove(double dx, double dy)
    {
        if (!SnapToGuides || Scene.Guides is not { Count: > 0 }) return (dx, dy);
        if (_transform.SnapBounds is not { } bounds) return (dx, dy);

        (double X, double Y)[] candidates =
        [
            (bounds.Left, bounds.Top), (bounds.Right, bounds.Top),
            (bounds.Left, bounds.Bottom), (bounds.Right, bounds.Bottom),
            (bounds.MidX, bounds.MidY),
        ];

        var bestDistance = double.MaxValue;
        (double X, double Y) best = (dx, dy);
        foreach (var (cx, cy) in candidates)
        {
            var landedX = cx + dx;
            var landedY = cy + dy;
            var (snappedX, snappedY) = SnappedPoint(landedX, landedY);
            var correctionX = snappedX - landedX;
            var correctionY = snappedY - landedY;
            // Nothing was near enough to pull this candidate anywhere.
            if (correctionX == 0 && correctionY == 0) continue;

            var distance = correctionX * correctionX + correctionY * correctionY;
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            best = (dx + correctionX, dy + correctionY);
        }
        return best;
    }

    /// <summary>Put it down. One undo step for the whole drag, or nothing at all.</summary>
    public void EndMove()
    {
        if (PlacementMoveActive)
        {
            EndPlacementMove();
            return;
        }
        if (_moveAnchor is null) return;
        var (dx, dy) = _moveDelta;
        _moveAnchor = null;
        _moveDelta = default;
        // A click that went nowhere is a click, not an edit. Committing it
        // would put an identity transform in the history for every stray tap.
        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9)
        {
            CancelMove();
            return;
        }
        CommitTransformAffine(0, 0, 1, 1, 0, dx, dy);
        TransformActive = false;
    }

    public void CancelMove()
    {
        if (PlacementMoveActive)
        {
            CancelPlacementMove();
            return;
        }
        _moveAnchor = null;
        _moveDelta = default;
        if (TransformActive) CancelTransform();
    }

    /// <summary>Begin moving selected guides.</summary>
    public void BeginGuidesMove()
    {
        if (_selectionManager.SelectedGuideIds.Count == 0) return;
        _guidesMoveDelta = (0, 0);
        AiStatus = $"Moving {_selectionManager.SelectedGuideIds.Count} guide(s)";
    }

    /// <summary>
    /// Move the selected guides by the delta since the last pointer event.
    /// </summary>
    /// <remarks>
    /// Live on the record and accumulated, which is <see cref="DragGuide"/> for
    /// a group — the same reason it gives: a pointer move arrives every few
    /// milliseconds, so recording each one would bury the last real edit under
    /// fifty identical nudges. It has to be added rather than assigned; the
    /// canvas reports the change since the previous event and advances its own
    /// anchor, and assigning keeps only the final increment (B109).
    /// </remarks>
    public void UpdateGuidesMove(double dx, double dy)
    {
        foreach (var guide in SelectedGuides())
        {
            guide.X += dx;
            guide.Y += dy;
        }
        _guidesMoveDelta = (_guidesMoveDelta.X + dx, _guidesMoveDelta.Y + dy);
        // The view only, for the same reason as DragGuide (B353) — and this is
        // the group case of exactly that, as the remark above already says.
        // NotifyGuides would publish a frame and re-flatten every taped
        // reference strip once per pointer event; EndGuidesMove records the
        // whole move as one step.
        NotifyGuidesView();
    }

    /// <summary>Close a group guide drag: the whole of it becomes one undo step.</summary>
    public void EndGuidesMove()
    {
        var (dx, dy) = _guidesMoveDelta;
        _guidesMoveDelta = default;
        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9) return;
        MoveGuidesBy(dx, dy);
    }

    /// <summary>
    /// The selected guides that may actually be moved.
    /// </summary>
    /// <remarks>
    /// A locked guide is skipped, the way <see cref="MoveGuide"/> and
    /// <see cref="DragGuide"/> both skip one. Locking exists so a perspective
    /// set can be leaned on without being knocked out of place, and a group
    /// move that ignored it would be the one gesture that could.
    ///
    /// <para>
    /// <b>B215 removed the index lookup this used to do</b>, and with it the
    /// case it could not defend against: an id that names no guide resolves to
    /// nothing, where an index that no longer names the guide it was taken from
    /// resolves to a different one and moves it.
    /// </para>
    /// </remarks>
    private List<Guide> SelectedGuides()
    {
        var guides = Scene.Guides;
        if (guides is null || guides.Count == 0) return [];
        var picked = new List<Guide>();
        foreach (var guide in guides)
        {
            if (!_selectionManager.IsGuideSelected(guide.Id)) continue;
            if (guide.Locked) continue;
            picked.Add(guide);
        }
        return picked;
    }

    private (double X, double Y) _guidesMoveDelta;

    /// <summary>Record a finished group guide move as one step.</summary>
    /// <remarks>
    /// Rewound first and then replayed forward, which is what
    /// <see cref="EndGuideDrag"/> does and for the same reason: the guides are
    /// already sitting at the end of the drag, so undo has to return them to
    /// where they were picked up rather than to the last pointer event. The
    /// guides are found by id each time the step runs, not held by reference
    /// or by index (B413): undoing a structural edit replaces the document, so
    /// a held guide is no longer the one on screen, and removing a guide moves
    /// the indices.
    /// </remarks>
    private void MoveGuidesBy(double dx, double dy)
    {
        var moved = SelectedGuides();
        if (moved.Count == 0) return;

        foreach (var guide in moved)
        {
            guide.X -= dx;
            guide.Y -= dy;
        }
        var ids = moved.Select(g => g.Id).ToHashSet();
        IEnumerable<Guide> Moved(Doc d) => d.Scene.Guides?.Where(g => ids.Contains(g.Id)) ?? [];
        _editor.PerformDelta(
            d =>
            {
                foreach (var guide in Moved(d))
                {
                    guide.X += dx;
                    guide.Y += dy;
                }
                NotifyGuidesView();
            },
            d =>
            {
                foreach (var guide in Moved(d))
                {
                    guide.X -= dx;
                    guide.Y -= dy;
                }
                NotifyGuidesView();
            });
        NotifyGuidesView();
    }

    /// <summary>Begin moving selected reference boxes.</summary>
    public void BeginRefBoxesMove()
    {
        if (_selectionManager.SelectedRefBoxIndices.Count == 0) return;
        _refBoxesMoveDelta = (0, 0);
        AiStatus = $"Moving {_selectionManager.SelectedRefBoxIndices.Count} reference box(es)";
    }

    /// <summary>
    /// Move the selected reference boxes by the delta since the last pointer
    /// event.
    /// </summary>
    /// <remarks>
    /// Live and accumulated, for the reason on <see cref="UpdateGuidesMove"/>.
    /// </remarks>
    public void UpdateRefBoxesMove(double dx, double dy)
    {
        foreach (var cell in SelectedRefBoxes())
        {
            cell.Dx += dx;
            cell.Dy += dy;
        }
        _refBoxesMoveDelta = (_refBoxesMoveDelta.X + dx, _refBoxesMoveDelta.Y + dy);
        AfterReferenceChange();
    }

    /// <summary>Close a group box drag: the whole of it becomes one undo step.</summary>
    public void EndRefBoxesMove()
    {
        var (dx, dy) = _refBoxesMoveDelta;
        _refBoxesMoveDelta = default;
        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9) return;
        MoveRefBoxesBy(dx, dy);
    }

    private (double X, double Y) _refBoxesMoveDelta;

    /// <summary>The selected boxes on the active sheet.</summary>
    private List<ReferenceCell> SelectedRefBoxes()
    {
        if (ActiveReference?.Cells is not { Count: > 0 } cells) return [];
        var picked = new List<ReferenceCell>();
        foreach (var index in _selectionManager.SelectedRefBoxIndices)
        {
            if (index < 0 || index >= cells.Count) continue;
            picked.Add(cells[index]);
        }
        return picked;
    }

    /// <summary>Record a finished group box move as one step.</summary>
    /// <remarks>
    /// <para>
    /// <c>Dx</c>/<c>Dy</c>, which is what <see cref="MoveReferenceCell"/>
    /// moves, and the distinction is the whole of this method. A cell's
    /// <c>X</c>/<c>Y</c> are the window onto the sheet in sheet pixels — moving
    /// those scrolls the photograph inside the box and leaves the box where it
    /// was, which is a different operation and destroys the registration the
    /// pivot exists to hold. They are also <c>int</c>, so a drag reported in
    /// fractions of a pixel would be rounded away a frame at a time.
    /// </para>
    /// <para>
    /// Rewound and replayed like the guides, for the reason on
    /// <see cref="MoveGuidesBy"/>, and finding the cells afresh for the same
    /// one: a cell has no id, so by its strip's id and its place in the strip.
    /// </para>
    /// </remarks>
    private void MoveRefBoxesBy(double dx, double dy)
    {
        var moved = SelectedRefBoxes();
        if (moved.Count == 0) return;

        foreach (var cell in moved)
        {
            cell.Dx -= dx;
            cell.Dy -= dy;
        }
        var places = (Scene.References ?? [])
            .SelectMany(strip => strip.Cells.Select((cell, index) => (strip.Id, index, cell)))
            .Where(p => moved.Contains(p.cell))
            .Select(p => (p.Id, p.index))
            .ToList();
        IEnumerable<ReferenceCell> Moved(Doc d) => places
            .Select(p => d.Scene.References?.Find(r => r.Id == p.Id) is { } r && p.index < r.Cells.Count ? r.Cells[p.index] : null)
            .OfType<ReferenceCell>();
        _editor.PerformDelta(
            d =>
            {
                foreach (var cell in Moved(d))
                {
                    cell.Dx += dx;
                    cell.Dy += dy;
                }
                NotifyReference();
            },
            d =>
            {
                foreach (var cell in Moved(d))
                {
                    cell.Dx -= dx;
                    cell.Dy -= dy;
                }
                NotifyReference();
            });
        AfterReferenceChange();
    }

    /// <summary>Begin moving selected anchors.</summary>
    public void BeginAnchorsMove()
    {
        if (_selectionManager.SelectedAnchorIds.Count == 0) return;
        _anchorsMoveDelta = (0, 0);
        AiStatus = $"Moving {_selectionManager.SelectedAnchorIds.Count} anchor(s)";
    }

    /// <summary>Update anchor move by the delta since the last pointer event.</summary>
    public void UpdateAnchorsMove(double dx, double dy)
    {
        _anchorsMoveDelta = (_anchorsMoveDelta.X + dx, _anchorsMoveDelta.Y + dy);
        RequestSnapshot();
    }

    /// <summary>Commit anchor moves.</summary>
    public void EndAnchorsMove()
    {
        var (dx, dy) = _anchorsMoveDelta;
        _anchorsMoveDelta = default;
        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9) return;
        MoveAnchorsBy(dx, dy);
        // Once per gesture, at the close — with a dressed variant on screen a
        // moved anchor is a pixel change now (Q143), and the worn overlay
        // cache re-renders itself off the editor revision at the publish this
        // triggers.
        AttachmentsMayHaveMoved();
    }

    private (double X, double Y) _anchorsMoveDelta;

    /// <summary>Apply movement delta to selected anchors.</summary>
    private void MoveAnchorsBy(double dx, double dy)
    {
        var selectedAnchorIds = _selectionManager.SelectedAnchorIds.ToList();
        if (selectedAnchorIds.Count == 0) return;

        var layerId = ActiveLayer.Id;
        var frame = CurrentFrameIndex;

        _editor.PerformDelta(
            doc =>
            {
                if (doc.Scene.Layers.FirstOrDefault(l => l.Id == layerId) is not { } layer) return;
                var anchors = Anchors.ResolvedAt(doc.Scene, frame);
                foreach (var anchorId in selectedAnchorIds)
                {
                    if (anchors.TryGetValue(anchorId, out var point))
                    {
                        // `with`, so the aim survives a group move — this is the
                        // second move path beside WriteRig, and it dropped the
                        // angle until an adversarial pass caught it.
                        Anchors.SetAcross(
                            layer, frame, 1, anchorId,
                            point with { X = point.X + dx, Y = point.Y + dy });
                    }
                }
                OnPropertyChanged(nameof(RigMarks));
            },
            doc =>
            {
                if (doc.Scene.Layers.FirstOrDefault(l => l.Id == layerId) is not { } layer) return;
                var anchors = Anchors.ResolvedAt(doc.Scene, frame);
                foreach (var anchorId in selectedAnchorIds)
                {
                    if (anchors.TryGetValue(anchorId, out var point))
                    {
                        Anchors.SetAcross(
                            layer, frame, 1, anchorId,
                            point with { X = point.X - dx, Y = point.Y - dy });
                    }
                }
                OnPropertyChanged(nameof(RigMarks));
            });
    }

    /// <summary>Begin moving selected collision shapes.</summary>
    public void BeginShapesMove()
    {
        if (_selectionManager.SelectedShapeIds.Count == 0) return;
        _shapesMoveDelta = (0, 0);
        AiStatus = $"Moving {_selectionManager.SelectedShapeIds.Count} shape(s)";
    }

    /// <summary>Update collision shape move by the delta since the last pointer event.</summary>
    public void UpdateShapesMove(double dx, double dy)
    {
        _shapesMoveDelta = (_shapesMoveDelta.X + dx, _shapesMoveDelta.Y + dy);
        RequestSnapshot();
    }

    /// <summary>Commit collision shape moves.</summary>
    public void EndShapesMove()
    {
        var (dx, dy) = _shapesMoveDelta;
        _shapesMoveDelta = default;
        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9) return;
        MoveShapesBy(dx, dy);
    }

    private (double X, double Y) _shapesMoveDelta;

    /// <summary>Apply movement delta to selected collision shapes.</summary>
    private void MoveShapesBy(double dx, double dy)
    {
        var selectedShapeIds = _selectionManager.SelectedShapeIds.ToList();
        if (selectedShapeIds.Count == 0) return;

        var layerId = ActiveLayer.Id;
        var frame = CurrentFrameIndex;

        _editor.PerformDelta(
            doc =>
            {
                if (doc.Scene.Layers.FirstOrDefault(l => l.Id == layerId) is not { } layer) return;
                var shapes = CollisionShapes.ResolvedAt(doc.Scene, frame);
                foreach (var shapeId in selectedShapeIds)
                {
                    if (shapes.TryGetValue(shapeId, out var box))
                    {
                        CollisionShapes.SetAcross(layer, frame, 1, shapeId, new Core.Documents.ShapeBox(box.X + dx, box.Y + dy, box.W, box.H));
                    }
                }
                OnPropertyChanged(nameof(RigMarks));
            },
            doc =>
            {
                if (doc.Scene.Layers.FirstOrDefault(l => l.Id == layerId) is not { } layer) return;
                var shapes = CollisionShapes.ResolvedAt(doc.Scene, frame);
                foreach (var shapeId in selectedShapeIds)
                {
                    if (shapes.TryGetValue(shapeId, out var box))
                    {
                        CollisionShapes.SetAcross(layer, frame, 1, shapeId, new Core.Documents.ShapeBox(box.X - dx, box.Y - dy, box.W, box.H));
                    }
                }
                OnPropertyChanged(nameof(RigMarks));
            });
    }

    partial void OnTransformScopeChanged(TransformScope value)
    {
        // Changing scope mid-session re-collects under the new scope.
        if (TransformActive) BeginTransform();
    }

    /// <summary>
    /// Whether the scope is pinned to this cel because a line selection is
    /// what is being transformed.
    /// </summary>
    /// <remarks>
    /// <b>B223.</b> A line selection is a set of stroke ids, and a stroke lives
    /// in exactly one drawing — so "all layers at this frame" or "the whole
    /// animation" would collect a hundred cels and find the picked lines in one
    /// of them. That is not a wider transform, it is the same transform with
    /// ninety-nine frames that resolve to nothing, and a scope control offering
    /// it would be describing work it cannot do.
    ///
    /// <para>
    /// Only when the lines are actually the subject: a marquee outranks them
    /// (Q97), and a marquee legitimately spans cels, so the scope stays live.
    /// </para>
    /// </remarks>
    public bool ScopeIsPinnedToThisCel => !HasSelection && HasStrokeSelection;

    /// <summary>Why the scope control is not offering its other options.</summary>
    public string ScopePinnedReason =>
        ScopeIsPinnedToThisCel
            ? "Scope is this drawing while lines are picked — a line lives on one drawing."
            : "";

    /// <summary>
    /// The drawings the session judges and previews by — a posed frame as
    /// the canvas shows it at the playhead, every other frame as it is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B381.</b> The record holds a rigged drawing at rest; what the artist
    /// boxes, drags and reads the gizmo against is the posed picture. So the
    /// marquee's classification, the box round the drawing, the moving/static
    /// preview split and the crossing test all read this view, and the commit
    /// writes back through <c>Skinning.PoseSpaceMover</c>. A frame that
    /// renders at rest at this playhead — unrigged, or exposed somewhere the
    /// pose does not reach — is handed back as itself, and that branch is the
    /// one every ordinary document takes.
    /// </para>
    /// <para>
    /// Built once per session and per frame: posing densifies the record, and
    /// the drag asks for this on every pointer event. The view keeps the
    /// record's stroke ids, which is what lets a filter built from it answer
    /// for the record's own strokes.
    /// </para>
    /// </remarks>
    private Frame PosedForTransform(Frame frame)
    {
        if (!_cache.Rig.IsPosed(frame)) return frame;
        // The playhead can move while a gizmo session is open; a view posed
        // for the old position would then disagree with the commit, which
        // reads the pose at the position the artist is standing on.
        if (_posedViewsAt != CurrentFrameIndex)
        {
            _posedViews.Clear();
            _posedViewsAt = CurrentFrameIndex;
        }
        if (_posedViews.TryGetValue(frame.Id, out var view)) return view;
        view = Skinning.PoseFrameForRender(Doc, frame, CurrentFrameIndex, _cache.Rig);
        _posedViews[frame.Id] = view;
        return view;
    }

    private List<Frame> PosedViews(List<Frame> frames) => frames.ConvertAll(PosedForTransform);

    private readonly Dictionary<string, Frame> _posedViews = [];
    private int _posedViewsAt = -1;

    /// <summary>Distinct drawings in scope (holds share Frame instances — dedupe by id).</summary>
    private List<Frame> CollectTransformFrames()
    {
        var frames = new List<Frame>();
        var seen = new HashSet<string>();
        void Add(Frame? f)
        {
            if (f is not null && seen.Add(f.Id)) frames.Add(f);
        }
        // B223: the picked lines are on one drawing, so that is the scope
        // whatever the control last said. Asked before the switch rather than
        // as a sixth case, because it is not a scope an artist chooses — it is
        // the others becoming unavailable.
        if (ScopeIsPinnedToThisCel)
        {
            Add(ExposureSheet.ExposedFrame(ActiveLayer, CurrentFrameIndex));
            return frames;
        }
        switch (EffectiveTransformScope)
        {
            case TransformScope.ActiveCel:
                // The frame the drag SHOWS, which on a hold is the drawing the
                // cel borrows. Where the commit WRITES is a different question,
                // answered at commit time by HeldCelsNeedingKey — see
                // KeyHeldCelsForCommit. Several layers picked in the docker
                // means this frame on each of them, as Krita does.
                foreach (var layer in CelScopeLayers()) Add(ExposureSheet.ExposedFrame(layer, CurrentFrameIndex));
                break;
            case TransformScope.AllLayersAtFrame:
                foreach (var layer in Scene.Layers)
                {
                    if (Scene.IsLayerVisible(layer)) Add(ExposureSheet.ExposedFrame(layer, CurrentFrameIndex));
                }
                break;
            case TransformScope.ActiveLayerAllFrames:
                foreach (var cel in ActiveLayer.Cels) Add(cel.Frame);
                break;
            case TransformScope.CelRange:
                // Every selected cel, not the run between the first and the
                // last: a Ctrl+click selection has holes in it on purpose, and
                // transforming what an artist deselected is the one reading of
                // this scope they cannot undo by deselecting harder.
                if (CelSelection.Count > 0)
                {
                    foreach (var (layerIndex, index) in CelSelection)
                    {
                        if (layerIndex < 0 || layerIndex >= Scene.Layers.Count) continue;
                        Add(ExposureSheet.ExposedFrame(Scene.Layers[layerIndex], index));
                    }
                }
                else
                {
                    Add(ExposureSheet.ExposedFrame(ActiveLayer, CurrentFrameIndex)); // nothing marked
                }
                break;
            case TransformScope.EntireAnimation:
                foreach (var layer in Scene.Layers)
                {
                    foreach (var cel in layer.Cels) Add(cel.Frame);
                }
                break;
        }
        return frames;
    }

    // ---- the session's own undo, and leaving it --------------------------------

    /// <summary>
    /// Step the open session back one gesture; false when it is as it opened.
    /// Set by the window, which owns the gizmo the history lives in.
    /// </summary>
    internal Func<bool>? TransformUndo { get; set; }

    /// <summary>Put back the step <see cref="TransformUndo"/> last took.</summary>
    internal Func<bool>? TransformRedo { get; set; }

    /// <summary>
    /// Apply the open session from the gizmo — what Enter does. Set by the
    /// window for the same reason as <see cref="TransformUndo"/>.
    /// </summary>
    internal Action? ConfirmTransform { get; set; }

    private bool _confirmingTransform;

    /// <summary>The layer stack the session opened on, by reference.</summary>
    private Layer[] _transformLayers = [];

    /// <summary>
    /// Undo or redo while a transform is open: the session's step, never the
    /// document's.
    /// </summary>
    /// <remarks>
    /// The document is not reachable from here on purpose, even with the
    /// session's history empty. The preview is composited over the record, and
    /// an undo underneath it would change the drawing the box is round while the
    /// box stayed where it was. Escape is the way out of a session, and the
    /// status line says so rather than the key doing nothing visible.
    /// </remarks>
    private void StepTransformSession(bool undo)
    {
        var stepped = (undo ? TransformUndo : TransformRedo)?.Invoke() ?? false;
        if (!stepped)
        {
            AiStatus = undo
                ? "Nothing to undo in this transform — Escape cancels it, Enter applies it."
                : "Nothing to redo in this transform.";
        }
    }

    /// <summary>
    /// Moving off the drawing or layer a session is on applies it, as Enter would.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The owner's call. The alternative of carrying the box to the new
    /// position meant a session whose preview, pose and held-cel keying all
    /// had to be re-asked of somewhere the artist had not boxed anything;
    /// cancelling would throw away work on a scrub. Applying keeps what was
    /// done and leaves one undo step for it, so Ctrl+Z on the new frame puts
    /// the drawing back as it was before the transform.
    /// </para>
    /// <para>
    /// Called from the <em>Changing</em> half of the property, so the commit
    /// still reads the playhead and layer the session was opened on — the pose
    /// a rigged drawing is moved through, and whether a held cel needs keying,
    /// are both answered against where the artist is standing.
    /// </para>
    /// </remarks>
    private void ConfirmTransformBeforeLeaving()
    {
        if (!TransformActive || _confirmingTransform || _switchingTabs) return;
        // A layer added, deleted, merged or reordered since the session opened
        // moves the index as a consequence, not as a choice — and by then the
        // frames the session holds may be gone, or the index may name another
        // layer. Applying there would write to the wrong drawing; the box was
        // drawn round a stack that no longer exists, so it is dropped.
        if (!Scene.Layers.SequenceEqual(_transformLayers))
        {
            CancelTransform();
            return;
        }
        if (ConfirmTransform is not { } confirm) return;
        _confirmingTransform = true;
        try
        {
            confirm();
        }
        finally
        {
            _confirmingTransform = false;
        }
    }

    /// <summary>The Edit menu's two entries say which history they step.</summary>
    partial void OnTransformActiveChanged(bool value)
    {
        // However the session ended — release, Esc, a tool switch, a frame
        // change — a move's own scope ends with it (B403).
        if (!value)
        {
            SetGestureScope(null);
            EndRamp();
        }
        RefreshUndoRedo();
    }

    partial void OnCurrentFrameIndexChanging(int value) => ConfirmTransformBeforeLeaving();

    partial void OnActiveLayerIndexChanging(int value) => ConfirmTransformBeforeLeaving();

    public void CancelTransform()
    {
        if (!TransformActive) return;
        EndTransformSession();
        // The preview was composited into every published frame, so the revert
        // has to be published too. The commit path gets this for free from the
        // editor's document-changed publish; a cancel changes no document and
        // therefore publishes here — without it, Escape left the screen showing
        // the abandoned preview until something else happened to repaint
        // (found by the adversarial pass on B189's publish pacing, which made
        // the stale window longer; the hole predates it).
        _publish.InvalidateWholeCanvas();
        PublishSnapshot();
    }

    private void EndTransformSession()
    {
        TransformActive = false;
        _previewSplit = null;
        _posedViews.Clear();
        _transform.End();
        // Commit and cancel both land here, so the chrome's preview matrix
        // cannot outlive the session however it ends. On a commit the raise
        // and the contour move happen in one synchronous chain, so no frame
        // can render between them with the transform applied twice.
        TransformPreviewChanged?.Invoke(null);
        TransformEnded?.Invoke();
    }

    // ---- live transform preview -------------------------------------------------

    /// <summary>
    /// The matrix the live preview is compositing through, null when it
    /// clears. The canvas subscribes so chrome that outlines the moving
    /// pixels — the marching ants — rides the same matrix the pixels do,
    /// instead of freezing at the pre-drag position until the commit.
    /// </summary>
    public event Action<SKMatrix?>? TransformPreviewChanged;

    /// <summary>
    /// Show a band drag (Q184): the moving pixels, one band at a time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A separate entry point from <see cref="PreviewTransform"/> rather than a
    /// matrix, because a band scale is not one affine map. What arrives is the
    /// grid already decomposed by the gizmo — a source crop and the rectangle it
    /// fills — and the pass builder turns each into one pass.
    /// </para>
    /// <para>
    /// <b>The dirty region is the box, always.</b> A band scale redistributes
    /// space inside the box and never crosses it, so the box bounds the whole
    /// change — which keeps invariant 6 without having to reason about which
    /// bands moved. The box is a fraction of the canvas on the drawing this was
    /// asked for, so that is bounded work rather than a full recomposite.
    /// </para>
    /// </remarks>
    public void PreviewTransformBands(IReadOnlyList<(SKRectI Source, SKMatrix Matrix)> passes)
    {
        if (!TransformActive)
        {
            if (_transform.BandPasses.Count == 0) return;
            passes = [];
        }
        var had = _transform.BandPasses.Count > 0;
        if (!had && passes.Count == 0) return;
        _transform.BandPasses = OnSurface(passes);
        // The ants have no single matrix to ride in this mode, so they stay on
        // the record's outline rather than following a band. Better an outline
        // that has not moved than one that claims a transform it cannot express.
        TransformPreviewChanged?.Invoke(null);
        if (_transform.MovingBounds is { } box)
        {
            _publish.MarkDirty(SKRectI.Round(OnSurface(box)));
        }
        else
        {
            _publish.InvalidateWholeCanvas();
        }
        PublishSnapshot();
    }

    /// <summary>
    /// Show a cage drag (Q199): the moving pixels over the lattice's mesh.
    /// Null clears it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A third entry point beside the matrix and the band passes, because a
    /// lattice warp is neither: it is one triangle mesh, built by the gizmo
    /// once per handle move and drawn as one pass.
    /// </para>
    /// <para>
    /// <b>The dirty region is the box plus wherever the mesh lands, last time
    /// and this time.</b> A cage may push pixels past the box — a handle on
    /// the edge can be dragged outside it — so the band rule that the box
    /// bounds the change does not hold; the mesh's own bounds do, and the
    /// previous mesh's have to be repainted too or the pixels it put there
    /// would stay behind.
    /// </para>
    /// </remarks>
    public void PreviewTransformCage(Lightbox.Raster.PassMesh? mesh)
    {
        if (!TransformActive)
        {
            if (_transform.CageMesh is null) return;
            mesh = null;
        }
        if (_transform.CageMesh is null && mesh is null) return;
        _transform.CageMesh = mesh;
        var shown = _transform.CageMeshOnSurface = OnSurface(mesh);
        TransformPreviewChanged?.Invoke(null);
        var dirty = _transform.CageDirty;
        if (shown is not null)
        {
            var now = SKRectI.Ceiling(shown.Bounds);
            if (_transform.MovingBounds is { } box) now.Union(SKRectI.Round(OnSurface(box)));
            now.Inflate(2, 2);
            dirty = dirty is { } was ? SKRectI.Union(was, now) : now;
            _transform.CageDirty = now;
        }
        else
        {
            _transform.CageDirty = null;
        }
        if (dirty is { } region) _publish.MarkDirty(region);
        else _publish.InvalidateWholeCanvas();
        PublishSnapshot();
    }

    /// <summary>
    /// Show the drag. Null clears the preview and puts the pixels back where
    /// the record says they are.
    /// </summary>
    public void PreviewTransform(SKMatrix? matrix)
    {
        if (!TransformActive)
        {
            if (_transform.Preview is null) return;
            matrix = null;
        }
        // Identity is "no preview": it renders the same and skips the split.
        if (matrix is { } m && m.IsIdentity) matrix = null;
        // B516: stored and shown in surface pixels; the gizmo's is stroke-space.
        matrix = OnSurface(matrix);
        if (_transform.Preview is null && matrix is null) return;
        var before = _transform.Preview;
        _transform.Preview = matrix;
        TransformPreviewChanged?.Invoke(matrix);
        // Repaint where the moving pixels were and where they now are — the
        // stroke path's bounded-work rule (invariant 6), which this preview
        // used to break with a full-canvas invalidation per pointer event.
        // Paced to the present rate, that read as a slideshow on any document
        // where a full recomposite is slow, exactly where a brush stroke
        // stays live. Whole-canvas remains the fallback when the moving
        // pixels cannot be bounded from the stroke record.
        if ((RampDirtyRegion() ?? PreviewDirtyRegion(before, matrix)) is { } dirty)
        {
            _publish.MarkDirty(dirty);
        }
        else
        {
            _publish.InvalidateWholeCanvas();
        }
        RequestSnapshot();
    }

    /// <summary>
    /// The doc-space region one preview step changes: the session's moving
    /// bounds through the previous matrix, unioned with the same bounds
    /// through the new one. Null when the moving pixels cannot be bounded and
    /// the caller must fall back to the whole canvas.
    /// </summary>
    /// <remarks>
    /// Not clamped to the document here: <c>ComposePlan</c> already clamps,
    /// and a region that leaves the canvas entirely simply patches nothing.
    /// The two-pixel inflation is the antialias seam, the same allowance
    /// <c>SnapshotGeometry</c> makes.
    /// </remarks>
    private SKRectI? PreviewDirtyRegion(SKMatrix? before, SKMatrix? after)
    {
        if (_transform.MovingBounds is not { } strokeBounds) return null;
        // The matrices are surface-space (B516), so the bounds go there first.
        var bounds = OnSurface(strokeBounds);
        var was = before is { } b ? b.MapRect(bounds) : bounds;
        var now = after is { } a ? a.MapRect(bounds) : bounds;
        was.Union(now);
        was.Inflate(2, 2);
        return SKRectI.Ceiling(was);
    }

    /// <summary>
    /// Doc-space bounds of what a preview moves, render reach included — or
    /// null when a frame's moving pixels are not all strokes (a raster
    /// baseline or a placement rides the layer bitmap), which is the honest
    /// "cannot bound this" answer.
    /// </summary>
    /// <remarks>
    /// The reach is <see cref="BrushEngine.ReachOf"/> per stroke rather than
    /// half the brush size (what the gizmo's <c>TransformOps.Bounds</c> uses):
    /// scatter and a medium's bleed put paint past the point geometry, and a
    /// repaint region that missed it would leave crumbs of the mark behind at
    /// the old position.
    /// </remarks>
    private static SKRect? PreviewMovingBounds(
        List<Frame> frames, Func<Stroke, bool>? filter, Func<Frame, SKRect?>? pixelsMoving = null)
    {
        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        var any = false;
        foreach (var frame in frames)
        {
            // With a selection filter only strokes move and the baseline
            // stays put; without one the whole layer bitmap moves, baseline
            // and placements included, and strokes no longer bound it.
            if (filter is null && (frame.HasBaseline || frame.HasPlacements)) return null;
            // B433: the part of the baseline a selection takes moves too.
            if (filter is not null && frame.HasBaseline && pixelsMoving?.Invoke(frame) is { } pixels)
            {
                any = true;
                minX = Math.Min(minX, pixels.Left);
                minY = Math.Min(minY, pixels.Top);
                maxX = Math.Max(maxX, pixels.Right);
                maxY = Math.Max(maxY, pixels.Bottom);
            }
            foreach (var stroke in frame.Strokes)
            {
                if (filter is not null && !filter(stroke)) continue;
                // A group has no points to bound it and can carry a filter or
                // pixels that reach anywhere (Q265): the whole surface, which
                // is what null asks for. Too small a region leaves crumbs.
                if (stroke.Group is not null) return null;
                var reach = BrushEngine.ReachOf(stroke.Brush);
                foreach (var p in stroke.Points)
                {
                    any = true;
                    if (p.X - reach < minX) minX = (float)(p.X - reach);
                    if (p.Y - reach < minY) minY = (float)(p.Y - reach);
                    if (p.X + reach > maxX) maxX = (float)(p.X + reach);
                    if (p.Y + reach > maxY) maxY = (float)(p.Y + reach);
                }
            }
        }
        return any ? new SKRect(minX, minY, maxX, maxY) : null;
    }

    /// <summary>
    /// The moving/static split for one in-scope frame, built once per session
    /// and reused for every pointer event of the drag. Null when this frame
    /// cannot be previewed honestly — a partial selection over a frame that is
    /// not a stroke record — in which case the gizmo alone stands in, as it
    /// did before.
    /// </summary>
    private TransformSession.Parts? PartsFor(Frame frame)
    {
        if (_transform.Filter is null)
        {
            // Everything moves, so the layer bitmap already IS the moving part
            // and no render is needed. It is deliberately re-fetched rather
            // than remembered: the cache owns and disposes these, and a
            // remembered one becomes a dangling pointer the moment anything
            // invalidates the frame.
            // At the playhead's cel, because a rigged drawing is a different
            // picture at every position and the one under the gizmo is the
            // posed one — B381's first symptom was the rest pose sliding
            // around under a drag of the posed drawing.
            return new TransformSession.Parts(
                _cache.Get(frame, Scene.Width, Scene.Height, celIndex: CurrentFrameIndex), null, Owned: false);
        }

        if (_transform.Cached(frame.Id) is { } cached) return cached;

        TransformSession.Parts? parts;
        if (PosedForTransform(frame) is var painted && _transform.Filter is { } filter)
        {
            // B319. The preview is built from the same split the commit will
            // write, on clones, rather than from a rule of its own. Before
            // this, the two halves were "every stroke the filter catches" and
            // "everything else, plus every erasure" — a fair approximation of
            // a transform that moved whole strokes, and a description of
            // nothing at all once a stroke can be divided between them. The
            // clones are thrown away; only their pixels are wanted.
            var (moving, rest) = PreviewSplit(painted, filter);
            SKBitmap stay;
            SKBitmap? movingPixels = null;
            if (painted.PngBase64 is { Length: > 0 } && BaselineHalves(painted) is var (stayingPixels, travellingPixels))
            {
                // B433: the selection cuts the baseline as the commit will —
                // the half outside it stays under the strokes that stay, the
                // half inside it travels under the strokes that move. Drawn
                // into paper-sized surfaces through the paper's corner, as the
                // whole baseline is below.
                stay = OnThePaper(stayingPixels);
                foreach (var s in rest) FrameRasterizer.Append(stay, s);
                movingPixels = OnThePaper(travellingPixels);
                foreach (var s in moving) FrameRasterizer.Append(movingPixels, s);
            }
            else if (painted.PngBase64 is { Length: > 0 })
            {
                // The baseline stays put under a region-limited transform,
                // exactly as the commit leaves it — and it goes underneath the
                // strokes that stay, because that is the order it renders in.
                stay = new SKBitmap(new SKImageInfo(
                    Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
                using (var canvas = new SKCanvas(stay))
                {
                    canvas.Clear(SKColors.Transparent);
                    using var baseline = Lightbox.Raster.PngCodec.Decode(painted.PngBase64);
                    canvas.DrawBitmap(baseline, 0, 0);
                }
                foreach (var s in rest) FrameRasterizer.Append(stay, s);
            }
            else
            {
                stay = FrameRasterizer.Rasterize(rest, Scene.Width, Scene.Height, origin: new SkiaSharp.SKPointI(Scene.Left, Scene.Top));
            }
            parts = new TransformSession.Parts(
                movingPixels ?? FrameRasterizer.Rasterize(moving, Scene.Width, Scene.Height, origin: new SkiaSharp.SKPointI(Scene.Left, Scene.Top)), stay, Owned: true);
        }
        else
        {
            parts = null;
        }

        if (parts is not null) _transform.Remember(frame.Id, parts);
        return parts;
    }

    /// <summary>
    /// The two stroke lists a live drag draws: what travels with the gizmo,
    /// and what is left behind under it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Clones throughout, and the record is not touched.</b> A preview that
    /// edited strokes would be an edit, which invariant 1 forbids before the
    /// commit says so — these exist to be rasterized and dropped.
    /// </para>
    /// <para>
    /// <b>The erasure rule that used to live here is gone, because the split
    /// subsumes it.</b> Every erasure joined the static half whether it moved
    /// or not, so that ink it had rubbed out of staying strokes could not
    /// reappear when it left. With a crossing erasure divided into a part that
    /// travels and a part that stays, the part that stays is still sitting on
    /// the ink it erased — no special case, and no erasure wrongly pinned in
    /// place when the artist selected the whole of it.
    /// </para>
    /// </remarks>
    private (List<Stroke> Moving, List<Stroke> Staying) PreviewSplit(
        Frame painted, Func<Stroke, bool> filter)
    {
        var moving = new List<Stroke>();
        var rest = new List<Stroke>();
        // Identity: the drag has not been decided yet, so the clips are built
        // for where the ink stands. The gizmo's matrix moves the moving half's
        // pixels, so its clip must not move with it here as well.
        //
        // Built once per session, not once per frame. The split does not depend
        // on which drawing is being previewed — it inverts and re-traces a
        // canvas-sized mask, which at 4K is millions of booleans and a contour
        // walk, and a scope of "the whole animation" would have paid for it
        // once per drawing in the scope for an identical answer. The selection
        // cannot change mid-session; the canvas belongs to the transform.
        _previewSplit ??= RegionSplit(filter, new ClipTravel((x, y) => (x, y)));
        var split = _previewSplit?.For(painted);
        foreach (var stroke in painted.Strokes)
        {
            if (!filter(stroke))
            {
                rest.Add(stroke);
                continue;
            }

            // Every caught erasure is in BOTH halves, and this is the line the
            // preview cannot do without: the copy that travels carves the ink
            // it travels with, and the original standing still keeps holding
            // down what it erased in place. Dropping it from the static half —
            // which is what "the moving strokes move" naively means — reveals
            // every stroke it was rubbing out, as a ghost that appears the
            // instant the drag starts. The commit says the same thing two
            // ways: a crossing erasure keeps its original unclipped, and a
            // wholly-caught one leaves a stay copy (TransformErasures).
            if (IsErasure(stroke)) rest.Add(stroke);

            if (split?.Invoke(stroke) is { } clips)
            {
                if (!IsErasure(stroke))
                {
                    var stayed = stroke.Clone(newId: false);
                    stayed.ClipId = clips.Stayed;
                    rest.Add(stayed);
                }

                var travelling = stroke.Clone(newId: false);
                travelling.ClipId = clips.Moved;
                moving.Add(travelling);
                continue;
            }
            moving.Add(stroke);
        }
        return (moving, rest);
    }

    /// <summary>Commit a move/scale/rotate/mirror (mirror = negative scale) around a pivot.</summary>
    public void CommitTransformAffine(
        double pivotX, double pivotY,
        double scaleX, double scaleY,
        double angleRadians,
        double offsetX, double offsetY)
    {
        if (!TransformActive) return;
        // Q216: with the ramp on, the box is the last drawing's transform and
        // every other drawing takes its share of it.
        if (RampOverFrames && RampAvailable)
        {
            var box = new AffineParts(pivotX, pivotY, scaleX, scaleY, angleRadians, offsetX, offsetY);
            if (box.Mirrors)
            {
                // Refused rather than applied in full: the artist asked for a
                // ramp, and a whole-layer mirror is not a smaller version of one.
                AiStatus = "A mirror cannot be ramped — it would pass through a flat line on the way. Turn the ramp off to mirror.";
                return;
            }
            CommitTransformRamp(box);
            return;
        }
        var map = TransformOps.Affine(pivotX, pivotY, scaleX, scaleY, angleRadians, offsetX, offsetY);
        var sizeScale = Math.Sqrt(Math.Abs(scaleX * scaleY));
        var m = SKMatrix.CreateTranslation((float)-pivotX, (float)-pivotY);
        m = m.PostConcat(SKMatrix.CreateScale((float)scaleX, (float)scaleY));
        m = m.PostConcat(SKMatrix.CreateRotation((float)angleRadians));
        m = m.PostConcat(SKMatrix.CreateTranslation((float)(pivotX + offsetX), (float)(pivotY + offsetY)));
        CommitTransformCore(map, sizeScale, m);
    }

    /// <summary>Commit a four-corner perspective transform.</summary>
    public void CommitTransformPerspective(double[] srcQuad, double[] dstQuad)
    {
        if (!TransformActive) return;
        double[] h;
        try
        {
            h = TransformOps.PerspectiveCoefficients(srcQuad, dstQuad);
        }
        catch (InvalidOperationException)
        {
            AiStatus = "That corner arrangement collapses the drawing — adjust the corners and try again.";
            return;
        }
        var map = TransformOps.Perspective(srcQuad, dstQuad);
        var m = new SKMatrix(
            (float)h[0], (float)h[1], (float)h[2],
            (float)h[3], (float)h[4], (float)h[5],
            (float)h[6], (float)h[7], 1f);
        CommitTransformCore(map, 1, m);
    }

    /// <summary>
    /// Commit a band scale (Q184): space redistributed inside the box, the box
    /// itself unmoved.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Points are inserted before the map is applied, and that order is the
    /// whole of its correctness.</b> The map is piecewise-linear, so a stroke
    /// crossing a divider gains a kink — and a kink can only exist at a sampled
    /// point. Mapping first and inserting afterwards would put the bend at
    /// whichever sample was nearest, which on a coarsely sampled diagonal is
    /// tens of pixels from the line the artist dragged (measured at 150 px in
    /// <c>BandScaleTests</c>).
    /// </para>
    /// <para>
    /// <b>Identity is the baseline matrix, and raster pixels are told about
    /// it.</b> A band scale cannot be written as one affine matrix, so an
    /// imported raster baseline has nothing to resample through and its pixels
    /// stay where they are. That is said out loud rather than left to be
    /// discovered — a stroke-only transform on a frame that is half imported
    /// pixels is a surprising result, and the artist should hear it from the
    /// status line rather than from the drawing.
    /// </para>
    /// </remarks>
    public void CommitTransformBands(BandScale.Axis x, BandScale.Axis y)
    {
        if (!TransformActive) return;
        if (!x.Moves && !y.Moves)
        {
            CancelTransform();
            return;
        }

        var filter = _transform.Filter;
        var baselines = 0;
        var inserted = 0;
        foreach (var frame in _transform.Frames)
        {
            if (frame is Frame { PngBase64.Length: > 0 }) baselines++;
            // A posed drawing gets no divider vertices (B381): the dividers
            // stand in pose space while the record's points are at rest, and
            // a point inserted into a weighted stroke would have no weight —
            // the inserted vertex would stay behind when the rig moved. The
            // band map still applies to every point it has, pointwise.
            if (!ReferenceEquals(PosedForTransform(frame), frame)) continue;
            foreach (var stroke in TransformOps.StrokesOf(frame))
            {
                if (filter is not null && !filter(stroke)) continue;
                inserted += BandScale.Insert(stroke, x, y);
            }
        }

        // sizeScale 1: a band scale has a different factor per band and along
        // one axis only, so there is no single number for brush size. A
        // stretched leg keeps the weight it was drawn with, which is what
        // correcting a proportion means.
        CommitTransformCore(BandScale.Map(x, y), 1, SKMatrix.Identity);

        AiStatus = baselines > 0
            ? $"Bands applied — {inserted} point(s) added on the dividers. "
              + $"{baselines} drawing(s) carry imported pixels, which a band scale cannot resample; "
              + "those pixels stayed where they were."
            : $"Bands applied — {inserted} point(s) added on the dividers.";
    }

    /// <summary>
    /// Commit a cage warp (Q199): points inserted so straight lines can bend,
    /// the lattice's map applied, and a raster baseline resampled through the
    /// same mesh the preview drew.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Brush size is left alone, as under a band scale: a cage has a different
    /// factor at every point and along no single axis, so there is no number to
    /// carry. A bent arm keeps the line weight it was drawn with.
    /// </para>
    /// <para>
    /// A posed drawing gets no inserted points, for B381's reason — weights are
    /// per point index and an inserted point would have none — and goes
    /// through the pose-space mover like every other transform; the cage's map
    /// applies to its posed picture pointwise.
    /// </para>
    /// </remarks>
    public void CommitTransformCage(CageWarp.Lattice lattice)
    {
        if (!TransformActive) return;
        if (!lattice.Moves)
        {
            CancelTransform();
            return;
        }

        var filter = _transform.Filter;
        var inserted = 0;
        var baselines = 0;
        foreach (var frame in _transform.Frames)
        {
            if (frame is Frame { PngBase64.Length: > 0 }) baselines++;
            if (!ReferenceEquals(PosedForTransform(frame), frame)) continue;
            foreach (var stroke in TransformOps.StrokesOf(frame))
            {
                if (filter is not null && !filter(stroke)) continue;
                inserted += CageWarp.Insert(stroke, lattice);
            }
        }

        var mesh = _transform.CageMesh ?? Rendering.CanvasControl.ToPassMesh(CageWarp.MeshOf(lattice));
        var box = new SKRect((float)lattice.Left, (float)lattice.Top, (float)lattice.Right, (float)lattice.Bottom);
        CommitTransformCore(
            CageWarp.Map(lattice), 1, SKMatrix.Identity,
            baselineResample: painted => ResampleBaselineThroughMesh(painted, mesh, box));

        AiStatus = baselines > 0
            ? $"Cage applied — {inserted} point(s) added along the bend; {baselines} drawing(s) of imported pixels resampled through the cage."
            : $"Cage applied — {inserted} point(s) added along the bend.";
    }

    /// <summary>
    /// The layers a "this cel" transform covers: the active layer, and — when
    /// several are picked in the layers docker — every picked layer that is
    /// visible and editable.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The owner's request, after Krita:</b> pick two layers, Ctrl+T, and the
    /// box goes round both drawings at this frame and moves them together. It is
    /// the same frame on each layer and nothing else — not animation-aware
    /// (yet); <see cref="TransformScope.ActiveLayerAllFrames"/> and the cel range
    /// are the scopes that reach across time.
    /// </para>
    /// <para>
    /// The active layer is always one of the picks — the docker keeps it so —
    /// and it moves whatever else is true of it, because the session already
    /// refused to open on one that cannot be edited.
    /// <b>Hidden and locked picks stay where they are</b> — a hidden layer moved
    /// would be a change nobody saw, and a locked one refuses every edit — and
    /// the status line names how many were left out
    /// (<see cref="SayWhichSelectedLayersStayed"/>).
    /// </para>
    /// </remarks>
    private List<Layer> CelScopeLayers()
    {
        if (ActiveLayer is not { } active) return [];
        if (!HasMultiLayerSelection) return [active];
        return SelectedLayers
            .Where(l => ReferenceEquals(l, active) || (Scene.IsLayerVisible(l) && Scene.IsLayerEditable(l)))
            .ToList();
    }

    /// <summary>Say so when picked layers were left out of a transform.</summary>
    private void SayWhichSelectedLayersStayed()
    {
        if (EffectiveTransformScope is not TransformScope.ActiveCel || ScopeIsPinnedToThisCel) return;
        if (!HasMultiLayerSelection) return;
        var left = SelectedLayerCount - CelScopeLayers().Count;
        if (left > 0)
        {
            AiStatus = $"{left} picked layer{(left == 1 ? " is" : "s are")} hidden or locked and will not move.";
        }
    }

    /// <summary>
    /// The drawings a single-frame gesture is borrowing, one per layer, when a
    /// commit here must key those cels instead of writing through to them.
    /// Empty when every cel has a drawing of its own, when the scope covers more
    /// than this frame, or when the artist has asked to edit the held drawing.
    /// </summary>
    /// <remarks>
    /// Asked when the session opens, because that is when the answer is true
    /// of what the artist is looking at; acted on at the commit, because that
    /// is when the record is allowed to change.
    /// </remarks>
    private List<(string LayerId, string FrameId)> HeldCelsNeedingKey()
    {
        var scope = EffectiveTransformScope;
        if (scope is not (TransformScope.ActiveCel or TransformScope.CelRange)) return [];
        if (scope is TransformScope.CelRange && CelSelection.Count > 0) return [];
        if (DrawingOnAHold == HoldDrawing.EditTheHeldDrawing) return [];
        // Pinned to the active cel by a line selection, whatever is picked.
        List<Layer> layers = ScopeIsPinnedToThisCel || scope is TransformScope.CelRange
            ? [ActiveLayer]
            : CelScopeLayers();
        var held = new List<(string, string)>();
        foreach (var layer in layers)
        {
            if (layer.Cels.Count == 0) continue;
            var here = Math.Clamp(CurrentFrameIndex, 0, layer.Cels.Count - 1);
            if (layer.Cels[here].Frame is not null) continue; // a drawing of its own
            if (ExposureSheet.ExposedFrame(layer, here) is { } exposed) held.Add((layer.Id, exposed.Id));
        }
        return held;
    }

    /// <summary>
    /// Key the held cels this gesture opened on and hand back, by the id of the
    /// drawing each was borrowing, the copy the commit should write to.
    /// </summary>
    /// <remarks>
    /// Re-checked rather than trusted: the playhead can move while a gizmo
    /// session is open, and keying a cel the artist has since left would put a
    /// drawing where they are standing now and still transform the one they
    /// are not. The active layer keys through <c>PaintTargetOrKey</c>, as it
    /// always did; another picked layer gets the same copy on its own row.
    /// </remarks>
    private Dictionary<string, Frame> KeyHeldCelsForCommit()
    {
        var keyed = new Dictionary<string, Frame>();
        foreach (var (layerId, heldId) in _transform.HeldToKey)
        {
            if (Scene.Layers.FirstOrDefault(l => l.Id == layerId) is not { Cels.Count: > 0 } layer) continue;
            var here = Math.Clamp(CurrentFrameIndex, 0, layer.Cels.Count - 1);
            if (layer.Cels[here].Frame is not null) continue;                         // keyed since
            if (ExposureSheet.ExposedFrame(layer, here) is not { } exposed || exposed.Id != heldId) continue;
            if (ReferenceEquals(layer, ActiveLayer))
            {
                if (PaintTargetOrKey(editsWhatTheHoldShows: true) is { } own) keyed[heldId] = own;
                continue;
            }
            var copy = KeyedCopyOf(exposed);
            var index = here;
            // B415: an exchange, so a redo restores the drawing as undo found it.
            Frame? other = copy;
            _editor.PerformDelta(
                apply: doc =>
                {
                    if (CelIn(doc, layerId, index) is { } cel) (cel.Frame, other) = (other, cel.Frame);
                },
                revert: doc =>
                {
                    if (CelIn(doc, layerId, index) is { } cel) (cel.Frame, other) = (other, cel.Frame);
                },
                label: "New drawing");
            if (CelIn(Doc, layerId, index)?.Frame is { } landed) keyed[heldId] = landed;
        }
        return keyed;
    }

    /// <param name="baselineResample">
    /// How a raster baseline follows a transform that is not one matrix — the
    /// cage's mesh (Q199). Null means the matrix path: resample through
    /// <paramref name="baselineMatrix"/>, or not at all when it is the identity.
    /// </param>
    private void CommitTransformCore(
        TransformOps.PointMap map, double sizeScale, SKMatrix baselineMatrix,
        Action<Frame>? baselineResample = null)
    {
        using var perf = PerfLog.Begin("transform.commit");
        var frames = _transform.Frames.ToList();
        // B381: how each drawing's strokes travel — through the pose for a
        // frame the canvas shows posed, plainly for every other. Resolved from
        // the frames as collected, before a held cel is keyed below: the keyed
        // copy is not in the rig index yet, and it is the same drawing.
        var movers = frames.ConvertAll(f => Skinning.PoseSpaceMover(Doc, f, CurrentFrameIndex, _cache.Rig, map));
        // The one point where a held cel becomes a drawing of its own. Before
        // this line the gesture has changed nothing — which is what lets Ctrl+T
        // followed by Escape leave the timeline as it was.
        var keyed = KeyHeldCelsForCommit();
        for (var i = 0; i < frames.Count; i++)
        {
            if (keyed.TryGetValue(frames[i].Id, out var copy)) frames[i] = copy;
        }
        var filter = _transform.Filter;
        // B406: asked before the edit, while the boxes are still the ones the
        // map is about to turn. Only whole drawings carry their boxes.
        var widened = filter is null && frames.Exists(f => TransformOps.WidensBoxes(map, f));
        // The preview goes first, and not only for tidiness: it borrows the
        // cache's own bitmaps, and the invalidation below disposes them.
        _transform.ClearPreview();
        _transform.ClearBands();
        // Invalidate before the edit so the Changed refresh re-renders from
        // the transformed record.
        foreach (var frame in frames) InvalidateFrameRender(frame.Id);
        // The clips a marquee splits a crossing stroke into, built once for the
        // whole commit — the selection carried through the transform for the
        // part that travels, its complement for the part that stays. Null when
        // the subject is picked lines rather than a region: clicking a line
        // means that line, all of it, so there is nothing to clip it to.
        // Every stencil the moving ink is cut by goes where the ink goes — B340.
        // Shared with the split below so a region that is both a stroke's own
        // clip and a boundary the marquee cuts is carried once.
        var travel = new ClipTravel(map);
        var split = RegionSplit(filter, travel);
        // The session is still open for the length of the edit, and the
        // refresh it raises may clamp the playhead; that must not read as
        // leaving the session and apply it a second time.
        _confirmingTransform = true;
        try
        {
            _editor.Perform(doc =>
            {
                for (var i = 0; i < frames.Count; i++)
                {
                    var frame = frames[i];
                    var mover = movers[i];
                    // A region-limited commit goes through the erasure-aware path:
                    // a moved erasure leaves a stay copy where it was still holding
                    // rubbed-out ink down, so erased strokes outside the selection
                    // do not come back (the ghost the preview split also guards).
                    // Q265: a group's stored pixels are a baseline one level
                    // in, resampled by whatever resamples the drawing's own.
                    Action<Frame>? pixels = baselineResample is not null
                        ? baselineResample
                        : !baselineMatrix.IsIdentity ? held => ResampleBaseline(held, baselineMatrix) : null;
                    if (filter is null)
                    {
                        TransformOps.TransformFrame(frame, map, sizeScale, null, travel.Carry, mover);
                        if (pixels is not null) StrokeGroups.ResamplePixels(frame.Strokes, pixels);
                    }
                    else
                    {
                        // Under a selection only the half of a cut group that
                        // travelled is resampled; the half that stayed is the
                        // picture it was.
                        TransformErasures.TransformFrame(
                            frame, map, sizeScale, filter, split?.For(frame), travel.Carry, mover,
                            pixels is null ? null : s => StrokeGroups.ResamplePixels([s], pixels));
                    }
                    // Raster baselines resample once per commit; a region-limited
                    // transform moves strokes only (baseline pixels stay put).
                    // Identity means "there is no matrix for this transform" — a
                    // band scale, which cannot be one — so there is nothing to
                    // resample through and re-encoding the PNG would cost a commit
                    // for no change. CommitTransformBands says so in the status line.
                    if (filter is null && frame is Frame { PngBase64.Length: > 0 } painted)
                    {
                        if (baselineResample is not null) baselineResample(painted);
                        else if (!baselineMatrix.IsIdentity) ResampleBaseline(painted, baselineMatrix);
                    }
                    // B433: under a selection, the baseline's part inside it
                    // moves by the same resample, and the rest stays put.
                    else if (filter is not null && _pixelsFollowSelection
                             && frame is Frame { PngBase64.Length: > 0 } cut
                             && (baselineResample is not null || !baselineMatrix.IsIdentity))
                    {
                        ResampleBaselineInsideRegion(
                            cut, f =>
                            {
                                if (baselineResample is not null) baselineResample(f);
                                else ResampleBaseline(f, baselineMatrix);
                            });
                    }
                }
                // After the frames, because the split only discovers which clips it
                // needs while it is walking them. A clip is part of the record
                // (invariant 3), so one the strokes now reference and the document
                // does not would reload as an unclipped stroke — the whole line
                // back, at both positions.
                if (split is not null)
                {
                    foreach (var (id, region) in split.Used) doc.ClipRegions.TryAdd(id, region);
                }
                foreach (var (id, region) in travel.Used) doc.ClipRegions.TryAdd(id, region);
            },
            // The drawings walked above are the only ones this edit changes —
            // the clip regions it adds are new entries no other stroke refers
            // to — so undoing it re-renders these and keeps the rest (the lab's
            // transform-undo measured 10.5 s per undo while it threw them all away).
            touchedFrames: frames.Select(f => f.Id).ToList());
        }
        finally
        {
            _confirmingTransform = false;
        }
        // The selection outline rides along so a follow-up transform lines up.
        if (HasSelection)
        {
            foreach (var contour in _selectionContours)
            {
                for (var i = 0; i < contour.Count; i++)
                {
                    var pt = contour[i];
                    var (x, y) = map(pt.X, pt.Y);
                    contour[i] = pt with { X = x, Y = y };
                }
            }
            NotifySelection();
        }
        // B223: and so does the line highlight, for the same reason one line
        // along. The outline is rebuilt from the strokes rather than mapped
        // like the contours above, because the strokes have just been rewritten
        // and re-reading them cannot disagree with what was written.
        if (HasStrokeSelection) OnStrokeSelectionChanged();
        EndTransformSession();
        AiStatus = HasStrokeSelection && !HasSelection
            ? $"Transformed {TransformSubject}."
            : $"Transformed {frames.Count} drawing{(frames.Count == 1 ? "" : "s")}.";
        if (widened)
        {
            AiStatus += " A collision box cannot turn, so the boxes are now the upright boxes around them — check the hurtboxes.";
        }
    }

    /// <summary>
    /// The plan for splitting the strokes a marquee cuts through: which ones
    /// cross, the clip each half gets, and the regions the document has to
    /// keep so they still resolve after a reload.
    /// </summary>
    /// <remarks>
    /// <b>B319.</b> Held as an object rather than a bare delegate because the
    /// clips are discovered while the frames are being walked — a stroke that
    /// already carried a clip needs the two intersected, and the intersection
    /// is a region nobody has seen before. <see cref="Used"/> is what the
    /// commit writes to <c>Doc.ClipRegions</c> once the walk is done.
    /// </remarks>
    private sealed class SelectionSplit(
        MainViewModel vm, bool[] mask, int width, int height,
        (string Id, ClipRegion Region) inside,
        (string Id, ClipRegion Region) outside,
        ClipTravel travel)
    {
        public Dictionary<string, ClipRegion> Used { get; } = [];

        /// <summary>The per-stroke question, bound to one frame's record.</summary>
        /// <remarks>
        /// Bound per frame because "does the region cut this stroke" is asked
        /// of a stroke's <em>visible</em> ink, and what is visible depends on
        /// the erasures around it — which is a property of the list, not of
        /// the stroke (B297's rule, and the reason the filter takes a record).
        /// </remarks>
        public Func<Stroke, TransformErasures.RegionClips?> For(Frame frame)
        {
            // Asked of the drawing as the artist sees it (B381): the mask was
            // drawn over the posed picture, so a stroke is judged by where its
            // posed ink is. The commit hands this the record's own strokes,
            // which the view shares ids with — hence the lookup.
            var view = vm.PosedForTransform(frame);
            var reading = new TransformErasures.RegionReading(view.Strokes, mask, width, height, vm.PaperCorner);
            Dictionary<string, Stroke>? seen = null;
            if (!ReferenceEquals(view, frame))
            {
                // First wins on a duplicated id rather than throwing: this runs
                // inside the editor's Perform, and a hand-edited file with two
                // strokes sharing an id must not take the session down with it.
                seen = new Dictionary<string, Stroke>(view.Strokes.Count);
                foreach (var s in view.Strokes) seen.TryAdd(s.Id, s);
            }
            return stroke =>
            {
                var judged = seen is not null && seen.TryGetValue(stroke.Id, out var posed) ? posed : stroke;
                if (!reading.Crosses(judged)) return null;

                // An erasure is not divided — it is duplicated, and the
                // original is left exactly as it was.
                //
                // B320's second lesson, and it cost two of B290's tests to
                // learn. An erasure's mark is an absence, so erasing twice is
                // erasing once and a duplicate is free; but clipping the half
                // left behind to "outside the selection" takes its carve off
                // everything INSIDE the selection that did not travel — and
                // wholly rubbed-out ink is exactly that, since rule three says
                // a stroke with no surviving ink is never caught. The lasso
                // then lifted the eraser off a line it was holding down and
                // the line came back, which is the bug this whole class exists
                // to prevent, reintroduced through its own fix.
                var stayed = IsErasure(stroke)
                    ? stroke.ClipId
                    : stroke.ClipId is { } already
                        ? vm.ClipMeeting(already, outside.Id, outside.Region)
                        : outside.Id;
                var travelling = stroke.ClipId is { } clipped
                    ? vm.ClipMeeting(clipped, inside.Id, inside.Region)
                    : inside.Id;
                // Intersected where the stroke IS, then carried to where it is
                // going. The other order would meet a clip standing at the old
                // position with a region that has already moved.
                var moved = travel.Carry(travelling);

                Remember(stayed);
                Remember(moved);
                return new TransformErasures.RegionClips(moved, stayed);
            };
        }

        /// <summary>
        /// Null is a real answer — an erasure's half left behind keeps
        /// whatever clip it already had, and usually that is none.
        /// </summary>
        private void Remember(string? id)
        {
            if (id is null || Used.ContainsKey(id)) return;
            if (ClipRegionRegistry.Resolve(id) is { } region) Used[id] = region;
        }
    }

    /// <summary>
    /// One transform's clip regions, carried through it — the same map the ink
    /// gets, applied to the stencils the ink is cut by.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The clip has to travel with the ink or the moved copy is carved by a
    /// stencil standing still: drag a selection to the right and the ink
    /// would be cut off at the boundary it started behind. Contours are
    /// document coordinates here — <c>PrepareClipForSelection</c> has
    /// already added the origin — which is the space the map works in.
    /// </para>
    /// <para>
    /// <b>Once per region, not once per stroke (B340).</b> Carrying one costs a
    /// serialize and a SHA-256 over its contours, which for the complement of a
    /// selection is the whole page's outline; a drawing where forty strokes
    /// share a clip would have paid for it forty times for an identical answer.
    /// </para>
    /// <para>
    /// <see cref="Used"/> is what the commit writes to <c>Doc.ClipRegions</c>.
    /// A clip the strokes now reference and the document does not would reload
    /// as an unclipped stroke — invariant 3, and the same reason
    /// <see cref="SelectionSplit.Used"/> exists.
    /// </para>
    /// </remarks>
    private sealed class ClipTravel(TransformOps.PointMap map)
    {
        private readonly Dictionary<string, string> _carried = [];

        public Dictionary<string, ClipRegion> Used { get; } = [];

        /// <summary>The same region, standing where the map puts it.</summary>
        public string Carry(string id)
        {
            if (_carried.TryGetValue(id, out var already)) return already;
            if (ClipRegionRegistry.Resolve(id) is not { } region) return _carried[id] = id;
            var moved = new ClipRegion
            {
                Contours =
                [
                    .. region.Contours.Select(contour => contour
                        .Select(p =>
                        {
                            var (x, y) = map(p.X, p.Y);
                            return p with { X = x, Y = y };
                        })
                        .ToList()),
                ],
                Feather = region.Feather,
            };
            var carried = RegisterClip(moved);
            Used[carried] = moved;
            return _carried[id] = carried;
        }
    }

    /// <summary>
    /// The split plan for this commit, or null when there is nothing to clip
    /// to.
    /// </summary>
    /// <remarks>
    /// Null for a transform with no filter (the whole drawing moves, so no
    /// boundary exists) and for one filtered by picked lines rather than a
    /// region: clicking a line means that line, all of it, however much of it
    /// the last marquee happened to cover. That asymmetry is the manual's, and
    /// it is why this asks <see cref="HasSelection"/> rather than testing the
    /// filter.
    /// </remarks>
    /// <summary>
    /// The live drag's split, kept for the length of the session — see
    /// <see cref="PreviewSplit"/> for why it is not rebuilt per frame.
    /// </summary>
    private SelectionSplit? _previewSplit;

    private SelectionSplit? RegionSplit(Func<Stroke, bool>? filter, ClipTravel travel)
    {
        if (filter is null || !HasSelection) return null;
        if (PrepareClipForSelection() is not { } inside) return null;
        if (PrepareClipOutsideSelection() is not { } outside) return null;
        int w = Scene.Width, h = Scene.Height;
        return new SelectionSplit(
            this, MaskFromContours(_selectionContours, w, h), w, h, inside, outside, travel);
    }

    private SKSamplingOptions SamplingFor(TransformSampling mode) => mode switch
    {
        TransformSampling.Nearest => new SKSamplingOptions(SKFilterMode.Nearest),
        TransformSampling.Bicubic => new SKSamplingOptions(SKCubicResampler.Mitchell),
        _ => new SKSamplingOptions(SKFilterMode.Linear),
    };

    /// <summary>
    /// Re-render a frame's baseline pixels through a matrix. Does nothing when the
    /// frame has no baseline.
    /// </summary>
    /// <remarks>
    /// The early return rather than a <c>!</c> at the one call site: the baseline
    /// is nullable now, every caller already tests it, and a method that is correct
    /// on its own does not need the next caller to remember. Nothing to resample is
    /// not an error.
    /// </remarks>
    private void ResampleBaseline(Frame frame, SKMatrix matrix)
    {
        if (frame.PngBase64 is not { Length: > 0 } encoded) return;
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            using var src = SKBitmap.Decode(bytes);
            if (src is null) return;
            var info = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            if (surface is null) return;
            surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
            surface.Canvas.SetMatrix(matrix);
            using var image = SKImage.FromBitmap(src);
            surface.Canvas.DrawImage(image, 0, 0, SamplingFor(TransformSampling));
            using var snap = surface.Snapshot();
            using var data = snap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            frame.PngBase64 = Convert.ToBase64String(data.ToArray());
        }
        catch (FormatException)
        {
            // Corrupt baseline: leave it untouched rather than destroy pixels.
        }
    }

    /// <summary>
    /// Re-render a frame's baseline pixels through the cage's mesh (Q199):
    /// everything outside the box stays as it was, and the box's pixels are
    /// stretched over the same triangles the preview drew — so what the artist
    /// saw while dragging is what the commit keeps.
    /// </summary>
    /// <remarks>
    /// The box is cleared before the mesh is drawn over it, or the undeformed
    /// pixels would show through wherever the warp pulled away from them.
    /// Pixels the mesh carries past the box land over whatever is there, which
    /// is what a warp that may leave its box means.
    /// </remarks>
    private void ResampleBaselineThroughMesh(Frame frame, Lightbox.Raster.PassMesh mesh, SKRect box)
    {
        if (frame.PngBase64 is not { Length: > 0 } encoded) return;
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            using var src = SKBitmap.Decode(bytes);
            if (src is null) return;
            var info = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            if (surface is null) return;
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            canvas.Save();
            canvas.ClipRect(box, SKClipOperation.Difference);
            canvas.DrawBitmap(src, 0, 0);
            canvas.Restore();
            using var pixels = src.PeekPixels();
            using var view = pixels is null ? null : SKImage.FromPixels(pixels);
            using var shader = view is not null
                ? view.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp)
                : SKShader.CreateBitmap(src, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            using var paint = new SKPaint { Shader = shader, IsAntialias = false };
            canvas.DrawVertices(SKVertexMode.Triangles, mesh.Positions, mesh.Texs, null, mesh.Indices, paint);
            using var snap = surface.Snapshot();
            using var data = snap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            frame.PngBase64 = Convert.ToBase64String(data.ToArray());
        }
        catch (FormatException)
        {
            // Corrupt baseline: leave it untouched rather than destroy pixels.
        }
    }
}
