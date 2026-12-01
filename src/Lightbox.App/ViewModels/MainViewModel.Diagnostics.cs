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
    // ---- internals ----------------------------------------------------------

    /// <summary>
    /// Advance by what the clock says, not by one.
    /// </summary>
    /// <remarks>
    /// The count is the whole of <see cref="PlaybackClock"/>'s contract: a tick
    /// that arrived a frame and a half late owes two frames, and honouring only
    /// one is the accumulating drift the paced clock exists to remove. Written
    /// as a loop rather than an index jump so a wrap, a range end and the audio
    /// resync all happen exactly as they do at speed.
    /// </remarks>
    /// <summary>
    /// Advance the playhead by the frames this tick owes, compositing only the
    /// one that will actually be seen.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B162. This loop rendered every frame it had just decided to skip, so
    /// dropping frames to keep up cost four times as much as keeping them.</b>
    /// <c>PlaybackClock.Pace</c> returns a frame count — 1 normally, up to
    /// <c>MaxCatchUpFrames</c> when the tick is late — and "drop 3 to catch up"
    /// was implemented as three full <c>StepPlayback</c> calls, each of which
    /// writes <c>CurrentFrameIndex</c> and therefore runs a whole publish.
    /// </para>
    /// <para>
    /// <b>It is a feedback loop, not a constant overhead, which is why it ran
    /// away.</b> A tick that is late asks for more frames; more frames cost
    /// proportionally more; the extra cost makes the next tick later still. The
    /// capture that found it: <b>178 ticks advanced the playhead and 568
    /// composites came out of them</b> — 3.2 per tick — with mean lateness
    /// climbing to 232 ms and <b>104 occasions where the clock gave up and
    /// re-based</b>, on a five-frame scene.
    /// </para>
    /// <para>
    /// <b>It also made the report lie in the reader's favour</b>, which is why
    /// four rounds of captures looked survivable. The tick breakdown divides by
    /// profiled ticks — one per <c>StepPlayback</c> — so it reported 38 ms
    /// against an 83 ms budget and called it comfortable, when a single timer
    /// fire was doing 3.2 of them: <b>138 ms of an 83.3 ms period, 165%.</b> The
    /// per-tick number was true and the per-<em>frame-period</em> number, which
    /// is the one that decides whether a clock can keep time, was never shown.
    /// </para>
    /// <para>
    /// A skipped frame still moves the playhead, still wraps the loop, still
    /// stops at the end of a range and still tracks audio — everything except
    /// the composite, which is the one part nobody was ever going to see.
    /// </para>
    /// </remarks>
    // The clock's own handler, reachable by the tests: the catch-up path is
    // driven by a real DispatcherTimer being late, which the headless harness
    // cannot produce — the same reason PlaybackClock's docs give for testing
    // Pace as pure arithmetic rather than through a timer.
    internal void HandlePlaybackTickForTests(int frames) => OnPlaybackTick(frames);

    private void OnPlaybackTick(int frames)
    {
        for (var i = 0; i < frames - 1 && IsPlaying; i++)
        {
            _skippingFrame = true;
            try { StepPlayback(); }
            finally { _skippingFrame = false; }
        }
        if (IsPlaying) StepPlayback();
    }



    private void OnDocumentChanged()
    {
        // One publish for the whole listener, however many of its parts ask (B402).
        using var held = HoldPublishes();
        // First, and above the scoped-edit return below: a stroke commit takes
        // that fast path and is exactly the edit the Edit menu must not miss.
        RefreshUndoRedo();
        RefreshCropAvailability();
        // An undo can take the symmetry axis away, move it, or swap the scene
        // for a clone of itself; a tab switch or ReplaceDocument brings another
        // scene entirely (AttachEditor ends by calling this). The axis in use
        // follows the scene here, where every one of those lands.
        ResyncSymmetry();
        // B502: the paper's corner is the document's too. An opened, switched-to
        // or undone document can arrive with a different one, and the canvas
        // converts every pen point against its own copy of it.
        SyncDocumentOrigin();
        // The playback range is the document's too (Scene.PlaybackStart): an
        // undo, a ripple or another document's arrival moves it the same way.
        ResyncPlaybackRange();
        // Q271: an undo of a match, or of anything under the keys being
        // matched, changes what the Match lines overlay shows.
        if (LineMatchMode) LineMatchDocumentChanged();
        // The Layer menu's checkboxes read the active layer live, so the value
        // is always right — but a binding only re-reads on a notification, and
        // an undo restores visibility/locks without one. Here rather than in
        // the undo path alone, because redo and a loaded document move the
        // same state the same way.
        NotifyLayerGating();
        // B151: the swatch's frame list describes a tree that just moved. An undo
        // or a structural edit can add, remove or replace the frames it names, and
        // a stale list would repaint the wrong ones — or, worse, none of them.
        _swatchRepaint = null;
        // Which drawings the rig moves is derived from the layer stack, so an
        // undo that took a link away — or a load that brought one in — has to
        // land here before anything renders. Rebuilt even on the scoped-edit
        // fast path: the index is a dictionary of a handful of ids, and a
        // stale one is wrong pixels rather than a slow repaint.
        RebuildRigIndex();

        // What a click would flood may have changed under a still pointer —
        // the fill that just committed there is the common case. Forgetting
        // the traced region is cheap; the recompute only runs if a preview
        // is actually up.
        ForgetFillPreviewRegion();
        // An edit landing while a bone gesture previews means undo fired
        // mid-drag: the preview describes a document that no longer exists,
        // so drop it. The next pointer move re-previews against what is
        // actually there. A no-op on the ordinary commit path, which clears
        // before it performs.
        ClearBoneGesturePreview();
        // Any edit can move a drawing's centre or its anchors, and the trail
        // must show the record as it now stands. A boolean when it is off;
        // when it is on, one bounds walk over the trailed drawings per
        // commit — the same order as the repaint the commit already pays,
        // and per gesture rather than per tick, which is the line B152 drew.
        RefreshMotionTrail();

        if (_committingScopedEdit)
        {
            // Q167. PushStep runs before this fires, so the editor's revision is
            // already the committed mark's — which is the point of filing the
            // held pixels here rather than at the five commit sites, each of
            // which would have to read a number it has not been given yet.
            _markSnapshots.Promote(_editor.Revision);
            MarkDocumentEdited();
            RefreshDocumentStats(); // memory grows as frames get cached
            return;
        }
        // Anything reaching here is a structural or document-wide edit, and the
        // pixels held for a mark that never became a delta step belong to
        // nothing. Dropping them keeps the pending slot from surviving into an
        // unrelated commit.
        _markSnapshots.Discard();
        MarkDocumentEdited();
        // A document-wide change can move any pixel — except the ones that say
        // of themselves that they move none (a lock: PerformMovingNoPixel).
        if (!_editMovesNoPixel)
        {
            _publish.InvalidateWholeCanvas();
            _composeRing.InvalidateAll();
        }
        // The structural listener in named parts for the lab (Q209): every
        // X-sheet verb measured 215-465 ms here and 1 ms in the edit itself.
        var panels = PerfLog.Begin("changed.panels");
        // The effects docker mirrors the record it edits, so an undo — or any
        // structural edit — re-reads it. After the scoped-edit return: a
        // stroke commit cannot move an effect.
        EffectsPanel.Rebuild();
        // The Scene panel is a projection of the layer stack and the camera,
        // both of which any structural edit — or its undo — can move. After
        // the scoped-edit return: a stroke commit changes neither.
        NotifyScenePanel();
        // The Motion docker and the ruler's layer marks project the same record.
        NotifyLayerMotion();
        BrushTipRegistry.Register(Doc.BrushTips);
        ClipRegionRegistry.Register(Doc.ClipRegions);
        RegisterResources();
        PaletteDocker.Load(Doc);
        GradientDocker.Load(Doc);
        panels.Dispose();
        using (PerfLog.Begin("changed.stats")) RefreshDocumentStats();
        OnPropertyChanged(nameof(ReferenceSheetsView));
        SyncLayerChoices();
        ClampCurrentFrame(publishIfUnchanged: !_applyingEditScope && !_editMovesNoPixel);
        using (PerfLog.Begin("changed.rows")) SyncLayerRows();
        var notify = PerfLog.Begin("changed.notify");
        OnPropertyChanged(nameof(FrameLabel));
        OnPropertyChanged(nameof(PlayheadPastTheEnd));
        OnPropertyChanged(nameof(TimelineExtent));
        OnPropertyChanged(nameof(MaxScrubFrame));
        OnPropertyChanged(nameof(Fps));
        NotifyAudioSurface();
        NotifyArmatureSurface();
        // The guides are document data, and this funnel is what runs when the
        // document under the UI is a different one — a tab switch, a file
        // opened, an undo. Without this the canvas kept the previous
        // document's rig: a reopened file's guides existed and were never
        // drawn, which reads as "guides are not saved".
        NotifyGuidesView();
        NotifyActiveLayerCompositing();
        MarkersView = Scene.Markers.ToList();
        NotifyOffSheetKeys();
        RefreshCelSelectionHighlights();
        ScheduleVolumeCheck();
        notify.Dispose();
        // Undo/redo publishes from ApplyEditScope instead, once the stale
        // frame bitmaps have been dropped.
        if (_applyingEditScope) return;
        // Nor does an edit that moved no pixel: there is no new picture to
        // publish and no thumbnail that changed.
        if (_editMovesNoPixel) return;
        PublishSnapshot();
        RefreshThumbnails();
    }

    private void SyncLayerChoices()
    {
        if (LayerChoices.SequenceEqual(Scene.Layers)) return;
        LayerChoices.Clear();
        foreach (var layer in Scene.Layers) LayerChoices.Add(layer);
        if (ActiveLayerIndex >= LayerChoices.Count) ActiveLayerIndex = LayerChoices.Count - 1;
    }

    /// <summary>
    /// Keep the playhead inside the timeline. Moving it repaints through the
    /// property setter; <paramref name="publishIfUnchanged"/> covers callers
    /// that rely on this to repaint even when nothing moved.
    /// </summary>
    private void ClampCurrentFrame(bool publishIfUnchanged = true)
    {
        // The sheet's extent rather than the scene's length (Q103): the playhead
        // is allowed past the end, and shrinking the scene pulls it back only as
        // far as the sheet still draws.
        var max = Math.Max(0, TimelineExtent - 1);
        if (CurrentFrameIndex > max) CurrentFrameIndex = max;
        else if (publishIfUnchanged) PublishSnapshot();
    }

    /// <summary>
    /// Mirror Scene.Layers into LayerRows (topmost layer first) and keep each
    /// row's cell strip in step with the timeline.
    /// </summary>
    private void SyncLayerRows()
    {
        var layers = Scene.Layers;
        while (LayerRows.Count > layers.Count) LayerRows.RemoveAt(LayerRows.Count - 1);
        while (LayerRows.Count < layers.Count) LayerRows.Add(new LayerRow(this));

        // Math.Max, because a document with no layers is loadable and `Clamp(_, 0, -1)` throws.
        // `new Doc()` has an empty layer list and nothing in `DocJson` backfills one, so a
        // `.lightbox.json` with `"layers": []` — hand-edited, machine-written, or from a version
        // that allowed it — took down File → Open with an ArgumentException about 0 and -1. B56.
        var active = Math.Clamp(ActiveLayerIndex, 0, Math.Max(0, layers.Count - 1));
        for (var i = 0; i < LayerRows.Count; i++)
        {
            var row = LayerRows[i];
            var sceneIndex = layers.Count - 1 - i;
            var layer = layers[sceneIndex];
            row.SyncFromModel(layer, sceneIndex);
            row.IsActive = sceneIndex == active;

            while (row.Cells.Count > TimelineExtent) row.Cells.RemoveAt(row.Cells.Count - 1);
            while (row.Cells.Count < TimelineExtent) row.Cells.Add(new FrameCell(row.Cells.Count));
            foreach (var cell in row.Cells)
            {
                var frame = ExposureSheet.FrameAtExactIndex(layer, cell.Index);
                cell.LayerIndex = sceneIndex;
                cell.IsKeyed = frame is not null;
                cell.IsBlank = frame is not null && IsBlankDrawing(frame);
                cell.Role = frame?.Role ?? FrameRole.Key;
                cell.IsVirtual = cell.Index >= Scene.FrameCount;
                cell.IsCurrent = cell.Index == CurrentFrameIndex;
            }
        }
        RebuildLayerPanel();
        // After the rows point at the current stack, not before: the refresh
        // drops ids whose layer has gone, and a row still holding a deleted
        // layer would keep one alive for a frame.
        RefreshLayerSelectionHighlights();
        OnPropertyChanged(nameof(FrameCells));
        OnPropertyChanged(nameof(TimelineTracks));
        OnPropertyChanged(nameof(TimelineFrameCount));
        OnPropertyChanged(nameof(GraphSeriesList));
        RefreshRangeHighlights();
    }

    // ---- performance preferences -----------------------------------------------


    public IReadOnlyList<CanvasQuality> CanvasQualityChoices { get; } = Enum.GetValues<CanvasQuality>();

    partial void OnCanvasQualityChanged(CanvasQuality value)
    {
        Settings.CanvasQuality = value.ToString();
        Settings.Save();
        _publish.InvalidateWholeCanvas();
        _composeRing.InvalidateAll();
        Performance.Reset();
        PublishSnapshot();
        RefreshDocumentStats();
    }

    /// <summary>The artist chose this quality, so nothing may revise it again.</summary>
    public void ChooseCanvasQuality(CanvasQuality value)
    {
        Settings.CanvasQualityChosen = true;
        CanvasQuality = value;   // its handler saves
    }

    /// <summary>
    /// The quality while an animation runs, or null to keep
    /// <see cref="CanvasQuality"/> during playback too.
    /// </summary>
    /// <remarks>
    /// Drawing and playback want opposite trades — sharpness on a still,
    /// frame rate on a moving sequence — so an animator can hold Full while
    /// inking and still play back at Half. <see cref="EffectiveCanvasQuality"/>
    /// is the one place the two are resolved.
    /// </remarks>
    [ObservableProperty]
    private CanvasQuality? _playbackQuality;

    /// <summary>
    /// The quality the compositor should honour right now: the playback
    /// choice while the sequence is running, the drawing choice otherwise.
    /// </summary>
    /// <remarks>
    /// Playback only, not scrubbing: a scrub is a drawing act — the onion
    /// ghosts are up and the artist is reading individual drawings — so it
    /// keeps the quality they chose to draw at.
    /// </remarks>
    private CanvasQuality EffectiveCanvasQuality =>
        IsPlaying && PlaybackQuality is { } playback ? playback : CanvasQuality;

    partial void OnPlaybackQualityChanged(CanvasQuality? value)
    {
        Settings.PlaybackQuality = value?.ToString();
        Settings.Save();
        // Only playback reads this, so a still canvas has nothing to redo —
        // but a change made while the scene is running takes effect now, the
        // same way the drawing quality does.
        if (!IsPlaying) return;
        _publish.InvalidateWholeCanvas();
        _composeRing.InvalidateAll();
        Performance.Reset();
        PublishSnapshot();
    }

    /// <summary>The playback answers, in the order they are offered.</summary>
    public IReadOnlyList<string> PlaybackQualityChoices { get; } =
        ["Same as while drawing", "Display", "Full", "Half"];

    /// <summary>
    /// The playback quality as the Configure page words it. "Same as while
    /// drawing" stores nothing, so the default keeps following the drawing
    /// quality rather than freezing to whatever it happened to be.
    /// </summary>
    public string PlaybackQualityChoice
    {
        get => PlaybackQuality?.ToString() ?? PlaybackQualityChoices[0];
        set => PlaybackQuality =
            Enum.TryParse<CanvasQuality>(value, out var quality) ? quality : null;
    }

    /// <summary>
    /// React to finding out the frame is being presented without a GPU.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The label alone was a diagnosis with no treatment. On the software
    /// rasteriser, presenting the canvas — rescaling the whole document for
    /// every frame — overtakes editing it as the dominant cost, and
    /// <see cref="CanvasQuality.Half"/> is the one setting that changes how
    /// many pixels that is. Turning it down is the difference between a
    /// laggy canvas and a usable one on exactly the machines that cannot fix
    /// it any other way.
    /// </para>
    /// <para>
    /// It only ever revises a default. Once somebody has picked a quality
    /// themselves the app has no business overruling it, however slow the
    /// machine — the whole point of a preference is that it is theirs. And it
    /// is announced rather than done quietly: a canvas that silently got
    /// softer is a bug report.
    /// </para>
    /// </remarks>
    public void NoteGraphicsBackend()
    {
        if (Rendering.CanvasControl.SoftwareRendering is not true) return;
        RefreshDocumentStats();
        if (!TurnTheCanvasQualityDown()) return;
        AiStatus =
            "No GPU here, so the canvas is being drawn in software — quality lowered to Half "
            + "while you work. Exports are unaffected. Edit ▸ Configure ▸ Performance changes it.";
    }

    /// <summary>
    /// The one lever, pulled once, and never over the artist.
    /// </summary>
    /// <remarks>
    /// Shared by the two things that can decide the canvas needs help — the
    /// backend coming back as software, and the measurement saying so — because
    /// the conditions under which it is allowed to happen at all are the same
    /// and must not drift apart.
    /// </remarks>
    private bool TurnTheCanvasQualityDown()
    {
        // Two rules, and between them they also carry "only once": the first
        // pull leaves the quality at Half, which is no longer the default.
        if (Settings.CanvasQualityChosen || CanvasQuality != CanvasQuality.Display) return false;
        CanvasQuality = CanvasQuality.Half;
        return true;
    }

    /// <summary>
    /// Turn the quality down when the canvas is <em>measurably</em> not keeping
    /// up, whatever the graphics backend says.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The software-rendering path above acts on a well-founded guess: no GPU
    /// context means presenting the frame will dominate, and that is true
    /// before a single frame has been measured. What it cannot do is help the
    /// machine that <em>has</em> a GPU and is still too slow — an integrated
    /// chip on a 4K canvas with a dozen onion ghosts is slower than a software
    /// rasteriser on a sprite sheet, and it was getting a label saying
    /// everything was fine.
    /// </para>
    /// <para>
    /// So the backend is an input rather than the trigger. Software renderers
    /// get help at the first sign of trouble because there is no other lever on
    /// those machines; a GPU has to be visibly struggling first, since the more
    /// likely fix there is something about the document and the advice already
    /// names it.
    /// </para>
    /// <para>
    /// Once per session, only over a default, and announced — the same three
    /// rules the backend path follows. A canvas that silently got softer is a
    /// bug report.
    /// </para>
    /// </remarks>
    public void ConsiderCanvasRelief()
    {
        if (Settings.CanvasQualityChosen || CanvasQuality != CanvasQuality.Display) return;
        if (!Performance.HasSettled) return;

        var software = Rendering.CanvasControl.SoftwareRendering is true;
        var threshold = software ? 40 : 20;
        if (Performance.HeadroomPercent > threshold) return;
        if (!TurnTheCanvasQualityDown()) return;

        AiStatus =
            $"The canvas is taking {Performance.FrameMs:0} ms a frame to show, so quality has been "
            + "lowered to Half while you work. The drawing, exports and thumbnails are unaffected. "
            + "Edit ▸ Configure ▸ Performance changes it.";
    }

    /// <summary>
    /// How many steps are actually on the undo stack right now.
    /// </summary>
    /// <remarks>
    /// <b>B224, and the name is the whole point of it.</b> Four tests asking
    /// "did this gesture record an edit?" reached for <see cref="UndoDepth"/>,
    /// which is <c>MaxUndo</c> — the *setting* for how many steps are kept, not
    /// how many there are. So they captured a constant, performed a gesture,
    /// and asserted the constant had not changed: green whether the gesture
    /// recorded a step or not. A test that cannot fail is worse than no test,
    /// because it is counted as coverage.
    ///
    /// <para>
    /// Undone steps do not count — they are on the redo side and a redo would
    /// bring them back, so "how many edits are behind me" is the undo line
    /// alone. Reading it allocates a small list of labels and touches no
    /// document, which is why a test may call it freely.
    /// </para>
    /// </remarks>
    internal int RecordedStepCount
    {
        get
        {
            var steps = 0;
            foreach (var entry in _editor.History)
            {
                if (!entry.IsUndone) steps++;
            }
            return steps;
        }
    }

    /// <summary>Undo steps kept. Deltas are cheap; snapshots hold a whole document each.</summary>
    public int UndoDepth
    {
        get => _editor.MaxUndo;
        set
        {
            var clamped = Math.Clamp(value, 5, 500);
            if (_editor.MaxUndo == clamped) return;
            foreach (var tab in Tabs) tab.Editor.MaxUndo = clamped;
            // Q167: a step past the depth can never be undone, so holding its
            // pixels is memory the artist pays for and cannot spend.
            _markSnapshots.MaxSteps = clamped;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Memory for pictures, in megabytes: the one limit every picture cache
    /// answers to (Q221, docs/DESIGN-memory-for-pictures.md).
    /// </summary>
    /// <remarks>
    /// Replaces the still-image "frame cache" figure, which capped one cache of
    /// six while the others' caps summed, unseen, to a third of the machine. The
    /// floor is where one 1080p frame's layers stop fitting; the ceiling is half
    /// the machine (<see cref="MemoryBudget.PicturesCeiling"/>). Saved, unlike the figure it replaces, and
    /// applied at once: over the new limit, the next publish gives memory back.
    /// </remarks>
    public int MemoryForPicturesMb
    {
        get => (int)(Lightbox.Raster.PictureMemory.Limit / (1024 * 1024));
        set
        {
            var clamped = (int)(MemoryBudget.ClampPictures(value * 1024L * 1024L) / (1024 * 1024));
            if (MemoryForPicturesMb == clamped) return;
            ApplyPictureLimit(clamped * 1024L * 1024L);
            Settings.MemoryForPicturesMb = clamped;
            Settings.Save();
            OnPropertyChanged();
            RefreshDocumentStats();
        }
    }

    /// <summary>
    /// The still cache may grow to the brokered share: which cache gives way is
    /// the broker's decision, by least recent use, not a fixed split. Held to
    /// the range here, so a figure from the settings file is too.
    /// </summary>
    internal static void ApplyPictureLimit(long bytes)
    {
        Lightbox.Raster.PictureMemory.Limit = MemoryBudget.ClampPictures(bytes);
        FrameBitmapCache.ByteBudget = Lightbox.Raster.PictureMemory.Brokered;
    }

    /// <summary>
    /// Whether a save stores a rendering beside a big drawing's strokes (B30).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Turning it off takes the stored pixels out</b>, rather than leaving
    /// megabytes in the document behind a switch that says no. That is what
    /// "optional" has to mean here — absent, not merely unused — and it is free
    /// to do, because a checkpoint is derived state and deleting one changes no
    /// pixel. The open documents lose theirs now and the file loses them at its
    /// next save; nothing is marked dirty for it, since the artwork did not
    /// change and claiming unsaved work over a cache would be a lie.
    /// </para>
    /// <para>
    /// Turning it back on asks for the render immediately rather than waiting
    /// for the next save, because somebody who has just ticked the box is asking
    /// for the thing the box describes.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Render the playback range in the background at idle (playback phase 2b,
    /// Q214). Turning it off stops a warm in progress at the render in hand.
    /// </summary>
    public bool WarmPlaybackAtIdle
    {
        get => Settings.WarmPlaybackAtIdle;
        set
        {
            if (Settings.WarmPlaybackAtIdle == value) return;
            Settings.WarmPlaybackAtIdle = value;
            Settings.Save();
            if (!value && !IsPlaying) _prewarm.Request([], 1);
            OnPropertyChanged();
        }
    }

    public bool RasterCheckpoints
    {
        get => Settings.RasterCheckpoints;
        set
        {
            if (Settings.RasterCheckpoints == value) return;
            Settings.RasterCheckpoints = value;
            Settings.Save();
            _checkpoints.Enabled = value;
            if (value)
            {
                _checkpoints.Request();
            }
            else
            {
                foreach (var tab in Tabs) Services.CheckpointService.Clear(tab.Doc);
            }
            OnPropertyChanged();
            RefreshDocumentStats();
        }
    }

    // ---- info strip ------------------------------------------------------------

    /// <summary>"3840 × 2160 px · 72 ppi" for the info strip.</summary>
    [ObservableProperty]
    private string _documentSizeLabel = "";

    /// <summary>"4 layers · 24 drawings" for the info strip.</summary>
    [ObservableProperty]
    private string _documentContentLabel = "";

    /// <summary>Approximate image memory this document is holding.</summary>
    [ObservableProperty]
    private string _memoryLabel = "";

    private void RefreshDocumentStats()
    {
        var scene = Scene;
        var drawings = new HashSet<string>();
        foreach (var layer in scene.Layers)
        {
            foreach (var cel in layer.Cels)
            {
                if (cel.Frame is { } frame) drawings.Add(frame.Id);
            }
        }

        DocumentSizeLabel = $"{scene.Width} × {scene.Height} px · {scene.Ppi} ppi";
        DocumentContentLabel =
            $"{scene.Layers.Count} layer{(scene.Layers.Count == 1 ? "" : "s")} · " +
            $"{drawings.Count} drawing{(drawings.Count == 1 ? "" : "s")}";

        // The saved undo pixels are image bytes the app is holding too (Q167),
        // and the strip is where an artist finds out what a document costs. Left
        // out, the number reads low by exactly the amount a canvas-crossing mark
        // adds — which is the one case where it is worth knowing.
        var bytes = _cache.CachedBytes + _composeRing.AllocatedBytes + _markSnapshots.Bytes;
        var backend = Rendering.CanvasControl.GraphicsBackend;
        MemoryLabel = (bytes >= 1024L * 1024 * 1024
            ? $"{bytes / (1024.0 * 1024 * 1024):0.0} GB images"
            : $"{bytes / (1024.0 * 1024):0} MB images")
            + (backend == "unknown" ? "" : $" · {backend}");
        Performance.DescribeDocument(scene.Width, scene.Height, scene.Layers.Count, drawings.Count, bytes);
        NoteMemory(force: true);
    }

    private long _memoryNotedAt;

    /// <summary>
    /// Where an open document's memory is, for the performance lab: the caches,
    /// the undo history's depth, the managed heap (which holds what undo keeps)
    /// and the process total. At most every two seconds, and only with the perf
    /// log on — the "MB images" label counts the still images alone.
    /// </summary>
    internal void NoteMemory(bool force = false)
    {
        if (!PerfLog.On) return;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!force && now - _memoryNotedAt < 2 * System.Diagnostics.Stopwatch.Frequency) return;
        _memoryNotedAt = now;
        static string Mb(long b) => (b / (1024.0 * 1024.0)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        var (undo, redo) = _editor.Depth;
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        PerfLog.Mark("memory", string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"stills={Mb(_cache.CachedBytes)}/{_cache.CachedFrames} tiles={Mb(_tileFrames.AllocatedBytes)}/{_tileFrames.CachedFrames} " +
            $"ring={Mb(_composeRing.AllocatedBytes)} marks={Mb(_markSnapshots.Bytes)} " +
            $"composed={Mb(Rendering.ComposeCacheHost.Shared.CachedBytes)} flats={Mb(_tileFlats.CachedBytes + _tileFlats.AwaitingUnpinBytes)} " +
            $"undo={undo} redo={redo} " +
            $"heap={Mb(GC.GetTotalMemory(false))} private={Mb(self.PrivateMemorySize64)} " +
            // The rest of the process, so the report can say what it does not
            // explain (Q223): GPU-side layer textures, the folded stacks,
            // thumbnails, bitmaps waiting for the render thread to let go, what
            // the GC has committed beyond the live heap, and Skia's own caches.
            $"textures={Mb(Lightbox.Raster.LayerTextureCache.TotalResidentBytes)} bakes={Mb(_stackBake.BakedBytes)} " +
            $"thumbs={Mb(_thumbs.Bytes)}/{_thumbs.Count} stillsWaiting={Mb(_cache.AwaitingUnpinBytes)} " +
            $"gcCommitted={Mb(GC.GetGCMemoryInfo().TotalCommittedBytes)} " +
            $"skia={Mb(SkiaSharp.SKGraphics.GetResourceCacheTotalBytesUsed())} fonts={Mb(SkiaSharp.SKGraphics.GetFontCacheUsed())} " +
            $"workingSet={Mb(self.WorkingSet64)}"));
    }

    /// <summary>
    /// Apply feature defaults to a new document based on the project's type.
    /// If no project is open, no features are set (document uses implicit defaults).
    /// </summary>
    private void ApplyFeatureDefaults(Doc doc)
    {
        if (ProjectDocker.Project?.Manifest.Type is not { } projectType) return;

        var defaults = new Lightbox.Core.Projects.FeatureDefaults();
        var features = Enum.GetValues<Lightbox.Core.Projects.FeatureKey>();

        // Build a dictionary of features that differ from false (our implicit default).
        // Only write overrides; absent features use their defaults.
        var overrides = new Dictionary<string, bool>();
        foreach (var feature in features)
        {
            var defaultValue = defaults.GetDefault(projectType, feature);
            if (defaultValue)
            {
                overrides[feature.ToString()] = true;
            }
        }

        // Only set Features if there are any overrides
        if (overrides.Count > 0)
        {
            doc.Features = overrides;
        }
    }

    /// <summary>Update a document feature toggle (Configure → Features page).</summary>
    public void SetDocumentFeature(Lightbox.Core.Projects.FeatureKey feature, bool value, bool projectDefault)
    {
        if (ActiveTab?.Doc is not { } doc) return;

        doc.Features ??= [];

        if (value == projectDefault)
        {
            // Value matches default; remove from overrides
            doc.Features.Remove(feature.ToString());
            if (doc.Features.Count == 0) doc.Features = null;
        }
        else
        {
            // Override the default
            doc.Features[feature.ToString()] = value;
        }

        // A feature can change how frames are rendered, so every render made
        // under the old setting is stale the moment the toggle lands.
        ClearFrameRenders();
        PublishSnapshot();

        MarkEditedOutsideTheRecord();
    }
}
