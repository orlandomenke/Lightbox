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
    // ---- how big the timeline is ---------------------------------------------

    /// <summary>
    /// How wide one frame's cell is, in pixels.
    /// </summary>
    /// <remarks>
    /// Adjustable, because how many frames you want on screen at once depends
    /// entirely on what you are doing: laying out a two-hundred-frame scene
    /// wants them narrow enough to see the shape of the timing, and working a
    /// twelve-drawing cycle wants them wide enough to read the thumbnails. A
    /// preference rather than document data — it is how you are looking at the
    /// animation, not something about it.
    /// </remarks>
    public double TimelineFrameWidth
    {
        get => Math.Clamp(Settings.TimelineFrameWidth, 14, 72);
        set
        {
            var clamped = Math.Clamp(value, 14, 72);
            if (Math.Abs(TimelineFrameWidth - clamped) < 0.5) return;
            Settings.TimelineFrameWidth = clamped;
            Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(TimelineRulerCellWidth));
            OnPropertyChanged(nameof(TimelineThumbWidth));
        }
    }

    /// <summary>
    /// The ruler's pitch: a cell plus the gap after it.
    /// </summary>
    /// <remarks>
    /// Derived rather than set twice. The ruler numbers have to sit over the
    /// cells they name, and two independent constants is how they stop doing
    /// that the first time either one moves.
    /// </remarks>
    public double TimelineRulerCellWidth => TimelineFrameWidth + CellGap;

    private const double CellGap = 2;

    /// <summary>
    /// How tall a timeline row is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Matched to the layer rows beside it. They were 44 against the Layers
    /// docker's shorter rows, which made the two lists of the same layers read
    /// as two unrelated things.
    /// </para>
    /// <para>
    /// <b>26, matching the Layers docker again after the density retune.</b> The
    /// two lists show the same layers and have to be read across, so the number
    /// that matters is not this one on its own — it is that this one and a
    /// docker row agree. They had drifted to 28 against 33; both are 26 now,
    /// which is the icon tile with no padding either side.
    /// </para>
    /// <para>
    /// The floor is the thumbnail, not the row: <see cref="TimelineThumbHeight"/>
    /// is 16 and the cel needs a couple of pixels around it. <c>DESIGN.md</c>
    /// protects timeline cells from being shrunk — "a 12 px cell is a misdrop
    /// waiting to happen" — and 26 is nowhere near that. It is a scale entry
    /// rather than a free number, so it moves when the scale does.
    /// </para>
    /// </remarks>
    public double TimelineRowHeight => 26;

    public double TimelineThumbWidth => Math.Max(12, TimelineFrameWidth - 8);

    public double TimelineThumbHeight => 16;

    /// <summary>Cells shown per row: the real frames plus empty tail cells to insert into.</summary>
    public int TimelineExtent => Scene.FrameCount + VirtualTail;

    private const int VirtualTail = 24;

    /// <summary>Last frame the ruler may scrub to.</summary>
    /// <remarks>
    /// <b>The sheet's extent, not the scene's length (Q103).</b> The playhead may
    /// stand past the end of the scene: the scene's length is a consequence of
    /// where the artist worked, not a gate they have to open before working, and
    /// requiring a keyframe or a hold before you can even go somewhere is the
    /// gate. Bounded by what the X-sheet actually draws, so it is self-limiting
    /// and needs no number of its own — if you can see the cell, you can stand
    /// on it.
    /// <para>
    /// Scrubbing there authors nothing. Playback is a different question and is
    /// deliberately unchanged: it runs to <see cref="EffectiveEndFrame"/>, which
    /// clamps to the scene and to the playback range.
    /// </para>
    /// </remarks>
    public int MaxScrubFrame => TimelineExtent - 1;

    /// <summary>Whether the playhead is standing past the end of the scene.</summary>
    public bool PlayheadPastTheEnd => CurrentFrameIndex >= Scene.FrameCount;

    public string FrameLabel => $"{CurrentFrameIndex + 1} / {Scene.FrameCount}";

    partial void OnCurrentFrameIndexChanged(int value)
    {
        // A mark, not a span: the cost of arriving at a frame lands in the
        // publish that follows, and during playback this fires every tick.
        if (PerfLog.On && !IsPlaying) PerfLog.Mark("playhead", value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _lastStrokeEnd = null;   // and it stops being true on another drawing
        // The Motion docker and a keyed opacity slider read the playhead (Q305);
        // a document nobody keyed with the docker shut pays two boolean reads.
        // The docker's view model exists from window start (it is bound), so
        // its existence says nothing; whether it is on screen does (leak-hunter).
        if (!IsPlaying && (ActiveLayerHasMotion || Workspace.MotionDockerVisible)) NotifyLayerMotion();
        // The tiles held after Stop were the stopped frame's (phase 3).
        if (!IsPlaying) _holdTilesAfterStop = false;

        // Only while playing: the same path serves scrubbing, and blending a
        // budgeted path with an unbudgeted one makes every number mean nothing.
        var profiling = IsPlaying;
        if (profiling) _tickProfile.Tick();

        // A line selected on another drawing is not on this one. Left alone the
        // count keeps reporting lines nothing can show, which reads as the
        // arrow having stopped working.
        PruneStrokeSelection();
        // The bucket's preview traced the drawing on the frame just left; on
        // this one it is a ghost of a region that is not there — the owner saw
        // the last fill's tint sitting on other frames (B418). Re-traced if
        // the bucket is still over the canvas, cleared otherwise.
        ForgetFillPreviewRegion();

        // Arriving at a frame by hand (a click, a key) in named parts for the
        // lab (Q209): the 2026-10-07 jump runs found ~870 ms between the
        // playhead moving and the publish starting, with nothing to say where.
        // Playback has its own TickProfile; these stay off its ticks.
        using (Profile(profiling, Services.TickProfile.Phase.Highlights))
        using (Arrive("arrive.highlights"))
        {
            RefreshCellHighlights();
        }

        // B152: NOT while playing. The exposed frame changes on every tick, so
        // the id check below always misses and every tick rasterized a full
        // 1920x1080 frame per layer — from the stroke record, because the
        // compositor is reading TILES during playback and never fills this
        // cache — to make a 44x26 picture nobody is looking at. Measured at
        // 159 ms of mean tick lateness on a 16-core machine. OnIsPlayingChanged
        // catches them up when playback stops.
        // The scope sits INSIDE the guard, not around it. Around it, the phase
        // logs a zero-length call on every tick and the report says "0 ms over
        // 336 of 336 ticks" — which is true, unreadable, and indistinguishable
        // from a phase that ran and was cheap. Inside it, the phase genuinely
        // never runs and the report says so, which is the finding.
        if (!IsPlaying)
        {
            using (Profile(profiling, Services.TickProfile.Phase.Thumbnails))
            using (Arrive("arrive.thumbs"))
            {
                RefreshLayerThumbs();
            }
        }
        // The rig stands at the playhead whenever it is showing a pose, so
        // moving the playhead moves it. Nothing asked BoneChromes again on a
        // frame change, so the overlay sat at whatever pose it last computed —
        // on a scrub as much as during playback, which is where it was noticed.
        // Gated on actually showing a pose: in bind mode the chrome is the rest
        // skeleton and does not move with the playhead, so notifying there
        // would repaint the overlay for nothing on every frame.
        if (ArmatureEditMode && BonesShowAPose) OnPropertyChanged(nameof(BoneChromes));

        using (Profile(profiling, Services.TickProfile.Phase.Bookkeeping))
        using (Arrive("arrive.bookkeeping"))
        {
            RefreshCamera();
            // Whether THIS frame is pinned changes with the playhead, and the pin
            // button has to say which way it will go.
            OnPropertyChanged(nameof(CurrentFrameIsGhost));
            OnPropertyChanged(nameof(GhostPinLabel));
            // Which reference frame is showing, and therefore which cell the
            // alignment fields are editing, is a property of the playhead.
            NotifyReference();
            // The trail's window and its current tick both move with the
            // playhead. A boolean when the trail is off, and nothing at all
            // while playing — RefreshMotionTrail clears it for the run and
            // OnIsPlayingChanged recomputes once on the stop, so the bounds
            // walk never rides the tick (B152).
            if (!IsPlaying) RefreshMotionTrail();

            // The rig's whole editing surface reads the playhead's pose — the
            // chrome in pose and weight modes, the heat dots on the posed
            // drawing, the correctives list for this frame — so a scrub has to
            // move it. Same B152 shape as the trail: never per playback tick,
            // caught up once by OnIsPlayingChanged when the run stops.
            if (!IsPlaying && ArmatureEditMode) RefreshArmatureAtPlayhead();
        }
        using (Profile(profiling, Services.TickProfile.Phase.Audio))
        {
            ScrubAudioTick();
        }
        // A frame the clock has already dropped is not composited: the pixels
        // would be replaced before anything drew them, and making them is what
        // turned "catch up" into the reason it was behind (B162).
        if (_skippingFrame) return;

        // No scope around this one: PublishSnapshot times its own two halves as
        // siblings (Compose and Handoff), and a scope here would be their sum
        // counted a second time in ALL PHASES. The flag is how the method knows
        // it is on a playback tick and should measure at all — it is called on
        // every stroke too, where none of this applies.
        _profilingTick = profiling;
        try
        {
            PublishSnapshot();
        }
        finally
        {
            _profilingTick = false;
        }
    }



    internal Services.TickProfile TickProfile => _tickProfile;

    /// <summary>A lab span for one part of arriving at a frame, never on a playback tick.</summary>
    private PerfLog.Span Arrive(string part) => IsPlaying ? default : PerfLog.Begin(part);

    /// <summary>
    /// Time a phase, or do nothing at all when this is not a playback tick.
    /// </summary>
    /// <remarks>
    /// A nullable scope rather than a branch at each call site: the alternative
    /// is an <c>if</c> around every phase, and the one somebody forgets is the
    /// one that then reports a scrub as playback.
    /// </remarks>
    private Services.TickProfile.Scope? Profile(bool on, Services.TickProfile.Phase phase) =>
        on ? _tickProfile.Measure(phase) : null;


    // ---- commands -----------------------------------------------------------

    // ---- playback transport --------------------------------------------------


    /// <summary>Playback start (index, -1 = unset → first frame).</summary>
    [ObservableProperty]
    private int _playbackStartFrame = -1;

    /// <summary>Playback end (index, -1 = unset → last frame).</summary>
    [ObservableProperty]
    private int _playbackEndFrame = -1;

    partial void OnPlaybackStartFrameChanged(int value)
    {
        RefreshRangeHighlights();
        CommitPlaybackRange();
    }

    partial void OnPlaybackEndFrameChanged(int value)
    {
        RefreshRangeHighlights();
        CommitPlaybackRange();
    }

    /// <summary>Set while the two bounds are written from the scene or together.</summary>
    private bool _holdRangeCommit;

    /// <summary>
    /// Write the range into the document (<see cref="Scene.PlaybackStart"/>),
    /// so it is saved, and mark the file as having unsaved work.
    /// </summary>
    /// <remarks>
    /// <b>Not an undo step (Q280).</b> Every new step empties the redo stack,
    /// so a range set after undoing a few strokes to compare would have thrown
    /// those strokes away. Undo keeps the range you have instead
    /// (<c>DocumentEditor</c>'s snapshot step), and only an edit that moved the
    /// range takes it back with it. No pixel depends on it, so it pays only for
    /// the bookkeeping: a ruler drag writes on every move and costs two ints.
    /// </remarks>
    private void CommitPlaybackRange()
    {
        if (_holdRangeCommit) return;
        int? start = PlaybackStartFrame < 0 ? null : PlaybackStartFrame;
        int? end = PlaybackEndFrame < 0 ? null : PlaybackEndFrame;
        if (Scene.PlaybackStart == start && Scene.PlaybackEnd == end) return;
        Scene.PlaybackStart = start;
        Scene.PlaybackEnd = end;
        MarkEditedOutsideTheRecord(); // the camera's route: badge, close prompt, recovery copy
    }

    /// <summary>Both bounds at once: one write, not two.</summary>
    private void SetPlaybackRange(int start, int end)
    {
        _holdRangeCommit = true;
        try
        {
            PlaybackStartFrame = start;
            PlaybackEndFrame = end;
        }
        finally
        {
            _holdRangeCommit = false;
        }
        CommitPlaybackRange();
    }

    /// <summary>
    /// Show the range the document holds — after an undo, a ripple, a load or a
    /// switch of document, every one of which lands in <c>OnDocumentChanged</c>.
    /// </summary>
    /// <remarks>
    /// A hand-edited file can hold anything; a negative bound reads as unset,
    /// and the rest is clamped wherever it is used (<see cref="EffectiveStartFrame"/>).
    /// </remarks>
    private void ResyncPlaybackRange()
    {
        _holdRangeCommit = true;
        try
        {
            PlaybackStartFrame = Math.Max(-1, Scene.PlaybackStart ?? -1);
            PlaybackEndFrame = Math.Max(-1, Scene.PlaybackEnd ?? -1);
        }
        finally
        {
            _holdRangeCommit = false;
        }
    }

    internal int EffectiveStartFrame =>
        Math.Clamp(PlaybackStartFrame < 0 ? 0 : PlaybackStartFrame, 0, Math.Max(0, Scene.FrameCount - 1));

    internal int EffectiveEndFrame =>
        Math.Clamp(PlaybackEndFrame < 0 ? Scene.FrameCount - 1 : PlaybackEndFrame, EffectiveStartFrame, Math.Max(0, Scene.FrameCount - 1));

    /// <summary>
    /// Pace playback by a window's refresh (<see cref="Services.PlaybackClock.Screen"/>),
    /// or by the timer again when <paramref name="screen"/> is null — the main
    /// window hands its refresh in when it opens and takes it back when it closes.
    /// </summary>
    internal void PaceBy(Action<Action<TimeSpan>>? screen) => _clock.Screen = screen;

    [RelayCommand]
    private void Play() => StartPlayback(1);

    [RelayCommand]
    private void PlayBackwards() => StartPlayback(-1);

    [RelayCommand]
    private void Pause()
    {
        CancelBuffering();
        if (!IsPlaying) return;
        _clock.Stop();
        StopPreparingFrames();
        // How well the clock kept time over this play, for the lab: a frame
        // assembled less often than the clock ticks is not a drop on a scene
        // shot on 2s, so cadence is read from the clock, not from publishes.
        if (PerfLog.On)
        {
            var pacing = _clock.Stats;
            PerfLog.Mark("play.pacing", string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"ticks={pacing.Ticks} late={pacing.LateTicks} dropped={pacing.DroppedFrames} resyncs={pacing.Resyncs} meanLateMs={pacing.MeanLatenessMs:0.0} worstLateMs={pacing.WorstLatenessMs:0.0}"));
        }
        IsPlaying = false;
        StopAudio();
        PublishSnapshot();
        // The navigator kept its picture while playing; the frame stopped on is
        // its picture now. During Stop's tile hold this returns at once, and the
        // hold's end refreshes it instead.
        RefreshNavigatorThumb();
    }

    private void StartPlayback(int direction)
    {
        PerfLog.Mark("play.start");
        _playDirection = direction;
        if (IsPlaying || IsBufferingPlay) return;
        if (BufferBeforePlaying(direction)) return;
        // A stroke cut off by playback records nothing, so a key its press
        // made on a hold goes back with it (Q197: a blank key left behind
        // would play as an empty frame).
        var strokeInProgress = _strokeBuilder.IsActive;
        _strokeBuilder.Cancel();
        if (strokeInProgress) TakeBackUnusedKey();
        _live.ClearEffectState();
        IsPlaying = true;
        _clock.Start(Scene.Fps, PlaybackSpeedPercent);
        TickAudio();
        PublishSnapshot();
    }

    [RelayCommand]
    private void TogglePlayback()
    {
        if (IsBufferingPlay) CancelBuffering();
        else if (IsPlaying) Pause();
        else Play();
    }

    /// <summary>
    /// Whether transport controls are worth showing at all.
    /// </summary>
    /// <remarks>
    /// Workspace-relevant, which here means: an illustration is not going to
    /// be played, so the shortcut bar does not carry a play button on one. The
    /// rest — an animation, a game sprite, a storyboard, or a plain document
    /// with no project saying otherwise — might be.
    /// </remarks>
    public bool ShowsTransport =>
        ProjectDocker.Project?.Manifest.Type != Lightbox.Core.Projects.ProjectType.Illustration;

    /// <summary>Onion skin on the layer being drawn on — the per-layer opt-out, on the canvas.</summary>
    public bool ActiveLayerOnion
    {
        get => ActiveLayer.OnionEnabled;
        set
        {
            if (ActiveLayer.OnionEnabled == value) return;
            SetLayerOnionEnabled(ActiveLayer, value);
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private void GoToStartFrame() => CurrentFrameIndex = EffectiveStartFrame;

    [RelayCommand]
    private void GoToEndFrame() => CurrentFrameIndex = EffectiveEndFrame;

    [RelayCommand]
    private void PreviousKeyframe()
    {
        if (KeyIndexFrom(CurrentFrameIndex, -1) is var i and >= 0) CurrentFrameIndex = i;
    }

    [RelayCommand]
    private void NextKeyframe()
    {
        if (KeyIndexFrom(CurrentFrameIndex, 1) is var i and >= 0) CurrentFrameIndex = i;
    }

    /// <summary>
    /// The frame "flip to next key" (<paramref name="direction"/> 1) or "flip
    /// to previous key" (-1) lands on from <paramref name="from"/>: the next
    /// key on the active layer that way, or -1 where there is none. The idle
    /// warm asks the same question, so the flip finds its drawings ready.
    /// </summary>
    internal int KeyIndexFrom(int from, int direction)
    {
        var layer = ActiveLayer;
        var i = direction > 0 ? from + 1 : Math.Min(from, Scene.FrameCount) - 1;
        for (; i >= 0 && i < Scene.FrameCount; i += direction > 0 ? 1 : -1)
        {
            if (ExposureSheet.FrameAtExactIndex(layer, i) is not null) return i;
        }
        return -1;
    }

    /// <summary>
    /// Whether playback wraps at the end of the range.
    /// </summary>
    /// <remarks>
    /// On, because a cycle is the thing you are usually looking at and
    /// stopping after one pass means reaching for the button every time. Off
    /// is for watching a shot end, which is the other half of the job — and a
    /// preference rather than a document property, because it is how you are
    /// reviewing right now, not something about the animation.
    /// </remarks>
    public bool LoopPlayback
    {
        get => Settings.LoopPlayback;
        set
        {
            if (Settings.LoopPlayback == value) return;
            Settings.LoopPlayback = value;
            Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>One playback tick: advance in the play direction, looping inside the selected range.</summary>
    public void StepPlayback()
    {
        var start = EffectiveStartFrame;
        var end = EffectiveEndFrame;
        var next = CurrentFrameIndex + _playDirection;
        if (next > end || next < start)
        {
            if (!LoopPlayback)
            {
                // Stop on the last frame of the range rather than wrapping —
                // and stop, rather than sitting there still "playing", so the
                // transport button says what is true.
                CurrentFrameIndex = Math.Clamp(
                    _playDirection >= 0 ? end : start, 0, Math.Max(0, Scene.FrameCount - 1));
                Pause();
                return;
            }
            // The loop wrapped: the sound cannot wrap with it, so it stops
            // here and TickAudio restarts it at the range's start.
            next = next > end ? start : end;
            StopAudio();
        }
        CurrentFrameIndex = Math.Clamp(next, 0, Math.Max(0, Scene.FrameCount - 1));
        TickAudio();
    }

    // ---- playback range + frame insertion (timeline context menu) -----------

    public void SetPlaybackStart(FrameCell cell) =>
        PlaybackStartFrame = Math.Min(cell.Index, Scene.FrameCount - 1);

    public void SetPlaybackEnd(FrameCell cell) =>
        PlaybackEndFrame = Math.Min(cell.Index, Scene.FrameCount - 1);

    // The track timeline's twins: no cell under a pointer there, just a frame.
    public void SetPlaybackStartAt(int frame) =>
        PlaybackStartFrame = Math.Clamp(frame, 0, Scene.FrameCount - 1);

    public void SetPlaybackEndAt(int frame) =>
        PlaybackEndFrame = Math.Clamp(frame, 0, Scene.FrameCount - 1);

    public void ClearPlaybackRange() => SetPlaybackRange(-1, -1);

    /// <summary>
    /// Insert a drawn frame with the given role at a timeline cell: on an empty
    /// cel (possibly a virtual one beyond the current end — the timeline extends
    /// to reach it) the cel becomes the drawing; on a cel that already has one,
    /// a blank drawing goes in after that drawing's hold
    /// (<see cref="DocumentEditor.InsertKeys"/>), and arriving lands on it.
    /// Re-marking a drawing's role is <see cref="MarkCelAs"/>.
    /// </summary>
    /// <param name="arrive">
    /// Whether to go to the cel afterwards: its layer becomes the one being
    /// drawn on and the playhead moves to it. True for a verb aimed at a
    /// particular cel from its own menu, which has always done so; false from
    /// the keyboard and the Animation menu, where the cel is whichever is
    /// picked — picking no longer moves the layer (Q224), and a cel picked with
    /// Ctrl+click is picked without moving the playhead either.
    /// </param>
    public void InsertFrameAt(FrameCell cell, FrameRole role, bool arrive = true)
    {
        if (cell.LayerIndex < 0 || cell.LayerIndex >= Scene.Layers.Count) return;
        // Every selected cel, so starting a run of drawings is one gesture and
        // one undo step. With nothing selected this is the clicked cel alone,
        // which is what every programmatic caller passes. Past the end is kept:
        // a drawing there grows the scene (Q103).
        var picks = new List<(Layer Layer, int Index)>();
        foreach (var layerIndex in OpLayersFor(cell))
        {
            if (LayerAt(layerIndex) is not { } layer) continue;
            foreach (var i in OpCelsOn(cell, layerIndex))
            {
                if (i >= 0) picks.Add((layer, i));
            }
        }
        var editable = EditablePicks(picks, "insert a drawing on it");
        if (editable.Count == 0) return;
        var cellLayerId = Scene.Layers[cell.LayerIndex].Id;
        var landed = _editor.InsertKeys(editable, role, follow: (cellLayerId, cell.Index));
        if (landed < 0) landed = cell.Index;
        if (arrive)
        {
            ActiveLayerIndex = cell.LayerIndex;
            CurrentFrameIndex = Math.Min(landed, Scene.FrameCount - 1);
        }
    }

    /// <summary>
    /// <b>Mark as</b>: re-mark the drawings in the selection — or the clicked
    /// cel — as keys, breakdowns or inbetweens, in place. A hold has no drawing
    /// to mark and is left alone: starting one is Insert's job.
    /// </summary>
    public void MarkCelAs(FrameCell cell, FrameRole role)
    {
        if (LayerOfCell(cell) is not { } cellLayer) return;
        ForEachSelectedCel(cell, "mark a drawing on it", (layer, index) =>
        {
            if (ExposureSheet.FrameAtExactIndex(layer, index) is { } frame && frame.Role != role)
            {
                _editor.SetKeyAt(layer.Id, index, role);
            }
        });
        var alone = !_keySelection.Contains(TimelineKey.Cel(cell.LayerIndex, cell.Index));
        if (alone && ExposureSheet.FrameAtExactIndex(cellLayer, cell.Index) is null)
        {
            AiStatus = "That cel is a hold — there is no drawing on it to mark.";
        }
    }

    // ---- exposure editing + cel clipboard --------------------------------------

    private Layer? LayerAt(int index) =>
        index >= 0 && index < Scene.Layers.Count ? Scene.Layers[index] : null;

    private Layer? LayerOfCell(FrameCell cell) => LayerAt(cell.LayerIndex);

    public void ExtendExposureAt(FrameCell cell) =>
        ForEachSelectedCel(cell, "extend an exposure on it",
            (layer, index) => _editor.ExtendExposure(layer.Id, index));

    public void ReduceExposureAt(FrameCell cell) =>
        ForEachSelectedCel(cell, "reduce an exposure on it",
            (layer, index) => _editor.ReduceExposure(layer.Id, index));

    /// <summary>Frames each drawing is held for by the two re-timing commands.</summary>
    [ObservableProperty]
    private int _exposureStep = 2;

    partial void OnExposureStepChanged(int value)
    {
        if (value is < 1 or > 8) ExposureStep = Math.Clamp(value, 1, 8);
    }

    /// <summary>
    /// Hold every drawing in the range for <see cref="ExposureStep"/> frames.
    /// The range gets longer and nothing is lost — this is what "animate on
    /// 2s" means to an animator.
    /// </summary>
    public void StretchExposureAt(FrameCell cell)
    {
        if (LayerOfCell(cell) is not { } layer) return;
        var grew = 0;
        ForEachSelectedRun(cell, "re-time it", (target, start, end) =>
        {
            grew += _editor.StretchExposure(target.Id, start, end, ExposureStep);
            AfterRetime(target);
        });
        AiStatus = grew > 0
            ? $"Stretched to {ExposureStep}s — the range grew by {grew} frame{(grew == 1 ? "" : "s")}."
            : "Nothing to stretch in that range.";
    }

    /// <summary>
    /// Keep every <see cref="ExposureStep"/>-th drawing and discard the rest,
    /// holding what survives so the range keeps its length. Destructive, which
    /// is why it is a separate command rather than a mode on the first.
    /// </summary>
    public void ReduceToStepAt(FrameCell cell)
    {
        if (LayerOfCell(cell) is not { } layer) return;
        var dropped = 0;
        ForEachSelectedRun(cell, "re-time it", (target, start, end) =>
        {
            dropped += _editor.ReduceToStep(target.Id, start, end, Math.Max(2, ExposureStep));
            AfterRetime(target);
        });
        AiStatus = dropped > 0
            ? $"Reduced to {Math.Max(2, ExposureStep)}s — discarded {dropped} drawing{(dropped == 1 ? "" : "s")}."
            : "Nothing to reduce in that range.";
    }

    // ---- timing presets (Q11's UI half) ----------------------------------------

    /// <summary>
    /// The patterns on offer: the built-ins, then whatever the artist has saved.
    /// </summary>
    /// <remarks>
    /// Built-ins first and never stored, so a later correction to "slow in"
    /// reaches everybody instead of being frozen into their settings file the
    /// first time they opened the app.
    /// </remarks>
    public ObservableCollection<TimingPreset> TimingPresets { get; } = [];

    [ObservableProperty]
    private TimingPreset? _selectedTimingPreset;

    /// <summary>Whether the selected pattern is one of the artist's own.</summary>
    public bool CanDeleteTimingPreset =>
        SelectedTimingPreset is { } preset && !TimingPreset.BuiltIns.Contains(preset);

    /// <summary>The cel menu's re-time item, naming the pattern the bar has chosen.</summary>
    /// <remarks>
    /// Naming it rather than offering the whole list again: a submenu on the cel
    /// would be a second picker to keep in step with the first, and the two
    /// disagreeing is the kind of thing an artist notices at the worst moment.
    /// </remarks>
    public string RetimeMenuLabel =>
        SelectedTimingPreset is { } preset ? $"Re-time to {preset.Name}" : "Re-time";

    partial void OnSelectedTimingPresetChanged(TimingPreset? value)
    {
        OnPropertyChanged(nameof(CanDeleteTimingPreset));
        OnPropertyChanged(nameof(RetimeMenuLabel));
    }

    private void LoadTimingPresets()
    {
        TimingPresets.Clear();
        foreach (var preset in TimingPreset.BuiltIns) TimingPresets.Add(preset);
        foreach (var preset in TimingPresetStore.Load()) TimingPresets.Add(preset);
        SelectedTimingPreset ??= TimingPresets.FirstOrDefault(p => p.Name == "On 2s") ?? TimingPresets.FirstOrDefault();
    }

    /// <summary>
    /// Re-time the cel's range to the selected pattern, as one undoable step.
    /// </summary>
    /// <remarks>
    /// The row grows or shrinks to fit the pattern rather than the selection,
    /// because "on 2s" must never mean "throw away half my drawings". The status
    /// line says which way it went, since a silent change of length on a long
    /// row is easy to miss.
    /// </remarks>
    public void ApplyTimingAt(FrameCell cell)
    {
        if (LayerOfCell(cell) is not { } layer) return;
        if (SelectedTimingPreset is not { } preset) return;

        var change = (Drawings: 0, Frames: 0, Grew: 0);
        ForEachSelectedRun(cell, "re-time it", (target, start, end) =>
        {
            var run = _editor.ApplyTiming(target.Id, start, end, preset);
            if (run.Drawings == 0) return;
            change = (change.Drawings + run.Drawings, change.Frames + run.Frames, change.Grew + run.Grew);
            AfterRetime(target);
        });
        if (change.Drawings == 0)
        {
            AiStatus = "Nothing to re-time there — that range holds no drawing of its own.";
            return;
        }

        var length = change.Grew switch
        {
            > 0 => $", {change.Grew} frame{(change.Grew == 1 ? "" : "s")} longer",
            < 0 => $", {-change.Grew} frame{(change.Grew == -1 ? "" : "s")} shorter",
            _ => "",
        };
        AiStatus =
            $"{preset.Name}: {change.Drawings} drawing{(change.Drawings == 1 ? "" : "s")} " +
            $"over {change.Frames} frame{(change.Frames == 1 ? "" : "s")}{length}.";
    }

    [RelayCommand]
    private void ApplySelectedTiming()
    {
        if (PickedOrCurrentCell() is { } cell) ApplyTimingAt(cell);
    }

    [ObservableProperty]
    private string _newTimingPresetName = "";

    [ObservableProperty]
    private string _newTimingPresetPattern = "";

    /// <summary>
    /// Save the typed pattern under the typed name. False when it will not parse.
    /// </summary>
    /// <remarks>
    /// A name already in use replaces that preset rather than adding a second
    /// with the same label, which is the only behaviour that leaves the list
    /// usable. Built-ins cannot be shadowed — an artist who saves "On 2s" gets
    /// their own entry beside it rather than silently overriding the one the
    /// manual describes.
    /// </remarks>
    public bool SaveTimingPreset()
    {
        var name = NewTimingPresetName.Trim();
        if (name.Length == 0) name = "Custom";
        if (!TimingPreset.TryParse(name, NewTimingPresetPattern, out var preset))
        {
            AiStatus = "A timing pattern is whole numbers of frames — \"2\", or \"1, 1, 2, 3, 4\".";
            return false;
        }

        var mine = TimingPresets.Where(p => !TimingPreset.BuiltIns.Contains(p)).ToList();
        if (mine.FirstOrDefault(p => string.Equals(p.Name, preset.Name, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            TimingPresets[TimingPresets.IndexOf(existing)] = preset;
        }
        else
        {
            TimingPresets.Add(preset);
        }

        TimingPresetStore.Save(TimingPresets.Where(p => !TimingPreset.BuiltIns.Contains(p)));
        SelectedTimingPreset = preset;
        NewTimingPresetName = "";
        NewTimingPresetPattern = "";
        AiStatus = $"Saved \"{preset.Name}\" — {preset.Pattern}.";
        return true;
    }

    /// <summary>Forget one of the artist's own patterns. Built-ins are not deletable.</summary>
    public void DeleteSelectedTimingPreset()
    {
        if (SelectedTimingPreset is not { } preset || TimingPreset.BuiltIns.Contains(preset)) return;
        TimingPresets.Remove(preset);
        TimingPresetStore.Save(TimingPresets.Where(p => !TimingPreset.BuiltIns.Contains(p)));
        SelectedTimingPreset = TimingPresets.FirstOrDefault();
        AiStatus = $"Deleted \"{preset.Name}\".";
    }

    private void AfterRetime(Layer layer)
    {
        foreach (var cel in layer.Cels)
        {
            if (cel.Frame is { } frame) _dirtyThumbIds.Add(frame.Id);
        }
        // Every re-timing operation can change the row's length, and stretching
        // already grew the scene with it. These three are derived from
        // Scene.FrameCount and have no notification of their own, so without
        // them the ruler and the scrub limit kept the old length until something
        // else happened to refresh them.
        OnPropertyChanged(nameof(TimelineExtent));
        OnPropertyChanged(nameof(MaxScrubFrame));
        OnPropertyChanged(nameof(FrameLabel));
        OnPropertyChanged(nameof(PlayheadPastTheEnd));
        SyncLayerRows();
        ClampCurrentFrame(publishIfUnchanged: false);
        _publish.InvalidateWholeCanvas();
        PublishSnapshot();
        RefreshThumbnails();
        MarkDocumentEdited();
    }

    [RelayCommand]
    private void StretchSelectedExposure()
    {
        if (PickedOrCurrentCell() is { } cell) StretchExposureAt(cell);
    }

    [RelayCommand]
    private void ReduceSelectedExposure()
    {
        if (PickedOrCurrentCell() is { } cell) ReduceToStepAt(cell);
    }

    // ---- Delete, Delete and pull, Insert blank frame (Q196) --------------------
    //
    // The X-sheet's three structural verbs. Each takes the whole cel selection —
    // or the clicked cel alone when it is outside the selection — and each is one
    // undo step however many layers it reaches. "Delete column" used to be a
    // fourth, separate verb; it is now what Delete and pull does when the
    // selection is a column (DocumentEditor.ColumnsOf), which is how the owner
    // described it: "remove the column and pull all next frames one back".
    //
    // The method names predate the menu's words: ClearCelAt is *Delete*,
    // DeleteCelAt is *Delete and pull*. Renaming them would touch every test
    // that drives the timeline for no change in behaviour.

    /// <summary>
    /// The real cels an operation started at <paramref name="cell"/> covers —
    /// every layer's selected cels, or the cell alone — paired with their layer.
    /// Cels past the end of the scene are dropped: there is nothing there.
    /// </summary>
    private List<(Layer Layer, int Index)> OpPicks(FrameCell cell)
    {
        var picks = new List<(Layer, int)>();
        foreach (var layerIndex in OpLayersFor(cell))
        {
            if (LayerAt(layerIndex) is not { } layer) continue;
            foreach (var i in OpCelsOn(cell, layerIndex))
            {
                if (i >= 0 && i < Scene.FrameCount) picks.Add((layer, i));
            }
        }
        return picks;
    }

    /// <summary>The picks on layers that accept edits, saying which refused.</summary>
    private List<(string LayerId, int Index)> EditablePicks(List<(Layer Layer, int Index)> picks, string verb)
    {
        var editable = new List<(string, int)>();
        foreach (var group in picks.GroupBy(p => p.Layer))
        {
            if (!CanEdit(group.Key, verb)) continue;
            editable.AddRange(group.Select(p => (p.Layer.Id, p.Index)));
        }
        return editable;
    }

    /// <summary>
    /// <b>Delete and pull</b>: remove the selected cels and pull what follows
    /// back. When the selection is a column — the same frames on every animated
    /// layer — the frames leave the <em>scene</em> and it gets shorter; otherwise
    /// each row is pulled back on its own and padded with holds, so the scene
    /// keeps its length and the other rows do not move. One undo step.
    /// </summary>
    /// <remarks>
    /// A document with one drawing layer (and paper) makes every selection a
    /// column, so there Delete and pull always shortens the scene — which is
    /// exactly "remove the frame and pull the rest back" when there is nothing
    /// else on the sheet to keep in step with.
    /// </remarks>
    public void DeleteCelAt(FrameCell cell)
    {
        using var held = HoldPublishes(); // B402: the edit, the playhead and the layer it lands on, one picture
        var picks = OpPicks(cell);
        if (picks.Count == 0) return;
        if (DocumentEditor.ColumnsOf(Scene, picks.Select(p => (p.Layer.Id, p.Index))) is { } columns)
        {
            DeleteColumns(columns);
            return;
        }
        var editable = EditablePicks(picks, "delete a cel on it");
        if (editable.Count == 0 || _editor.DeleteCelsAcross(editable) == 0) return;
        // Q212: a trailing empty trims the scene to its last drawing. Said either
        // way — the command used to do nothing here and say nothing.
        if (_editor.LastTrim > 0)
        {
            AiStatus = $"The scene now ends at frame {Scene.FrameCount}, after its last drawing.";
            CurrentFrameIndex = Math.Min(CurrentFrameIndex, Scene.FrameCount - 1);
        }
        else if (_editor.LastTrim == 0)
        {
            var last = Scene.Layers.FirstOrDefault(l => !l.IsBackground
                && l.Cels.Count >= Scene.FrameCount && l.Cels[Scene.FrameCount - 1].Frame is not null);
            AiStatus = last is null
                ? "Nothing to trim — the scene already ends at its last drawing."
                : $"Nothing to trim — “{last.Name}” has a drawing on the last frame.";
        }
        _allThumbsDirty = true;
        ClearCelRange(); // the indices it held have shifted out from under it
        RefreshThumbnails();
    }

    /// <summary>
    /// Take whole frames out of the scene — every layer's cel at each — and pull
    /// the rest of the sheet back. Q88's column delete, now reached through a
    /// column selection rather than a verb of its own.
    /// </summary>
    /// <remarks>
    /// Every layer loses a cel, so a locked one is a refusal for the whole
    /// operation rather than something to skip past: deleting the frame from
    /// four layers and not the fifth would slide those four out of step with
    /// it, which is worse than not deleting at all. The paper is the exception,
    /// because it is locked from birth and the editor carries its drawing along
    /// (<see cref="DocumentEditor.DeleteColumns"/>) — a lock check that counted
    /// it would refuse every column delete in the ordinary case.
    /// </remarks>
    private void DeleteColumns(IReadOnlyCollection<int> frames)
    {
        if (Scene.FrameCount <= 1)
        {
            AiStatus = "A scene is never shorter than one frame — there is no frame to pull back.";
            return;
        }
        if (ColumnLockReason() is { } lockedName)
        {
            AiStatus = $"“{lockedName}” is locked — unlock it to remove frames from the scene.";
            return;
        }
        var removed = _editor.DeleteColumns(frames);
        if (removed == 0) return;
        if (removed < frames.Count)
        {
            AiStatus = "A scene is never shorter than one frame, so the first one stayed.";
        }
        CurrentFrameIndex = Math.Min(CurrentFrameIndex, Scene.FrameCount - 1);
        _allThumbsDirty = true;
        ClearCelRange(); // the indices it held have shifted out from under it
        RefreshThumbnails();
    }

    /// <summary>
    /// The name to blame when a column edit must refuse — a drawing layer that
    /// is locked, or the locked folder it sits in — or null when every drawing
    /// layer takes the edit.
    /// </summary>
    /// <remarks>
    /// <see cref="Scene.IsLayerEditable"/> rather than <c>Layer.Locked</c>: a
    /// row edit already refuses a layer inside a locked folder (it goes through
    /// <c>CanEdit</c>), and a column edit that only read the layer's own flag
    /// would push that layer along with the rest. The folder is the reason, so
    /// the folder is what the message names. The paper is exempt for the
    /// reason <see cref="DeleteColumns"/> gives.
    /// </remarks>
    private string? ColumnLockReason()
    {
        if (Scene.Layers.FirstOrDefault(l => !l.IsBackground && !Scene.IsLayerEditable(l)) is not { } layer)
        {
            return null;
        }
        return layer.Locked ? layer.Name : FolderTree.LockedFolderOf(Scene, layer)?.Name ?? layer.Name;
    }

    /// <summary>
    /// <b>Delete</b>: the drawings in the selected cels go and the cels become
    /// holds; every slot stays, so nothing after them moves. One undo step.
    /// </summary>
    public void ClearCelAt(FrameCell cell)
    {
        using var held = HoldPublishes();
        var picks = OpPicks(cell);
        // One cel and no drawing on it is worth saying so; a selection with a
        // hold or two in it is not, because deleting the rest still did something.
        if (picks.Count == 1 && ExposureSheet.FrameAtExactIndex(picks[0].Layer, picks[0].Index) is null)
        {
            AiStatus = "That cel is a hold — there is no drawing on it to delete.";
            return;
        }
        var editable = EditablePicks(picks, "delete a cel on it");
        if (editable.Count == 0) return;
        if (_editor.ClearCelsAcross(editable) > 0) RefreshThumbnails();
    }

    /// <summary>
    /// <b>Insert empty cell</b> (Q196's <i>Insert blank frame</i>): a hold goes in <em>at</em> the cel, so the new
    /// cel shows the drawing before it and the cel and the rest of its row move
    /// right. A run of n selected cels inserts n holds at its start. When the
    /// selection is a column it is a column insert — every layer, the paper
    /// holding, references rippled. One undo step.
    /// </summary>
    /// <remarks>
    /// A row that runs past the end grows the scene, as Extend exposure does.
    /// A column insert refuses on a locked layer for the column delete's reason:
    /// pushing four rows and not the fifth slides them out of step.
    /// </remarks>
    /// <param name="arrive">
    /// Whether to go to the cel afterwards: its layer becomes the one being
    /// drawn on and the playhead moves to it. True for a verb aimed at a
    /// particular cel from its own menu, which has always done so; false from
    /// the keyboard and the Animation menu, where the cel is whichever is
    /// picked — picking no longer moves the layer (Q224), and a cel picked with
    /// Ctrl+click is picked without moving the playhead either.
    /// </param>
    public void InsertBlankFrameAt(FrameCell cell, bool arrive = true)
    {
        using var held = HoldPublishes();
        var picks = OpPicks(cell);
        if (picks.Count == 0)
        {
            AiStatus = "Past the end of the scene there is nothing to push along — draw there instead.";
            return;
        }
        int inserted;
        if (DocumentEditor.ColumnsOf(Scene, picks.Select(p => (p.Layer.Id, p.Index))) is { } columns)
        {
            if (ColumnLockReason() is { } lockedName)
            {
                AiStatus = $"“{lockedName}” is locked — unlock it to insert frames into the scene.";
                return;
            }
            inserted = _editor.InsertHoldColumns(columns);
        }
        else
        {
            var editable = EditablePicks(picks, "insert a blank frame on it");
            if (editable.Count == 0) return;
            inserted = _editor.InsertHolds(editable);
        }
        if (inserted == 0) return;
        _allThumbsDirty = true;
        ClearCelRange(); // the indices it held have shifted out from under it
        if (arrive)
        {
            ActiveLayerIndex = cell.LayerIndex;
            CurrentFrameIndex = Math.Min(cell.Index, Scene.FrameCount - 1);
        }
        RefreshThumbnails();
    }

    /// <summary>
    /// <b>Insert blank keyframe</b>: every empty cel in the selection becomes a
    /// keyframe with nothing drawn on it — a white cel, the sheet of paper before
    /// the first mark. Drawn cels are left as they are. One undo step.
    /// </summary>
    /// <remarks>
    /// Unlike the other three verbs this reaches past the end of the scene: a
    /// key there is an edit that lands, the same as drawing there (Q103), so the
    /// scene grows to it. Pushing frames along past the end has nothing to push,
    /// which is why Insert empty cell refuses there and this does not.
    /// </remarks>
    public void InsertBlankKeyframeAt(FrameCell cell)
    {
        using var held = HoldPublishes();
        var picks = new List<(Layer Layer, int Index)>();
        foreach (var layerIndex in OpLayersFor(cell))
        {
            if (LayerAt(layerIndex) is not { } layer) continue;
            foreach (var i in OpCelsOn(cell, layerIndex))
            {
                if (i >= 0) picks.Add((layer, i));
            }
        }
        var editable = EditablePicks(picks, "insert a blank keyframe on it");
        if (editable.Count == 0) return;
        if (_editor.KeyBlankCels(editable) == 0)
        {
            AiStatus = picks.Count == 1
                ? "That cel already has a drawing — Delete it first to start it blank."
                : "Every cel picked already has a drawing — a blank keyframe goes on an empty cel.";
            return;
        }
        RefreshThumbnails();
    }

    /// <summary>App-internal cel clipboard: a cel sequence (null = hold) + its source layer kind.</summary>
    private (List<Frame?> Frames, LayerKind Kind)? _celClipboard;

    public bool HasCelClipboard => _celClipboard is not null;

    /// <summary>
    /// Copy the cell — or the whole Shift+click range when the cell is inside
    /// it. A single hold cel copies the drawing it shows; ranges copy cels
    /// verbatim, holds included, so timing survives the round trip.
    /// </summary>
    public void CopyCel(FrameCell cell)
    {
        if (LayerOfCell(cell) is not { } layer) return;
        var cels = OpCelsOn(cell, cell.LayerIndex);
        List<Frame?> frames;
        if (cels.Count <= 1)
        {
            var exposed = ExposureSheet.ExposedFrame(layer, cell.Index);
            if (exposed is null)
            {
                AiStatus = "Nothing to copy — the cel is empty.";
                return;
            }
            frames = [DocumentEditor.CloneFrame(exposed)];
        }
        else
        {
            // Verbatim, holds included, so the timing survives the round trip —
            // and the cels a Ctrl+click left out are simply not in the list, so
            // a picked-out selection pastes as the sequence it looks like.
            frames = [];
            foreach (var i in cels)
            {
                frames.Add(DocumentEditor.CloneFrame(ExposureSheet.FrameAtExactIndex(layer, i)));
            }
        }
        _celClipboard = (frames, layer.Kind);
        // Stamped on the order the line clipboard shares, so Ctrl+V can paste
        // whichever of the two was filled last rather than always preferring
        // one of them.
        _celClipboardStamp = StrokeClipboard.NextOrder();
        OnPropertyChanged(nameof(HasCelClipboard));
        // The clipboard is one row's worth of cels, so a selection reaching
        // other layers is copied from this one and the rest is said out loud
        // rather than dropped silently.
        var otherLayers = OpLayersFor(cell).Count - 1;
        AiStatus = (frames.Count == 1 ? "Cel copied." : $"{frames.Count} cels copied.")
            + (otherLayers > 0 ? $" Selected cels on {otherLayers} other layer(s) were not copied." : "");
    }

    public void CutCel(FrameCell cell)
    {
        using var held = HoldPublishes();
        if (LayerOfCell(cell) is not { } layer) return;
        if (!CanEdit(layer, "cut a cel from it")) return;
        var cels = OpCelsOn(cell, cell.LayerIndex);
        if (cels.Count <= 1 && ExposureSheet.FrameAtExactIndex(layer, cell.Index) is null)
        {
            AiStatus = "Nothing to cut — the cel is a hold.";
            return;
        }
        CopyCel(cell);
        foreach (var (start, end) in RunsOf(cels)) _editor.ClearCels(layer.Id, start, end);
        RefreshThumbnails();
    }

    /// <summary>Paste the copied cel(s) starting at the cell (holds paste as holds).</summary>
    /// <param name="arrive">
    /// Whether to go to the cel afterwards: its layer becomes the one being
    /// drawn on and the playhead moves to it. True for a verb aimed at a
    /// particular cel from its own menu, which has always done so; false from
    /// the keyboard and the Animation menu, where the cel is whichever is
    /// picked — picking no longer moves the layer (Q224), and a cel picked with
    /// Ctrl+click is picked without moving the playhead either.
    /// </param>
    public void PasteCel(FrameCell cell, bool arrive = true)
    {
        using var held = HoldPublishes();
        if (_celClipboard is not { } clip)
        {
            AiStatus = "The cel clipboard is empty.";
            return;
        }
        if (LayerOfCell(cell) is not { } layer) return;
        if (!CanEdit(layer, "paste onto it")) return;

        var frames = new List<Frame?>(clip.Frames.Count);
        foreach (var source in clip.Frames)
        {
            // No conversion, and nothing refused. One frame class means a copied
            // cel is already the shape every layer takes — this used to rebuild
            // the frame as the other kind, and to reject a paste outright when a
            // baseline could not "become vector". Both were consequences of the
            // split rather than decisions: pixels and strokes always coexisted on
            // one frame, so there was never anything to convert.
            frames.Add(DocumentEditor.CloneFrame(source)); // fresh id per paste
        }
        _editor.SetFrameRange(layer.Id, cell.Index, frames);
        if (arrive)
        {
            ActiveLayerIndex = cell.LayerIndex;
            CurrentFrameIndex = Math.Min(cell.Index, Scene.FrameCount - 1);
        }
    }

    /// <summary>When the cel clipboard was filled, on the order it shares with the lines.</summary>
    private long _celClipboardStamp;

    /// <summary>
    /// Whether Ctrl+V means the copied lines rather than the copied cel: the
    /// line clipboard holds something, and it is the newer of the two.
    /// </summary>
    internal bool LinesAreTheFresherClipboard =>
        StrokeClipboard.HasContent && StrokeClipboard.Stamp > _celClipboardStamp;

    /// <summary>
    /// The cel at the playhead on the layer being drawn on. What a verb falls
    /// back to when no cel is picked — ask <see cref="SelectionOrCurrentCell"/>,
    /// not this, for "which cel does the artist mean".
    /// </summary>
    private FrameCell? CurrentCell()
    {
        var row = LayerRows.FirstOrDefault(r => r.SceneIndex == ActiveLayerIndex);
        return row?.Cells.FirstOrDefault(c => c.Index == CurrentFrameIndex);
    }

    // Q224. A plain click in another layer's row picks that cel and leaves the
    // layer being drawn on alone, so "the cel that is picked" and "the playhead
    // on my layer" can be different cels. Every verb below therefore asks
    // SelectionOrCurrentCell: the highlighted cel is the one acted on, and the
    // playhead's cel on the drawing layer only when nothing is picked. And none
    // of them changes the drawing layer — that is the double click's job, and
    // a Ctrl+V that moved it would undo the reason for the change.

    public void CopyCurrentCel()
    {
        if (PickedOrCurrentCell() is { } cell) CopyCel(cell);
    }

    public void CutCurrentCel()
    {
        if (PickedOrCurrentCell() is { } cell) CutCel(cell);
    }

    public void PasteCurrentCel()
    {
        if (PickedOrCurrentCell() is { } cell) PasteCel(cell, arrive: false);
    }

    // ---- Animation menu: the cel context menu's verbs, aimed at the playhead ----
    // A menu item has no cel under a pointer, so these are the same twins the
    // shortcuts above use: the active layer's cel at the current frame.

    /// <summary>Insert frame at the playhead's cel (Animation menu) — see <see cref="InsertFrameAt"/>.</summary>
    public void InsertFrameAtPlayhead(FrameRole role)
    {
        // A cel that is picked is the one meant (Q224) — on another layer, or
        // on this one away from the playhead, where Ctrl+click picks without
        // moving it. With nothing picked, or the pick being the playhead's own
        // cel, the cel menu's verb on the playhead's cel.
        if (PickedOrCurrentCell() is { } picked
            && (picked.LayerIndex != ActiveLayerIndex || picked.Index != CurrentFrameIndex))
        {
            InsertFrameAt(picked, role, arrive: false);
            return;
        }
        // The playhead's own cel: the same verb as the cel menu's — the lock
        // check, the selection it may sit in — and the playhead goes to the new
        // drawing, which is the one the artist asked for.
        InsertFrameAt(CurrentCell() ?? new FrameCell(CurrentFrameIndex) { LayerIndex = ActiveLayerIndex }, role);
    }

    /// <summary>Mark as, aimed at the picked cel or the playhead's (Animation menu).</summary>
    public void MarkCelAtPlayheadAs(FrameRole role)
    {
        if (PickedOrCurrentCell() is { } cell) MarkCelAs(cell, role);
    }

    public void ExtendExposureAtPlayhead()
    {
        if (PickedOrCurrentCell() is { } cell) ExtendExposureAt(cell);
    }

    public void ReduceExposureAtPlayhead()
    {
        if (PickedOrCurrentCell() is { } cell) ReduceExposureAt(cell);
    }

    // Delete, Delete and pull and Insert blank frame are the Timeline docker's
    // keys as well as menu items, and a key has no cel under a pointer. So these
    // three take the selection when there is one — wherever the playhead is —
    // and the playhead's cel only when nothing is selected. Ctrl+click picks
    // cels without moving the playhead, so "the playhead's cel, unless it
    // happens to be inside the selection" would make Delete ignore a selection
    // the artist can see, depending on where they last clicked plainly.

    public void ClearCelAtPlayhead()
    {
        if (SelectionOrCurrentCell() is { } cell) ClearCelAt(cell);
    }

    public void DeleteCelAtPlayhead()
    {
        if (SelectionOrCurrentCell() is { } cell) DeleteCelAt(cell);
    }

    public void InsertBlankFrameAtPlayhead()
    {
        if (SelectionOrCurrentCell() is { } cell) InsertBlankFrameAt(cell, arrive: false);
    }

    public void InsertBlankKeyframeAtPlayhead()
    {
        if (SelectionOrCurrentCell() is { } cell) InsertBlankKeyframeAt(cell);
    }

    /// <summary>
    /// A cel inside the selection (the playhead's, when it is one of them), or
    /// the playhead's cel when nothing is selected — the anchor that makes an
    /// operation cover the whole selection.
    /// </summary>
    private FrameCell? SelectionOrCurrentCell()
    {
        // Camera or pose keys picked on the Timeline, and no cel among them:
        // the selection names no cel, so falling back to the playhead's would
        // delete a drawing the artist did not pick — silently, since the keys
        // they did pick stay where they are.
        if (_keySelection.Count > 0 && !_keySelection.Any(k => k.IsCel))
        {
            AiStatus = "The selection has no cels in it — pick cels on the X-sheet, or clear the selection.";
            return null;
        }
        if (CurrentCell() is { } current
            && (_keySelection.Count == 0 || _keySelection.Contains(TimelineKey.Cel(current.LayerIndex, current.Index))))
        {
            return current;
        }
        // The earliest frame, and at that frame the topmost row: a set has no
        // order of its own, and "whichever was clicked first" is not something
        // an artist can see on the sheet.
        foreach (var (layer, index) in _celSelection.OrderBy(c => c.Index).ThenBy(c => RowPosition(c.Layer)))
        {
            var cell = LayerRows.FirstOrDefault(r => r.SceneIndex == layer)?.Cells.FirstOrDefault(c => c.Index == index);
            if (cell is not null) return cell;
        }
        return CurrentCell();
    }

    /// <summary>
    /// The picked cel when cels are picked, the playhead's on the drawing
    /// layer otherwise — for the verbs that cannot hurt.
    /// </summary>
    /// <remarks>
    /// <see cref="SelectionOrCurrentCell"/> refuses when only camera or pose
    /// keys are picked, and for Delete that is right: guessing a drawing to
    /// delete is not safe. Copying, pasting, re-timing and marking a role are
    /// not that kind of verb, and they worked on the playhead's cel with a
    /// camera key picked before Q224; a selection that names no cel is no
    /// reason for them to stop.
    /// </remarks>
    private FrameCell? PickedOrCurrentCell() =>
        _keySelection.Any(k => k.IsCel) ? SelectionOrCurrentCell() : CurrentCell();

    public void SetPlaybackStartAtPlayhead() =>
        PlaybackStartFrame = Math.Min(CurrentFrameIndex, Scene.FrameCount - 1);

    public void SetPlaybackEndAtPlayhead() =>
        PlaybackEndFrame = Math.Min(CurrentFrameIndex, Scene.FrameCount - 1);

    // ---- multi-cel selection ------------------------------------------------------

    /// <summary>
    /// The cels picked in the timeline: Shift+click lays a run from the anchor,
    /// Ctrl+click adds or removes one cel at a time.
    /// </summary>
    /// <remarks>
    /// A set rather than the <c>(Layer, Start, End)</c> triple this used to be.
    /// A triple can only say "one contiguous run on one row", which is exactly
    /// what Ctrl+click is for departing from — and the shapes an artist reaches
    /// for (every third cel of a cycle, the same two cels on four layers) have
    /// holes in them by construction. <see cref="CelRange"/> still answers the
    /// old question for the callers that only ever asked it.
    /// </remarks>
    private readonly HashSet<TimelineKey> _keySelection = [];

    /// <summary>
    /// The cels in the selection, which is all the X-sheet and the cel
    /// operations can act on. Camera and pose keys are in the same set and are
    /// simply not cels; see <see cref="TimelineKey"/> for why one set holds all
    /// three.
    /// </summary>
    private IEnumerable<(int Layer, int Index)> _celSelection =>
        _keySelection.Where(k => k.IsCel).Select(k => (k.LayerIndex, k.Frame));

    /// <summary>The selected cels, as (scene layer index, frame index) pairs.</summary>
    public IReadOnlySet<TimelineKey> KeySelection => _keySelection;

    /// <summary>The cel half of the selection, as (scene layer index, frame) pairs.</summary>
    public IReadOnlySet<(int Layer, int Index)> CelSelection => _celSelection.ToHashSet();

    /// <summary>
    /// The selection read as one contiguous run on one row, or null when it is
    /// not one — empty, holed by a Ctrl+click, or spread across layers.
    /// </summary>
    /// <remarks>
    /// The shape the selection used to be stored in, kept because "is a single
    /// run marked, and where" is still the only question some callers have.
    /// </remarks>
    public (int Layer, int Start, int End)? CelRange
    {
        get
        {
            var cels = _celSelection.ToList();
            if (cels.Count == 0) return null;
            var layer = cels[0].Layer;
            if (cels.Any(c => c.Layer != layer)) return null;
            var start = cels.Min(c => c.Index);
            var end = cels.Max(c => c.Index);
            return end - start + 1 == cels.Count ? (layer, start, end) : null;
        }
    }

    /// <summary>
    /// Shift+click: select the block from the anchor cel to this one — every
    /// frame between them on every row between them, as a spreadsheet does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The block <em>replaces</em> the selection rather than adding to it, which
    /// is what makes Shift a way to correct an overshoot: click 4, Shift+click
    /// 20, then Shift+click 12 and the selection is 4–12 rather than 4–20 with a
    /// second run bolted on. Ctrl is the additive gesture; Shift is the ranging
    /// one, and giving both the same job would leave no way to shrink a run.
    /// </para>
    /// <para>
    /// <b>Across rows since Q207.</b> It used to range along one row and drop
    /// the anchor when the click landed on another, so a block over several
    /// layers had to be Ctrl+clicked a cel at a time — the selection the X-sheet
    /// deletes and the animation-aware tools are meant to act on.
    /// </para>
    /// </remarks>
    public void RangeSelectTo(FrameCell cell)
    {
        if (cell.IsVirtual) return;
        var anchor = _celAnchor;
        if (RowPosition(anchor.Layer) < 0) anchor = (cell.LayerIndex, cell.Index);
        SelectBlock(anchor, (cell.LayerIndex, cell.Index));
    }

    /// <summary>
    /// A drag across the sheet (Q207): the block from the cel the press landed
    /// on to the one under the pointer now. The press cel becomes the anchor, so
    /// a Shift+click afterwards resizes the same block.
    /// </summary>
    public void DragSelectTo(FrameCell from, FrameCell to)
    {
        if (from.IsVirtual) return;
        _celAnchor = (from.LayerIndex, from.Index);
        SelectBlock(_celAnchor, (to.LayerIndex, to.Index));
    }

    /// <summary>
    /// Where a scene layer sits among the layers the sheet shows, or -1 — which
    /// is also the answer for a layer folded away inside its folder (Q227).
    /// </summary>
    private int RowPosition(int sceneLayer)
    {
        var r = 0;
        foreach (var row in SheetLayerRows)
        {
            if (row.SceneIndex == sceneLayer) return r;
            r++;
        }
        return -1;
    }

    /// <summary>
    /// Select every cel in the rectangle between two corners, in the sheet's row
    /// order — which is the order on screen, not the scene's stacking order.
    /// </summary>
    /// <remarks>
    /// Frames past the end of the scene are left out: there is no cel there to
    /// act on (Q103), so a block dragged into the hatch stops at its edge.
    /// </remarks>
    private void SelectBlock((int Layer, int Index) a, (int Layer, int Index) b)
    {
        var ra = RowPosition(a.Layer);
        var rb = RowPosition(b.Layer);
        if (ra < 0 || rb < 0) return;
        var first = Math.Min(a.Index, b.Index);
        var last = Math.Min(Math.Max(a.Index, b.Index), Scene.FrameCount - 1);
        _keySelection.Clear();
        // The rows on screen between the two corners. A layer folded away
        // inside a folder is not one of them: a block is what the eye sweeps,
        // and a cel nobody can see must not be picked by sweeping past it.
        var shown = SheetLayerRows.ToList();
        for (var r = Math.Min(ra, rb); r <= Math.Max(ra, rb); r++)
        {
            var layer = shown[r].SceneIndex;
            for (var i = first; i <= last; i++) _keySelection.Add(TimelineKey.Cel(layer, i));
        }
        RefreshTimelineSelection();
    }

    /// <summary>
    /// Ctrl+click: add this cel to the selection, or drop it when it is already in.
    /// </summary>
    /// <remarks>
    /// The cel also becomes the anchor either way, so a Ctrl+click followed by a
    /// Shift+click ranges from where the hand last was rather than from wherever
    /// the previous plain click happened to be.
    /// </remarks>
    public void ToggleCelSelection(FrameCell cell)
    {
        if (cell.IsVirtual) return;
        var key = TimelineKey.Cel(cell.LayerIndex, cell.Index);
        if (!_keySelection.Add(key)) _keySelection.Remove(key);
        _celAnchor = (cell.LayerIndex, cell.Index);
        RefreshTimelineSelection();
    }

    public void ClearCelRange()
    {
        if (_keySelection.Count == 0) return;
        _keySelection.Clear();
        RefreshTimelineSelection();
    }

    private void RefreshCelSelectionHighlights()
    {
        foreach (var row in LayerRows)
        {
            foreach (var c in row.Cells)
            {
                c.IsSelected = _keySelection.Contains(TimelineKey.Cel(c.LayerIndex, c.Index));
            }
        }
    }

    /// <summary>
    /// The cels on one layer that an operation started at <paramref name="cell"/>
    /// covers: the selected ones when the cell is inside the selection, else just
    /// the cell. Ascending, no duplicates.
    /// </summary>
    private List<int> OpCelsOn(FrameCell cell, int layerIndex)
    {
        if (!_keySelection.Contains(TimelineKey.Cel(cell.LayerIndex, cell.Index)))
        {
            return cell.LayerIndex == layerIndex ? [cell.Index] : [];
        }
        return _celSelection.Where(c => c.Layer == layerIndex).Select(c => c.Index).Order().ToList();
    }

    /// <summary>
    /// Run a per-cel operation over every cel the operation reaches — the
    /// selection when the cell is inside it, else just that cell — skipping any
    /// layer that refuses edits and saying which.
    /// </summary>
    /// <remarks>
    /// <b>Descending, and that is the whole reason this is a helper rather than
    /// a loop at each call site.</b> Extending an exposure pushes the rest of
    /// the row down; reducing pulls it up. Applied up the row, the second cel an
    /// artist picked no longer means the cel they picked, because the first
    /// operation moved it. Worked from the end, every index still means what it
    /// meant when it was clicked.
    /// </remarks>
    private void ForEachSelectedCel(FrameCell cell, string verb, Action<Layer, int> apply)
    {
        using var held = HoldPublishes(); // extend and reduce exposure, across every picked cel
        foreach (var layerIndex in OpLayersFor(cell))
        {
            if (LayerAt(layerIndex) is not { } layer) continue;
            if (!CanEdit(layer, verb)) continue;
            foreach (var index in OpCelsOn(cell, layerIndex).OrderDescending()) apply(layer, index);
        }
    }

    /// <summary>
    /// The same, for the operations that take a <em>run</em> rather than a cel:
    /// each contiguous run of selected cels, latest first.
    /// </summary>
    /// <remarks>
    /// Re-timing a range is not the same as re-timing each of its cels, so these
    /// cannot use <see cref="ForEachSelectedCel"/> — a preset applied cel by cel
    /// would lay its whole pattern on every one. A Ctrl+click selection with a
    /// hole in it is two runs, and two runs is what they get.
    /// </remarks>
    private void ForEachSelectedRun(FrameCell cell, string verb, Action<Layer, int, int> apply)
    {
        foreach (var layerIndex in OpLayersFor(cell))
        {
            if (LayerAt(layerIndex) is not { } layer) continue;
            if (!CanEdit(layer, verb)) continue;
            foreach (var (start, end) in RunsOf(OpCelsOn(cell, layerIndex))) apply(layer, start, end);
        }
    }

    /// <summary>
    /// Every layer an operation started at <paramref name="cell"/> reaches:
    /// each layer holding a selected cel when the cell is inside the selection,
    /// else just the cell's own layer.
    /// </summary>
    private List<int> OpLayersFor(FrameCell cell) =>
        _keySelection.Contains(TimelineKey.Cel(cell.LayerIndex, cell.Index))
            ? _celSelection.Select(c => c.Layer).Distinct().Order().ToList()
            : [cell.LayerIndex];

    /// <summary>
    /// Ascending indices split into contiguous runs, latest run first.
    /// </summary>
    /// <remarks>
    /// Descending, because the callers that need runs are the ones that
    /// <em>remove</em> cels and pull the rest of the row back. Deleting 2–3
    /// before 7–8 would leave 7–8 pointing two cels further along than the
    /// artist selected, so a discontiguous delete has to be worked from the end.
    /// </remarks>
    private static List<(int Start, int End)> RunsOf(List<int> indices)
    {
        var runs = new List<(int Start, int End)>();
        foreach (var i in indices)
        {
            if (runs.Count > 0 && runs[^1].End == i - 1) runs[^1] = (runs[^1].Start, i);
            else runs.Add((i, i));
        }
        runs.Reverse();
        return runs;
    }

    /// <summary>
    /// Drop of a dragged cel: move (or Ctrl-copy) the drawing along its row —
    /// and, when the drawing is one of several selected, everything selected
    /// with it by the same number of frames.
    /// </summary>
    /// <remarks>
    /// The selection travels as a block because that is what was picked up: a
    /// run on one layer re-timed in one pull, or the same frames down several
    /// layers kept in step. A drawing outside the selection moves alone and
    /// leaves the selection where it was.
    /// </remarks>
    public void MoveCel(FrameCell from, FrameCell to, bool copy)
    {
        if (from.LayerIndex != to.LayerIndex)
        {
            AiStatus = "Cels move along their own layer row.";
            return;
        }
        if (LayerOfCell(from) is not { } layer) return;
        var grabbed = TimelineKey.Cel(from.LayerIndex, from.Index);
        if (_keySelection.Count > 1 && _keySelection.Contains(grabbed))
        {
            var delta = to.Index - from.Index;
            var moved = copy ? CopySelectedCels(delta) : RetimeSelection(grabbed, delta);
            if (moved == 0) return;
        }
        else
        {
            _editor.MoveCel(layer.Id, from.Index, to.Index, copy);
        }
        ActiveLayerIndex = from.LayerIndex;
        CurrentFrameIndex = Math.Min(to.Index, Scene.FrameCount - 1);
    }

    /// <summary>
    /// Ctrl+drop of a selected block: a copy of every selected drawing lands
    /// <paramref name="delta"/> frames along its own row, as one undo step, and
    /// the selection moves onto the copies.
    /// </summary>
    /// <remarks>
    /// Cels only. A camera or bone key selected on the Timeline tab is retimed
    /// by a move and has no meaning as a copy made from the X-sheet. Ordered by
    /// direction for <see cref="RetimeSelection"/>'s reason: a copy must be
    /// taken from a cel before another copy lands on it.
    /// </remarks>
    private int CopySelectedCels(int delta)
    {
        if (delta == 0) return 0;
        var cels = _keySelection.Where(k => k.IsCel).ToList();
        if (cels.Any(k => k.Frame + delta < 0)) return 0;
        var ordered = delta > 0
            ? cels.OrderByDescending(k => k.Frame).ToList()
            : cels.OrderBy(k => k.Frame).ToList();

        var copied = 0;
        var revision = _editor.NextRevision;
        _editor.Perform(doc =>
        {
            foreach (var key in ordered)
            {
                if (key.LayerIndex < 0 || key.LayerIndex >= doc.Scene.Layers.Count) continue;
                var id = doc.Scene.Layers[key.LayerIndex].Id;
                if (DocumentEditor.MoveCelIn(doc, id, key.Frame, key.Frame + delta, copy: true)) copied++;
            }
        }, label: "Copy cels");
        if (copied == 0)
        {
            _editor.DiscardStep(revision);
            return 0;
        }

        _keySelection.Clear();
        foreach (var key in cels) _keySelection.Add(key with { Frame = key.Frame + delta });
        _celAnchor = (_celAnchor.Layer, _celAnchor.Index + delta);
        AfterRetimeSelection(ordered);
        AiStatus = copied == 1 ? "Cel copied." : $"{copied} cels copied.";
        return copied;
    }

    // ---- frame markers --------------------------------------------------------------

    /// <summary>Ruler tags, refreshed as a new list so the ruler re-renders.</summary>
    [ObservableProperty]
    private IReadOnlyList<FrameMarker> _markersView = [];

    public FrameMarker? MarkerAt(int frame) => Scene.Markers.FirstOrDefault(m => m.Frame == frame);

    /// <summary>
    /// Set or replace the marker at a frame, keeping what the label does not own.
    /// </summary>
    /// <remarks>
    /// This <em>replaces</em> the marker, so its note and its event flag have to be
    /// carried across explicitly. Without that, renaming a marker would silently
    /// throw away the prose attached to it and un-export an engine event — a
    /// deletion disguised as an edit, and the kind that is only noticed later.
    /// </remarks>
    public void SetMarkerAt(int frame, string label, string color)
    {
        var existing = MarkerAt(frame);
        var note = existing?.Note;
        var isEvent = existing?.IsEvent;

        _editor.Perform(doc =>
        {
            doc.Scene.Markers.RemoveAll(m => m.Frame == frame);
            doc.Scene.Markers.Add(new FrameMarker
            {
                Frame = frame,
                Label = label.Trim(),
                Color = color,
                Note = note,
                IsEvent = isEvent,
            });
            doc.Scene.Markers.Sort((a, b) => a.Frame.CompareTo(b.Frame));
        });
    }

    /// <summary>
    /// Attach prose to the marker at a frame, making one if there is none.
    /// </summary>
    /// <remarks>
    /// A note needs somewhere to live, and a frame the artist wants to write about
    /// is a frame worth marking — so writing a note on an unmarked frame creates
    /// the marker rather than refusing. Clearing the text back to nothing removes
    /// the note but keeps the marker, because the marker may be doing its own job.
    /// </remarks>
    public void SetMarkerNoteAt(int frame, string? note)
    {
        var trimmed = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (trimmed is null && MarkerAt(frame) is null) return;

        _editor.Perform(doc =>
        {
            if (doc.Scene.Markers.FirstOrDefault(m => m.Frame == frame) is { } marker)
            {
                marker.Note = trimmed;
                return;
            }
            doc.Scene.Markers.Add(new FrameMarker { Frame = frame, Note = trimmed });
            doc.Scene.Markers.Sort((a, b) => a.Frame.CompareTo(b.Frame));
        });
    }

    /// <summary>Whether the marker at a frame is exported to an engine.</summary>
    public void SetMarkerIsEventAt(int frame, bool isEvent)
    {
        if (MarkerAt(frame) is null) return;
        // Null rather than false when off, so an ordinary marker writes no key.
        _editor.Perform(doc =>
        {
            if (doc.Scene.Markers.FirstOrDefault(m => m.Frame == frame) is { } marker)
            {
                marker.IsEvent = isEvent ? true : null;
            }
        });
    }

    /// <summary>Markers carrying prose, in frame order. What a notes list shows.</summary>
    public IReadOnlyList<FrameMarker> Notes =>
        Scene.Markers.Where(m => m.HasNote).OrderBy(m => m.Frame).ToList();

    /// <summary>
    /// Jump to the next marker after the playhead. False when there is none.
    /// </summary>
    /// <remarks>
    /// What "timeline bookmarks" actually wanted, and the one thing genuinely
    /// missing: a named point you can *reach*. Markers have existed since M9c and
    /// there has never been a way to walk between them, so on a long sheet they
    /// were labels you had to hunt for by eye.
    /// </remarks>
    public bool GoToNextMarker()
    {
        var next = Scene.Markers.Where(m => m.Frame > CurrentFrameIndex).OrderBy(m => m.Frame).FirstOrDefault();
        if (next is null) return false;
        CurrentFrameIndex = Math.Clamp(next.Frame, 0, Math.Max(0, Scene.FrameCount - 1));
        return true;
    }

    /// <summary>Jump to the marker before the playhead. False when there is none.</summary>
    public bool GoToPreviousMarker()
    {
        var previous = Scene.Markers
            .Where(m => m.Frame < CurrentFrameIndex)
            .OrderByDescending(m => m.Frame)
            .FirstOrDefault();
        if (previous is null) return false;
        CurrentFrameIndex = Math.Clamp(previous.Frame, 0, Math.Max(0, Scene.FrameCount - 1));
        return true;
    }

    [RelayCommand]
    private void NextMarker() => GoToNextMarker();

    [RelayCommand]
    private void PreviousMarker() => GoToPreviousMarker();

    public void RemoveMarkerAt(int frame)
    {
        if (MarkerAt(frame) is null) return;
        _editor.Perform(doc => doc.Scene.Markers.RemoveAll(m => m.Frame == frame));
    }

    /// <summary>
    /// Deterministic inbetweens across the run the playhead sits in — extreme
    /// to extreme, filling every gap and passing through any breakdown on the
    /// way. Strokes are interpolated, then re-rendered by the same brush
    /// pipeline as hand-painted frames when the cels are displayed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The run rather than the interval (Q83).</b> This used to fill to the
    /// next <em>drawing</em>, so a breakdown ended the span and the easing
    /// restarted at it — one slow-out/slow-in the animator drew across a run
    /// came out as two, stuttering at the breakdown. It also meant the artist
    /// ran the command once per gap, and that the timing chart on the opening
    /// key described a different span here than it did in
    /// <see cref="SpacingChart"/>, which has closed runs at extremes all along.
    /// </para>
    /// <para>
    /// A document with no breakdowns is unaffected: <c>Key</c> is the default
    /// role, so every drawing is an extreme and the run is the interval.
    /// </para>
    /// <para>
    /// One undo step for the whole run — <see cref="DocumentEditor.InsertRunInbetweens"/>
    /// exists for that and nothing else.
    /// </para>
    /// </remarks>
    [RelayCommand]
    private void InsertInbetweens()
    {
        var layer = ActiveLayer;
        var run = ExposureSheet.RunAt(layer, CurrentFrameIndex);
        if (run.Count < 2) return;

        var aIndex = run[0];
        var span = (double)(run[^1] - aIndex);
        var stops = run
            .Select(i => new Inbetweener.RunStop(
                (i - aIndex) / span, StrokesOf(layer.Cels[i].Frame!), layer.Cels[i].Frame!.Matches))
            .ToList();

        // The opening extreme's timing chart wins over the bar's count and
        // easing (Q58), and Q83 settled what it spans: the whole run, which is
        // what SpacingChart already reads it as. A rung is a position across
        // the run, so it lands in whichever gap contains it.
        var chart = layer.Cels[aIndex].Frame!.Chart;
        var charted = chart is { Count: > 0 };
        var easing = charted ? Easing.Linear : TweenEasing;

        // Which new drawings go where. Grouped by gap, because that is how they
        // are inserted and because a rung that coincides with a drawing the
        // artist already made is a rung that is already satisfied.
        var gaps = new List<(int AIndex, List<double> Times)>();
        for (var k = 0; k < stops.Count - 1; k++)
        {
            double lo = stops[k].Time, hi = stops[k + 1].Time;
            var times = charted
                ? chart!.Where(rung => rung > lo + RungEpsilon && rung < hi - RungEpsilon).ToList()
                : [.. Enumerable.Range(1, TweenCount).Select(j => lo + (hi - lo) * j / (TweenCount + 1))];
            gaps.Add((run[k], times));
        }

        var filled = gaps
            .Select(gap => (
                gap.AIndex,
                Frames: (IReadOnlyList<Frame?>)Inbetweener
                    .InbetweenRun(stops, gap.Times, easing)
                    .Select((strokes, k) => (Frame?)NewFrameFor(layer, CleanedIfAsked(strokes, gap.Times[k], stops), FrameRole.Inbetween))
                    .ToList()))
            .Where(gap => gap.Frames.Count > 0)
            .ToList();
        if (filled.Count == 0) return;

        _editor.InsertRunInbetweens(layer.Id, filled);
        CurrentFrameIndex = Math.Min(aIndex + 1, Scene.FrameCount - 1);
        // Q299: the opt-in AI review, after the insert has landed as its own step.
        ReviewAfterInsert = ReviewInsertedIfAskedAsync(layer.Id, [.. filled.SelectMany(g => g.Frames).OfType<Frame>().Select(f => f.Id)]);
    }

    /// <summary>
    /// How close a chart rung has to be to a drawing already in the run to
    /// count as describing it rather than asking for a new one. Half a frame
    /// on a twenty-frame run, which is finer than a rung can be authored.
    /// </summary>
    private const double RungEpsilon = 0.025;

    // ---- timing charts (Q58) ----------------------------------------------------

    /// <summary>
    /// The timing chart on the key at or before <paramref name="cell"/>'s
    /// frame on its layer, or null — either no chart, or no key.
    /// </summary>
    public IReadOnlyList<double>? ChartAt(FrameCell cell)
    {
        if (LayerOfCell(cell) is not { } layer) return null;
        var at = ExposureSheet.KeyIndexAtOrBefore(layer, cell.Index);
        return at < 0 ? null : layer.Cels[at].Frame?.Chart;
    }

    /// <summary>The frame the chart under <paramref name="cell"/> belongs to, for the editor's title.</summary>
    public int ChartAnchorFrame(FrameCell cell) =>
        LayerOfCell(cell) is { } layer ? ExposureSheet.KeyIndexAtOrBefore(layer, cell.Index) : -1;

    /// <summary>
    /// How many drawings currently sit between the chart's extreme and the
    /// next key, or null when there is no next key yet. The editor derives
    /// its live/stale line from this — a chart whose rung count disagrees is
    /// ignored by the spacing curve, and that has to be visible where the
    /// chart is edited or the artist discovers it by counting.
    /// </summary>
    public int? ChartRunInbetweens(FrameCell cell)
    {
        if (LayerOfCell(cell) is not { } layer) return null;
        var a = ExposureSheet.KeyIndexAtOrBefore(layer, cell.Index);
        if (a < 0) return null;
        var b = ExposureSheet.NextKeyIndex(layer, a);
        if (b < 0) return null;
        var count = 0;
        for (var i = a + 1; i < b; i++)
        {
            if (ExposureSheet.FrameAtExactIndex(layer, i) is not null) count++;
        }
        return count;
    }

    /// <summary>
    /// Write (or clear, with null/empty) the timing chart on the key at or
    /// before <paramref name="cell"/>'s frame on its layer. One undo step —
    /// a chart is authored timing, the same as a re-time.
    /// </summary>
    public void SetChartAt(FrameCell cell, IEnumerable<double>? rungs)
    {
        if (LayerOfCell(cell) is not { } layer) return;
        if (!CanEdit(layer, "chart its timing")) return;
        var at = ExposureSheet.KeyIndexAtOrBefore(layer, cell.Index);
        if (at < 0 || layer.Cels[at].Frame is not { } frame) return;
        var chart = Lightbox.Core.Inbetween.TimingChart.Normalise(rungs);
        if (ChartsEqual(frame.Chart, chart)) return;

        var layerId = layer.Id;
        var frameId = frame.Id;
        _editor.Perform(doc =>
        {
            var target = doc.Scene.Layers.FirstOrDefault(l => l.Id == layerId)?
                .Cels.FirstOrDefault(c => c.Frame?.Id == frameId)?.Frame;
            if (target is not null) target.Chart = chart is null ? null : [.. chart];
        });
        OnPropertyChanged(nameof(GraphSeriesList));   // the intended curve reads it
    }

    private static bool ChartsEqual(IReadOnlyList<double>? a, IReadOnlyList<double>? b) =>
        (a is null && b is null)
        || (a is not null && b is not null && a.SequenceEqual(b));

    private static List<Stroke> StrokesOf(Frame frame) => frame.Strokes;

    /// <summary>
    /// Resolve a frame's stroke list by id inside a given document instance —
    /// delta undo steps must not capture object references, because a
    /// snapshot-undo in between replaces the whole instance tree.
    /// </summary>
    /// <summary>Remove a stroke by id — reference equality dies when a snapshot-undo swaps in a cloned tree.</summary>
    /// <summary>Take a stroke out of a drawing by id; the stroke taken, or null when it was not there.</summary>
    private static Stroke? RemoveStrokeById(Doc doc, string frameId, string strokeId) =>
        TakeLast(StrokeListIn(doc, frameId), s => s.Id == strokeId);

    /// <summary>
    /// Take every match out of a list, as <c>RemoveAll</c> did, and hand back the
    /// last for the redo (B415). For placements, carves and frame groups, whose
    /// undo always removed every match: a file written while B415 was open can
    /// hold one twice, and their undo still leaves none.
    /// </summary>
    private static T? TakeEvery<T>(List<T>? list, Predicate<T> match) where T : class
    {
        var last = list?.FindLast(match);
        list?.RemoveAll(match);
        return last;
    }

    /// <summary>
    /// Take the last match out of a list and hand it back (B415): an undo keeps
    /// what it took out of the document, so its redo can put that back rather
    /// than the object the step was made with. One match only, as stroke undo
    /// always took — a stroke held twice keeps its other copy, as on main.
    /// </summary>
    private static T? TakeLast<T>(List<T>? list, Predicate<T> match) where T : class
    {
        var index = list?.FindLastIndex(match) ?? -1;
        if (index < 0) return null;
        var item = list![index];
        list.RemoveAt(index);
        return item;
    }

    private static List<Stroke>? StrokeListIn(Doc doc, string frameId)
    {
        foreach (var layer in doc.Scene.Layers)
        {
            // A mask's drawing is a frame like any other, and mask strokes
            // undo through this resolver like any other — it just lives on
            // the layer instead of in a cel.
            if (layer.Mask is { } mask && mask.Frame.Id == frameId) return StrokesOf(mask.Frame);
            foreach (var cel in layer.Cels)
            {
                if (cel.Frame is { } frame && frame.Id == frameId) return StrokesOf(frame);
            }
        }
        return null;
    }

    /// <summary>A new frame carrying the given strokes.</summary>
    /// <remarks>
    /// Took a <see cref="Layer"/> to pick a frame class from its kind, and both
    /// arms of that switch now construct the same thing. The parameter stays so
    /// every call site keeps reading as "a frame for this layer" — the layer is
    /// what a caller has to hand, and threading it through costs nothing.
    /// </remarks>
    private static Frame NewFrameFor(Layer layer, List<Stroke> strokes, FrameRole role = FrameRole.Key) =>
        new() { Strokes = strokes, Role = role };
}
