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
    // ---- video clip bars (Q57) --------------------------------------------------

    /// <summary>
    /// The footage clips the timeline shows as bars: one per section of every
    /// video strip with at least one frame on the timeline (Q57) — an unsplit
    /// clip is one bar, a split one is a bar per section. Image references
    /// stay out — their timing is the sheet's business, and a bar for every
    /// sprite sheet would bury the clips the feature exists for.
    /// </summary>
    public IReadOnlyList<Controls.ClipBar> TimelineVideoClips
    {
        get
        {
            if (Scene.References is not { Count: > 0 } strips) return [];
            var clips = new List<Controls.ClipBar>();
            for (var i = 0; i < strips.Count; i++)
            {
                var strip = strips[i];
                if (strip.VideoPath is null && strip.VideoData is null) continue;
                var runs = strip.AssignedRuns();
                for (var r = 0; r < runs.Count; r++)
                {
                    var name = runs.Count == 1 ? strip.Name : $"{strip.Name} {r + 1}";
                    clips.Add(new Controls.ClipBar(name, runs[r].Start, runs[r].End, i));
                }
            }
            return clips;
        }
    }

    /// <summary>
    /// The section starting at <paramref name="runStart"/> and its timeline
    /// neighbours in the same strip, or null when no section starts there —
    /// the drag began on a bar the last edit has already replaced.
    /// </summary>
    private static ((int Start, int End) Run, (int Start, int End)? Prev, (int Start, int End)? Next)?
        VideoRunAt(ReferenceStrip strip, int runStart)
    {
        var runs = strip.AssignedRuns();
        for (var i = 0; i < runs.Count; i++)
        {
            if (runs[i].Start != runStart) continue;
            return (runs[i],
                i > 0 ? runs[i - 1] : null,
                i < runs.Count - 1 ? runs[i + 1] : null);
        }
        return null;
    }

    /// <summary>
    /// Two sections an edit has butted together stay two sections: the split
    /// point at the junction is what keeps <see cref="ReferenceStrip.AssignedRuns"/>
    /// from reading them as one bar again.
    /// </summary>
    private static void KeepSectionsApart(ReferenceStrip strip, int junction)
    {
        strip.SplitPoints ??= [];
        if (!strip.SplitPoints.Contains(junction)) strip.SplitPoints.Add(junction);
        strip.NormaliseSplitPoints();
    }

    /// <summary>
    /// The clip bar's body drag (Q57): the section starting at
    /// <paramref name="runStart"/> slides along the timeline, stopping at its
    /// neighbours — sections never ride over each other.
    /// </summary>
    public void SlideVideoClip(int stripIndex, int runStart, int deltaFrames)
    {
        if (deltaFrames == 0 || Scene.References is not { } strips
            || stripIndex < 0 || stripIndex >= strips.Count) return;
        var strip = strips[stripIndex];
        if (VideoRunAt(strip, runStart) is not { } hit) return;
        var (run, prev, next) = hit;

        var delta = deltaFrames;
        if (prev is { } p) delta = Math.Max(delta, p.End + 1 - run.Start);
        if (next is { } n) delta = Math.Min(delta, n.Start - 1 - run.End);
        if (delta == 0) return;

        strip.SlideRange(run.Start, run.End, delta);
        if (prev is { } pb && run.Start + delta == pb.End + 1) KeepSectionsApart(strip, run.Start + delta);
        if (next is { } nb && run.End + delta == nb.Start - 1) KeepSectionsApart(strip, nb.Start);
        GrowTimelineTo(strip.LastAssignedSlot() + 1);
        AfterReferenceChange();
        NotifyAudioSurface();   // the shared track surface redraws
    }

    /// <summary>
    /// Drag a video section's IN edge (Q57): +d hides d more leading frames of
    /// the footage; −d brings hidden ones back until the section meets its
    /// neighbour or the footage runs out. The frames themselves never leave
    /// the strip — trimming is which of them the timeline shows.
    /// </summary>
    public void TrimVideoClipIn(int stripIndex, int runStart, int deltaFrames)
    {
        if (deltaFrames == 0 || Scene.References is not { } strips
            || stripIndex < 0 || stripIndex >= strips.Count) return;
        var strip = strips[stripIndex];
        if (VideoRunAt(strip, runStart) is not { } hit) return;
        var (run, prev, _) = hit;

        if (deltaFrames > 0)
        {
            // Hide leading frames, never the last one standing.
            for (var i = run.Start; i < Math.Min(run.Start + deltaFrames, run.End); i++)
            {
                strip.Assign(i, -1);
            }
            strip.NormaliseSplitPoints();
        }
        else
        {
            // Bring hidden leading frames back, while the timeline, the
            // footage and the previous section all leave room.
            var cell = strip.Slots[run.Start];
            for (var step = 1; step <= -deltaFrames; step++)
            {
                var slot = run.Start - step;
                var earlier = cell - step;
                if (slot < 0 || earlier < 0) break;
                if (slot < strip.Slots.Count && strip.Slots[slot] >= 0) break;
                strip.Assign(slot, earlier);
                if (prev is { } p && slot == p.End + 1)
                {
                    KeepSectionsApart(strip, slot);
                    break;
                }
            }
        }
        AfterReferenceChange();
        NotifyAudioSurface();
    }

    /// <summary>
    /// Drag a video section's OUT edge: +d shows d more trailing frames until
    /// the footage ends or the next section starts, −d hides them.
    /// </summary>
    public void TrimVideoClipOut(int stripIndex, int runStart, int deltaFrames)
    {
        if (deltaFrames == 0 || Scene.References is not { } strips
            || stripIndex < 0 || stripIndex >= strips.Count) return;
        var strip = strips[stripIndex];
        if (VideoRunAt(strip, runStart) is not { } hit) return;
        var (run, _, next) = hit;

        if (deltaFrames < 0)
        {
            for (var i = run.End; i > Math.Max(run.End + deltaFrames, run.Start); i--)
            {
                strip.Assign(i, -1);
            }
            strip.NormaliseSplitPoints();
        }
        else
        {
            var cell = strip.Slots[run.End];
            for (var step = 1; step <= deltaFrames; step++)
            {
                var slot = run.End + step;
                var later = cell + step;
                if (later >= strip.Cells.Count) break;
                if (slot < strip.Slots.Count && strip.Slots[slot] >= 0) break;
                strip.Assign(slot, later);
                if (next is { } n && slot == n.Start - 1)
                {
                    KeepSectionsApart(strip, n.Start);
                    break;
                }
            }
            GrowTimelineTo(strip.LastAssignedSlot() + 1);
        }
        AfterReferenceChange();
        NotifyAudioSurface();
    }

    /// <summary>
    /// Cut the video section under the playhead in two (Q57). False when the
    /// playhead is not inside a section of this strip — an edge or a gap has
    /// nothing to split.
    /// </summary>
    public bool SplitVideoAtPlayhead(int stripIndex)
    {
        if (Scene.References is not { } strips
            || stripIndex < 0 || stripIndex >= strips.Count) return false;
        var strip = strips[stripIndex];
        var frame = CurrentFrameIndex;
        foreach (var run in strip.AssignedRuns())
        {
            if (frame <= run.Start || frame > run.End) continue;
            KeepSectionsApart(strip, frame);
            AfterReferenceChange();
            NotifyAudioSurface();
            return true;
        }
        return false;
    }

    private void GrowTimelineTo(int frameCount)
    {
        if (frameCount <= Scene.FrameCount) return;
        _editor.Perform(doc => doc.Scene.FrameCount = Math.Max(doc.Scene.FrameCount, frameCount));
    }

    private void NotifyReference()
    {
        OnPropertyChanged(nameof(References));
        OnPropertyChanged(nameof(HasReferences));
        OnPropertyChanged(nameof(ActiveReference));
        OnPropertyChanged(nameof(ActiveReferenceCell));
        OnPropertyChanged(nameof(HasReferenceCell));
        OnPropertyChanged(nameof(ReferenceScale));
        OnPropertyChanged(nameof(ReferenceOpacity));
        OnPropertyChanged(nameof(ReferenceVisible));
        OnPropertyChanged(nameof(ReferenceFollowsTimeline));
        OnPropertyChanged(nameof(ReferenceCellDx));
        OnPropertyChanged(nameof(ReferenceCellDy));
        OnPropertyChanged(nameof(ReferenceCellLabel));
        OnPropertyChanged(nameof(ReferenceSummary));
        RemoveReferenceCommand.NotifyCanExecuteChanged();
        NotifyReferenceLink();
    }

    /// <summary>"Run — 12 frames, 240×160" for the panel's subtitle.</summary>
    public string ReferenceSummary =>
        ActiveReference is not { } strip
            ? "No reference imported."
            : $"{strip.Cells.Count} frames · {strip.SheetWidth}×{strip.SheetHeight} sheet";

    /// <summary>
    /// The document region the last publish actually recomposited (null = the
    /// whole canvas). What the artist feels as a stutter is this rect growing,
    /// so tests assert on it rather than on wall-clock, which is unusable on a
    /// shared runner.
    /// </summary>
    internal SKRectI? LastPublishClip => _publish.LastPublishClip;

    /// <summary>
    /// Playback frames that composed to the pixels already on screen and were
    /// therefore not composed at all.
    /// </summary>
    public int FramesReused => _publish.FramesReused;

    /// <summary>
    /// Forget the frame on screen, so the next publish composes rather than
    /// reusing.
    /// </summary>
    /// <remarks>
    /// <b>Called wherever the composite could change without the document or the
    /// playhead changing</b> — a new document, a layer shown or hidden, a
    /// setting that reaches pixels. The fingerprint cannot see those, and a
    /// reuse across one of them shows the previous document's art. Cheap to call
    /// and expensive to forget, so it is wired to the same places that already
    /// invalidate the whole canvas.
    /// </remarks>
    internal void ForgetPublishedFrame() => _publish.LastPublished = null;

    /// <summary>Mark everything dirty, as any pixel-changing edit does. Tests only.</summary>
    internal void MarkWholeCanvasDirtyForTests() => _publish.InvalidateWholeCanvas();

    /// <summary>
    /// The builder's view of a frame under a live transform. A method with a
    /// cached delegate rather than a lambda at the call site, so the publish
    /// path allocates nothing for it.
    /// </summary>
    private ScenePassBuilder.TransformSplit? TransformSplitFor(Frame frame) =>
        PartsFor(frame) is { } parts
            ? new ScenePassBuilder.TransformSplit(parts.Moving, parts.Static)
            : null;

    private Func<Frame, ScenePassBuilder.TransformSplit?>? _passTransformSplit;

    /// <summary>
    /// A layer's following ghosts composited into one document-sized bitmap,
    /// built once per session and per set of ghosts (Q216) — see
    /// <c>TransformSession.GhostSheet</c> for why.
    /// </summary>
    /// <remarks>
    /// The ghosts go in untransformed and unmasked: the sheet is drawn through
    /// the drag and carved by the layer's mask as one pass, which is the same
    /// picture because source-over is associative and every ghost of a layer
    /// is carved by the same mask.
    /// </remarks>
    /// <param name="keepMatrices">
    /// Draw each ghost through its own matrix into the sheet — the ramp's far
    /// ghosts, which each stand at their own settled share and are drawn as an
    /// untransformed sheet. False for the whole-layer drag, whose sheet is drawn
    /// through the one shared matrix instead.
    /// </param>
    private SKBitmap? GhostSheetFor(Layer layer, IReadOnlyList<ScenePassBuilder.PassSpec> ghosts) =>
        GhostSheetFor(layer, ghosts, keepMatrices: false);

    private SKBitmap? GhostSheetFor(Layer layer, IReadOnlyList<ScenePassBuilder.PassSpec> ghosts, bool keepMatrices)
    {
        var hash = new HashCode();
        hash.Add(keepMatrices);
        foreach (var g in ghosts)
        {
            hash.Add(g.CelFrame?.Id);
            hash.Add(g.CelIndex);
            hash.Add(g.Tint);
            hash.Add(g.Opacity);
            if (keepMatrices && g.Matrix is { } m)
            {
                hash.Add(m.ScaleX); hash.Add(m.SkewX); hash.Add(m.TransX);
                hash.Add(m.SkewY); hash.Add(m.ScaleY); hash.Add(m.TransY);
            }
        }
        var key = hash.ToHashCode();
        var slot = keepMatrices ? layer.Id + "|far" : layer.Id;
        if (_transform.GhostSheet(slot, key) is { } have) return have;

        var info = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var sheet = new SKBitmap(info);
        using (var surface = SKSurface.Create(info, sheet.GetPixels(), sheet.RowBytes))
        using (_cache.HoldFetches())
        {
            var passes = new List<RenderPass>(ghosts.Count);
            foreach (var g in ghosts)
            {
                passes.Add(ScenePassBuilder.Materialize(
                    keepMatrices ? g with { Shapes = null } : g with { Matrix = null, Shapes = null },
                    _cache, Scene.Width, Scene.Height));
            }
            SceneRenderer.ComposeInto(surface, passes, SKColors.Transparent);
        }
        _transform.RememberGhostSheet(slot, key, sheet);
        return sheet;
    }

    private Func<Layer, IReadOnlyList<ScenePassBuilder.PassSpec>, SKBitmap?>? _passGhostSheet;

    /// <summary>
    /// The fetch the fold defers — cached in a field for the same reason as
    /// <see cref="_passTransformSplit"/>: a lambda capturing <c>this</c>
    /// allocates per publish, and a publish runs per pointer event.
    /// </summary>
    private Func<ScenePassBuilder.PassSpec, RenderPass>? _materializePass;

    /// <summary>
    /// Every cel fetched for the publish in flight, pinned from the moment it
    /// leaves the cache until the publish is over.
    /// </summary>
    /// <remarks>
    /// <b>Closes a use-after-free that was reachable before anything here
    /// changed.</b> A publish materializes its whole pass list before
    /// compositing, and the cache disposes an unpinned bitmap the moment
    /// eviction picks it — so on a document whose single-frame working set
    /// exceeds the byte budget (about 64 layers at 1080p against the 512 MB
    /// default, B198's exact measurement), fetching layer N evicted and freed
    /// layer 1's bitmap while the pass list still referenced it, and the
    /// composite drew disposed pixels. The bench never hit it because it
    /// composes each pass as it fetches; the publish path does not have that
    /// luxury. <c>PinPasses</c> could not help — it pins at snapshot creation,
    /// after the whole list is already materialized. So the pin moves to the
    /// fetch, and the release to the end of the publish, by which point the
    /// snapshot holds its own pins on everything that is still referenced.
    /// </remarks>
    private readonly List<SKBitmap> _fetchHolds = [];

    /// <summary>
    /// The flatten cache's half of <see cref="_fetchHolds"/>: every flattened
    /// tile pass fetched or inserted for the publish in flight (B392).
    /// </summary>
    private readonly List<SKBitmap> _flatHolds = [];

    private RenderPass MaterializePass(ScenePassBuilder.PassSpec spec)
    {
        // Only cache-owned bitmaps need the hold: eviction is the only thing
        // that frees pixels mid-publish, and it only reaches what the cache
        // owns. Live scratches, transform parts and reference sheets are
        // owned elsewhere and outlive the publish on their own.
        //
        // B392: pinned inside the fetch, not after it. A masked layer fetches
        // its masks before its cel, so the cel's fetch could evict the mask
        // fetched a moment before — and only the cel used to be pinned.
        using var fetches = _cache.HoldFetches();
        var pass = ScenePassBuilder.Materialize(spec, _cache, Scene.Width, Scene.Height);
        fetches.HandOver(_fetchHolds);
        return pass;
    }

    /// <inheritdoc cref="_fetchHolds"/>
    private void ReleaseFetchHolds()
    {
        for (var i = 0; i < _fetchHolds.Count; i++) _cache.Unpin(_fetchHolds[i]);
        _fetchHolds.Clear();
        for (var i = 0; i < _flatHolds.Count; i++) _tileFlats.Unpin(_flatHolds[i]);
        _flatHolds.Clear();
    }

    /// <summary>
    /// B170's debug tripwire: a live stroke's scratch is owned and mutated by
    /// the UI thread, so a deferred compose that carries one is reading — and
    /// possibly outliving — a bitmap nobody handed over. The culled route
    /// should only go deferred on whole-canvas publishes, which a live stroke
    /// does not ordinarily produce; the known exception is a live pass that
    /// returns no bounds and invalidates the whole canvas mid-stroke, which is
    /// exactly the unusual publish the diagnosis wants caught in the act.
    /// Debug builds only — the shipped build records the breadcrumb instead.
    /// </summary>
    /// <remarks>
    /// The tiled route is deliberately not asserted: with the unbounded canvas
    /// on, every publish goes deferred, live overlays included — a known open
    /// hazard recorded in B170, and an assert that fires on every unbounded
    /// stroke would be noise rather than a tripwire.
    /// </remarks>
    [System.Diagnostics.Conditional("DEBUG")]
    private static void AssertNoLiveScratchCrossesTheThread(List<RenderPass> passes)
    {
        for (var i = 0; i < passes.Count; i++)
        {
            // B473: a layer clipped to the one being drawn on carries the same
            // scratch in its shape.
            System.Diagnostics.Debug.Assert(
                passes[i].Overlay is null && !CarriesALiveStroke(passes[i].Shapes),
                "B170: a live stroke's scratch is crossing to the render thread "
                + "on the culled route — record how this publish came about.");
        }

        static bool CarriesALiveStroke(IReadOnlyList<PassShape>? shapes)
        {
            if (shapes is null) return false;
            for (var s = 0; s < shapes.Count; s++)
            {
                if (shapes[s].Live is not null || CarriesALiveStroke(shapes[s].Or)) return true;
            }
            return false;
        }
    }

    /// <summary>Every frame mutation goes through here, whichever cache holds it.</summary>
    /// <remarks>
    /// The stack bake is in the list because its spec key compares frames by
    /// reference and an edit mutates the frame behind the reference — this
    /// funnel is the only thing standing between an under-the-bake edit and
    /// stale art on screen. A mutation path that bypasses the funnel is a
    /// defect here even if every cache happens to survive it.
    /// </remarks>
    /// <param name="repaintBounds">
    /// Every pixel the edit could have moved, in document coordinates — B327's
    /// hint. With one, the frame's cached bitmap is <em>patched</em> over that
    /// rectangle instead of dropped, so undoing a mark costs what making it
    /// cost. Null, or a frame the patch cannot promise, falls back to dropping
    /// it. Only the full-render cache takes the hint: the tiles and the
    /// thumbnail are cheap to rebuild and the bake only wants telling.
    /// </param>
    private void InvalidateFrameRender(
        string frameId, GeometryOps.BBox? repaintBounds = null, long revision = 0,
        // B332: which call site dropped the frame. A dozen of them pass no
        // bounds, and reading the code picked the wrong one twice; the compiler
        // fills this in at every call site for nothing.
        [System.Runtime.CompilerServices.CallerMemberName] string by = "")
    {
        _publish.BumpRenderEpoch();
        // Before the cache work rather than after it (B327). A warm in flight was
        // started from the frame as it stood before this edit; on the drop path it
        // would be refused on arrival because the entry it targets is gone, but a
        // *patched* entry is still there to be overwritten — so a stale warm could
        // land on top of the repair. Flushing first removes the question.
        _prewarm.Flush();
        _idleWarmFull = false;
        _holdTilesAfterStop = false;
        // Both region paths take the rectangle in the cached picture's own
        // pixels, stroke coordinates moved by the paper's corner, which is what
        // every producer of repaint bounds hands them (RepaintBoundsOf).
        if (TryRestoreFrameRegion(frameId, repaintBounds, revision))
        {
            FrameRegionRestores++;
        }
        else if (TryRepaintFrameRegion(frameId, repaintBounds))
        {
            FrameRegionRepaints++;
        }
        else
        {
            // The bitmap is about to be rebuilt from the record, so no saved
            // patch for this drawing describes a transition any more (Q167).
            // Dropping them is what keeps the exchange in MarkSnapshot.Swap
            // honest: it can only stay right while every transition goes
            // through it.
            _markSnapshots.Forget(frameId);
            FrameRenderDrops++;
            if (_dropCallers.Count < 8)
            {
                _dropCallers.Add(by + (repaintBounds is null ? " (no bounds)" : " (bounds refused)"));
            }

            _cache.Invalidate(frameId);
        }
        _tileFrames.Invalidate(frameId);
        _thumbs.Invalidate(frameId);
        _thumbWorker?.Invalidate(frameId);
        _stackBake.NoteFrameChanged(frameId);
        // A parked tab's bake too: a swatch recolour reaches every open document
        // (B102), and a bake keys on frame references, which an in-place change
        // does not move. Ids can repeat across documents (B483), so this may drop
        // a bake that was still good: one rebuild, never a stale picture.
        foreach (var tab in Tabs) tab.State.Bake?.NoteFrameChanged(frameId);
    }

    /// <summary>
    /// A committed mark's footprint, as the rectangle an undo of it would have
    /// to repaint (B327). Null for a mark with no computable reach, which is
    /// the answer that keeps the old whole-drawing behaviour.
    /// </summary>
    /// <remarks>
    /// <b>In the cached picture's own pixels: <see cref="BrushEngine.CommitBounds"/>
    /// with the paper's corner.</b> Since B409 the frame cache renders a cel
    /// with the corner, so on paper grown on its left or top the bitmap this
    /// rectangle indexes starts at <c>Scene.Left</c>, <c>Scene.Top</c> in stroke
    /// coordinates, not at zero. A rectangle in stroke coordinates would repair
    /// the wrong part of the picture by exactly the distance the paper grew,
    /// which is why, until this took the corner, every region path stood down
    /// on such paper and an undo there re-rendered the whole drawing.
    /// </remarks>
    private GeometryOps.BBox? RepaintBoundsOf(Stroke stroke)
    {
        var info = new SKImageInfo(
            Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        // CommitRegion, not CommitBounds (B505): a stroke under a mirror or a
        // tile wrap is stamped once per copy, and the undo has to take every
        // copy back out. The drawn copy's rectangle alone saved and restored the
        // pixels under it and left each reflection standing.
        return BrushEngine.CommitRegion(stroke, info, PaperCorner) is { } rect
            ? new GeometryOps.BBox(rect.Left, rect.Top, rect.Right, rect.Bottom)
            : null;
    }

    /// <summary>
    /// Patch the cached render of one frame over <paramref name="repaintBounds"/>,
    /// or say it could not be done. See B327.
    /// </summary>
    /// <summary>
    /// How many frame invalidations were served by patching a rectangle rather
    /// than by dropping the drawing's pixels (B327), and how many were not.
    /// </summary>
    /// <remarks>
    /// Counters rather than timings, for the reason the performance budgets
    /// give: what the fix is about is <em>which path ran</em>, and a millisecond
    /// assertion measures the machine it ran on. The refused count is the one
    /// worth watching — it is how a new commit path that forgets to declare its
    /// footprint shows up as something other than a mystery.
    /// </remarks>
    internal int FrameRegionRepaints { get; private set; }

    /// <inheritdoc cref="FrameRegionRepaints"/>
    internal int FrameRenderDrops { get; private set; }

    /// <summary>
    /// Undos and redos served by swapping saved pixels back rather than by
    /// replaying strokes (Q167) — the counter that says how often the fast path
    /// actually fires, against <see cref="FrameRegionRepaints"/> for the replay
    /// and <see cref="FrameRenderDrops"/> for the whole-drawing rebuild.
    /// </summary>
    internal int FrameRegionRestores { get; private set; }

    /// <summary>
    /// The pixels under each committed mark, so undo swaps them back rather
    /// than replaying the strokes that cross them (Q167).
    /// </summary>
    /// <remarks>
    /// Here rather than beside <c>_cache</c> in <c>MainViewModel.cs</c>, which
    /// its ratchet asked for: the render-cache funnel it serves is in this file,
    /// and that file is over its line limit.
    /// </remarks>
    private readonly MarkSnapshot _markSnapshots = new();

    /// <inheritdoc cref="_markSnapshots"/>
    internal MarkSnapshot MarkSnapshots => _markSnapshots;

    private readonly List<string> _dropCallers = [];

    /// <summary>Which call sites dropped a whole frame, and whether they had bounds (B332).</summary>
    internal IReadOnlyList<string> FrameDropCallers => _dropCallers;

    /// <summary>
    /// Builds over 100 ms, and how many of those had a cache miss in them (B332).
    /// </summary>
    /// <remarks>
    /// <b>The worst build is one frame; this is the shape of all of them.</b> It
    /// is the line that separates "one freeze" from "it lags continuously", and
    /// the owner reports both. Lost once to a revert that swept it up with the
    /// fix it was measuring, which is its own lesson: an instrument committed
    /// alongside a fix dies with the fix.
    /// </remarks>
    internal (int Slow, int SlowWithMiss) SlowBuilds { get; private set; }

    /// <summary>
    /// What counts as a stall: three screen refreshes at 60 Hz (B332).
    /// </summary>
    /// <remarks>
    /// <b>Defined by what the artist can see rather than by a round number.</b>
    /// One refresh is 16.67 ms and the chain already spends about 1.7 of them
    /// getting a finished frame to the glass (B321), so a build inside one
    /// refresh is invisible by construction. Three is the point where the mark
    /// visibly stops following the nib. A hundred milliseconds — the first
    /// threshold here — was chosen because it is a round number, and it counted
    /// one stall in a session the owner described as continuously laggy.
    /// </remarks>
    internal const double StallMs = 50.0;

    /// <summary>
    /// Whether to audit the ink on screen against the ink that was stamped
    /// (B332/B322). Off unless <c>LIGHTBOX_INK_AUDIT</c> is set.
    /// </summary>
    /// <remarks>
    /// <b>Because the owner reports ink DISAPPEARING, and nothing in this file
    /// can see that.</b> Every counter here measures when things happen, not
    /// whether they are there: `live tip drawn 505 of 505` with zero stalls sat
    /// beside *"the first dabs are visible but stop and disappear soon
    /// thereafter"*. Late ink and absent ink are different faults and only one
    /// of them is instrumented.
    /// <para>
    /// The dab accounting cannot be the hole — the tip starts exactly where the
    /// pass claims to have finished, so no dab falls between them. What can is
    /// the PIXELS: a pass writes only the band it processed (B313) and then
    /// records `PostStampedDabs = dabsAtPass`, claiming every dab below that
    /// line. Any of those whose pixels no band ever wrote is in neither the body
    /// nor the tip.
    /// </para>
    /// <para>
    /// Expensive on purpose and gated behind an environment variable, in a
    /// build the owner runs deliberately. It samples rather than sweeps, and it
    /// runs on one publish in eight.
    /// </para>
    /// </remarks>
    internal static readonly bool InkAudit =
        Environment.GetEnvironmentVariable("LIGHTBOX_INK_AUDIT") is "1" or "on";

    /// <summary>Publishes audited, and the worst share of stamped ink that was missing.</summary>
    internal (int Audited, int WithLoss, double WorstLossPercent, double LastLossPercent)
        InkAuditResult { get; private set; }

    private int _inkAuditTick;

    /// <summary>
    /// Compare the ink the compositor will show against the ink the stroke
    /// actually stamped, and record what is missing (B332).
    /// </summary>
    private void AuditInk(SKBitmap? shown, SKRectI? tipBounds)
    {
        if (!InkAudit || _live.Scratch is null) return;
        if (++_inkAuditTick % 8 != 0) return;
        if (shown is null) return;

        var stamped = _live.Scratch;
        var w = Math.Min(stamped.Width, shown.Width);
        var h = Math.Min(stamped.Height, shown.Height);

        // **What the compositor actually draws, which this failed to model once
        // already.** Written against the old composition — body, plus tip — it
        // reported 95.4% of the ink missing on the very build that fixed the
        // missing ink, because after B334 the raw scratch is drawn wherever the
        // body has not covered. An instrument that has not learned the fix
        // measures the bug it was built for forever.
        var covered = _live.PostUsed;
        long inked = 0, missing = 0;
        // Every fourth pixel on both axes: a sixteenth of the work, and ink that
        // vanishes is a region rather than a speckle.
        for (var y = 0; y < h; y += 4)
        {
            for (var x = 0; x < w; x += 4)
            {
                if (stamped.GetPixel(x, y).Alpha <= 8) continue;
                inked++;
                if (shown.GetPixel(x, y).Alpha > 8) continue;
                // The tip carries what the body has not processed, so ink inside
                // its rectangle is accounted for even when the body lacks it.
                if (tipBounds is { } t && x >= t.Left && x < t.Right && y >= t.Top && y < t.Bottom) continue;
                // And outside what the passes have covered, the compositor draws
                // the raw scratch itself (B334) — so ink there is on screen by
                // construction, whatever the body holds.
                if (covered is { } c && !(x >= c.Left && x < c.Right && y >= c.Top && y < c.Bottom)) continue;
                missing++;
            }
        }

        if (inked == 0) return;
        var loss = 100.0 * missing / inked;
        var prior = InkAuditResult;
        InkAuditResult = (
            prior.Audited + 1,
            prior.WithLoss + (loss > 1 ? 1 : 0),
            Math.Max(prior.WorstLossPercent, loss),
            loss);
    }

    /// <summary>
    /// When each stroke began, when its first ink reached the screen, and when
    /// it ended — in WALL CLOCK, so a screen recording can be lined up with it
    /// (B189/B333).
    /// </summary>
    /// <remarks>
    /// <b>Wall clock and not session seconds, which is the whole point.</b> Every
    /// other time in this report is measured from launch, and a video file has
    /// no idea when the application started. The owner recorded a session and
    /// could not tell which stroke on screen was which row in the file. These
    /// are the two facts that let a recording and a report be read together.
    /// </remarks>
    internal IReadOnlyList<(DateTime Began, double ToFirstInkMs, double LastedMs, int Points, int Dabs)>
        StrokeLog => _strokeLog;

    private readonly List<(DateTime Began, double ToFirstInkMs, double LastedMs, int Points, int Dabs)>
        _strokeLog = [];

    private DateTime _strokeBeganAt;
    private long _strokeBeganTicks;
    private bool _strokeInkShown;

    /// <summary>A stroke has begun. Wall clock, for lining up with a recording.</summary>
    internal void NoteStrokeBegan()
    {
        _strokeFirstPublishSeen = false;
        _strokeBeganAt = DateTime.Now;
        _strokeBeganTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _strokeInkShown = false;
    }

    /// <summary>
    /// A publish showing the mark FOLLOWING the pen, not the opening dab (B189).
    /// </summary>
    /// <remarks>
    /// <b>The first version of this could only ever return zero, which is worse
    /// than no measurement at all.</b> BeginStroke publishes on its last line, so
    /// timing from the stroke's start to the next publish timed my own next
    /// statement: every row read 0 ms while the owner watched the mark hang at
    /// the start of a stroke. What they describe is the SECOND publish -- the
    /// opening dab lands and then the mark stops following -- so that is what is
    /// timed here, and a stroke that never gets one reads never rather than zero.
    /// </remarks>
    internal void NoteStrokeInkShown()
    {
        if (_strokeInkShown || _strokeBeganTicks == 0) return;
        // More than the opening dab. One point is what BeginStroke already
        // published, and calling that ink on screen is what made this vacuous.
        if ((_strokeBuilder.Current?.Points.Count ?? 0) < 2) return;
        _strokeInkShown = true;
        _strokeFirstInkMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _strokeBeganTicks)
                            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    private double _strokeFirstInkMs;

    /// <summary>The stroke has ended; close its row.</summary>
    internal void NoteStrokeEnded(int points, int dabs)
    {
        if (_strokeBeganTicks == 0 || _strokeLog.Count >= 32) return;
        _strokeLog.Add((
            _strokeBeganAt,
            _strokeInkShown ? _strokeFirstInkMs : -1,
            (System.Diagnostics.Stopwatch.GetTimestamp() - _strokeBeganTicks)
                * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
            points,
            dabs));
        _strokeBeganTicks = 0;
    }

    private readonly List<(double Ms, double AtSeconds, int Points, int Outstanding, bool TipRefused,
        bool Missed, long EventsInGap, double StampMs)> _previewGaps = [];

    private bool _strokeFirstPublishSeen;
    private long _lastGapEvents;
    private double _lastGapStampMs;

    private long _lastTipRefusals;
    private long _lastCycleMisses;

    /// <summary>
    /// Every gap between publishes long enough to see, while a stroke was in
    /// flight, and what was missing from it (B332).
    /// </summary>
    /// <remarks>
    /// <b>The census the artist would recognise.</b> A build census counts
    /// frames that took too long to make; this counts moments where the mark
    /// stopped moving under the pen, which is a different set and the one being
    /// complained about. A publish that gapped shows as a large Ms; a publish
    /// that arrived on time with no tip shows as TipRefused, and those do not
    /// overlap — the second is a frame that was never late at all.
    /// </remarks>
    internal IReadOnlyList<(double Ms, double AtSeconds, int Points, int Outstanding, bool TipRefused,
        bool Missed, long EventsInGap, double StampMs)> PreviewGaps => _previewGaps;

    private void NotePreviewGap(long publishAt)
    {
        var ms = (publishAt - _publish.LastPublishTicks) * 1000.0
                 / System.Diagnostics.Stopwatch.Frequency;
        var refusedNow = LiveTipTooFarBehind > _lastTipRefusals;
        var missedNow = _cache.Misses > _lastCycleMisses;
        // **The split that decides where a gap comes from.** Events during the
        // gap means the app had input and did not publish, which is ours. NO
        // events means nothing arrived to publish, which is the pen, the driver
        // or the OS — and the pen-interval tally cannot say so because it drops
        // anything over 250 ms as a pause.
        var eventsInGap = PointerEventsReceived - _lastGapEvents;
        var stampedTotal = Rendering.StrokeToScreen.Shared.StampedTotalMs;
        var stampInGap = stampedTotal - _lastGapStampMs;
        _lastTipRefusals = LiveTipTooFarBehind;
        _lastCycleMisses = _cache.Misses;
        _lastGapEvents = PointerEventsReceived;
        _lastGapStampMs = stampedTotal;

        // Only while a stroke is in flight: a gap with the pen up is the
        // application idling, which is correct and is not a stall.
        if (_strokeBuilder.Current is not { } live || !_strokeBuilder.IsActive) return;

        // **And never the FIRST publish of a stroke, which is the artifact that
        // nearly cost a night chasing the wrong layer.** BeginStroke publishes
        // the opening dab, and the interval back from it reaches into the pause
        // BEFORE the pen went down. Every such row read zero pointer events --
        // correctly, because the artist was not drawing yet -- and four of them
        // in a row was read as input starvation. One was 40 seconds long, which
        // should have been the tell and was explained away instead.
        if (live.Points.Count < 2)
        {
            _strokeFirstPublishSeen = true;
            return;
        }

        if (!_strokeFirstPublishSeen) return;
        if (ms <= StallMs && !refusedNow) return;
        if (_previewGaps.Count >= 24) return;

        _previewGaps.Add((
            ms,
            (System.Diagnostics.Stopwatch.GetTimestamp() - AppStartedTicks)
                / (double)System.Diagnostics.Stopwatch.Frequency,
            live.Points.Count,
            Math.Max(0, _live.PostStampedDabs > 0 ? _live.StableDabs - _live.PostStampedDabs : 0),
            refusedNow,
            missedNow,
            eventsInGap,
            stampInGap));
    }

    /// <summary>Milliseconds lost to stalls, and the session's length (B332).</summary>
    internal (double LostMs, double SessionMs) StallCensus =>
        (_stallLostMs,
         (System.Diagnostics.Stopwatch.GetTimestamp() - AppStartedTicks)
            * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

    private double _stallLostMs;

    private readonly List<(double Ms, double AtSeconds, int Points, int Dabs, long Misses, double DescribeMs)>
        _slowBuildLog = [];

    /// <summary>
    /// Every build over 100 ms, not just the worst one (B332).
    /// </summary>
    /// <remarks>
    /// <b>The owner's suggestion, and it is better than what it replaces.</b> The
    /// worst build is one anecdote: it said "0 points under the pen" and settled
    /// nothing, because the artist reports stalling on long strokes AND a freeze
    /// between them, and one sample cannot show two populations. A list shows
    /// whether the stalls cluster at zero points (something between strokes) or
    /// spread across deep ones (a cost that grows with the mark), and whether
    /// the ones with misses are a different size from the ones without.
    /// </remarks>
    internal IReadOnlyList<(double Ms, double AtSeconds, int Points, int Dabs, long Misses, double DescribeMs)>
        SlowBuildLog => _slowBuildLog;

    /// <summary>What the frame cache last had to render, and why (B332).</summary>
    internal IReadOnlyList<(string FrameId, int Width, int Height, double Scale, int Cel, string Why)>
        FrameCacheMissLog => _cache.RecentMisses;

    private bool TryRepaintFrameRegion(string frameId, GeometryOps.BBox? repaintBounds)
    {
        if (repaintBounds is not { } bounds) return false;
        if (FrameById(Doc, frameId) is not { } frame) return false;
        return _cache.RepaintRegion(frame, RegionOf(bounds));
    }

    /// <summary>
    /// Q167: put back the pixels saved under this step's mark, if they are still
    /// held. Undo and redo both come here first, and both fall through to
    /// B327's replay when they cannot be served.
    /// </summary>
    /// <remarks>
    /// <b>Revision zero is not a step</b> — it is what <c>EditScope</c> reports
    /// for a history jump that walked several, and for any edit that never had
    /// pixels held. Both take the replay.
    /// </remarks>
    private bool TryRestoreFrameRegion(
        string frameId, GeometryOps.BBox? repaintBounds, long revision)
    {
        if (revision == 0) return false;
        if (repaintBounds is not { } bounds) return false;
        if (FrameById(Doc, frameId) is not { } frame) return false;
        return _markSnapshots.Swap(revision, _cache, frame, RegionOf(bounds));
    }

    /// <summary>
    /// A mark's footprint as whole document pixels.
    /// </summary>
    /// <remarks>
    /// <b>One function because three callers have to agree exactly.</b> The
    /// rectangle a snapshot is saved from, the one an undo writes back into and
    /// the one a replay rebuilds are the same rectangle; two readings of the
    /// same rounding rule is how they would stop being.
    /// <para>
    /// Outward to whole pixels: a mark covering part of a pixel dirties all of
    /// it, and rounding inward leaves a hairline of the old drawing behind.
    /// </para>
    /// </remarks>
    private static SKRectI RegionOf(GeometryOps.BBox bounds) => new(
        (int)Math.Floor(bounds.MinX),
        (int)Math.Floor(bounds.MinY),
        (int)Math.Ceiling(bounds.MaxX),
        (int)Math.Ceiling(bounds.MaxY));

    /// <inheritdoc cref="InvalidateFrameRender"/>
    /// <param name="keepFramesOf">
    /// Non-null on a document swap, which then keeps every cached frame
    /// bitmap rather than dropping them (B362). Entries are keyed by frame
    /// identity, so a frame stays valid for the document it belongs to however
    /// many tabs you cross; what decides how many are held is the cache's own
    /// byte budget and LRU, which do not care which document one came from.
    /// Clearing them wholesale made every crossing a cold start — measured at
    /// 4,147,200 bytes rebuilt per crossing at 1080p, inside the switch.
    /// </param>
    /// <param name="keepFramesOf">
    /// Non-null on a document swap, which then keeps every cached frame
    /// bitmap rather than dropping them (B362). Entries are keyed by frame
    /// identity, so a frame stays valid for the document it belongs to however
    /// many tabs you cross; what decides how many are held is the cache's own
    /// byte budget and LRU, which do not care which document one came from.
    /// Clearing them wholesale made every crossing a cold start — measured at
    /// 4,147,200 bytes rebuilt per crossing at 1080p, inside the switch.
    /// </param>
    /// <summary>Every frame id a scene can still reach, across all its layers.</summary>
    private static IReadOnlySet<string> FrameIdsOf(Scene scene)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var layer in scene.Layers)
        {
            foreach (var cel in layer.Cels)
            {
                if (cel.Frame is { } frame) ids.Add(frame.Id);
            }
        }
        return ids;
    }

    private void ClearFrameRenders(Scene? keepFramesOf = null, bool keepPictures = false)
    {
        _publish.BumpRenderEpoch();
        if (keepFramesOf is null) _cache.Clear();
        _tileFrames.Clear();
        // A tab switch has already put the arriving document's own pictures
        // here (ParkPictures), and the epoch it just moved is the view model's,
        // not that document's: carry them to it, or the return re-blends every
        // layer of a picture it already has. Anything else means the document
        // changed wholesale, and they describe nothing.
        if (keepPictures) _revisits.Rebase(_publish.RenderEpoch);
        else _revisits.Clear();
        // Correctness does not need this — every flatten key carries the stamp of
        // tiles that no longer exist, so none of them can be found again. It is
        // here because "the whole document changed" is the moment those bytes are
        // certainly dead, and waiting for an LRU to notice would hold a document's
        // worth of viewports across a document switch.
        _tileFlats.Clear();
        _thumbs.Clear();
        _thumbWorker?.Flush();
        if (!keepPictures) _stackBake.Reset();
        _prewarm.Flush();
        _idleWarmFull = false;
        _holdTilesAfterStop = false;
        // Every bitmap a saved patch could be swapped into has just gone, so the
        // patches describe nothing (Q167).
        _markSnapshots.Clear();
    }

    /// <summary>
    /// Whether the paper's corner is somewhere other than stroke (0, 0) — the
    /// canvas has been grown or cropped on its left or top (B409).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The frame cache renders such a document correctly: the origin reaches
    /// <c>FrameRasterizer.Materialize</c> and every picture that comes out of
    /// the cache. Appending a stroke at pen-up and both undo repairs, the
    /// saved pixels and the region replay, take the corner too: their
    /// rectangles are in the picture's own pixels (<see cref="RepaintBoundsOf"/>).
    /// </para>
    /// <para>
    /// <b>What still stands down here</b>, because it indexes a bitmap or a
    /// tile as though the paper started at zero: keeping the live mark at
    /// pen-up rather than stamping the record again, the playback tiles, the
    /// warms and prepared frames, and a <c>StrokeCheckpoint</c>. On paper that
    /// has moved each of those rebuilds from the record instead, which is
    /// exact and slower. Teaching them the corner is the rest of the roadmap
    /// item <i>A grown document paints, undoes and plays back at full speed</i>.
    /// </para>
    /// </remarks>
    private bool PaperHasMoved => Scene.Left != 0 || Scene.Top != 0;

    /// <summary>The paper's corner in stroke coordinates, as the brush engine takes it.</summary>
    private SKPointI PaperCorner => new(Scene.Left, Scene.Top);

    /// <summary>
    /// A stroke's mirror and wrap copies, for the live dabs — which are in surface
    /// pixels (B422) while the copies are reflections in stroke coordinates.
    /// </summary>
    /// <remarks>
    /// Each copy conjugated by the corner: a surface point goes back to stroke
    /// coordinates, through the reflection, and out to surface pixels again. On
    /// paper that has not moved this is exactly <see cref="BrushEngine.SymmetryCopies"/>.
    /// </remarks>
    private SKMatrix?[] SurfaceSymmetryCopies(Stroke live)
    {
        var copies = BrushEngine.SymmetryCopies(live);
        if (!PaperHasMoved) return copies;
        var toStroke = SKMatrix.CreateTranslation(Scene.Left, Scene.Top);
        var toSurface = SKMatrix.CreateTranslation(-Scene.Left, -Scene.Top);
        var moved = new SKMatrix?[copies.Length];
        for (var i = 0; i < copies.Length; i++)
        {
            moved[i] = copies[i] is { } m ? toSurface.PreConcat(m).PreConcat(toStroke) : null;
        }
        return moved;
    }

    /// <summary>
    /// Commit one stroke's pixels incrementally — onto the cached bitmap, and
    /// into the cached tiles when playback holds this frame as tiles. Both
    /// are invariant 6's shape: work proportional to the stroke.
    /// </summary>
    private void AppendToFrameRender(
        Lightbox.Core.Documents.Frame target, Stroke stroke, LiveMark? promoted = null)
    {
        if (_cache.Rig.IsPosed(target))
        {
            // B382. A posed drawing's cached pixels are a pose of the record,
            // keyed by cel, and the stroke now holds rest geometry: stamping it
            // onto that bitmap would put a rest-space mark inside a posed
            // picture, and onto cel 0's entry whatever the playhead says. The
            // record changed, so the render is rebuilt from it — the one route
            // that is exact for a rig, and the one the undo of this same mark
            // already takes (RepaintRegion refuses a posed frame). The cost is
            // real and recorded under B382: a pen lift on a posed drawing
            // re-renders that drawing from its record, where an unrigged one
            // appends one stroke. Appending the posed stroke to the playhead's
            // cel entry would be exact for THAT cel and leave every other cel
            // of a held drawing stale, which is why it is not done.
            InvalidateFrameRender(target.Id);
            return;
        }
        // Unconditionally, now that playback warms the tile cache on bounded
        // documents too: a no-op for a frame tiles do not hold, and a stroke
        // tiles cannot say evicts the frame's entry itself. Skipping this on
        // the bounded arm would leave playback-warmed tiles one stroke stale
        // — the next play would show the drawing without its newest line.
        // A warm in flight was started from this frame's record as it stood a
        // stroke ago. The bitmap arm below caches the frame either way, so a
        // stale bitmap warm would be refused on arrival — but the tile arm
        // returns without caching anything, and a stale tile warm would then
        // install a version of the drawing missing its newest line. Flushing is
        // free here: warms are only ever requested while playing.
        _prewarm.Flush();
        _idleWarmFull = false;
        _holdTilesAfterStop = false;
        // The append's parts, for the lab (B424): each a static read off.
        SKBitmap bitmap;
        using (Services.PerfLog.Begin("append.get")) bitmap = _cache.Get(target, Scene.Width, Scene.Height);
        // Q167, and the ordering is the whole of it: this is the last moment the
        // pixels under the mark still exist, and Get above is what guarantees
        // there is a bitmap to read them from. Held rather than filed, because
        // the step this belongs to has not been pushed yet and so has no
        // revision — see MarkSnapshot.Promote.
        if (RepaintBoundsOf(stroke) is { } footprint)
        {
            using (Services.PerfLog.Begin("append.hold")) _markSnapshots.Hold(_cache, target, RegionOf(footprint));
        }
        if (promoted is not null)
        {
            // One mark, made once: the pixels the artist drew, not a second
            // rendering of them (docs/DESIGN-paint-path.md).
            using (Services.PerfLog.Begin("append.promote"))
            {
                FrameRasterizer.Promote(bitmap, promoted.Pixels, promoted.Region, stroke);
            }
            PromotedStrokes++;
        }
        else
        {
            // With the paper's corner, as the bitmap was rendered (B409): on
            // paper grown on its left or top the stamp lands where Materialize
            // would put it, so the append stays bit-identical to a rebuild.
            using (Services.PerfLog.Begin("append.raster")) FrameRasterizer.Append(bitmap, stroke, PaperCorner);
        }
        // After the bitmap, because the tiles take the mark from it (B424): one
        // stamp for the frame, a copy for the tiles, not a stamp per tile.
        using (Services.PerfLog.Begin("append.tiles")) _tileFrames.Append(target, stroke, bitmap, Scene.Width, Scene.Height, PaperCorner);
        // Almost always a no-op — the active layer's own segment is never
        // baked — but the same Frame can be exposed on another layer too, and
        // a bake covering that layer would otherwise keep the pre-stroke
        // pixels. Two hash lookups buys never having to think about it.
        _stackBake.NoteFrameChanged(target.Id);
    }

    /// <summary>
    /// Hold every cached bitmap a published pass list borrows, and give back the
    /// release that lets go of them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The lifetime protocol B125 stage 1 built and nothing had yet used.</b>
    /// A pass carries an <see cref="SKBitmap"/> the frame cache owns, and cache
    /// eviction disposes it. While the composite was synchronous on this thread
    /// that was safe by construction — only the finished image crossed, and
    /// <c>CanvasControl._retired</c> managed its lifetime. A published pass list
    /// outlives the call, so an eviction between publish and render would free
    /// pixels Skia is about to read: a use-after-free in native code, which is
    /// B130's exact signature — no managed stack, an empty crash log, and
    /// "Lightbox dies as soon as I touch anything".
    /// </para>
    /// <para>
    /// <b>Counted rather than flagged</b>, because one bitmap can be in two live
    /// pass lists at once — the same cel exposed on two layers, or a publish
    /// overlapping the one before it — and a boolean would free it on the first
    /// release while the second reader was still going.
    /// </para>
    /// <para>
    /// Bitmaps the cache does not own (the live scratch, a bake) pass through
    /// harmlessly: a pin the cache never evicts is a dictionary entry that the
    /// release takes straight back out.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Let go of everything a published snapshot held: unpin what it borrowed,
    /// free what this publish allocated.
    /// </summary>
    /// <remarks>
    /// <b>Two opposite operations on one list, which is why they are named
    /// together.</b> Layer bitmaps belong to the frame cache and must be released
    /// without being freed; flattened tile bitmaps belong to nobody and must be
    /// freed. Disposing a borrowed one is B130; leaking an owned one is a
    /// viewport-sized bitmap per frame of playback.
    /// </remarks>
    /// <summary>
    /// What is being edited live, as the pass builder reads it — one expression
    /// for the tick and for a frame prepared ahead, so the two cannot describe a
    /// frame differently.
    /// </summary>
    private ScenePassBuilder.LiveEdit LiveEditNow() =>
        new ScenePassBuilder.LiveEdit(
            _live.Composite, _live.Scratch, _live.PostScratch, _live.PostStampedPoints,
            _liveShape, _liveGradient, LiveTextPaint, _strokeBuilder.Current,
            _transform.Preview, _transform.Frames,
            _transform.BandPasses,
            // The moving/staying split stays behind a delegate because building
            // it caches bitmaps and owns their disposal — state with a lifetime,
            // which is the one thing the pure builder must not hold. Held in a
            // field rather than written as a lambda here: a lambda capturing
            // `this` allocates a closure and a delegate on every publish, and a
            // publish happens per pointer event while drawing.
            _passTransformSplit ??= TransformSplitFor,
            TransformMesh: _transform.CageMeshOnSurface,
            MaskEditing: EditingLayerMask,
            TipScratch: BuildLiveTip(),
            TipBounds: _live.TipUsed,
            // Read AFTER BuildLiveTip, which is what sets it. Argument evaluation
            // is left to right, so this is the scale the tip above was stamped at.
            TipScale: _live.TipScale,
            // B334: what the passes have actually covered, so the compositor can
            // show the raw stamped ink everywhere they have not.
            PostUsed: _live.PostUsed,
            // Q216: whole drawings move, so their ghosts can move with them.
            GhostsFollow: _transform.Filter is null,
            TransformFrameIds: _transform.FrameIds,
            GhostSheet: _passGhostSheet ??= GhostSheetFor,
            // Q216: a ramp gives each drawing its own share of the box.
            RampPreview: RampApplies ? _passRampPreview ??= RampPreviewAt : null,
            // The owner's "near live, rest on pause": the far ghosts at the
            // last pause's box, as one sheet between pauses.
            RampSettledPreview: RampApplies ? _passRampSettledPreview ??= RampSettledPreviewAt : null,
            RampFarSheet: RampApplies ? _passRampFarSheet ??= RampFarSheetFor : null);

    private Action ReleaseFor(List<RenderPass> passes, List<SKBitmap>? owned)
    {
        var unpin = PinPasses(passes);
        if (owned is null || owned.Count == 0) return unpin;
        return () =>
        {
            unpin();
            for (var i = 0; i < owned.Count; i++) owned[i].Dispose();
        };
    }

    private Action PinPasses(List<RenderPass> passes)
    {
        // One list per publish, sized to the passes rather than grown. A publish
        // runs per pointer event while drawing, so this is on the drawing path.
        var held = new List<SKBitmap>(passes.Count);
        for (var i = 0; i < passes.Count; i++)
        {
            if (passes[i].Bitmap is { } bmp) Hold(bmp);
            // B392: a mask is a cache bitmap too, and the snapshot draws it
            // after the publish's own fetch holds are gone.
            if (passes[i].Shapes is { } shapes)
            {
                for (var s = 0; s < shapes.Count; s++) HoldShape(shapes[s]);
            }
        }

        // A folder's shape (Q215) draws from every member and each member's
        // mask, and all of them are cache bitmaps the snapshot reads late.
        void HoldShape(PassShape shape)
        {
            Hold(shape.Mask);
            if (shape.Carve is { } carve) Hold(carve);
            if (shape.Or is not { } members) return;
            for (var m = 0; m < members.Count; m++) HoldShape(members[m]);
        }

        void Hold(SKBitmap bmp)
        {
            // Both caches, because a pass list mixes their bitmaps: layer rasters
            // belong to the frame cache and flattened tiles to the flatten cache
            // (B167 phase 2). Asking which owns a given bitmap would be a third
            // answer to a question two caches already answer for themselves — and
            // a pin on a cache that does not own it is a dictionary entry the
            // matching unpin takes straight back out, which is the same way a
            // live scratch bitmap has always passed through here.
            _cache.Pin(bmp);
            _tileFlats.Pin(bmp);
            held.Add(bmp);
        }

        return () =>
        {
            for (var i = 0; i < held.Count; i++)
            {
                _cache.Unpin(held[i]);
                _tileFlats.Unpin(held[i]);
            }
        };
    }

    /// <summary>
    /// Who published while the clock was running (B178) — the counter its
    /// entry asks for instead of another change to the publish path. Declared
    /// in this partial because only the publish path writes it.
    /// </summary>
    private readonly PublishTally _publishTally = new();

    /// <inheritdoc cref="_publishTally"/>
    internal PublishTally ReportPublishTally => _publishTally;

    /// <summary>Composite the scene for the current playhead and hand it to the view.</summary>
    /// <param name="publisher">
    /// Compiler-stamped name of the member that asked, for B178's per-caller
    /// tally. Never pass it by hand — the value's worth is that it cannot lie
    /// about where the call came from.
    /// </param>
    /// <summary>
    /// The last few published frames and the buffers behind them, for looking
    /// at an artifact after it has gone. Off until armed from the Help menu.
    /// </summary>
    /// <remarks>
    /// Here rather than in <c>MainViewModel.cs</c> because that file is under a
    /// ratchet and this is new work: the rule is that new work goes into a
    /// partial rather than onto the end of a file that is already too big. The
    /// publish path this records from is in this partial anyway, which makes it
    /// the right home rather than merely an available one.
    /// </remarks>
    internal Services.FrameCapture Capture { get; } = new();

    /// <summary>
    /// Every frame the UI thread has built and what each cost (B321) — as a
    /// distribution, not a running total.
    /// </summary>
    /// <remarks>
    /// A <see cref="Services.Tally"/> rather than three fields because the mean
    /// alone was read off this and believed: one 2,062 ms stall in a session of
    /// 381 publishes put 5.4 ms on a build whose typical cost is 3.2, and the
    /// report drew a confident and wrong conclusion from it.
    /// </remarks>
    private readonly Services.Tally _buildTally = new();

    /// <inheritdoc cref="_buildTally"/>
    internal int ComposeCount => (int)_buildTally.Count;

    /// <inheritdoc cref="_buildTally"/>
    internal double ComposeTotalMs => _buildTally.TotalMs;

    /// <inheritdoc cref="_buildTally"/>
    internal double ComposeWorstMs => _buildTally.WorstMs;

    /// <inheritdoc cref="_buildTally"/>
    internal double ComposeMedianMs => _buildTally.MedianMs;

    /// <inheritdoc cref="Services.Tally.MeanIsDistorted"/>
    internal bool ComposeMeanIsDistorted => _buildTally.MeanIsDistorted;

    /// <summary>
    /// The whole publish cycle — one publish to the next — so every part of it
    /// can be measured as a share of something rather than in isolation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Because the parts stopped adding up.</b> After the dam's release was
    /// made prompt, the owner's capture read a hold of 28.31 ms and a
    /// <c>publish -&gt; drawn</c> of 31.92 — which together allow about sixteen
    /// publishes a second, and the session managed nine and a half. Roughly
    /// <b>forty-five milliseconds a cycle</b> is in neither, and no number in
    /// the report went anywhere near it.
    /// </para>
    /// <para>
    /// So the cycle is measured whole and the known parts are subtracted from
    /// it, the same discipline the frame build's phases were given after three
    /// of them summed to 2.52 ms of 22.63 and the report said nothing about the
    /// difference. A remainder that has to be printed cannot be a blind spot.
    /// </para>
    /// </remarks>
    private readonly Services.Tally _cycleTally = new();

    /// <summary>
    /// From the dam letting go to the publish it released actually running.
    /// </summary>
    /// <remarks>
    /// <b>The prime suspect, and it is there by choice.</b> The announcement now
    /// jumps ahead of pointer input, but <c>NoteFramePresented</c> releases the
    /// dam and then goes through <c>RequestSnapshot</c>, whose own post stays at
    /// Input — deliberately, because B73's ordering says a released publish must
    /// land behind the events already queued. So the release is prompt and the
    /// publish it triggers still waits for every queued pointer event, each
    /// paying its own stamping. Whether that is most of the missing time or a
    /// slice of it is exactly what this says.
    /// </remarks>
    private readonly Services.Tally _releaseToPublishTally = new();

    /// <inheritdoc cref="_cycleTally"/>
    internal Services.Tally CycleTally => _cycleTally;

    /// <inheritdoc cref="_releaseToPublishTally"/>
    internal Services.Tally ReleaseToPublishTally => _releaseToPublishTally;

    /// <summary>When the dam last let go, for the split above. Zero when it has not.</summary>
    internal long DamReleasedAtTicks { get; set; }

    /// <summary>
    /// The three phases inside one frame build, so a slow build names its own
    /// cause instead of being one number (B321's split, one level down).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Asked because the one number stopped discriminating.</b> B321 split
    /// the pen-to-screen wait and the split is what caught its own verdict
    /// being wrong. Its remaining term, "building each frame", then grew from
    /// 11.27 ms to 27.73 ms on the owner's machine and is now the largest work
    /// item in the chain — seven times the draw — and there is nothing in the
    /// report that says which of the three things it does is responsible.
    /// </para>
    /// <para>
    /// The three are genuinely different fixes, which is the point of
    /// separating them: <b>describing</b> is the pass list, the stack fold and
    /// the cel fetches, and a cost here is cache or bookkeeping;
    /// <b>compositing</b> is the CPU blend on the UI thread, and a cost here is
    /// B125 stage 6, which is architectural and expensive; <b>handing off</b>
    /// is the snapshot swap and the retire, and a cost here is neither.
    /// </para>
    /// </remarks>
    internal double BuildDescribeMs { get; private set; }

    /// <inheritdoc cref="BuildDescribeMs"/>
    internal double BuildComposeMs { get; private set; }

    /// <inheritdoc cref="BuildDescribeMs"/>
    internal double BuildHandoffMs { get; private set; }

    private double _buildStartDescribeMs;
    private double _buildStartComposeMs;
    private double _buildStartHandoffMs;
    private long _buildStartMisses;
    private long _buildStartEvictions;

    /// <summary>
    /// The single worst frame build, broken into the phases IT spent its time
    /// in, and whether a frame-cache miss happened inside it (B332).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The hypothesis this exists to refute.</b> `FrameBitmapCache.Get`
    /// counts a miss and then renders the whole frame synchronously on the
    /// calling thread, which mid-stroke is the UI thread inside the phase the
    /// report calls <em>describing it</em>. If that is the stall, the worst
    /// build is a describe-dominated build with a miss in it. If the worst
    /// build carries no miss, or spends its time compositing, the hypothesis is
    /// wrong and B332 says so.
    /// </para>
    /// <para>
    /// <b>Recorded for the worst build rather than averaged, because averaging
    /// is what hid this.</b> A mean over a thousand two-millisecond builds and
    /// one six-second one describes the thousand. Nothing in four captures
    /// could say which phase the six seconds was in, and the entry that
    /// depended on it guessed.
    /// </para>
    /// </remarks>
    internal (double TotalMs, double DescribeMs, double ComposeMs, double HandoffMs, long Misses,
        double AtSeconds, int StrokePoints, int StrokeDabs) WorstBuild { get; private set; }

    private static readonly long AppStartedTicks = System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>Wall clock at launch, so session seconds can be turned into a time of day (B189).</summary>
    internal static readonly DateTime AppStartedAt = DateTime.Now;

    /// <summary>
    /// Close off one frame's build, timed from the publish stamp (B321).
    /// </summary>
    /// <remarks>
    /// Reuses <see cref="PublishState.LastPublishTicks"/> rather than taking a
    /// second timestamp: it is stamped at the top of this method for the dam's
    /// liveness check, so it already marks the moment the build began and a
    /// second reading would only invite the two to drift.
    /// </remarks>
    private void NoteComposeCost()
    {
        var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - _publish.LastPublishTicks)
                 * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        _buildTally.Add(ms);

        // B332. Deltas rather than totals: the phase counters accumulate across
        // the session, so only the difference belongs to this build.
        if (ms > StallMs)
        {
            var missesHere = _cache.Misses - _buildStartMisses;
            SlowBuilds = (SlowBuilds.Slow + 1, SlowBuilds.SlowWithMiss + (missesHere > 0 ? 1 : 0));
            // Capped, because a list that grows with the fault is the shape of
            // cost this whole entry is about. Twelve is enough to see a pattern
            // and small enough that a bad session cannot make it a leak.
            _stallLostMs += ms;
            if (_slowBuildLog.Count < 20)
            {
                _slowBuildLog.Add((
                    ms,
                    (System.Diagnostics.Stopwatch.GetTimestamp() - AppStartedTicks)
                        / (double)System.Diagnostics.Stopwatch.Frequency,
                    _strokeBuilder.Current?.Points.Count ?? 0,
                    _live.StableDabs,
                    missesHere,
                    BuildDescribeMs - _buildStartDescribeMs));
            }
        }

        NoteMemory();
        // The overall limit (Q221), between publishes and never while playing:
        // playback evicts the most recent on purpose (B28), and a global
        // least-recently-used pass would undo that. Stop catches up.
        if (!IsPlaying) Lightbox.Raster.PictureMemory.Enforce();

        // The whole build, in its parts, for the headroom band's advice: it
        // names a cause only from these (the compose time alone, which is all
        // it had, could never see a drawing being rendered).
        Performance.RecordBuild(new Services.PerformanceMonitor.BuildSample(
            ms,
            BuildDescribeMs - _buildStartDescribeMs,
            BuildComposeMs - _buildStartComposeMs,
            BuildHandoffMs - _buildStartHandoffMs,
            _cache.Misses - _buildStartMisses,
            _cache.Evictions - _buildStartEvictions,
            (System.Diagnostics.Stopwatch.GetTimestamp() - AppStartedTicks)
                / (double)System.Diagnostics.Stopwatch.Frequency));

        if (ms > WorstBuild.TotalMs)
        {
            // **When, and what was under the pen.** The owner reports the stall on
            // the FIRST long stroke after opening and on subsequent long ones,
            // mid-stroke, after the start of the mark has already drawn. A
            // first-render story cannot explain the second half of that and a
            // stroke-length story cannot explain a build with cache misses in
            // it, so the report has to carry both facts about the same frame
            // instead of leaving them to be inferred from two other numbers.
            var live = _strokeBuilder.Current;
            WorstBuild = (
                ms,
                BuildDescribeMs - _buildStartDescribeMs,
                BuildComposeMs - _buildStartComposeMs,
                BuildHandoffMs - _buildStartHandoffMs,
                _cache.Misses - _buildStartMisses,
                (System.Diagnostics.Stopwatch.GetTimestamp() - AppStartedTicks)
                    / (double)System.Diagnostics.Stopwatch.Frequency,
                live?.Points.Count ?? 0,
                _live.StableDabs);
        }
    }

    /// <summary>
    /// Every publish since this view model was made. Each is a full-canvas
    /// composite after a structural edit (~200 ms on the owner-shaped document),
    /// so how many one edit pays is a number worth guarding.
    /// </summary>
    internal int PublishCount { get; private set; }

    private int _publishHolds;
    private bool _publishOwed;
    private bool _thumbsOwed;

    /// <summary>
    /// Until disposed, a publish only notes that the canvas is owed one; the
    /// last hold to go makes it, once.
    /// </summary>
    /// <remarks>
    /// An edit reaches the canvas through several hands — the listener on the
    /// record, the playhead it moves, the active layer it picks — and each used
    /// to publish. After a structural edit every publish composites the whole
    /// canvas (~200 ms on the owner-shaped document, the performance lab), so an
    /// X-sheet verb paid two or three and adding a frame three, for one picture.
    /// Never during playback: a tick's publish is the frame, and holding it
    /// would be a dropped frame.
    /// </remarks>
    internal PublishHold HoldPublishes()
    {
        _publishHolds++;
        return new PublishHold(this);
    }

    internal readonly struct PublishHold(MainViewModel vm) : IDisposable
    {
        public void Dispose() => vm.ReleasePublishes();
    }

    private void ReleasePublishes()
    {
        if (--_publishHolds > 0) return;
        // The canvas first, then the thumbnails: the picture the artist is
        // waiting for is not made to queue behind the docker's.
        if (_publishOwed)
        {
            _publishOwed = false;
            PublishSnapshot();
        }
        if (_thumbsOwed)
        {
            _thumbsOwed = false;
            RefreshThumbnails();
        }
    }

    public void PublishSnapshot(
        [System.Runtime.CompilerServices.CallerMemberName] string publisher = "")
    {
        if (_publishHolds > 0 && !IsPlaying)
        {
            _publishOwed = true;
            return;
        }
        using var perf = PerfLog.Begin(IsPlaying ? "publish.play" : "publish", publisher);
        PublishCount++;
        // What this publish fetches is the frame on screen: the still cache
        // keeps it, whatever the budget says, until the next publish.
        // Named up front, so a miss part way through cannot evict the stills
        // this publish has yet to fetch. Not while playing: the tick draws tiles.
        // A stroke's publishes keep the frame, so they name the same list again
        // rather than walk the layers on every pointer event.
        if (!_strokeBuilder.IsActive || _stillsOnScreen is null) _stillsOnScreen = StillImagesNeeded().ToList();
        using var onScreen = _cache.Publishing(IsPlaying ? null : _stillsOnScreen, Scene.Width, Scene.Height);
        // A frame arrived at with its drawings not cached: render them on the
        // workers, all at once, before this publish asks for them one by one.
        // Not while Stop holds the playback tiles: that frame is shown at
        // once and its stills arrive in the background (Q218).
        if (!IsPlaying && !_strokeBuilder.IsActive && !_holdTilesAfterStop) RenderMissingStillsInParallel();
        // B178: publishing outran drawing 1.5× in the field capture — 757
        // published against 339 ticks — and which of PublishSnapshot's 45 call
        // sites supply the surplus is a question for a counter, not a grep.
        // Tallied during playback only, so the table is the tick's surplus
        // rather than thousands of legitimate pointer publishes.
        if (IsPlaying) _publishTally.Note(publisher);

        // Any publish satisfies a deferred one — the snapshot it hands over is
        // built from the current state, which includes whatever the deferral
        // was waiting to show.
        // A publish satisfies whatever deferral was open, however it came to be
        // let through — and until now only two of the three ways closed the
        // BOOKS on it. The pointer-event path (CanvasIsBehind answering false
        // because AdoptRenderedSeq saw the draw) published and left the tally
        // open, so `publish held back` was a mean over the quarter of deferrals
        // that happened to go through the announcement or the timer. Measured
        // 2026-08-27: 1,568 deferrals against 388 accounted releases.
        if (_publish.WaitingForPresent) NoteDamReleased(byPresent: true, byEvent: true);
        _publish.WaitingForPresent = false;
        var publishAt = System.Diagnostics.Stopwatch.GetTimestamp();
        // Before LastPublishTicks is overwritten, because that field IS the
        // previous publish until this line moves it.
        if (_publish.LastPublishTicks != 0)
        {
            // **B332/B322: a preview stall is not a slow frame.** The owner
            // reported the preview freezing several times in a session whose
            // build census found ONE stall — because a frame that arrives on
            // time carrying a mark that has stopped growing is not slow, it is
            // empty. Two ways that happens: the publish itself gapped, or it
            // arrived without a tip because the budget refused one. Both are
            // invisible to a timer on the build, and both are what the artist
            // calls stalling.
            if (_strokeBuilder.IsActive) NoteStrokeInkShown();
        if (InkAudit && _strokeBuilder.IsActive)
        {
            PrepareLiveMark();
            AuditInk(_live.PostStampedPoints > 0 ? _live.PostScratch : _live.Scratch, _live.TipUsed);
        }

        NotePreviewGap(publishAt);
            _cycleTally.Add((publishAt - _publish.LastPublishTicks)
                            * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        }
        if (DamReleasedAtTicks != 0)
        {
            _releaseToPublishTally.Add((publishAt - DamReleasedAtTicks)
                                       * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            DamReleasedAtTicks = 0;
        }
        _publish.LastPublishTicks = publishAt;

        // **B332: the worst build has to name its own phase.** Everything the
        // report says about where a build's time goes is a MEAN over every
        // build, and the distribution is 2 ms typical against six SECONDS
        // worst — so the mean describes the typical frame and says nothing
        // about the stall, which is the only part an artist feels. Four
        // captures blamed "describing it" on that basis and none of them could
        // have distinguished a slow phase from one slow frame.
        _buildStartDescribeMs = BuildDescribeMs;
        _buildStartComposeMs = BuildComposeMs;
        _buildStartHandoffMs = BuildHandoffMs;
        _buildStartMisses = _cache.Misses;
        _buildStartEvictions = _cache.Evictions;

        // Belt to the release at the end of this method: if an exception left
        // holds behind, the next publish must not stack a second set on top.
        ReleaseFetchHolds();

        var scene = Scene;

        // Take whatever the prewarmer finished since the last publish, BEFORE
        // the pass list asks the caches for anything. Draining afterwards would
        // install a frame one publish after the one that needed it, which is the
        // whole of the benefit gone.
        TakeWarmedFrames();
        ReleaseHeldTilesIfStillsReady();

        // B165, second half: if this frame would compose to exactly the pixels
        // already on screen, do not compose it.
        //
        // On 2s every second playhead position exposes the drawings the last one
        // did, so the composite is identical — and at 4K that composite measured
        // 62.76 ms against an 83.3 ms budget, the largest single cost in the tick.
        // Unlike B125's GPU work this is route-independent: it applies wherever
        // the composite would have happened, including the tiled path playback
        // actually takes.
        //
        // Playback only. While drawing, a publish is how a mark reaches the
        // screen, and the dirty-region machinery already makes that cheap; adding
        // a second "did anything change" question there would be two answers to
        // one question, which is how they come to disagree.
        var fingerprint = new Rendering.FrameFingerprint(
            CurrentFrameIndex, ComposeScale, _publish.Viewport,
            CameraViewTransform(ComposeScale),
            Rendering.UnchangedLayerRun.VisibleLayers(scene));
        if (IsPlaying
            && Rendering.FrameFingerprint.WouldBeIdentical(
                _publish.LastPublished, fingerprint, scene,
                anythingDirty: _publish.AnythingDirty))
        {
            _publish.FramesReused++;
            // Still prewarm: the worker is guessing at frames after this one, and
            // a reused frame is exactly when there is spare time to do it in.
            RequestPlaybackPrewarm(IsPlaying, ComposeScale);
            return;
        }

        // A frame composed before — a second lap, or prepared ahead — is shown
        // from the cache as it is, without building it: the pass list, the folds
        // and the tile flattening below are what a playing tick spends the UI
        // thread on, and paced by the screen's refresh that time holds the
        // refresh itself (Q248).
        if (TryShowPlayingFrameFromCache(fingerprint, scene))
        {
            RequestPlaybackPrewarm(IsPlaying, ComposeScale);
            return;
        }

        // The pass list is built by ScenePassBuilder (B166): a pure function
        // from the document and the state below to an ordered list, with no
        // surface and no graphics context in it. It was 230 lines here, and
        // it is what B125 stage 3 hands across a thread — so it is worth
        // being a named unit whose inputs are written down.
        var passState = new ScenePassBuilder.State(
            CurrentFrameIndex,
            // Asked once here rather than per layer inside the loop, which means
            // a layerless document now reaches it — ActiveLayer indexes and
            // throws on one. It used to be unreachable rather than safe.
            scene.Layers.Count > 0 ? ActiveLayer.Id : null,
            IsPlaying, IsLightTable,
            HaveViewport: _publish.Viewport is { Width: > 0, Height: > 0 },
            Onion,
            // A stop holding the playback tiles composes as a scrub does
            // (phase 3, Q218) — the only thing IsScrubbing changes in the
            // builder is that tile mode is on.
            IsScrubbing || _holdTilesAfterStop,
            // Depth answers to a camera move, so it applies exactly when the
            // composite is about to be drawn under the camera's matrix.
            ThroughCamera: ViewThroughCamera,
            GhostsLater: _holdTilesAfterStop);
        // The frame is about to read the live mark: finish what the pen has
        // touched since the last one did.
        PrepareLiveMark();
        var live = LiveEditNow();

        var built = ScenePassBuilder.Describe(scene, passState, _cache, _tileFallbacks, live);
        var tileNativeDoc = built.TileNative;

        // Fold the layers that are not being drawn on into two baked bitmaps,
        // and materialize the rest — see LayerStackBake for the whole
        // argument. The fold sits BETWEEN describing and fetching on purpose
        // (B198): a spec under a valid bake is never handed to the cache, so
        // its cel does not need to be resident at all, which is what dissolves
        // the wall where one frame's working set outgrows the cache budget and
        // every recomposite re-rasterizes what the last one evicted. Held off
        // during playback, where the pass list changes every frame and a bake
        // could never be reused before it was stale. Downstream (the ring, the
        // culled path, the tiled path) sees a shorter list of the same pixels.
        // Both folds are asked every publish, even the one that will decline.
        // Each owns a "was I serving a bake last time" flag, and skipping the call
        // leaves that flag stale — so stopping playback could miss a fold
        // transition, and a missed transition is folded and unfolded pixels mixed
        // on one surface by a dirty-region patch. Declining is cheap; not asking
        // is not.
        var passes = _stackBake.Fold(
            built, scene.Width, scene.Height, hold: IsPlaying,
            _materializePass ??= MaterializePass,
            out var foldTransitioned);

        // B165. During playback the not-being-drawn-on segment changes every
        // frame, so Fold above gives up — but the layers holding still for the
        // whole range do not, and folding those is one blend instead of however
        // many there are. A five-frame two-layer capture showed 1 138 layer passes
        // over 568 ticks: a held BG plate, a colour hold and a locked prop
        // re-blended twelve times a second to produce pixels already on screen.
        //
        // The count comes from the exposure sheet rather than from the passes,
        // because they are two different questions: which layers hold still over
        // time is a property of the document, and whether a run may be pre-folded
        // at all is a property of their blends, which the bake checks itself.
        // Zero when not playing, which is how the held segment gets reset.
        var heldRun = IsPlaying
            ? UnchangedLayerRun.HeldPrefix(scene, EffectiveStartFrame, EffectiveEndFrame)
            : 0;
        passes = _stackBake.FoldHeldRun(
            passes, heldRun, scene.Width, scene.Height, out var heldTransitioned);
        foldTransitioned |= heldTransitioned;

        // Q143: what the viewed variant wears, one pass over the whole stack.
        // Appended after the folds so every compositor route carries it; the
        // bitmap is cached per frame index in MainViewModel.Variants.cs, and a
        // bitmap neither cache owns passes through pin/unpin harmlessly. Null
        // — one delegate test — for everyone not viewing a dressed variant.
        if (WornOverlayFor(scene, CurrentFrameIndex) is { } worn)
        {
            passes.Add(new RenderPass(worn, null, 1.0));
        }

        // A fold transition repaints everything once (see the out parameter's
        // remarks): folded and unfolded pixels can differ by an LSB, and a
        // dirty-region patch must never mix the two on one surface.
        if (foldTransitioned) _publish.RepaintEverythingThisPublish();

        // Compose at the resolution the canvas can actually show. A 4K document
        // in a laptop window is displayed at roughly 40%, and handing the
        // renderer full detail makes it rescale 8.3 M pixels on every frame —
        // ~29 ms, which is the whole stutter budget before anything is drawn.
        var renderScale = ComposeScale;
        var cameraView = CameraViewTransform(renderScale);

        // What changed since the last publish. Null means "everything", which is
        // what a frame change, a layer edit or a view change produces.
        //
        // Read BEFORE the routing decision on purpose: whether culling is worth
        // taking depends entirely on this, per B121 in ComposePlan.
        // Q305: the layer being painted may be drawn somewhere its keys put it.
        var dirty = CoverActivePlacement(_publish.TakeDirty());

        // A dirty rect is document-space on the layer being painted, and a
        // layer with a depth lands its pixels somewhere else on screen while
        // the view is through the camera. Widened here — the one funnel every
        // MarkDirty drains through — so the ring's and the cull's clips cover
        // the plane without either learning about parallax. The whole check
        // costs a null test on documents that never author a depth.
        if (dirty is { } dirtyRect && ViewThroughCamera
            && scene.Camera is { } dirtyCam
            && scene.Layers.Count > 0 && ActiveLayer.HasDepth)
        {
            var parallaxFrame = Rendering.ParallaxTransform.Prepare(
                CameraOps.At(dirtyCam, CurrentFrameIndex, scene.Width, scene.Height),
                CameraFraming.Centred(scene.Width, scene.Height),
                dirtyCam.OutputWidth, dirtyCam.OutputHeight);
            if (parallaxFrame?.MatrixFor(ActiveLayer.Depth) is { } planeMatrix)
            {
                dirty = Rendering.ParallaxTransform.CoverPlane(dirtyRect, planeMatrix);
            }
        }

        // Which compositor, on what surface, covering what (B166). Arithmetic on
        // six numbers, and the three conditions in it were each learned by
        // breaking them — so it lives where it can be asserted on directly
        // rather than only through a composed image.
        var plan = ComposePlan.For(
            scene.Width, scene.Height,
            cameraView is null ? null : new SKSizeI(scene.Camera!.OutputWidth, scene.Camera!.OutputHeight),
            _publish.Viewport, dirty, tileNativeDoc, renderScale);
        var viewWidth = plan.ViewWidth;
        var viewHeight = plan.ViewHeight;
        var info = plan.Info;

        // B170's breadcrumb: if the next thing that happens is a native crash,
        // the report can at least say whether a stroke was live and which
        // compositor the last publish took — the two facts its diagnosis
        // needs from the next sighting. Const strings on purpose; this runs
        // per pointer event and an enum ToString allocates.
        Services.DiagnosticLog.NoteRender(
            live.BrushStroke is not null || live.Shape is not null
                || live.Gradient is not null || live.Composite is not null,
            plan.Route switch
            {
                ComposeRoute.Ring => "ring",
                ComposeRoute.ViewportCulled => "culled (deferred)",
                _ => "tiled (deferred)",
            });

        var seq = _publish.NextSequence();
        var background = SceneRenderer.BackgroundOf(scene);
        // Everything above this line is describing the frame: the pass list,
        // the stack fold and the cel fetches. Timed from the publish stamp for
        // NoteComposeCost's reason — one clock, no drift between the parts and
        // the whole (B321).
        BuildDescribeMs += (System.Diagnostics.Stopwatch.GetTimestamp() - _publish.LastPublishTicks)
                           * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var composeScope = Profile(_profilingTick, Services.TickProfile.Phase.Compose);
        SKRectI? usedClip = null;

        // Which document rectangle the finished image actually covers. Decided by
        // the route rather than set in each branch, so it cannot disagree with the
        // surface it describes.
        var imageCovers = plan.ImageCovers;

        SKImage? image;
        DeferredCompose? deferred = null;
        // Bitmaps this publish allocated rather than borrowed (B167 phase 3a):
        // flattened tiles. Borrowed passes are unpinned when the snapshot dies;
        // these have to be freed, which is the opposite operation and the one
        // thing easy to get wrong now that they cross a thread.
        List<SKBitmap>? flattenedOwned = null;
        if (plan.Route == ComposeRoute.Tiled)
        {
            // Tiled compositing covers only the visible viewport.
            //
            // Tile passes are flattened into bitmap passes first (B167 phase 3),
            // which is what makes the composite below a pure function of bitmaps
            // and therefore movable to the render thread. A flattened bitmap is
            // now usually borrowed from the flatten cache (B167 phase 2) and
            // unpinned; only one the cache refused is owned here and disposed.
            // B167 phase 3b: describe it rather than do it. Flattening still
            // happens here — it needs the tile cache — but the blending, which
            // phase 1 measured at roughly two thirds of Compose, moves to the
            // draw op where the graphics context is.
            var vp = _publish.Viewport!.Value;
            flattenedOwned = [];
            passes = FlattenTilePasses(passes, scene, vp, renderScale, flattenedOwned);
            deferred = new DeferredCompose(
                passes, background, renderScale, info, vp, Tiled: true);
            image = null;
            usedClip = imageCovers;
        }
        else if (plan.CullRect is { } cullRect)
        {
            // B82: bounded canvas, culled to the clamped visible rectangle.
            // B125 stage 3b: describe it rather than do it. The culled route is
            // the one that can move — it already built a fresh surface every
            // publish and filled all of it, so nothing is lost by building it on
            // the render thread instead, where the graphics context is. The ring
            // and the tiled path stay here; see DeferredCompose for why.
            AssertNoLiveScratchCrossesTheThread(passes);
            deferred = new DeferredCompose(passes, background, renderScale, info, cullRect);
            image = null;
            usedClip = cullRect;
            // This publish went around the ring, so every buffer in it now holds
            // an older frame than the artist is looking at. ComposeRing decides
            // what to repaint from its own staleness, so a buffer that believes
            // it is current would repaint a dab onto the previous frame's art and
            // leave the rest of it showing.
            //
            // **Honest note: this is unproven defence, not a tested fix.** I could
            // not construct the stale case through the public API —
            // `AnIncrementalPublishAfterACulledOneDoesNotShowThePreviousFrame`
            // passes with this line deleted, because every EndStroke publishes
            // whole-canvas and marks the other two buffers NeedsFull, so the
            // rotation lands on a buffer that repaints in full anyway. It is kept
            // because it costs nothing (it only runs on a publish that repaints
            // everything regardless) and because stale pixels are wrong quietly,
            // which is the failure this codebase is least able to notice. If a
            // later change makes ComposeRing keep buffers warm across full
            // publishes, this line stops being redundant and starts being load-
            // bearing — do not delete it as dead code on the strength of the test
            // passing without it.
            _composeRing.InvalidateAll();
        }
        else
        {
            // The ring, over the whole document or over a window onto it (B291).
            // `plan.Origin` is zero for the whole-document case, so that route is
            // byte-for-byte what it always was.
            // A paused whole-page publish of a frame already seen draws the
            // picture it made then (the lab, 2026-10-11: ~320 ms a flip back on
            // 30 layers). Keyed by exactly what the compositor reads — see
            // RevisitKey — and only for plain layers with nothing live.
            var revisit = ReuseRevisits && !IsPlaying && dirty is null && cameraView is null
                && live.BrushStroke is null && live.Shape is null && live.Gradient is null && live.Composite is null
                && RevisitKey.CanKey(passes)
                    ? new RevisitKey([.. passes], background, renderScale, plan.Origin,
                        new SKSizeI(info.Width, info.Height), _publish.RenderEpoch, _editor.Revision)
                    : null;
            var seen = revisit is null ? null : _revisits.Find(revisit);
            image = _composeRing.Publish(info, dirty, (surface, clip) =>
            {
                usedClip = clip;
                if (seen is not null && clip is null)
                {
                    RevisitHits++;
                    var canvas = surface.Canvas;
                    canvas.Save();
                    canvas.ResetMatrix();
                    using var copy = new SKPaint { BlendMode = SKBlendMode.Src };
                    canvas.DrawImage(seen, 0, 0, copy);
                    canvas.Restore();
                    return;
                }
                SceneRenderer.ComposeInto(
                    surface, passes, background, clip, renderScale, cameraView, plan.Origin);
            }, renderScale, cameraView, plan.Origin);
            if (revisit is not null && seen is null && usedClip is null) _revisits.Store(revisit, image);
        }
        sw.Stop();
        BuildComposeMs += sw.Elapsed.TotalMilliseconds;
        composeScope?.Dispose();
        if (Environment.GetEnvironmentVariable("LIGHTBOX_PERFTRACE") is not null)
        {
            Console.Error.WriteLine($"[publish] dirty={dirty} clip={usedClip} passes={passes.Count} {sw.Elapsed.TotalMilliseconds:0.0}ms");
        }
        Performance.RecordPublish(sw.Elapsed.TotalMilliseconds);
        _publish.LastPublishClip = usedClip;
        _publish.LastPublished = fingerprint;
        // Everything from here is the handoff: the snapshot swap, the retired
        // images being disposed, and the invalidate. Timed apart from the
        // composite above because one number for both is what sent B156 after
        // the wrong half.
        var handoffFrom = System.Diagnostics.Stopwatch.GetTimestamp();
        using var handoffScope = Profile(_profilingTick, Services.TickProfile.Phase.Handoff);
        if (SnapshotChanged is { } handler)
        {
            // ALWAYS the full document size, whatever the compositor did. The canvas
            // derives its fit scale and its pointer mapping from these two numbers,
            // so reporting a culled image's size here moves the cursor off its mark
            // (CursorAlignmentTests measures exactly how far).
            //
            // The viewport passed alongside is the rectangle THIS image covers — not
            // the rectangle the canvas last asked for — because it is what tells the
            // painter where to put the image. Null means "the whole document", which
            // is what every uncalled path produces.
            var snapshot = new RenderSnapshot(
                image, (int)viewWidth, (int)viewHeight, seq, imageCovers,
                SnapshotGeometry.ChangedInImageSpace(
                    usedClip, imageCovers, renderScale, throughCamera: cameraView is not null),
                passes, ReleaseFor(passes, flattenedOwned), deferred)
            {
                // B167 phase 7: which composite this is, when it is one worth
                // keeping. Only while playing, and only with no live edit —
                // the same scope B165's reuse check already takes, for the same
                // reason. A composite taken mid-stroke is one nothing will ever
                // ask for again, and caching it would spend the budget on
                // frames that cannot be hit.
                // `deferred is not null` is the load-bearing half and it is not
                // belt-and-braces: a snapshot that already carries an image has
                // nothing left to compose, so Materialise returns before it ever
                // reaches the cache. Keying one would be a setting wired to
                // nothing — the failure this codebase keeps finding. The ring
                // route publishes an image; the tiled route playback takes does
                // not, which is where the saving is.
                // No stroke in flight, rather than "no scratch": the scratch is
                // allocated by the first stroke and kept for the session, so
                // testing it switched the cache off for good the moment
                // anything was drawn (found 2026-10-12).
                CacheKey = deferred is not null && IsPlaying
                    && _live.Composite is null && !_strokeBuilder.IsActive
                    ? new Rendering.ComposeKey(
                        fingerprint, _publish.RenderEpoch, _editor.Revision, StackStamp(scene, CurrentFrameIndex))
                    : null,
            };
            if (snapshot.CacheKey is { } placedKey)
            {
                NotePlaybackPlacement(placedKey, (int)viewWidth, (int)viewHeight, imageCovers);
            }
            // B321: the last unmeasured box in the chain from pen to screen.
            // Everything from the publish stamp at the top of this method to
            // here is the UI thread BUILDING the frame — the composite B189
            // sized at ~27 ms when it added the publish dam, and which nothing
            // has re-measured since. The rest of the chain is instrumented end
            // to end now, and a gap in the middle is the one place a cost can
            // still hide.
            BuildHandoffMs += (System.Diagnostics.Stopwatch.GetTimestamp() - handoffFrom)
                              * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            NoteComposeCost();
            Record();
            handler(snapshot);
        }
        else
        {
            // Recorded here too, before the image below is freed. A capture
            // that only worked when a canvas happened to be listening is a
            // diagnostic with a silent hole in it, and three tests found the
            // hole the same minute it was made.
            Record();
            // No canvas attached (headless or IPC-only): nobody would ever
            // free this image, and a live snapshot makes the next repaint
            // duplicate the whole buffer. A deferred composite needs no
            // disposal at all — it was never performed, which is the cheapest
            // this path has ever been.
            image?.Dispose();
            if (flattenedOwned is not null) foreach (var b in flattenedOwned) b.Dispose();
        }

        // Kept as a local so both arms above record the same thing from the
        // same state, rather than one of them drifting.
        //
        // Called AFTER the build is timed, and that is not tidiness. Recording
        // costs three scaled blits of document-sized bitmaps, and from inside
        // the timed window it added ~20 ms to a 22.63 ms "building each frame"
        // on the owner's machine — an instrument that made the thing it was
        // measuring look four times worse than it is, on 1,279 of 1,337
        // publishes. The buffers are unchanged by the handoff, so recording
        // here records exactly what the composite read.
        void Record()
        {
            if (!Capture.Armed) return;
            Capture.Note(
                image, _live.Scratch, _live.PostScratch,
                $"route {plan.Route} clip {usedClip} dirty {dirty} "
                + $"points {_strokeBuilder.Current?.Points.Count ?? 0} "
                + $"passRendered {_live.PostStampedPoints} passes {LivePostPasses}");
        }

        // The snapshot above holds its own pins on every bitmap still in the
        // pass list, so the per-fetch holds have done their job: from here a
        // later fetch evicting an earlier one is deferred disposal, not a
        // use-after-free.
        ReleaseFetchHolds();

        // **B332: fill the cache before the pen arrives, never while it is
        // moving.** The freeze is a whole-frame render on the UI thread, and the
        // capture of 2026-08-28 00:50 shows what it costs the artist: the two
        // strokes that read `following: never` are the first of the session and
        // the first after a thirteen-second pause, both sitting beside the one
        // 1131 ms build with two cache misses in it. Every other stroke began
        // following in 28-39 ms. **The freeze does not interrupt a stroke, it
        // eats the first one after an idle.**
        //
        // So the moment to pay for it is the idle itself, off this thread. That
        // is what the prewarmer already does for the playhead, and unlike every
        // other attempt on this entry it has NO visible trade: nothing stale is
        // shown, because nothing is shown at all until the pixels exist.
        WarmAtIdle();

        // Last, and after the frame is on its way to the screen: the worker
        // starts on the frames after this one while the artist is looking at
        // this one. Queued from here rather than from the playback tick so that
        // the guess is refreshed by every publish that moves the playhead —
        // scrubbing and stepping included, not only the timer.
        RequestPlaybackPrewarm(tileNativeDoc, renderScale);
    }

    /// <summary>
    /// Install whatever the prewarmer finished, or dispose it if the cache will
    /// not have it.
    /// </summary>
    /// <remarks>
    /// A cache refuses a warm when it already holds the frame, when the warm
    /// does not fit inside the byte budget, or when the frame is one that is
    /// never stored at all. All three are ordinary — speculative work is allowed
    /// to be wasted — and every one of them ends in the pixels being freed here
    /// rather than leaked.
    /// </remarks>
    /// <summary>
    /// Render the frames the next stroke will ask for, off the UI thread, while
    /// nobody is drawing (B332).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Only while idle, and that is the whole of its safety.</b> Adding work
    /// during a stroke is what took B322's fourth attempt from 2.41 ms a frame
    /// to 23.06; this runs when no stroke is in flight and nothing is playing,
    /// so the worst it can cost is a worker rendering a frame nobody ends up
    /// needing.
    /// </para>
    /// <para>
    /// <b>And it asks for nothing already held or already coming.</b> The
    /// prewarmer's <c>Request</c> supersedes its queue, so calling it every
    /// publish would restart the same render forever; <c>IsBusy</c> is the
    /// guard. Frames that sample the layers beneath are skipped because
    /// <c>CanCache</c> refuses them by design and a warm would be discarded on
    /// arrival.
    /// </para>
    /// </remarks>
    /// <summary>
    /// What idle time is for: first the frames the next stroke will ask for,
    /// then — when idle warming is on — the playback range, so that pressing
    /// play finds it rendered (playback phase 2b, Q214).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The range in the order it will play</b>: from the playhead to the end,
    /// then from the start back round to it. Where a window is all the tile
    /// budget allows (4K on the minimum spec, phase 1), it is the window play
    /// reaches first.
    /// </para>
    /// <para>
    /// <b>It stops when a cache refuses a warm for room</b> and starts again at
    /// the next edit: <c>InsertWarm</c> never evicts, so a full cache would
    /// otherwise have the workers render the rest of the range only to throw it
    /// away, after every publish.
    /// </para>
    /// <para>
    /// <b>Off without a way to hand results back while idle.</b> The app sets
    /// <see cref="Services.ThumbnailWorker.Post"/> at start; a headless test
    /// that does not leaves this off, so the suite's own timing budgets never
    /// share their cores with a warm they did not ask for.
    /// </para>
    /// </remarks>
    private void WarmAtIdle()
    {
        if (IsPlaying || IsBufferingPlay || _strokeBuilder.IsActive || _prewarm.IsBusy) return;
        _prewarm.Changed ??= OnPrewarmChanged;

        var jobs = StrokeWarmJobs() ?? [];
        var idle = IdleWarmingActive && !_idleWarmFull
            // Under the overall limit too (Q221): warming past it would only
            // have the broker take back what the warm just made, every publish.
            && Lightbox.Raster.PictureMemory.Total < Lightbox.Raster.PictureMemory.Brokered;
        if (idle)
        {
            // Then the drawings either side, which a flip lands on: the paused
            // canvas draws stills, and the playback range below is tiles.
            jobs.AddRange(NeighbourStillJobs());
            var tileNative = Scene.Camera is null
                && _publish.Viewport is { Width: > 0, Height: > 0 }
                && !Lightbox.Raster.EffectPasses.AnyLive(Scene);
            jobs.AddRange(PlaybackWarmJobs(PlaybackRangeInPlayOrder(), tileNative, ComposeScale));
        }
        // No warms on paper that has moved (B409): a warm renders off this
        // thread with no origin and would be adopted as the drawing.
        if (PaperHasMoved) jobs.Clear();
        if (jobs.Count > 0) _prewarm.Request(jobs, idle ? FramePrewarmer.IdleWorkers : 1);
    }

    /// <summary>Whether idle time renders the playback range: the artist's switch, and a UI to deliver to.</summary>
    internal bool IdleWarmingActive => Settings.WarmPlaybackAtIdle && Services.ThumbnailWorker.Post is not null;

    /// <summary>Set when a cache refused an idle warm for room; cleared by the next edit's flush.</summary>
    private bool _idleWarmFull;

    private int _prewarmDrainQueued;

    /// <summary>
    /// On a worker thread: a result is ready or the workers have stopped. One
    /// drain is posted to the UI thread however many arrive, and it asks for
    /// more when the workers are idle — which is how the warm restarts after
    /// an edit flushed it mid-run.
    /// </summary>
    private void OnPrewarmChanged()
    {
        if (Services.ThumbnailWorker.Post is not { } post) return;
        if (Interlocked.Exchange(ref _prewarmDrainQueued, 1) == 1) return;
        post(() =>
        {
            Interlocked.Exchange(ref _prewarmDrainQueued, 0);
            var refusedBefore = _prewarm.Refused;
            var installedBefore = _prewarm.Installed;
            TakeWarmedFrames();
            if (ContinueBuffering(
                    _prewarm.Installed == installedBefore && _prewarm.Refused > refusedBefore))
            {
                return;
            }
            if (ReleaseHeldTilesIfStillsReady()) PublishSnapshot();
            // A drain that installed nothing and was refused never asks again on
            // its own: asking again is how a refusal became a loop (B408). The
            // next publish — an edit, a frame change — asks afresh.
            if (_prewarm.Installed == installedBefore && _prewarm.Refused > refusedBefore) return;
            WarmAtIdle();
        });
    }

    // ---- stopping on the playback tiles (phase 3, Q218) -----------------------

    /// <summary>
    /// After Stop, the stopped frame keeps composing from the playback tiles
    /// until the still canvas's own images of it are ready.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why.</b> Playback composes from tiles and the paused canvas from
    /// document-sized bitmaps, so Stop used to render every drawing of the
    /// stopped frame on the UI thread before showing it: 5.7-8.8 s on the
    /// owner-shaped document (the lab, 2026-10-08). The tiles are already
    /// there; the idle warm makes the stills behind them.
    /// </para>
    /// <para>
    /// <b>The exception to "never leave a tiled still on screen", and its size.</b>
    /// The two routes give identical bytes from 50% zoom up (measured on the
    /// same frame at 100, 75, 60 and 50%). Further out the mip level resamples
    /// differently: about 2-3% of pixel values at stroke edges, at most 64/255,
    /// for the moment until the stills arrive — then the swap publishes the
    /// exact still. The owner chose instant at every zoom over a brief
    /// pause below 50% (Q218).
    /// </para>
    /// <para>
    /// Held only when every tileable drawing of the frame is in the tile cache,
    /// and only when there is a way to hand the stills back while idle
    /// (<see cref="Services.ThumbnailWorker.Post"/>): without one nothing would
    /// ever swap, and the tiled still would stay. Ended by the swap, an edit, a
    /// stroke starting, the playhead moving, or play.
    /// </para>
    /// </remarks>
    private bool _holdTilesAfterStop;

    internal bool HoldingTilesAfterStop => _holdTilesAfterStop;

    private bool CanHoldTilesOnStop()
    {
        if (Services.ThumbnailWorker.Post is null) return false;
        // The hold ends when the stills are all in; if they cannot all be in at
        // once — a still cache set smaller than one frame's drawings — it would
        // never end (B408). Then Stop does what it did before the hold existed.
        var stills = StillImagesNeeded().Count();
        if (stills > FrameBitmapCache.MaxEntries
            || stills * (long)Scene.Width * Scene.Height * 4 > FrameBitmapCache.ByteBudget)
        {
            return false;
        }
        if (Scene.Camera is not null || _publish.Viewport is not { Width: > 0, Height: > 0 }) return false;
        if (Lightbox.Raster.EffectPasses.AnyLive(Scene)) return false;
        foreach (var layer in Scene.Layers)
        {
            if (!Scene.IsLayerVisible(layer)) continue;
            if (ExposureSheet.ExposedFrame(layer, CurrentFrameIndex) is not { } frame) continue;
            // A drawing the tiles cannot hold is composed from its bitmap either
            // way, so it neither blocks the hold nor changes under it.
            if (!TileFrameCache.CanTileFrame(frame, _cache.Rig.IsPosed(frame))) continue;
            if (!_tileFrames.Holds(frame.Id)) return false;
        }
        return true;
    }

    /// <summary>
    /// End the hold if the still canvas now has every image the paused picture
    /// will draw — the frame and its onion ghosts (Q219) — true when it did.
    /// </summary>
    private bool ReleaseHeldTilesIfStillsReady()
    {
        if (!_holdTilesAfterStop || IsPlaying) return false;
        var scene = Scene;
        foreach (var (frame, cel) in StillImagesNeeded())
        {
            if (!_cache.Holds(frame, scene.Width, scene.Height, 1.0, cel)) return false;
        }
        _holdTilesAfterStop = false;
        // The navigator kept its picture through the hold; the still is here now.
        RefreshNavigatorThumb();
        return true;
    }

    /// <summary>
    /// The full-size images the paused picture at the playhead draws: each
    /// visible layer's drawing, and its onion ghosts as the pass builder itself
    /// would ask for them — asked of <see cref="ScenePassBuilder.GhostSpecsFor"/>
    /// rather than restated, so the two cannot disagree about which ghosts.
    /// </summary>
    private IEnumerable<(Frame Frame, int Cel)> StillImagesNeeded() => StillImagesNeeded(CurrentFrameIndex);

    /// <summary>
    /// The same, for the paused picture at <paramref name="index"/> — what a flip
    /// there would draw, which the idle warm prepares ahead of it.
    /// </summary>
    private IEnumerable<(Frame Frame, int Cel)> StillImagesNeeded(int index)
    {
        var scene = Scene;
        var still = new ScenePassBuilder.State(
            index, scene.Layers.Count > 0 ? ActiveLayer.Id : null,
            IsPlaying: false, IsLightTable,
            HaveViewport: _publish.Viewport is { Width: > 0, Height: > 0 },
            Onion);
        foreach (var layer in scene.Layers)
        {
            if (!scene.IsLayerVisible(layer)) continue;
            if (ExposureSheet.ExposedFrame(layer, index) is { } frame && FrameBitmapCache.CanCache(frame))
            {
                yield return (frame, index);
            }
            foreach (var ghost in ScenePassBuilder.GhostSpecsFor(layer, scene, still))
            {
                if (ghost.CelFrame is { } g && FrameBitmapCache.CanCache(g)) yield return (g, ghost.CelIndex);
            }
        }
    }

    /// <summary>The playback range from the playhead to its end, then from its start round to the playhead.</summary>
    private IEnumerable<int> PlaybackRangeInPlayOrder()
    {
        int start = EffectiveStartFrame, end = EffectiveEndFrame;
        var from = Math.Clamp(CurrentFrameIndex, start, end);
        for (var i = from; i <= end; i++) yield return i;
        for (var i = start; i < from; i++) yield return i;
    }

    /// <summary>
    /// Render the frame on screen's missing stills on the prewarmer's workers,
    /// in parallel, and wait for them, rather than have the publish render them
    /// one after another on this thread.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Found by the lab on a large document</b> (2026-10-09, 30 layers, 200
    /// drawings): a flip took 3.6 s at 1080p and 12.5 s at 4K, nearly all of it
    /// the UI thread rendering layer after layer (<c>raster.miss</c>) while the
    /// other cores idled. The wait is now about the slowest drawing rather than
    /// all of them in turn.
    /// </para>
    /// <para>
    /// Only when more than one is missing: a single still costs the same either
    /// way — an undo, a stroke — and the hand-off would only add latency.
    /// </para>
    /// </remarks>
    /// <summary>Finished pictures of paused frames, for a flip back (see <see cref="RevisitCache"/>).</summary>
    /// <remarks>
    /// Not readonly: it belongs to the document on screen, and a tab switch puts
    /// it down on the tab being left and picks up the arriving tab's
    /// (<see cref="DocumentScopedState.Picture"/>).
    /// </remarks>
    private RevisitCache _revisits = new();

    /// <summary>
    /// Put the pictures made for the document being left on its tab, and pick
    /// up the arriving tab's: the finished picture (<see cref="_revisits"/>)
    /// and the layer-stack bake.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a tab switch was slow.</b> Every layer's pixels survive a switch
    /// (B362), but what was made from them did not. Arriving re-blended every
    /// layer, 0.5 to 1.0 s on 31 layers at 1080p with no frame-cache miss at
    /// all, and the first strokes afterwards paid about the same again to
    /// rebuild the bake.
    /// </para>
    /// <para>
    /// <b>The bake has to travel too, or the picture is never found.</b> A
    /// kept picture is keyed by the passes it was blended from, and on a
    /// document being drawn on two of those are the bake's bitmaps; a bake
    /// rebuilt on arrival is a new bitmap and the key misses. Measured: the
    /// first version kept only the picture and still composed on every return.
    /// </para>
    /// <para>
    /// <b>Memory, deliberately.</b> A parked tab holds one picture and its bake
    /// bitmaps. The owner's rule is responsiveness first, memory only where it
    /// slows the app; closing the tab frees them. A tab with nothing to bring
    /// back arrives with an empty bake, which is what every arrival used to get.
    /// </para>
    /// </remarks>
    private void ParkPictures(DocumentTab? leaving, DocumentTab arriving)
    {
        var picture = arriving.State.Picture;
        var bake = arriving.State.Bake;
        arriving.State.Picture = null;
        arriving.State.Bake = null;
        if (leaving is not null)
        {
            // A return needs the frame it left, not the revisit budget's worth.
            _revisits.TrimTo(1);
            leaving.State.Picture = _revisits;
            leaving.State.Bake = _stackBake;
        }
        else
        {
            // The document on screen belonged to no tab: it was just closed.
            _revisits.Dispose();
            _stackBake.Reset();
        }
        _revisits = picture ?? new RevisitCache();
        _stackBake = bake ?? NewStackBake();
    }

    /// <summary>Free what a tab kept for a return that will not happen.</summary>
    private static void ForgetPictures(DocumentScopedState state)
    {
        state.Picture?.Dispose();
        state.Picture = null;
        // Through the bake's own retirement, which defers to the frame cache's
        // pins: a published pass may still carry one of its bitmaps.
        state.Bake?.Reset();
        state.Bake = null;
    }

    /// <summary>A bake that retires its bitmaps the way every bake must (see <see cref="LayerStackBake"/>).</summary>
    private LayerStackBake NewStackBake() => new() { RetireBitmap = _cache.DisposeExternal };

    /// <summary>Paused publishes that drew a frame's earlier picture instead of composing it — for tests.</summary>
    internal int RevisitHits { get; private set; }

    /// <summary>
    /// Whether a paused revisit may draw its earlier picture — on, and off only
    /// for a test that times compositing itself and must not be answered by
    /// the cache instead.
    /// </summary>
    internal bool ReuseRevisits { get; set; } = true;

    /// <summary>What the last paused publish named as the frame on screen.</summary>
    private List<(Frame Frame, int Cel)>? _stillsOnScreen;

    /// <summary>The most <see cref="RenderMissingStillsInParallel"/> has rendered at once — for tests.</summary>
    internal int LargestParallelRender { get; set; }

    /// <summary>What <see cref="RenderMissingStillsInParallel"/> rendered last — for tests.</summary>
    internal IReadOnlyList<(string FrameId, int Cel)> LastParallelBatch { get; private set; } = [];

    private void RenderMissingStillsInParallel()
    {
        var scene = Scene;
        var missing = StillImagesNeeded()
            .Where(s => !_cache.Holds(s.Frame, scene.Width, scene.Height, 1.0, s.Cel)
                        // A posed drawing renders through the cache's pose
                        // resolver, which a detached render does not have.
                        && !_cache.Rig.IsPosed(s.Frame))
            .DistinctBy(s => (s.Frame.Id, s.Cel))
            // The frame's own drawings before its ghosts (stable, so layer order
            // holds within each), so a cut below takes ghosts rather than layers.
            .OrderBy(s => s.Cel == CurrentFrameIndex ? 0 : 1)
            // No more than the cache can hold: past it the batch would evict its
            // own first renders for the publish to render again, and every one is
            // in hand before any is taken in — 30 layers at 4K with onion ghosts
            // is several GB. The rest render the ordinary way.
            .Take(StillsTheCacheCanHold(scene.Width, scene.Height))
            .ToList();
        if (missing.Count < 2) return;

        // Rendered here and waited for here, not handed to the prewarmer: its
        // queue also holds playback tiles for other frames, and waiting for it
        // waited for those too — an undo at 4K went from 0.3 to 3.5 s in the
        // lab before this was separated.
        LargestParallelRender = Math.Max(LargestParallelRender, missing.Count);
        LastParallelBatch = missing.Select(s => (s.Frame.Id, s.Cel)).ToList();
        var rendered = new SKBitmap[missing.Count];
        // Room first: every render is in hand before any is taken in, and the
        // cache would otherwise hold its old contents beside the whole batch.
        _cache.MakeRoom(missing.Count * (long)scene.Width * scene.Height * 4);
        // The cores go to the renders this publish is waiting for, not to guesses.
        using var held = _prewarm.Hold();
        // The corner is read here, on the thread that owns the document, and
        // handed to every render: InsertWanted files each one under the key of
        // the paper as it is now, so a render made at the old corner would show
        // that layer unmoved on grown paper — every layer but the one being
        // drawn on, whichever anchor the resize was given.
        var origin = _cache.Origin;
        try
        {
            Parallel.For(0, missing.Count, new ParallelOptions { MaxDegreeOfParallelism = FramePrewarmer.IdleWorkers },
                i => rendered[i] = FrameBitmapCache.RenderDetached(
                    missing[i].Frame, scene.Width, scene.Height, origin, celIndex: missing[i].Cel));
        }
        catch
        {
            // One render failed: the others finished, and nothing will take them in.
            foreach (var bmp in rendered) bmp?.Dispose();
            throw;
        }
        for (var i = 0; i < missing.Count; i++)
        {
            if (!_cache.InsertWanted(missing[i].Frame, scene.Width, scene.Height, 1.0, missing[i].Cel, rendered[i]))
            {
                rendered[i].Dispose();
            }
        }
    }

    private static int StillsTheCacheCanHold(int width, int height) =>
        (int)Math.Min(FrameBitmapCache.MaxEntries, FrameBitmapCache.ByteBudget / Math.Max(1L, (long)width * height * 4));

    private List<Services.WarmRequest>? StrokeWarmJobs()
    {
        var scene = Scene;
        List<Services.WarmRequest>? jobs = null;
        foreach (var layer in scene.Layers)
        {
            if (!scene.IsLayerVisible(layer)) continue;
            if (ExposureSheet.ExposedFrame(layer, CurrentFrameIndex) is not { } frame) continue;
            if (!FrameBitmapCache.CanCache(frame)) continue;
            if (_cache.Holds(frame, scene.Width, scene.Height, 1.0, CurrentFrameIndex)) continue;

            jobs ??= [];
            jobs.Add(new Services.WarmRequest(
                frame, scene.Width, scene.Height, CurrentFrameIndex, Services.WarmProduct.Bitmap, Wanted: true));
        }

        // Then the onion ghosts (Q219): the still picture draws them, so a
        // stop's swap — and the next stroke — would otherwise render them on
        // the UI thread. After the drawings, which a stroke needs first.
        foreach (var (frame, cel) in StillImagesNeeded())
        {
            if (cel == CurrentFrameIndex) continue; // the drawings, queued above
            if (_cache.Holds(frame, scene.Width, scene.Height, 1.0, cel)) continue;
            jobs ??= [];
            jobs.Add(new Services.WarmRequest(frame, scene.Width, scene.Height, cel, Services.WarmProduct.Bitmap, Wanted: true));
        }
        return jobs;
    }

    /// <summary>
    /// The stills of the frames either side of the playhead — the next first,
    /// the usual direction of a flip — as guesses.
    /// </summary>
    /// <remarks>
    /// The lab's 30-layer document spent most of a flip rendering the frame it
    /// arrived at (2026-10-09). With onion on, the frames one either side are
    /// already warmed as ghosts; with onion off, the owner's default, nothing
    /// was. Not <c>Wanted</c>: a guess goes in only where there is room, and never
    /// pushes out the frame on screen — so no more are asked for than the room
    /// there is now, nearest first, or the rest would be rendered to be refused.
    /// </remarks>
    /// <summary>Neighbour stills rendered and then refused for room — for tests.</summary>
    internal int NeighboursRefused { get; private set; }

    /// <summary>
    /// How many stills of <paramref name="perStill"/> bytes a guess may take:
    /// what the still cache has left and what the overall picture limit has
    /// left, whichever is less, less one still's worth.
    /// </summary>
    /// <remarks>
    /// The slack is for the smaller pictures other paths put in while the
    /// guesses render, or the last guess would lose its room. The overall limit
    /// is the broker's (Q221), which the tile caches share: measured against the
    /// still cache alone, once its count cap stopped binding (B440), one batch of
    /// guesses could take the total past the limit by its whole size, and the
    /// next publish evicted playback tiles to pay for it (the leak review).
    /// </remarks>
    internal static int RoomForGuesses(long budget, long cached, long brokered, long total, long perStill)
    {
        var bytes = Math.Min(budget - cached, brokered - total);
        return (int)Math.Max(0, bytes / Math.Max(1L, perStill) - 1);
    }

    private List<WarmRequest> NeighbourStillJobs()
    {
        var scene = Scene;
        var jobs = new List<WarmRequest>();
        var perStill = Math.Max(1L, (long)scene.Width * scene.Height * 4);
        var room = (int)Math.Min(
            FrameBitmapCache.MaxEntries - _cache.CachedFrames - 1,
            RoomForGuesses(FrameBitmapCache.ByteBudget, _cache.CachedBytes,
                Lightbox.Raster.PictureMemory.Brokered, Lightbox.Raster.PictureMemory.Total, perStill));
        if (room <= 0) return jobs;
        var seen = new HashSet<string>();
        // Where "flip to next key" and "flip to previous key" land first: a
        // drawing held for a few frames puts them past the frames either side,
        // and on the lab's large document every forward flip then rendered its
        // thirty drawings while the artist waited (2026-10-11). Then the
        // frames either side, for a step or a scrub.
        var current = CurrentFrameIndex;
        int[] candidates = [KeyIndexFrom(current, 1), KeyIndexFrom(current, -1), current + 1, current - 1, current + 2, current - 2];
        foreach (var index in candidates.Distinct())
        {
            if (index < 0 || index >= scene.FrameCount || index == current) continue;
            // Everything the paused picture there draws: each layer's drawing
            // and, with onion skin on, its ghosts. Preparing the drawing alone
            // left a forward flip rendering the next key's ghosts while the
            // artist waited — 1.1-1.6 s of every one on the lab's large
            // document (2026-10-11).
            foreach (var (frame, cel) in StillImagesNeeded(index))
            {
                if (_cache.Rig.IsPosed(frame)) continue;
                if (_cache.Holds(frame, scene.Width, scene.Height, 1.0, cel)) continue;
                if (jobs.Count >= room) return jobs;
                if (!seen.Add($"{frame.Id}#{cel}")) continue;
                jobs.Add(new WarmRequest(frame, scene.Width, scene.Height, cel, WarmProduct.Bitmap, Neighbour: true));
            }
        }
        return jobs;
    }

    private void TakeWarmedFrames() => _prewarm.Drain(warmed =>
    {
        var want = warmed.Request;
        // A warm is rendered with no origin, and none is asked for on paper
        // whose corner has moved. One that arrives there was asked for before
        // the paper moved (B409): not adopted, since the cache would key it by
        // the corner the paper has now.
        if (PaperHasMoved) return false;
        bool taken, held;
        if (want.Want == WarmProduct.Tiles)
        {
            taken = warmed is { Store: { } store, Pyramid: { } pyramid }
                && _tileFrames.InsertWarm(want.Frame, store, pyramid);
            held = _tileFrames.Holds(want.Frame.Id);
        }
        else
        {
            // Wanted now (the paused picture's stills): in, as a miss would be.
            // A guess: only into room there already is (B408).
            taken = warmed.Bitmap is { } bmp
                && (want.Wanted
                    ? _cache.InsertWanted(want.Frame, want.Width, want.Height, 1.0, want.CelIndex, bmp)
                    : _cache.InsertWarm(want.Frame, want.Width, want.Height, 1.0, want.CelIndex, bmp));
            held = _cache.Holds(want.Frame, want.Width, want.Height, 1.0, want.CelIndex);
        }
        // Refused and still not held: there was no room. The idle warm stops
        // here rather than render the rest of the range into a full cache. Not
        // for a neighbour: those are sized to the room when asked for, and a
        // full still cache says nothing about the tile cache the range fills.
        if (!taken && !held && !want.Neighbour) _idleWarmFull = true;
        if (!taken && !held && want.Neighbour) NeighboursRefused++;
        return taken;
    });

    /// <summary>
    /// Queue the frames the playhead is about to reach, so the tick that shows
    /// them does not have to rasterize them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Only while playing.</b> The prediction is only worth making when the
    /// playhead is moving on its own: an artist drawing goes where they like,
    /// and warming a guess about that would spend a core to fill the cache with
    /// frames nobody asked for. Playback is the one time the next few frames are
    /// known rather than guessed.
    /// </para>
    /// <para>
    /// <b>The tile-or-bitmap decision is <see cref="TileFallback.Reason"/>, the
    /// same call the publish makes.</b> Warming a frame as a bitmap that the
    /// publish then wants as tiles is not wrong, but it is the whole cost paid
    /// for nothing — and it is exactly the kind of divergence that appears when
    /// two places restate one rule. One function, asked twice.
    /// </para>
    /// </remarks>
    private void RequestPlaybackPrewarm(bool tileNativeDoc, double renderScale)
    {
        if (!IsPlaying) return;

        var ahead = FramePrewarmer.Upcoming(
            CurrentFrameIndex, _playDirection,
            EffectiveStartFrame, EffectiveEndFrame, LoopPlayback, FramePrewarmer.Lookahead);
        if (ahead.Count == 0) return;

        // An empty list still supersedes: everything the playhead was going to
        // need is already held, so anything still queued is a frame it has
        // passed.
        // As above: nothing is warmed for paper that has moved (B409). An
        // empty request still supersedes what was queued.
        _prewarm.Request(PaperHasMoved ? [] : PlaybackWarmJobs(ahead, tileNativeDoc, renderScale));
    }

    /// <summary>
    /// The drawings these frames need for playback, as the publish will ask for
    /// them — tiles where the tiled route will take them, bitmaps where it will
    /// not, one job per drawing. Shared by the playing lookahead and the idle
    /// warm (phase 2b), so the two cannot disagree about what playback wants.
    /// </summary>
    private List<WarmRequest> PlaybackWarmJobs(IEnumerable<int> frames, bool tileNativeDoc, double renderScale)
    {
        var scene = Scene;
        var last = Math.Max(0, scene.FrameCount - 1);
        var level = TilePyramid.LevelFor(renderScale);
        var jobs = new List<WarmRequest>();

        // One drawing, one job. A held cel is the same frame at every exposure
        // it covers, and the paper is one frame under the whole sequence — so
        // without this the background alone is rendered once per position
        // looked ahead, every publish, for a frame that never changes. Measured
        // at six warms where four were wanted on a two-layer document, which is
        // the smallest document there is.
        var queued = new HashSet<string>();
        foreach (var index in frames)
        {
            var celIndex = Math.Clamp(index, 0, last);
            for (var layerIndex = 0; layerIndex < scene.Layers.Count; layerIndex++)
            {
                var layer = scene.Layers[layerIndex];
                if (!scene.IsLayerVisible(layer)) continue;
                if (ExposureSheet.ExposedFrame(layer, celIndex) is not { } frame) continue;

                // A frame that places a symbol renders differently at different
                // exposures — a placed cycle advances with the sequence — and is
                // cached per index for that reason. Every other frame is the same
                // picture wherever it sits, which is what makes deduplicating by
                // id alone correct for them and wrong for these.
                var once = frame.HasPlacements ? $"{frame.Id}#{celIndex}" : frame.Id;
                if (!queued.Add(once)) continue;

                // No live effect can be in progress: playback abandons a stroke
                // in flight, which is what makes this false rather than a guess.
                var why = tileNativeDoc
                    ? TileFallback.Reason(
                        frame, scene.Camera is not null, true, liveEffectHere: false,
                        posed: _cache.Rig.IsPosed(frame),
                        shaped: LayerShapes.Carves(scene, layerIndex),
                        // Already folded into tileNativeDoc, but asked again so
                        // the warm cannot tile moved paper if that gate changes.
                        paperMoved: scene.Left != 0 || scene.Top != 0,
                        // tileNativeDoc already folded the document-level
                        // effects gate in (the builder computed it), so the
                        // per-frame ask cannot be reached with effects live.
                        docEffects: false)
                    : TileFallbackReason.NoViewport;

                if (why == TileFallbackReason.None)
                {
                    if (_tileFrames.Holds(frame.Id)) continue;
                    jobs.Add(new WarmRequest(
                        frame, scene.Width, scene.Height, celIndex, WarmProduct.Tiles, level));
                }
                else
                {
                    if (!FrameBitmapCache.CanCache(frame)) continue;
                    if (_cache.Holds(frame, scene.Width, scene.Height, 1.0, celIndex)) continue;
                    jobs.Add(new WarmRequest(
                        frame, scene.Width, scene.Height, celIndex, WarmProduct.Bitmap));
                }
            }
        }

        return jobs;
    }

    /// <summary>
    /// Composite the visible rectangle through the tiled route.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Each pass is one direct draw with a viewport source rectangle</b> —
    /// Skia reads only the source region a draw covers, so this is already
    /// proportional to the viewport rather than the document, and a single
    /// image has no interior edges to seam at any zoom. The previous version
    /// split every layer bitmap into a cached <c>TileStore</c> first, which
    /// bought nothing (the document-sized bitmap it split already existed)
    /// and cost two real defects: the cached store was disposed at the end of
    /// the very loop that cached it, so every repaint after the first drew
    /// from freed tiles — "the infinite canvas does not work at all" — and
    /// the cache keyed on bitmap identity, which a stroke commit does not
    /// change because <c>FrameRasterizer.Append</c> stamps into the cached
    /// bitmap in place (see <c>BitmapVersion</c>).
    /// </para>
    /// <para>
    /// Tileable frames arrive as <c>SourceFrame</c> passes and composite from
    /// <see cref="TileFrameCache"/> — rasterised stroke→tile with no
    /// document-sized bitmap anywhere, through <c>TilePyramid</c> levels so
    /// deep zoom-outs get mip quality. Frames tiles cannot say (baseline
    /// pixels, placements, effect strokes) and ghost passes still ride the
    /// bitmap path below. Ink beyond the nominal canvas is the remaining
    /// step: stroke bounds are still clamped to the document (B134), so the
    /// record keeps off-paper strokes but no tile holds them yet.
    /// </para>
    /// <para>
    /// Pass opacity, tint and blend ride on the draw's paint — the same math
    /// as <c>SceneRenderer.DrawPass</c>, isolation included. The live-stroke
    /// overlay draws in document space under the same viewport transform with
    /// its erase mode and opacity honoured; the alpha-lock and selection-clip
    /// masks are commit-time-only on this path for now — noted rather than
    /// silently dropped.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Turn tile-native passes into ordinary bitmap passes with a placement
    /// matrix, flattening their visible tiles here (B167 phase 3).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is what dissolves the blocker rather than confronting it.</b> The
    /// tiled composite is the one playback takes and the one that has to move to
    /// the render thread — but it reads <c>_tileFrames</c>, which the view model
    /// owns and the draw op cannot reach. Flattening first turns every tile pass
    /// into a bitmap pass, and a bitmap pass is something the deferred compositor
    /// already carries across a thread with a lifetime protocol that works.
    /// </para>
    /// <para>
    /// <b>The flattening still happens here, on the UI thread.</b> Phase 1
    /// measured it at 30–35% of Compose; phase 3b moved the other two thirds to
    /// the render thread.
    /// </para>
    /// <para>
    /// <b>B167 phase 2: most flattens are now looked up rather than done.</b> The
    /// inputs are the frame's tiles, the pyramid level and the level-space
    /// rectangle, and all three are identical from one playback frame to the next
    /// for a layer that holds — so <see cref="TileFlattenCache"/> keys on exactly
    /// those. B165 measured the share of layer draws that repeat a drawing at 26%
    /// at two layers and 59% at ten, and that is the share of this work that
    /// disappears.
    /// </para>
    /// <para>
    /// <b>So a flattened bitmap is now usually borrowed, and the two cases must
    /// not be confused.</b> A cached one is pinned and unpinned — disposing it
    /// would free pixels another live snapshot is still reading, which is B130.
    /// One the cache refused (a viewport larger than the whole budget) is owned
    /// exactly as every flatten was before this phase, and disposed with the
    /// snapshot. Leaking that one is a viewport-sized bitmap per frame of
    /// playback, so neither mistake is quiet.
    /// </para>
    /// </remarks>
    private List<RenderPass> FlattenTilePasses(
        List<RenderPass> passes, Scene scene, SKRectI viewport, double renderScale,
        List<SKBitmap> owned)
    {
        List<RenderPass>? flattened = null;
        for (var i = 0; i < passes.Count; i++)
        {
            if (passes[i].SourceFrame is not { } tileSrc) continue;

            flattened ??= [.. passes];
            // A tile-native pass: composite the visible tiles 1:1 at the pyramid
            // level nearest the screen's resolution, then place that one image in
            // document space — the outer transform does the rest. The residual
            // resample is a single ≤2× downscale of one image, so deep zoom-outs
            // get box-mip quality instead of skip-sampling shimmer, and the
            // intermediate is bounded by the surface however many document pixels
            // the viewport spans.
            var (_, pyramid) = _tileFrames.Get(tileSrc, scene.Width, scene.Height);
            var level = Lightbox.Raster.TilePyramid.LevelFor(renderScale);
            var step = Lightbox.Raster.TilePyramid.StepOf(level);
            var lvp = SKRectI.Create(
                FloorDiv(viewport.Left, step),
                FloorDiv(viewport.Top, step),
                Math.Max(1, viewport.Width / step + 2),
                Math.Max(1, viewport.Height / step + 2));

            // The stamp is what makes a hit safe: it changes whenever this
            // frame's tiles do, so a cached flatten can only match pixels that
            // are still current. See TileFrameCache.StampOf.
            var stamp = _tileFrames.StampOf(tileSrc.Id);
            var flat = _tileFlats.Get(tileSrc.Id, stamp, level, lvp);
            if (flat is null)
            {
                using (Profile(_profilingTick, Services.TickProfile.Phase.TileFlatten))
                {
                    flat = Lightbox.Raster.TileCompositor.CompositeToBitmap(
                        pyramid.Level(level), lvp);
                }
                // Refused means the cache could never hold it — a viewport larger
                // than the whole budget — and then this publish owns it, exactly
                // as every publish did before phase 2.
                if (!_tileFlats.Insert(tileSrc.Id, stamp, level, lvp, flat)) owned.Add(flat);
            }
            // B392: held from here to the end of the publish. The next layer's
            // Insert evicts by bytes, and an unpinned flat fetched for this
            // layer would be freed before PinPasses ever saw it.
            _tileFlats.Pin(flat);
            _flatHolds.Add(flat);

            // Translate then scale, which is what the canvas did around the draw.
            var placement = SKMatrix.CreateScaleTranslation(
                step, step, lvp.Left * step, lvp.Top * step);
            var p = passes[i];
            // Shapes ride along unchanged; a shaped pass never goes
            // tile-native (TileFallbackReason.Shaped), so this is null today
            // and carrying it is what keeps that a fallback decision rather
            // than a silent drop here.
            flattened[i] = new RenderPass(
                flat, p.Tint, p.Opacity, p.Blend, p.Overlay, placement, Shapes: p.Shapes);
        }
        return flattened ?? passes;
    }


    /// <summary>A pass drawn in full — a windowed reference cell, or one under its own matrix.</summary>

    private static readonly SKSamplingOptions Linear = new(SKFilterMode.Linear);

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : (a - b + 1) / b;

    /// <summary>
    /// How far, in document pixels, this document's live effects spread a
    /// change — what every dirty region grows by (see
    /// <see cref="PublishState.DirtyInflationOf"/>). Conservative on purpose:
    /// the active layer's own stack, every visible adjustment stack, and the
    /// scene grade are summed whether or not each one actually covers the
    /// edit, because a too-wide repaint costs milliseconds and a too-narrow
    /// one leaves a smear at the region's edge that nobody traces back.
    /// </summary>
    private int EffectDirtyInflation()
    {
        var scene = Scene;
        if (!EffectPasses.AnyLive(scene)) return 0;
        var frame = CurrentFrameIndex;
        var reach = Lightbox.Raster.Effects.EffectRegistry.ReachOf(scene.Effects, frame);
        var active = ActiveLayer;
        foreach (var layer in scene.Layers)
        {
            if (!layer.HasLiveEffects || !scene.IsLayerVisible(layer)) continue;
            if (layer.IsAdjustment || ReferenceEquals(layer, active))
            {
                reach += Lightbox.Raster.Effects.EffectRegistry.ReachOf(layer.Effects, frame);
            }
        }
        return (int)Math.Ceiling(reach);
    }

    /// <summary>
    /// Everything visible below the layer being painted on, at the playhead, or
    /// null when there is nothing there.
    /// </summary>
    /// <remarks>
    /// Null rather than a transparent bitmap for the bottom layer, so a smudge
    /// there costs nothing and behaves exactly as it always did. Here rather
    /// than in MainViewModel.cs for the ratchet's reason: it is render-path
    /// code, and the main file may not grow.
    /// </remarks>
    private SKBitmap? CompositeBelowActiveLayer()
    {
        var scene = Scene;
        var active = ActiveLayer;
        using var hold = _cache.HoldFetches(); // B392
        var passes = new List<RenderPass>();
        for (var layerIndex = 0; layerIndex < scene.Layers.Count; layerIndex++)
        {
            var layer = scene.Layers[layerIndex];
            if (ReferenceEquals(layer, active)) break;
            if (!scene.IsLayerVisible(layer)) continue;
            if (layer.IsAdjustment)
            {
                if (EffectPasses.AdjustmentPass(scene, layerIndex, CurrentFrameIndex, _cache) is { } adj)
                {
                    passes.Add(adj);
                }
                continue;
            }
            if (ExposureSheet.ExposedFrame(layer, CurrentFrameIndex) is not { } frame) continue;
            // A smudge or blur samples what it visibly sits on, so the
            // backdrop is shaped exactly as the composite is.
            var shapes = LayerShapes.For(scene, layerIndex, CurrentFrameIndex);
            if (shapes is { Count: 0 }) continue;
            passes.Add(new RenderPass(
                _cache.Get(frame, scene.Width, scene.Height, celIndex: CurrentFrameIndex),
                null, LayerMotionRender.Opacity(layer, CurrentFrameIndex), SceneRenderer.ToSkia(layer.BlendMode),
                Matrix: LayerMotionRender.Matrix(layer, CurrentFrameIndex),
                Shapes: LayerShapes.Resolve(shapes, _cache, scene.Width, scene.Height, CurrentFrameIndex),
                Effect: EffectPasses.SelfFilter(layer, CurrentFrameIndex),
                Style: EffectPasses.SelfStyle(layer, CurrentFrameIndex)));
        }
        if (passes.Count == 0) return null;
        using var below = SceneRenderer.Compose(
            scene.Width, scene.Height, passes, SKColors.Transparent);
        return SKBitmap.FromImage(below);
    }

    /// <summary>How often the live tip was drawn, refused, and how far behind the pass was (B322).</summary>
    internal int LiveTipDrawn { get; private set; }

    /// <summary>Publishes where the pass was too far behind to draw a tip within the budget.</summary>
    internal int LiveTipTooFarBehind { get; private set; }

    /// <summary>
    /// Publishes where no live pass had run at all, so a tip was neither needed
    /// nor possible (B322).
    /// </summary>
    /// <remarks>
    /// <b>Counted because its absence was read as a result.</b> The first capture
    /// of the fifth attempt printed no tip line, and the tip line's absence is
    /// produced equally by "the fix did nothing" and "this brush never had the
    /// bug". The owner had drawn with an Airbrush, which takes no post-process
    /// pass — every dab was already on screen and there was nothing to fix — and
    /// the report could not say so. A diagnostic that is silent in two different
    /// situations reports neither.
    /// </remarks>
    internal int LiveTipNoPass { get; private set; }

    /// <summary>Every outstanding-dab count seen, so the report can say where the budget should sit.</summary>
    internal Services.Tally LiveTipOutstanding { get; } = new();

    /// <summary>
    /// What restamping the tip actually costs, so the budget is set from a
    /// measurement rather than from caution (B322).
    /// </summary>
    /// <remarks>
    /// <b>The budget's whole job is to keep this bounded, and until it was timed
    /// nobody could say what value did that.</b> 128 was picked to be obviously
    /// safe and turned the fix off during exactly the fast strokes it exists
    /// for — the owner reported no preview at all mid-stroke while slow strokes
    /// showed it throughout, which is this refusal seen from the pen. Read
    /// against the outstanding count's own spread, this says how far the budget
    /// can move before the stamp stops being free.
    /// </remarks>
    internal Services.Tally LiveTipStampMs { get; } = new();

    /// <summary>
    /// Dabs added between one publish and the next, which is what a tip that
    /// ACCUMULATED would have to stamp (B322, attempt 6).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The one number that says whether the fast-stroke case is reachable.</b>
    /// The tip is rebuilt from scratch every publish, so it stamps the whole
    /// outstanding run each time — 783 dabs at the p90, 16.8 us each, 13 ms a
    /// publish against a 20.7 ms cycle. That is why the budget refuses fast
    /// strokes and why the preview vanishes in them.
    /// </para>
    /// <para>
    /// A tip that kept what it had and stamped only what arrived since would
    /// pay <em>this</em> instead, and the total over a stroke would be
    /// proportional to its dabs rather than to the sum of every outstanding
    /// run. If this median is small while the outstanding median is not, the
    /// sixth attempt is worth building. If they are the same, it is not, and
    /// the fast case needs a different idea entirely.
    /// </para>
    /// <para>
    /// Recorded on <b>every</b> publish of a live stroke, including the ones the
    /// budget refuses — those are precisely the fast strokes the question is
    /// about, and measuring only the publishes that drew a tip would sample the
    /// slow ones and answer confidently about the wrong case.
    /// </para>
    /// </remarks>
    internal Services.Tally LiveTipNewDabs { get; } = new();

    private int _lastPublishDabs = -1;

    /// <summary>Publishes that added to the tip rather than rebuilding it (B322 attempt 6).</summary>
    internal int LiveTipAdded { get; private set; }

    /// <summary>Publishes that had to rebuild it because the pass had moved.</summary>
    internal int LiveTipRebuilt { get; private set; }

    /// <summary>Dabs stamped by an addition, and by a rebuild — the two costs, kept apart.</summary>
    internal Services.Tally LiveTipDabsAdded { get; } = new();

    /// <summary>Dabs stamped by a rebuild.</summary>
    internal Services.Tally LiveTipDabsRebuilt { get; } = new();

    /// <summary>
    /// Dabs the tip stamped per publish, whichever path it took — the divisor
    /// for anything per-dab, and the number to compare against the outstanding
    /// run (B322 attempt 6).
    /// </summary>
    /// <remarks>
    /// <b>Because the report kept dividing by the wrong thing.</b> When the tip
    /// was rebuilt every publish, dabs stamped WAS the outstanding run and the
    /// report divided by that. Attempt 6 stamps a fraction of it, and the
    /// divisor was not changed with the mechanism — so a per-dab cost came out
    /// 3.3x high and a verdict compared how OFTEN each path ran instead of what
    /// each cost, and announced a saving of 3.3x as "attempt 6 has not paid".
    /// </remarks>
    internal Services.Tally LiveTipDabsStamped { get; } = new();

    /// <summary>
    /// Milliseconds per dab, measured over the stamp alone (B322).
    /// </summary>
    /// <remarks>
    /// <b>Marginal, not average.</b> The average over the whole operation
    /// includes creating a canvas, wiping the last rectangle and taking bounds
    /// — costs that do not move with the dab count — so dividing it by a small
    /// count reports the fixed part as though it were per-dab. That is how the
    /// budget came to allow 51 dabs on a brush whose dabs cost 5.45 us, and it
    /// refused 107 publishes of 225 on the owner's machine.
    /// </remarks>
    internal Services.Tally LiveTipStampOnlyMs { get; } = new();

    /// <summary>
    /// What one dab costs at the margin: the stamping time over the dabs
    /// stamped, across the session (B322).
    /// </summary>
    /// <remarks>
    /// <b>Weighted by dab count on purpose.</b> Marginal cost is what a budget
    /// in milliseconds must be divided by, and it is only visible where enough
    /// dabs were stamped to swamp the setup. Both earlier attempts at this
    /// number divided a total that carried a constant — first the whole
    /// operation over the outstanding run, then the whole operation over the
    /// dabs — and both produced a per-dab figure an order of magnitude too high
    /// and a budget that refused affordable work.
    /// </remarks>
    /// <summary>
    /// The scale the tip was last actually stamped at, for the report (B322).
    /// </summary>
    /// <remarks>
    /// <b>Recorded rather than recomputed, because the two can disagree.</b> The
    /// report is written after the fact and the compose scale follows the view,
    /// so asking <c>LiveTipScale.For(ComposeScale)</c> at report time answers
    /// for the zoom the artist happens to be at <em>now</em> rather than the one
    /// they drew at. The arm would still be named correctly and the number
    /// beside it could be wrong — which is precisely the class of error this
    /// entry has made four times, and it is not worth making a fifth for one
    /// saved field.
    /// </remarks>
    internal double ReportTipScale { get; private set; } = 1.0;

    internal double LiveTipMarginalMs =>
        LiveTipDabsStamped.TotalMs > 0
            ? LiveTipStampOnlyMs.TotalMs / LiveTipDabsStamped.TotalMs
            : 0;

    /// <summary>
    /// The dabs stamped since the last completed pass, drawn raw so the tip of
    /// the mark is on screen while the pass catches up (B322).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What it may cost is decided before anything is stamped</b>, by
    /// <see cref="Rendering.LiveTipPlan"/>, and that separation is the whole
    /// lesson of the fourth attempt: the rule "draw what is outstanding" is
    /// unbounded and self-amplifying, and it was buried in the code that acted
    /// on it where no test could reach it.
    /// </para>
    /// <para>
    /// <b>Restamped rather than copied.</b> Copying the region the new dabs
    /// occupy out of the shared scratch brings the older dabs overlapping it
    /// forward too, and those are the pixels the pass has already finished —
    /// hard seams between processed and raw, which is the third attempt that
    /// reached the owner and was called worse than the bug.
    /// </para>
    /// <para>
    /// <b>Per publish, not per pointer event.</b> The per-event path carries the
    /// settled-prefix cut and the tail lend-and-take-back; this is only ever read
    /// when a frame is built.
    /// </para>
    /// </remarks>
    private SKBitmap? BuildLiveTip()
    {
        if (_strokeBuilder.Current is not { } stroke || _live.Dabs is not { Count: > 0 } dabs)
        {
            // Between strokes: forget where the last one had got to, or the
            // first publish of the next would report its whole dab list as new.
            _lastPublishDabs = -1;
            _live.TipUsed = null;
            return null;
        }

        // Before every early return below, because the refused publishes are the
        // fast strokes and they are what attempt 6 needs to know about.
        if (_lastPublishDabs >= 0 && dabs.Count >= _lastPublishDabs)
        {
            LiveTipNewDabs.Add(dabs.Count - _lastPublishDabs);
        }

        _lastPublishDabs = dabs.Count;

        if (_live.PostScratch is null) { _live.TipUsed = null; return null; }

        // Q168, 2026-08-27: the effects whose raw tip breaks live-matches-committed
        // keep today's behaviour. The owner's call over a recommendation to show
        // the tip everywhere and compare after the pass had landed.
        if (BrushEngine.LiveTipWouldDivergeTooFar(stroke.Brush)) { _live.TipUsed = null; return null; }

        // **PostStampedDabs, not PostStampedPoints.** The older field is points on
        // one path and dabs on the other, so subtracting it from a dab count
        // answers a question nobody asked — and answered it as "the whole
        // stroke", which is what the fourth attempt then restamped every
        // publish. See LivePaintSession.PostStampedDabs and B329.
        // The cost of a dab, measured on this brush rather than assumed: the
        // budget is a time and this is what converts it into dabs. Zero until
        // something has been stamped, which LiveTipPlan reads as "be generous".
        var perDabMs = LiveTipMarginalMs;

        // **The arm this run is drawing** — document resolution, or the scale
        // the frame is composed at. A size-70 dab measures about 45-50 us into
        // a document-sized buffer and about 11 into the composed one, so the
        // same budget buys 4.2x the tip. See LiveTipScale, and B322 for why it
        // is a flag and not simply the cheaper default.
        var tipScale = Rendering.LiveTipScale.For(ComposeScale);

        // A scale change makes what the buffer holds unusable — it is the wrong
        // size, and BeginTip will drop it. Told to the PLAN rather than handled
        // after it, because the plan is what budgets the work: letting it
        // believe an addition were possible would budget a delta and then stamp
        // a rebuild, which is exactly the mismatch that turned this fix off in
        // attempts 5 and 6.
        var reusable = _live.TipScratch is not null && _live.TipScale == tipScale;
        var (range, planStampFrom, why, outstanding) = Rendering.LiveTipPlan.For(
            _live.PostStampedDabs, dabs.Count,
            reusable ? _live.TipFrom : -1,
            reusable ? _live.TipStampedTo : -1,
            perDabMs);
        if (outstanding > 0) LiveTipOutstanding.Add(outstanding);
        if (why == Rendering.LiveTipPlan.Skip.TooFarBehind) LiveTipTooFarBehind++;
        if (why == Rendering.LiveTipPlan.Skip.NoPassYet) LiveTipNoPass++;
        if (range is not { } plan)
        {
            _live.ResetTip();
            return null;
        }

        // Document space, and it stays document space: RangeBounds clamps the
        // drawn rectangle against the document and the compositor reads that
        // rectangle. Only the BUFFER shrinks.
        var info = new SKImageInfo(
            Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var (tipWidth, tipHeight) =
            Rendering.LiveTipScale.BufferSize(Scene.Width, Scene.Height, tipScale);
        // **Add what arrived, rebuild only when the pass moved** (attempt 6).
        // The tip keeps its contents between publishes, so an ordinary publish
        // stamps the difference rather than the whole outstanding run. A pass
        // completing is the one thing that invalidates what is already there —
        // those dabs are in the processed body now, and leaving them in the tip
        // would draw raw ink over finished pixels, which is the artifact three
        // earlier attempts produced.
        // The plan already decided this — it had to, because the budget is now
        // about what THIS publish stamps and that depends on whether the buffer
        // can be added to. Keeping the decision in one place is what stops the
        // two from disagreeing about which dabs the buffer holds.
        var canAdd = planStampFrom > plan.From && reusable;

        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var stampedFrom = canAdd ? planStampFrom : plan.From;
        var canvas = canAdd ? _live.ContinueTip() : _live.BeginTip(tipWidth, tipHeight);
        if (canvas is null) return null;
        // Set after BeginTip, which wipes the last rectangle through the OLD
        // scale — the buffer it is wiping is still the old one.
        _live.TipScale = tipScale;
        ReportTipScale = tipScale;

        // **The SURFACE carries the scale, never the geometry** (invariant 7).
        // Dab coordinates reach Hash01 untouched, so scatter, size, flow,
        // roundness, rotation and the three colour jitters all re-roll
        // identically and the tip is the same mark drawn smaller. Multiplying
        // the coordinates instead would be a different mark.
        if (tipScale < 1.0) canvas.Scale((float)tipScale);

        // **The stamp is timed apart from the setup, and that separation is the
        // difference between a working budget and a useless one.** Creating the
        // canvas, wiping the previous rectangle and taking the bounds cost the
        // same whether one dab is stamped or a thousand. Timing the whole
        // operation and dividing by the dab count therefore reports the FIXED
        // cost as if it were marginal: on the owner's capture, 0.47 ms over 8
        // dabs read as 58 us a dab where the same brush measured 5.45 on a
        // busier publish — and a 3 ms budget bought 51 dabs instead of 550.
        var stampFromTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        var stamped = 0;
        try
        {
            if (stampedFrom < plan.To)
            {
                BrushEngine.StampDabRange(canvas, stroke, dabs, stampedFrom, plan.To);
                canvas.Flush();
                stamped = plan.To - stampedFrom;
            }
        }
        finally
        {
            canvas.Dispose();
        }

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var freq = System.Diagnostics.Stopwatch.Frequency;
        LiveTipStampMs.Add((now - startedAt) * 1000.0 / freq);
        if (stamped > 0)
        {
            // **The stamp's own duration, not a ratio.** The per-dab cost is
            // then total time over total dabs, which weights the publishes that
            // stamped a lot — where marginal cost actually lives. A median of
            // per-publish ratios is dominated by the small publishes, and
            // whatever fixed cost remains inside the stamp gets divided by five
            // there: on a model with 50 us of setup and a true 6 us a dab, the
            // median of ratios reads 8.6 and the weighted figure 6.5.
            LiveTipStampOnlyMs.Add((now - stampFromTicks) * 1000.0 / freq);
        }

        // Counted apart, because the saving this attempt exists for is entirely
        // in how often each happens — and the report's prediction of it (1.21 ms
        // against 5.11) assumed every publish was an addition and ignored these.
        var stampedNow = plan.To - stampedFrom;
        if (canAdd) { LiveTipAdded++; LiveTipDabsAdded.Add(stampedNow); }
        else { LiveTipRebuilt++; LiveTipDabsRebuilt.Add(stampedNow); }
        LiveTipDabsStamped.Add(stampedNow);

        _live.TipFrom = plan.From;
        _live.TipStampedTo = plan.To;

        // From plan.From and not from stampedFrom: the tip holds everything back
        // to the pass's position, so the rectangle drawn from it has to cover
        // all of that. Bounding it to this publish's addition alone would clip
        // the older part of the tip off the screen every publish — a mark that
        // flickers down to its newest dabs, which is worse than the bug.
        _live.TipUsed = BrushEngine.RangeBounds(dabs, plan.From, stroke.Brush, info);
        if (_live.TipUsed is null) return null;

        LiveTipDrawn++;
        return _live.TipScratch;
    }
}
